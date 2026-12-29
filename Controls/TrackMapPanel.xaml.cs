using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Localization;
using Chassis_Master_Test_Suite.Map;
using Chassis_Master_Test_Suite.Themes;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>
/// 车辆轨迹地图面板。
///
/// 数据层用真实经纬度（内部换算成以轨迹中心为原点的"米"平面），
/// 显示层是 ScottPlot 画的轨迹 + 一层屏幕层的比例尺网格。
///
/// 网格行为（用户明确要求）：
///     类似底图的固定比例尺。
///     拖动平移时完全不动（方便来回拖动核对尺寸），
///     只有滚轮缩放时间距才跟着变。
///
/// 所以网格画在 GridOverlay 这个 Canvas 上，
/// 它的位置只由"当前每像素多少米"决定，跟轨迹的世界坐标无关。
///
/// 坐标系约定：X 正东、Y 正北，单位米。
/// 横向和纵向锁定等比例（plot.Axes.SquareUnits()），
/// 否则环形轨迹会被拉成椭圆。
/// </summary>
public partial class TrackMapPanel : UserControl
{
    /// <summary>
    /// Soft cap for drawn polyline vertices (stride decimation above this).
    /// 15k keeps ScottPlot + basemap responsive on multi-million-sample NCOM;
    /// full samples stay in _samples for cursor / gate / analysis sync.
    /// </summary>
    private const int MaxDisplayPoints = 15_000;

    /// <summary>
    /// 网格线大致每隔这么多像素一条。
    /// 实际间距会被 NiceDistanceStep 收敛成 1/2/5/10... 的整齐米数。
    /// </summary>
    private const double GridTargetPixels = 20.0;

    /// <summary>
    /// Limit expensive full rebuilds. Live appends can follow each 100 ms UI tick.
    /// </summary>
    private const int MinRefreshIntervalMilliseconds = 250;

    /// <summary>
    /// 鼠标离轨迹这么多个像素以内才算"悬停到轨迹上"。
    /// </summary>
    private const double HoverPickPixels = 14.0;

    public readonly record struct TrackLayer(
        string Name,
        string ColorHex,
        IReadOnlyList<VehicleSample> Samples,
        object? Identity = null,
        bool IsLive = false,
        bool IsVisible = true,
        int SourceIndex = -1);

    public readonly record struct CompareCursor(
        VehicleSample Sample,
        string ColorHex,
        int RunNumber);

    private readonly ScottPlot.WPF.WpfPlot _wpfPlot = new();
    private readonly List<TrackLayer> _tracks = new();
    private int? _selectedTrackSourceIndex;
    private object _liveTrackIdentity = new();
    private IReadOnlyList<TrackLayer>? _live3DTracks;
    internal Func<VehicleSample?>? ReadLiveSample { get; set; }
    private List<double>? _liveXs, _liveYs;
    private (double South, double North, double West, double East) _liveBounds;
    private int _liveStride;
    private readonly Dictionary<(double Latitude, double Longitude), (int Count, int Stride, double DistanceSq, double Altitude)> _gateAltitudes = new();
    /// <summary>所有轨迹样本展平，供点选/悬停；与 _sampleTrackIndex 对齐。</summary>
    private readonly List<VehicleSample> _samples = new();
    private readonly List<int> _sampleTrackIndex = new();
    private readonly Dictionary<VehicleSample, bool> _sampleVisibility = new(ReferenceEqualityComparer.Instance);
    private readonly Stopwatch _refreshStopwatch = Stopwatch.StartNew();

    /// <summary>
    /// 当前轨迹的投影（原点 = 轨迹外接矩形中心）。
    /// 只在换数据源时重建，实时采集期间保持不动，
    /// 否则轨迹会随着新数据加入而整体漂移。
    /// </summary>
    private TrackProjection? _projection;

    /// <summary>
    /// 用来判断"是不是换了一批数据"。
    /// 用第一条样本的经纬度做锚点：实时采集时它永远不变，
    /// 打开另一个 VBO 时它必然变化。
    /// </summary>
    private (double Latitude, double Longitude)? _projectionAnchor;

    private ScottPlot.Plottables.Scatter? _track;

    /// <summary>曲线光标对应的车辆位置标记。</summary>
    private readonly VehicleCursorLayer _vehicleCursors;
    private IReadOnlyList<CompareCursor> _compareCursors = Array.Empty<CompareCursor>();

    /// <summary>当前光标样本；null 表示跟最新点。</summary>
    private VehicleSample? _cursorSample;

    private IReadOnlyList<AnnotatedTestRun> _runHighlights = Array.Empty<AnnotatedTestRun>();
    // (samples live on each AnnotatedTestRun)
    private int? _selectedRunNumber;
    private readonly List<ScottPlot.Plottables.Scatter> _runHighlightPlots = new();

    private bool _hasData;

    /// <summary>
    /// 用户是否已手动平移/缩放。为 true 后重建轨迹不再 AutoFit，
    /// 并在 Plot.Clear() 后恢复原先视野（否则 ScottPlot 会对 unset 轴自动缩放到数据）。
    /// 换数据源或 Clear 时复位。
    /// </summary>
    private bool _userHasAdjustedView;

    /// <summary>
    /// 本次左键按下是点选轨迹（不是拖动画布）。为 true 时忽略左键拖动锁定。
    /// </summary>
    private bool _leftDownWasTrackPick;

    private enum GatePlaceMode { None, Add }
    private GatePlaceMode _gatePlaceMode;
    private readonly List<ScottPlot.Plottables.Scatter> _gatePlots = new();
    private bool _suppressGateComboChanged;

    // 网格重绘缓存：间距和尺寸都没变就不用重画。
    private double _drawnSpacing;
    private double _drawnWidth;
    private double _drawnHeight;
    private bool _updatingGrid;

    private MapTileLayerController? _tileLayer;
    private bool _suppressBasemapSourceChanged;
    private TrackMap3DController? _map3D;
    private bool _is3DMode;

    public TrackMapPanel()
    {
        InitializeComponent();

        _vehicleCursors = new VehicleCursorLayer(this) { IsHitTestVisible = false, ClipToBounds = true };
        BuildPlot();
        _map3D = new TrackMap3DController(Map3DWebView) { ReadLiveSample = () => ReadLiveSample?.Invoke() };
        _map3D.StatusChanged += message => Dispatcher.Invoke(() => Show3DStatus(message));
        _map3D.ManualDrag += () => Dispatcher.Invoke(() => FollowVehicleCheck.IsChecked = false);
        _map3D.GateSelected += id => Dispatcher.Invoke(() => GateStore.Instance.Select(id));
        _map3D.SampleSelected += (samples, trackIndex, sampleIndex) => Dispatcher.Invoke(() =>
        {
            if (sampleIndex < 0 || sampleIndex >= samples.Count)
                return;
            var sample = samples[sampleIndex];
            if (_gatePlaceMode == GatePlaceMode.Add)
            {
                PlaceGateAtSample(sample, sampleIndex, samples);
                return;
            }
            SetCursorSample(sample);
            SampleSelected?.Invoke(sample, trackIndex);
        });
        _map3D.Ready += () => Dispatcher.Invoke(() => { PushGatesTo3D(); RefreshGateColorLegend(); });

        GateStore.Instance.Changed += (_, _) =>
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() =>
                {
                    RefreshGateCombo();
                    RedrawGates();
                    PushGatesTo3D();
                });
                return;
            }
            RefreshGateCombo();
            RedrawGates();
            PushGatesTo3D();
        };

        PlotHost.Children.Add(_wpfPlot);
        PlotHost.Children.Add(_vehicleCursors);
        Loaded += (_, _) =>
        {
            RefreshGateCombo();
            InitBasemapUi();
            ApplyLocalizedChrome();
        };

        GridOverlay.SizeChanged += (_, _) =>
        {
            UpdateGridOverlay();
            _tileLayer?.Invalidate();
        };
        TileCanvas.SizeChanged += (_, _) => _tileLayer?.Invalidate(force: true);

        _tileLayer = new MapTileLayerController(
            TileCanvas,
            () => _wpfPlot,
            () => _projection);

        AppearanceService.PreferencesChanged += (_, _) =>
        {
            void Apply()
            {
                ApplyBasemapFromPreferences();
                ApplyDarkStyle();
                ResetGridCache(); // The same scale may now require a different theme brush.
                UpdateGridOverlay();
                _wpfPlot.Refresh();
            }

            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(Apply);
                return;
            }
            Apply();
        };
        Loc.LanguageChanged += (_, _) =>
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(ApplyLocalizedChrome);
                return;
            }
            ApplyLocalizedChrome();
        };
    }

    /// <summary>
    /// 当前载入的样本条数。
    /// </summary>
    public int SampleCount => _live3DTracks is { } live ? live[0].Samples.Count : _samples.Count;

    /// <summary>
    /// 用户在轨迹上点选样本时触发（供曲线光标 / Dashboard 同步）。
    /// </summary>
    public event Action<VehicleSample, int>? SampleSelected;

    /// <summary>Raised when the header maximize / restore button is clicked.</summary>
    public event Action? MaximizeToggleRequested;

    private bool _workspaceMaximized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        => MaximizeToggleRequested?.Invoke();

    public void SetWorkspaceMaximized(bool maximized)
    {
        _workspaceMaximized = maximized;
        ApplyMaximizeChrome();
    }

    private void ApplyMaximizeChrome()
    {
        if (MaximizeButton is null)
            return;
        MaximizeButton.Content = _workspaceMaximized ? WorkspaceMaximizeIcons.CreateRestoreIcon() : WorkspaceMaximizeIcons.CreateExpandIcon();
        MaximizeButton.ToolTip = Loc.T(_workspaceMaximized ? "Layout.RestoreTip" : "Layout.MaximizeTip");
    }

    // ============================================================
    // 初始化
    // ============================================================

    private void BuildPlot()
    {
        _wpfPlot.HorizontalAlignment = HorizontalAlignment.Stretch;
        _wpfPlot.VerticalAlignment = VerticalAlignment.Stretch;
        _wpfPlot.Margin = new Thickness(0);

        var plot = _wpfPlot.Plot;

        // 轴刻度全部不要 —— 距离刻度的活由网格层干。
        plot.HideAxesAndGrid();
        plot.Axes.Frameless(true);

        // 横向纵向锁定等比例，否则轨迹形状会被拉伸。
        plot.Axes.SquareUnits();

        ApplyDarkStyle();

        // 背景透明，让下方 GridOverlay 网格透出来（网格在轨迹之下）。
        _wpfPlot.Background = Brushes.Transparent;

        // Clear() 后轴会变成 unset，下一帧 AutoscaleUnsetAxesToData 会把视野弹回；
        // 关掉持续自动缩放，视野只由我们显式 SetLimits / AutoFit 控制。
        plot.Axes.ContinuouslyAutoscale = false;

        // 保留 ScottPlot 默认交互（左键拖动平移、滚轮缩放、右键拖动缩放）。
        _wpfPlot.UserInputProcessor.Reset();

        // 显式确保左键拖动 = 平移（点在轨迹上时由我们接管，见 PreviewMouseLeftButtonDown）。
        _wpfPlot.UserInputProcessor.LeftClickDragPan(
            enable: true,
            horizontal: true,
            vertical: true);

        // 关掉中键单击自动缩放（默认会把图缩回全图，和用户手动视野冲突）。
        _wpfPlot.UserInputProcessor.RemoveAll<
            ScottPlot.Interactivity.UserActionResponses.SingleClickAutoscale>();

        plot.RenderManager.RenderFinished += (_, render) =>
        {
            UpdateGridOverlay();
            if (Dispatcher.CheckAccess()) _vehicleCursors.InvalidateVisual();
            _tileLayer?.OnRenderFinished(render);
        };

        _wpfPlot.PreviewMouseMove += WpfPlot_PreviewMouseMove;
        _wpfPlot.PreviewMouseLeftButtonDown += WpfPlot_PreviewMouseLeftButtonDown;
        _wpfPlot.PreviewMouseDown += WpfPlot_PreviewMouseDown;
        _wpfPlot.PreviewMouseWheel += WpfPlot_PreviewMouseWheel;
        _wpfPlot.MouseLeave += WpfPlot_MouseLeave;
    }

    /// <summary>
    /// 深色主题。
    /// 注意：Plot.Clear() 会把样式复位，所以每次清空后都要重新套一遍。
    /// </summary>
    private void ApplyDarkStyle()
    {
        // Transparent plot so GridOverlay shows through; legend must stay dark (not default white).
        var transparent = ScottPlot.Colors.Transparent;
        _wpfPlot.Plot.SetStyle(
            new ScottPlot.PlotStyle
            {
                FigureBackgroundColor = transparent,
                DataBackgroundColor = transparent,
                LegendBackgroundColor = ThemeBrushes.ScottPlot("PanelBackground", "#12171E").WithAlpha(0.92),
                LegendFontColor = ThemeBrushes.ScottPlot("TextBright", "#C3CBD8"),
                LegendOutlineColor = ThemeBrushes.ScottPlot("BorderBrushSoft", "#1E2530"),
                Palette = new ScottPlot.Palettes.Dark()
            });

        ApplyDarkLegendPlacement();
    }

    /// <summary>
    /// Top-left legend so it does not cover Lat/Lon/Alt readout (bottom-right).
    /// </summary>
    private void ApplyDarkLegendPlacement()
    {
        var legend = _wpfPlot.Plot.Legend;
        legend.Alignment = ScottPlot.Alignment.UpperLeft;
        legend.FontColor = ThemeBrushes.ScottPlot("TextBright", "#C3CBD8");
        legend.FontSize = 11;
        // Nudge away from edges; keep clear of bottom coordinate stack.
        legend.Margin = new ScottPlot.PixelPadding(10, 10, 10, 10);
    }

    private void UpdateLegendVisibility(bool show)
    {
        if (show || _tracks.Any(track => track.IsVisible))
            _wpfPlot.Plot.ShowLegend(ScottPlot.Alignment.UpperLeft);
        else
            _wpfPlot.Plot.Legend.IsVisible = false;

        ApplyDarkLegendPlacement();
    }

    // ============================================================
    // 对外接口
    // ============================================================

    /// <summary>
    /// 用一批样本刷新轨迹。
    ///
    /// 实时采集时 MainWindow 会以 10 Hz 调用，
    /// 这里按 250 ms 限流，避免每帧重画整条轨迹。
    /// 打开文件/数据量突跳时立刻刷新。
    /// </summary>
    public void SetTrack(IReadOnlyList<VehicleSample> samples)
    {
        if (samples.Count == 0)
        {
            Clear();
            return;
        }

        SetSelectedTrack(0);
        SetTracks(new[]
        {
            new TrackLayer("Track", "#E05252", samples, _liveTrackIdentity, IsLive: true)
        });
    }

    /// <summary>
    /// 多车/多文件轨迹同步显示。
    /// </summary>
    public void SetTracks(IReadOnlyList<TrackLayer> tracks)
    {
        var valid = tracks
            .Select((track, index) => track.SourceIndex < 0 ? track with { SourceIndex = index } : track)
            .Where(t => t.Samples is { Count: > 0 })
            .ToList();

        if (valid.Count == 0)
        {
            Clear();
            return;
        }

        if (_is3DMode && valid.Count == 1 && valid[0].IsLive && valid[0].IsVisible)
        {
            // The WebView owns this view. Keep the latest snapshot for Fit, picking
            // and one ScottPlot rebuild on return to 2D.
            bool firstLiveScene = _live3DTracks is null;
            _live3DTracks = valid;
            _map3D?.SetTracks(valid);
            if (firstLiveScene) PushGatesTo3D();
            return;
        }
        bool leftLive3D = _live3DTracks is not null;
        _live3DTracks = null;
        // Offline UI timer (~10 Hz) re-presents the same OfflineFileSet samples.
        // Rebuilding a multi-million-point track that often freezes the UI — skip
        // when layer identity (sample list refs + name/color) is unchanged.
        if (!leftLive3D && AreSameTracks(valid, _tracks) && _hasData && _projection is not null)
        {
            _map3D?.SetTracks(valid);
            return;
        }

        var total = valid.Sum(t => t.Samples.Count);
        var countDelta = total - _samples.Count;

        var isBigChange =
            leftLive3D || countDelta < 0
            || countDelta > 500
            || _projectionAnchor is null
            || valid.Count != _tracks.Count
            || valid.Where((track, index) => index < _tracks.Count
                && (track.IsVisible != _tracks[index].IsVisible
                    || track.SourceIndex != _tracks[index].SourceIndex)).Any();

        if (!isBigChange && valid.Count == 1 && TryAppendLiveTrack(valid[0]))
        {
            _refreshStopwatch.Restart();
            _map3D?.SetTracks(valid);
            if (_is3DMode) PushGatesTo3D();
            return;
        }

        if (!isBigChange
            && _refreshStopwatch.ElapsedMilliseconds
                < MinRefreshIntervalMilliseconds)
        {
            return;
        }

        _refreshStopwatch.Restart();
        Rebuild(valid);
        _map3D?.SetTracks(valid);
        PushGatesTo3D();
    }

    // Within this box every fix is within the batch filter's minimum radius of
    // any coordinate median. Once that guarantee fails, use the full GPS filter.
    private static bool WithinFilterRadius((double South, double North, double West, double East) box)
    {
        double dy = (box.North - box.South) * TrackProjection.MetersPerDegreeLatitude;
        double dx = (box.East - box.West) * TrackProjection.MetersPerDegreeLatitude;
        return dx * dx + dy * dy <= TrackProjection.DefaultOutlierRadiusMeters * TrackProjection.DefaultOutlierRadiusMeters;
    }

    private static (double, double, double, double) IncludeFix(
        (double South, double North, double West, double East) box, VehicleSample sample) =>
        (Math.Min(box.South, sample.Latitude), Math.Max(box.North, sample.Latitude),
         Math.Min(box.West, sample.Longitude), Math.Max(box.East, sample.Longitude));

    private bool TryAppendLiveTrack(TrackLayer layer)
    {
        if (_liveXs is null || _liveYs is null || _projection is null || !layer.IsLive || !layer.IsVisible
            || _tracks.Count != 1 || _samples.Count < 2) return false;
        var old = _tracks[0];
        var history = layer.Samples;
        int count = _samples.Count;
        if (old.Name != layer.Name || old.ColorHex != layer.ColorHex || old.SourceIndex != layer.SourceIndex
            || !Equals(old.Identity, layer.Identity) || history.Count < count
            || !ReferenceEquals(history[0], _samples[0]) || !ReferenceEquals(history[count - 1], _samples[^1])
            || Math.Max(1, history.Count / MaxDisplayPoints) != _liveStride) return false;

        var bounds = _liveBounds;
        for (int i = count; i < history.Count; i++)
        {
            if (!TrackProjection.IsValidGps(history[i])) return false;
            bounds = IncludeFix(bounds, history[i]);
        }
        if (!WithinFilterRadius(bounds)) return false;
        _tracks[0] = layer;
        if (history.Count == count) return true;

        if ((count - 1) % _liveStride != 0)
        {
            _liveXs.RemoveAt(_liveXs.Count - 1);
            _liveYs.RemoveAt(_liveYs.Count - 1);
        }
        for (int i = count; i < history.Count; i++)
        {
            var sample = history[i];
            _samples.Add(sample);
            _sampleTrackIndex.Add(layer.SourceIndex);
            if (i % _liveStride != 0 && i != history.Count - 1) continue;
            var (x, y) = _projection.ToMeters(sample.Latitude, sample.Longitude);
            _liveXs.Add(x);
            _liveYs.Add(y);
        }
        if (!_userHasAdjustedView && bounds != _liveBounds)
        {
            var (minX, minY) = _projection.ToMeters(bounds.South, bounds.West);
            var (maxX, maxY) = _projection.ToMeters(bounds.North, bounds.East);
            ApplyFitBounds(minX, maxX, minY, maxY);
            _tileLayer?.Invalidate(force: false);
        }
        _liveBounds = bounds;
        UpdateCoordinateReadout();
        CenterCurrentVehicle();
        _wpfPlot.Refresh();
        return true;
    }

    private static bool AreSameTracks(
        IReadOnlyList<TrackLayer> current,
        IReadOnlyList<TrackLayer> previous)
    {
        if (current.Count != previous.Count)
            return false;

        for (var i = 0; i < current.Count; i++)
        {
            var a = current[i];
            var b = previous[i];
            if (!ReferenceEquals(a.Samples, b.Samples)
                || !string.Equals(a.Name, b.Name, StringComparison.Ordinal)
                || !string.Equals(a.ColorHex, b.ColorHex, StringComparison.Ordinal)
                || a.IsVisible != b.IsVisible
                || a.SourceIndex != b.SourceIndex
                || a.Samples.Count != b.Samples.Count)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Source index remains stable when other layers are hidden or empty.</summary>
    public void SetSelectedTrack(int sourceIndex)
    {
        if (_selectedTrackSourceIndex == sourceIndex)
            return;
        _selectedTrackSourceIndex = sourceIndex;
        _map3D?.SetSelectedTrack(sourceIndex);
    }

    private TrackLayer? SelectedTrack
    {
        get
        {
            var tracks = _live3DTracks ?? _tracks;
            foreach (var track in tracks)
                if (track.SourceIndex == _selectedTrackSourceIndex)
                    return track;
            return _selectedTrackSourceIndex is null && tracks.Count > 0 ? tracks[0] : null;
        }
    }

    /// <summary>
    /// 清空轨迹。
    /// </summary>
    public void Clear()
    {
        _live3DTracks = null;
        _liveTrackIdentity = new();
        ClearRunHighlights();
        _tracks.Clear();
        _samples.Clear();
        _sampleTrackIndex.Clear();
        _liveXs = _liveYs = null;
        _gateAltitudes.Clear();
        _sampleVisibility.Clear();
        _projection = null;
        _projectionAnchor = null;
        _track = null;
        _compareCursors = Array.Empty<CompareCursor>();
        _cursorSample = null;
        _vehicleCursors.InvalidateVisual();
        _hasData = false;
        _userHasAdjustedView = false;

        ClearRunHighlightPlots();
        _wpfPlot.Plot.Clear();

        ApplyDarkStyle();

        GridOverlay.Children.Clear();
        ResetGridCache();

        HoverTip.Visibility = Visibility.Collapsed;
        EmptyHint.Visibility = Visibility.Visible;

        LatText.Text = "--";
        LonText.Text = "--";
        AltText.Text = "--";

        _wpfPlot.Refresh();
        _map3D?.Clear();
    }

    /// <summary>
    /// Fit only the selected source, including a hidden source without revealing it.
    /// </summary>
    public void AutoFit()
    {
        if (SelectedTrack is not { } track || !track.Samples.Any(TrackProjection.IsValidGps))
        {
            StatusGate(Loc.T("Map.NoTrackToFit"));
            return;
        }
        FollowVehicleCheck.IsChecked = false;
        ChaseVehicleCheck.IsChecked = false;
        if (_is3DMode)
        {
            _map3D?.Fit();
            return;
        }

        if (_projection is null)
        {
            return;
        }

        // Preserve this explicit view while other sources update or visibility changes.
        _userHasAdjustedView = true;

        var gps = TrackProjection.FilterGpsOutliers(track.Samples);
        if (gps.Count < 2)
            gps = track.Samples.Where(TrackProjection.IsValidGps).ToList();

        AutoFitToSamples(gps);
        _tileLayer?.Invalidate(force: true);
    }

    private void AutoFitToSamples(IReadOnlyList<VehicleSample> samples)
    {
        if (_projection is null || samples.Count == 0)
            return;

        var (minX, maxX, minY, maxY) = GetBounds(samples, _projection);
        ApplyFitBounds(minX, maxX, minY, maxY);
    }

    private void ApplyFitBounds(double minX, double maxX, double minY, double maxY)
    {

        // 全是同一点时给一个最小视野
        if (maxX - minX < 1e-6)
        {
            minX -= 25;
            maxX += 25;
        }

        if (maxY - minY < 1e-6)
        {
            minY -= 25;
            maxY += 25;
        }

        var padX = Math.Max((maxX - minX) * 0.08, 5.0);
        var padY = Math.Max((maxY - minY) * 0.08, 5.0);

        _wpfPlot.Plot.Axes.SetLimits(
            minX - padX,
            maxX + padX,
            minY - padY,
            maxY + padY);

        _wpfPlot.Refresh();
    }

    /// <summary>
    /// 用曲线光标对应的样本更新车辆位置标记。
    /// sample 为 null 时清除标记，坐标读数回到轨迹最新点。
    /// </summary>
    public void SetCursorSample(VehicleSample? sample, bool animateMap = false, VehicleSample? nextSample = null, double fraction = 0)
    {
        // 同一条样本就别重画，避免 UI 定时器 10 Hz 刷闪
        if (ReferenceEquals(_cursorSample, sample) && _compareCursors.Count == 0 && (nextSample is null || !_is3DMode))
        {
            CenterCurrentVehicle(send3DCursor: false);
            return;
        }

        _cursorSample = sample;
        _compareCursors = Array.Empty<CompareCursor>();
        if (!_is3DMode) _vehicleCursors.InvalidateVisual();
        UpdateCoordinateReadout();
        // SetCursor already clears comparison state in both the controller and JS.
        _map3D?.SetCursor(sample, animateMap, nextSample, fraction);
        CenterCurrentVehicle(send3DCursor: false);
    }

    public void Finish3DCursorAnimation() => _map3D?.FinishCursorAnimation();

    private void FollowVehicleChanged(object sender, RoutedEventArgs e)
    {
        if (FollowVehicleCheck.IsChecked == true && ChaseVehicleCheck is not null)
            ChaseVehicleCheck.IsChecked = false;
        _map3D?.SetFollowVehicle(FollowVehicleCheck.IsChecked == true);
        CenterCurrentVehicle();
    }

    private void ChaseVehicleChanged(object sender, RoutedEventArgs e)
    {
        if (ChaseVehicleCheck.IsChecked == true)
            FollowVehicleCheck.IsChecked = false;
        _map3D?.SetChaseVehicle(_is3DMode && ChaseVehicleCheck.IsChecked == true);
    }

    private void CenterCurrentVehicle(bool send3DCursor = true)
    {
        if (_is3DMode && (_live3DTracks is not null || (_tracks.Count == 1 && _tracks[0].IsLive))) return;
        if (FollowVehicleCheck?.IsChecked != true) return;
        var sample = _cursorSample ?? _samples.LastOrDefault(TrackProjection.IsValidGps);
        if (sample is null || !TrackProjection.IsValidGps(sample) || !IsSampleVisible(sample)) return;
        if (send3DCursor && _is3DMode && _compareCursors.Count == 0) _map3D?.SetCursor(sample);
        if (_is3DMode) return;
        if (_projection is null) return;
        _userHasAdjustedView = true;
        var (x, y) = _projection.ToMeters(sample.Latitude, sample.Longitude);
        var limits = _wpfPlot.Plot.Axes.GetLimits();
        var halfWidth = Math.Max(1, (limits.Right - limits.Left) / 2);
        var halfHeight = Math.Max(1, (limits.Top - limits.Bottom) / 2);
        _wpfPlot.Plot.Axes.SetLimits(x - halfWidth, x + halfWidth, y - halfHeight, y + halfHeight);
        if (!_is3DMode) _wpfPlot.Refresh();
        _tileLayer?.Invalidate();
    }

    public void SetCompareCursorSamples(IReadOnlyList<CompareCursor> cursors)
    {
        _compareCursors = cursors ?? Array.Empty<CompareCursor>();
        _cursorSample = _compareCursors.Count > 0 ? _compareCursors[0].Sample : null;
        _vehicleCursors.InvalidateVisual();
        UpdateCoordinateReadout();
        _map3D?.SetCompareCursors(_compareCursors);
        CenterCurrentVehicle();
    }

    private void GateToolsToggle_Click(object sender, RoutedEventArgs e)
    {
        GateToolbarPanel.Visibility = GateToolbarPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        UpdateGateToolsLabel();
    }

    private void UpdateGateToolsLabel()
    {
        bool open = GateToolbarPanel.Visibility == Visibility.Visible;
        GateToolsToggle.Content = Loc.T("Layout.Gates") + (open ? "  ▴" : "  ▾");
        GateToolsToggle.SetResourceReference(BorderBrushProperty, open ? "AccentBrush" : "ToolButtonBorder");
    }

    private void Mode2DButton_Click(object sender, RoutedEventArgs e) => SetMapMode(false);

    private async void Mode3DButton_Click(object sender, RoutedEventArgs e)
    {
        SetMapMode(true);
        Show3DStatus(Loc.T("Map.ThreeDLoading"));
        if (_map3D is not null)
            await _map3D.EnsureInitializedAsync();
    }

    private void SetMapMode(bool use3D)
    {
        _is3DMode = use3D;
        Map2DHost.Visibility = use3D ? Visibility.Collapsed : Visibility.Visible;
        Map3DHost.Visibility = use3D ? Visibility.Visible : Visibility.Collapsed;
        Map2DToolbar.Visibility = use3D ? Visibility.Collapsed : Visibility.Visible;
        ShowGridDistances.Visibility = Map2DToolbar.Visibility;
        Map3DToolbar.Visibility = use3D ? Visibility.Visible : Visibility.Collapsed;
        Mode2DButton.IsEnabled = use3D;
        Mode3DButton.IsEnabled = !use3D;
        ChaseVehicleCheck.Visibility = use3D ? Visibility.Visible : Visibility.Collapsed;
        _map3D?.SetChaseVehicle(use3D && ChaseVehicleCheck.IsChecked == true);
        _map3D?.SetActive(use3D);
        // Gate legend lives above both hosts; keep it in sync when switching.
        RefreshGateColorLegend();
        PushGatesTo3D();
        if (!use3D)
        {
            if (_live3DTracks is { } live)
            {
                _live3DTracks = null;
                Rebuild(live);
            }
            _wpfPlot.Refresh();
            _vehicleCursors.InvalidateVisual();
            _tileLayer?.Invalidate(force: true);
        }
    }

    private void AltitudeModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Apply3DDisplayOptions();

    private void Apply3DDisplayOptions()
    {
        if (_map3D is null)
            return;
        var mode = (AltitudeModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ground";
        _map3D.SetDisplay(mode);
        PushGatesTo3D();
    }

    private void FitButton_Click(object sender, RoutedEventArgs e) => AutoFit();

    private void Show3DStatus(string message)
    {
        Map3DStatusText.Text = message;
        Map3DStatusPanel.Visibility = string.IsNullOrWhiteSpace(message)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    // ============================================================
    // 重建轨迹
    // ============================================================

    

    /// <summary>
    /// 标注试验结果轨迹段（样本下标相对 <paramref name="samples"/>）。
    /// selectedRunNumber 非空时该 run 加粗高亮，其余变淡。
    /// </summary>
    /// <summary>
    /// Annotate test-run path segments. selectedRunNumber emphasizes that run.
    /// </summary>
    public void SetRunHighlights(
        IReadOnlyList<AnnotatedTestRun> runs,
        int? selectedRunNumber = null)
    {
        var next = runs ?? Array.Empty<AnnotatedTestRun>();
        // UI timer re-pushes the same annotation list; avoid ScottPlot Clear/Refresh storms.
        if (ReferenceEquals(_runHighlights, next)
            && _selectedRunNumber == selectedRunNumber)
        {
            return;
        }

        _runHighlights = next;
        _selectedRunNumber = selectedRunNumber;
        if (_live3DTracks is not null) return;
        RedrawRunHighlights();
        RedrawGates();
    }

    public void ClearRunHighlights()
    {
        _runHighlights = Array.Empty<AnnotatedTestRun>();
        _selectedRunNumber = null;
        ClearRunHighlightPlots();
        if (_hasData)
            _wpfPlot.Refresh();
    }

    private void Rebuild(IReadOnlyList<TrackLayer> tracks)
    {
        // 每条轨迹先滤掉无效 GPS / 远距毛刺，再投影与取景。
        // 否则单个坏点会把视野拉到十几公里，真轨迹缩成看不见的点，
        // 只剩一条对角“假线”。
        var filteredLayers = new List<(TrackLayer Layer, List<VehicleSample> Gps)>();
        foreach (var layer in tracks)
        {
            var gps = TrackProjection.FilterGpsOutliers(layer.Samples);
            // Match AutoFit: if outlier filter emptied a long/bimodal track,
            // fall back to all valid GPS so TrackMap is not left blank.
            if (gps.Count < 2)
                gps = layer.Samples.Where(TrackProjection.IsValidGps).ToList();
            if (gps.Count >= 2)
                filteredLayers.Add((layer, gps));
        }

        if (filteredLayers.Count == 0)
        {
            // 有样本但都无有效 GPS：清空地图，避免画对角假线
            Clear();
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }

        // Validate each file independently. A distant selected file must remain
        // drawable when Fit moves to it; other files are not GPS outliers.

        var allGps = filteredLayers.SelectMany(t => t.Gps).ToList();
        var first = allGps[0];

        var needNewProjection =
            _projection is null
            || _projectionAnchor is null
            || Math.Abs(_projectionAnchor.Value.Latitude - first.Latitude) > 1e-9
            || Math.Abs(_projectionAnchor.Value.Longitude - first.Longitude) > 1e-9
            || tracks.Count != _tracks.Count;

        var hadData = _hasData;
        var savedLimits = hadData
            ? _wpfPlot.Plot.Axes.GetLimits()
            : default;

        _tracks.Clear();
        _tracks.AddRange(tracks);
        _sampleVisibility.Clear();

        // 点选/悬停仍用原始样本顺序（与文件对齐），投影时再校验 GPS
        _samples.Clear();
        _sampleTrackIndex.Clear();
        for (var ti = 0; ti < tracks.Count; ti++)
        {
            if (!tracks[ti].IsVisible)
                continue;
            foreach (var sample in tracks[ti].Samples)
            {
                _samples.Add(sample);
                _sampleTrackIndex.Add(tracks[ti].SourceIndex);
            }
        }

        if (needNewProjection)
        {
            _projection = TrackProjection.FitToTrack(allGps);
            _projectionAnchor = (first.Latitude, first.Longitude);
            _userHasAdjustedView = false;
        }

        var projection = _projection!;

        ClearRunHighlightPlots();
        _wpfPlot.Plot.Clear();
        ApplyDarkStyle();
        // Clear 后部分轴设置会丢，必须重套，否则多轨时比例/取景异常
        _wpfPlot.Plot.HideAxesAndGrid();
        _wpfPlot.Plot.Axes.Frameless(true);
        _wpfPlot.Plot.Axes.SquareUnits();
        _wpfPlot.Plot.Axes.ContinuouslyAutoscale = false;

        _track = null;
        _liveXs = _liveYs = null;
        foreach (var (layer, gps) in filteredLayers)
        {
            if (!layer.IsVisible)
                continue;
            var stride = Math.Max(1, gps.Count / MaxDisplayPoints);
            var xs = new List<double>(gps.Count / stride + 1);
            var ys = new List<double>(gps.Count / stride + 1);

            for (var i = 0; i < gps.Count; i += stride)
            {
                var (x, y) = projection.ToMeters(
                    gps[i].Latitude,
                    gps[i].Longitude);
                xs.Add(x);
                ys.Add(y);
            }

            if (gps.Count > 0 && (gps.Count - 1) % stride != 0)
            {
                var (x, y) = projection.ToMeters(
                    gps[^1].Latitude,
                    gps[^1].Longitude);
                xs.Add(x);
                ys.Add(y);
            }

            if (xs.Count < 2)
                continue;

            var colorHex = string.IsNullOrWhiteSpace(layer.ColorHex)
                ? "#E05252"
                : layer.ColorHex;

            if (tracks.Count == 1 && layer.IsLive && gps.Count == layer.Samples.Count)
            {
                var origin = gps[0];
                _liveBounds = (origin.Latitude, origin.Latitude, origin.Longitude, origin.Longitude);
                foreach (var sample in gps) _liveBounds = IncludeFix(_liveBounds, sample);
                if (WithinFilterRadius(_liveBounds))
                {
                    _liveXs = xs;
                    _liveYs = ys;
                    _liveStride = stride;
                }
            }

            // ScottPlot reads these UI-thread-owned lists directly on each render.
            var scatter = _wpfPlot.Plot.Add.ScatterLine(
                xs,
                ys,
                ScottPlot.Color.FromHex(colorHex).WithAlpha(0.85));

            scatter.LineWidth = 2.4f;
            scatter.MarkerStyle.IsVisible = false;
            scatter.LegendText = layer.Name;
            _track ??= scatter;
        }

        UpdateLegendVisibility(filteredLayers.Count(layer => layer.Layer.IsVisible) > 1 || _runHighlights.Count > 0);

        _hasData = true;
        EmptyHint.Visibility = Visibility.Collapsed;
        UpdateCoordinateReadout();

        _vehicleCursors.InvalidateVisual();

        if (!_userHasAdjustedView)
        {
            var selected = SelectedTrack;
            var selectedGps = filteredLayers.FirstOrDefault(layer =>
                layer.Layer.SourceIndex == selected?.SourceIndex).Gps;
            AutoFitToSamples(selectedGps ?? allGps);
        }
        else
        {
            _wpfPlot.Plot.Axes.SetLimits(savedLimits);
            _wpfPlot.Refresh();
        }

        RedrawRunHighlights();
        RedrawGates();
        CenterCurrentVehicle();
        _tileLayer?.Invalidate(force: true);
    }


    /// <summary>
    /// 标记用户已手动改过视野，后续实时刷新不再 AutoFit。
    /// </summary>
    private void MarkUserAdjustedView()
    {
        if (!_hasData)
        {
            return;
        }

        _userHasAdjustedView = true;
    }

    private void WpfPlot_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 左键可能是点选轨迹（见 PreviewMouseLeftButtonDown），不在这里锁定；
        // 中键平移、右键缩放才算手动改视野。
        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            MarkUserAdjustedView();
        }
    }

    private void ZoomMap_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasData || _is3DMode) return;
        MarkUserAdjustedView();
        var limits = _wpfPlot.Plot.Axes.GetLimits();
        var factor = sender == ZoomIn ? .8 : 1.25;
        var x = (limits.Left + limits.Right) / 2;
        var y = (limits.Bottom + limits.Top) / 2;
        var dx = (limits.Right - limits.Left) * factor / 2;
        var dy = (limits.Top - limits.Bottom) * factor / 2;
        if (!double.IsFinite(dx + dy) || Math.Min(dx, dy) < .01 || Math.Max(dx, dy) > 50_000_000) return;
        _wpfPlot.Plot.Axes.SetLimits(x - dx, x + dx, y - dy, y + dy);
        _wpfPlot.Refresh();
    }

    private void WpfPlot_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        MarkUserAdjustedView();
    }

    /// <summary>
    /// 保留中心靠近场地中位数的轨迹；中心偏离 > 8 km 的整条丢掉（不参与取景）。
    /// 仍会尝试画所有滤后轨迹中“在场地内”的那些。
    /// </summary>
    private static List<(TrackLayer Layer, List<VehicleSample> Gps)> KeepLayersNearVenue(
        List<(TrackLayer Layer, List<VehicleSample> Gps)> layers)
    {
        if (layers.Count <= 1)
            return layers;

        var centers = layers.Select(l =>
        {
            var lat = l.Gps.Average(s => s.Latitude);
            var lon = l.Gps.Average(s => s.Longitude);
            return (l, lat, lon);
        }).ToList();

        var medLat = centers.Select(c => c.lat).OrderBy(v => v).ElementAt(centers.Count / 2);
        var medLon = centers.Select(c => c.lon).OrderBy(v => v).ElementAt(centers.Count / 2);
        var mPerLon = TrackProjection.MetersPerDegreeLatitude *
                      Math.Cos(medLat * Math.PI / 180.0);
        const double maxMeters = 8_000.0;
        var maxSq = maxMeters * maxMeters;

        var kept = centers.Where(c =>
        {
            var dx = (c.lon - medLon) * mPerLon;
            var dy = (c.lat - medLat) * TrackProjection.MetersPerDegreeLatitude;
            return dx * dx + dy * dy <= maxSq;
        }).Select(c => c.l).ToList();

        return kept.Count > 0 ? kept : layers;
    }

    private static (double MinX, double MaxX, double MinY, double MaxY) GetBounds(
        IReadOnlyList<VehicleSample> samples,
        TrackProjection projection)
    {
        var minX = double.MaxValue;
        var maxX = double.MinValue;
        var minY = double.MaxValue;
        var maxY = double.MinValue;
        var any = false;

        // Bounds only need a coarse envelope; stride long tracks.
        var stride = Math.Max(1, samples.Count / MaxDisplayPoints);
        for (var i = 0; i < samples.Count; i += stride)
        {
            var sample = samples[i];
            if (!TrackProjection.IsValidGps(sample))
                continue;

            any = true;
            var (x, y) = projection.ToMeters(
                sample.Latitude,
                sample.Longitude);

            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }

        // Always include the last sample so a long out-and-back is not clipped.
        if (samples.Count > 0)
        {
            var sample = samples[^1];
            if (TrackProjection.IsValidGps(sample))
            {
                any = true;
                var (x, y) = projection.ToMeters(sample.Latitude, sample.Longitude);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        }

        if (!any)
            return (0, 0, 0, 0);

        return (minX, maxX, minY, maxY);
    }

    private void UpdateCoordinateReadout()
    {
        var sample = _cursorSample;

        if (sample is null)
        {
            if (_samples.Count == 0)
            {
                LatText.Text = "--";
                LonText.Text = "--";
                AltText.Text = "--";
                return;
            }

            sample = _samples[^1];
        }

        LatText.Text = FormatLatitude(sample.Latitude);
        LonText.Text = FormatLongitude(sample.Longitude);
        AltText.Text = $"{sample.Altitude:0.0} m";
    }


    /// <summary>曲线光标联动时只移动标记。跟随、缩放和平移改变视口后重新投影。</summary>
    private sealed class VehicleCursorLayer(TrackMapPanel map) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc)
        {
            if (!map._hasData || map._projection is not { } projection ||
                !PlotViewport.TryGet(map._wpfPlot, this, out var view)) return;

            void Draw(VehicleSample sample, string? color)
            {
                if (!TrackProjection.IsValidGps(sample) || !map.IsSampleVisible(sample)) return;
                var (x, y) = projection.ToMeters(sample.Latitude, sample.Longitude);
                var center = new Point(view.ProjectX(x), view.ProjectY(y));
                if (!view.Bounds.Contains(center)) return;
                if (color is null)
                    dc.DrawEllipse(ThemeBrushes.Accent(), null, center, 8, 8);
                else
                {
                    var ink = ScottPlot.Color.FromHex(color);
                    var fill = new SolidColorBrush(Color.FromArgb(ink.A, ink.R, ink.G, ink.B));
                    dc.DrawEllipse(fill, new Pen(Brushes.Black, 2), center, 8.5, 8.5);
                }
            }

            if (map._compareCursors.Count > 0)
            {
                foreach (var cursor in map._compareCursors)
                    Draw(cursor.Sample, cursor.ColorHex);
            }
            else if (map._cursorSample is { } sample)
                Draw(sample, null);
        }
    }

    private bool IsSampleVisible(VehicleSample sample)
    {
        if (_sampleVisibility.TryGetValue(sample, out var visible))
            return visible;
        visible = true;
        var found = false;
        foreach (var layer in _tracks)
        {
            if (sample.Sequence >= 0 && sample.Sequence < layer.Samples.Count
                && ReferenceEquals(layer.Samples[(int)sample.Sequence], sample))
            {
                visible = layer.IsVisible;
                found = true;
                break;
            }
        }
        // Check all cheap sequence matches before the rare trimmed/reindexed fallback.
        if (!found)
            visible = !_tracks.Any(layer => !layer.IsVisible
                && layer.Samples.Any(candidate => ReferenceEquals(candidate, sample)));
        if (_sampleVisibility.Count > 256)
            _sampleVisibility.Clear();
        _sampleVisibility[sample] = visible;
        return visible;
    }

    private static string FormatLatitude(double value)
        => $"{Math.Abs(value):0.000000}°{(value >= 0 ? "N" : "S")}";

    private static string FormatLongitude(double value)
        => $"{Math.Abs(value):0.000000}°{(value >= 0 ? "E" : "W")}";

    // ============================================================
    // 比例尺网格（屏幕层）
    // ============================================================

    private void ResetGridCache()
    {
        _drawnSpacing = 0.0;
        _drawnWidth = 0.0;
        _drawnHeight = 0.0;
    }

    /// <summary>
    /// 重画比例尺网格。
    ///
    /// 网格锚定在屏幕上：
    ///     竖线从左边框起算、横线从下边框起算，
    ///     所以平移时它一动不动（这正是用户要的"核对尺寸"参照）。
    ///     只有缩放导致"每像素多少米"变化时，间距才跟着变。
    /// </summary>
    private void GridDistances_Changed(object sender, RoutedEventArgs e)
    {
        ResetGridCache();
        UpdateGridOverlay();
    }

    private void UpdateGridOverlay()
    {
        if (_updatingGrid)
        {
            return;
        }

        PositionRunBadges();
        var width = GridOverlay.ActualWidth;
        MapCoordinates.Orientation = width >= 505 ? Orientation.Horizontal : Orientation.Vertical;
        MapScale.Visibility = _hasData && width > 290 && ShowGridDistances.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;
        var height = GridOverlay.ActualHeight;

        if (width < 1.0 || height < 1.0)
        {
            return;
        }

        if (!_hasData)
        {
            if (GridOverlay.Children.Count > 0)
            {
                GridOverlay.Children.Clear();
                ResetGridCache();
            }

            return;
        }

        var limits = _wpfPlot.Plot.Axes.GetLimits();

        var spanX = limits.Right - limits.Left;

        if (double.IsNaN(spanX) || spanX <= 0.0)
        {
            return;
        }

        // Plot axes are local Web Mercator metres. Convert to ground metres for
        // scale labels (Mercator scale ≈ 1/cos(lat) relative to ground).
        var mercatorMetersPerPixel = spanX / width;

        if (double.IsNaN(mercatorMetersPerPixel) || mercatorMetersPerPixel <= 0.0)
        {
            return;
        }

        var groundScale = _projection?.GroundMetersPerMercatorMeter ?? 1.0;
        var groundMetersPerPixel = mercatorMetersPerPixel * groundScale;

        var step = TrackProjection.NiceDistanceStep(
            groundMetersPerPixel * GridTargetPixels);

        var spacing = step / groundMetersPerPixel;
        if (double.IsFinite(spacing) && spacing > 0)
        {
            MapScaleLabel.Text = TrackProjection.FormatDistance(step);
            MapScaleRule.Width = spacing;
        }

        if (spacing < 6.0)
        {
            return;
        }

        // 间距和画布尺寸都没变就跳过，避免每次渲染都重建视觉树。
        if (Math.Abs(spacing - _drawnSpacing) < 0.5
            && Math.Abs(width - _drawnWidth) < 0.5
            && Math.Abs(height - _drawnHeight) < 0.5)
        {
            return;
        }

        _updatingGrid = true;

        try
        {
            GridOverlay.Children.Clear();

            var lineBrush = ThemeBrushes.Brush("MapGridLine");

            var labelBrush = ThemeBrushes.TextMuted();

            // 竖线：从左边框起算，距离向右递增
            for (var i = 0; i * spacing <= width; i++)
            {
                var x = i * spacing;

                GridOverlay.Children.Add(
                    new Line
                    {
                        X1 = x,
                        Y1 = 0.0,
                        X2 = x,
                        Y2 = height,
                        Stroke = lineBrush,
                        StrokeThickness = 1.0
                    });

                if (i > 0 && ShowGridDistances.IsChecked == true)
                {
                    var label = new TextBlock
                    {
                        Text = TrackProjection.FormatDistance(i * step),
                        Foreground = labelBrush,
                        FontSize = 9,
                        FontFamily = new FontFamily("Consolas")
                    };

                    Canvas.SetLeft(label, x + 3.0);
                    Canvas.SetTop(label, height - 13.0);

                    GridOverlay.Children.Add(label);
                }
            }

            // 横线：从下边框起算，距离向上递增
            for (var j = 0; j * spacing <= height; j++)
            {
                var y = height - j * spacing;

                GridOverlay.Children.Add(
                    new Line
                    {
                        X1 = 0.0,
                        Y1 = y,
                        X2 = width,
                        Y2 = y,
                        Stroke = lineBrush,
                        StrokeThickness = 1.0
                    });

                if (j > 0 && ShowGridDistances.IsChecked == true)
                {
                    var label = new TextBlock
                    {
                        Text = TrackProjection.FormatDistance(j * step),
                        Foreground = labelBrush,
                        FontSize = 9,
                        FontFamily = new FontFamily("Consolas")
                    };

                    Canvas.SetLeft(label, 4.0);
                    Canvas.SetTop(label, y - 12.0);

                    GridOverlay.Children.Add(label);
                }
            }

            _drawnSpacing = spacing;
            _drawnWidth = width;
            _drawnHeight = height;
        }
        finally
        {
            _updatingGrid = false;
        }
    }

    // ============================================================
    // 悬停提示（暂时只显示速度）
    // ============================================================

    private void WpfPlot_PreviewMouseMove(
        object sender,
        MouseEventArgs e)
    {
        // 左键拖动画布平移：按住左键移动且不是点选轨迹时，退出自动取景
        if (e.LeftButton == MouseButtonState.Pressed && !_leftDownWasTrackPick)
        {
            FollowVehicleCheck.IsChecked = false;
            MarkUserAdjustedView();
        }
        if (e.MiddleButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed)
            FollowVehicleCheck.IsChecked = false;

        if (!_hasData || _projection is null || _samples.Count == 0)
        {
            HoverTip.Visibility = Visibility.Collapsed;
            return;
        }

        var pixel = _wpfPlot.GetPlotPixelPosition(e);

        var coordinates = _wpfPlot.Plot.GetCoordinates(
            pixel.X,
            pixel.Y,
            _wpfPlot.Plot.Axes.Bottom,
            _wpfPlot.Plot.Axes.Left);

        var width = GridOverlay.ActualWidth;

        if (width < 1.0)
        {
            return;
        }

        var limits = _wpfPlot.Plot.Axes.GetLimits();

        var metersPerPixelX = (limits.Right - limits.Left) / width;

        var index = FindNearestSample(
            coordinates.X,
            coordinates.Y,
            metersPerPixelX * HoverPickPixels);

        if (index < 0)
        {
            HoverTip.Visibility = Visibility.Collapsed;
            return;
        }

        var sample = _samples[index];

        HoverTipText.Text = $"{sample.SpeedKph:0.0} km/h";

        HoverTip.Visibility = Visibility.Visible;

        var position = e.GetPosition(MapHost);

        var left = position.X + 14.0;
        var top = position.Y + 14.0;

        // 别让提示框跑出面板
        if (left + HoverTip.ActualWidth > MapHost.ActualWidth - 8.0)
        {
            left = position.X - HoverTip.ActualWidth - 14.0;
        }

        if (top + HoverTip.ActualHeight > MapHost.ActualHeight - 8.0)
        {
            top = position.Y - HoverTip.ActualHeight - 14.0;
        }

        // HoverTip 的父级是 Grid，Canvas.SetLeft 不生效，
        // 用 Margin 配 Left/Top 对齐来定位。
        HoverTip.Margin = new Thickness(
            Math.Max(0.0, left),
            Math.Max(0.0, top),
            0.0,
            0.0);
    }

    private void WpfPlot_PreviewMouseLeftButtonDown(
        object sender,
        MouseButtonEventArgs e)
    {
        _leftDownWasTrackPick = false;

        if (TryPlaceGateAtMouse(e))
            return;

        if (TrySelectGateAtMouse(e))
            return;

        if (!_hasData || _projection is null || _samples.Count == 0)
            return;

        var pixel = _wpfPlot.GetPlotPixelPosition(e);
        var coordinates = _wpfPlot.Plot.GetCoordinates(
            pixel.X,
            pixel.Y,
            _wpfPlot.Plot.Axes.Bottom,
            _wpfPlot.Plot.Axes.Left);

        var width = GridOverlay.ActualWidth;
        if (width < 1.0)
            return;

        var limits = _wpfPlot.Plot.Axes.GetLimits();
        var metersPerPixelX = (limits.Right - limits.Left) / width;

        var index = FindNearestSample(
            coordinates.X,
            coordinates.Y,
            metersPerPixelX * HoverPickPixels);

        if (index < 0)
            return;

        _leftDownWasTrackPick = true;

        var sample = _samples[index];
        SetCursorSample(sample);
        var trackIndex = index >= 0 && index < _sampleTrackIndex.Count
            ? _sampleTrackIndex[index]
            : 0;
        SampleSelected?.Invoke(sample, trackIndex);

        // 点在轨迹上：选点并同步，不启动平移
        e.Handled = true;
    }

    private void WpfPlot_MouseLeave(object sender, MouseEventArgs e)
    {
        HoverTip.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 找离给定点最近的样本。
    /// 超过阈值就返回 -1（说明鼠标没靠近轨迹）。
    ///
    /// 线性扫描。样本量极大时按步长跳着扫，
    /// 精度略降但悬停本来就是粗定位。
    /// </summary>

    private static readonly string[] RunHighlightPalette =
    {
        "#3FBF6F", "#4A9FD8", "#C06AD8", "#E08A4A",
        "#5AC8C8", "#E05252", "#D8D84A", ThemeBrushes.Hex("AccentBrush", "#C8A34A")
    };

    private readonly List<(double X, double Y, Border Label, bool Selected)> _badges = new();

    private (double X, double Y, double Right, double Top, double Width, double Height)? _badgeViewport;
    private static readonly double[] BadgeOffsets = [-37, 13, -64];

    private void PositionRunBadges()
    {
        if (_badges.Count == 0) return;
        var limits = _wpfPlot.Plot.Axes.GetLimits();
        var w = RunBadges.ActualWidth;
        var h = RunBadges.ActualHeight;
        var viewport = (limits.Left, limits.Bottom, limits.Right, limits.Top, w, h);
        if (_badgeViewport == viewport) return;
        _badgeViewport = viewport;
        var occupied = new List<Rect> { new(w - 52, 0, 52, 86), new(0, 0, 135, 42) };
        foreach (var (x, y, label, _) in _badges)
        {
            double px = w * (x - limits.Left) / (limits.Right - limits.Left);
            double py = h * (limits.Top - y) / (limits.Top - limits.Bottom);
            bool placed = false;
            if (px >= 0 && px <= w && py >= 0 && py <= h)
            {
                foreach (double offset in BadgeOffsets)
                {
                    var box = new Rect(px - 18, py + offset, 36, 24);
                    if (box.Left < 0 || box.Right > w || box.Top < 0 || box.Bottom > h || occupied.Any(box.IntersectsWith)) continue;
                    Canvas.SetLeft(label, box.Left + 2);
                    Canvas.SetTop(label, box.Top + 1);
                    occupied.Add(box);
                    placed = true;
                    break;
                }
            }
            label.Visibility = placed ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ClearRunHighlightPlots()
    {
        _badgeViewport = null;
        _badges.Clear();
        RunBadges.Children.Clear();
        foreach (var p in _runHighlightPlots)
            _wpfPlot.Plot.Remove(p);
        _runHighlightPlots.Clear();
    }

    private void RedrawRunHighlights()
    {
        ClearRunHighlightPlots();

        if (!_hasData || _projection is null || _runHighlights.Count == 0)
        {
            if (_hasData)
                _wpfPlot.Refresh();
            return;
        }

        var projection = _projection;
        foreach (var annotated in _runHighlights)
        {
            var run = annotated.Result;
            var samples = annotated.Samples;
            if (samples.Count == 0 || !IsSampleVisible(samples[0]))
                continue;

            var start = Math.Clamp(run.StartSampleIndex, 0, samples.Count - 1);
            var end = Math.Clamp(run.EndSampleIndex, 0, samples.Count - 1);
            if (end < start)
                (start, end) = (end, start);

            var xs = new List<double>();
            var ys = new List<double>();
            for (var i = start; i <= end; i++)
            {
                var s = samples[i];
                if (!TrackProjection.IsValidGps(s))
                    continue;
                var (x, y) = projection.ToMeters(s.Latitude, s.Longitude);
                xs.Add(x);
                ys.Add(y);
            }

            if (xs.Count < 2)
                continue;

            // Colors must match chart HorizontalSpan (AnnotatedTestRun.ColorHex / shared palette).
            var colorHex = string.IsNullOrWhiteSpace(annotated.ColorHex)
                ? RunHighlightPalette[(run.RunNumber - 1) % RunHighlightPalette.Length]
                : annotated.ColorHex;
            var selected = _selectedRunNumber is int sel && sel == run.RunNumber;
            var dimOthers = _selectedRunNumber is not null && !selected;
            var xa = xs.ToArray();
            var ya = ys.ToArray();

            // Dark underlay for contrast against muted base path (VBTS: thick solid run overlay).
            var under = _wpfPlot.Plot.Add.ScatterLine(
                xa, ya, ThemeBrushes.ScottPlot("SurfaceSunken", "#0A0E14").WithAlpha(dimOthers ? 0.45 : 0.85));
            under.LineWidth = selected ? 14.0f : (dimOthers ? 8.0f : 11.0f);
            under.MarkerStyle.IsVisible = false;
            under.LegendText = string.Empty;
            _runHighlightPlots.Add(under);

            var scatter = _wpfPlot.Plot.Add.ScatterLine(
                xa, ya,
                ScottPlot.Color.FromHex(colorHex).WithAlpha(dimOthers ? 0.70 : 1.0));
            // ~4–5× muted base (1.0): selected brightest/thickest.
            scatter.LineWidth = selected ? 10.0f : (dimOthers ? 6.0f : 8.0f);
            scatter.MarkerStyle.IsVisible = false;
            var src = string.IsNullOrWhiteSpace(annotated.SourceLabel) ? "" : annotated.SourceLabel + " · ";
            if (_runHighlights.Count <= 16 || selected)
            {
                var ink = (Brush)new BrushConverter().ConvertFromString(colorHex)!;
                var text = new TextBlock
                {
                    Text = $"{run.RunNumber:00}", FontFamily = new FontFamily("Consolas"),
                    FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center, FontSize = 13
                };
                var label = new Border { Width = 32, Height = 22, Child = text, BorderBrush = ink,
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
                if (selected) { label.Background = ink; text.Foreground = Brushes.Black; }
                else
                {
                    label.SetResourceReference(Border.BackgroundProperty, "WorkspaceFlyout");
                    text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                }
                RunBadges.Children.Add(label);
                _badges.Add((xa[xa.Length / 2], ya[ya.Length / 2], label, selected));
            }
            scatter.LegendText = _runHighlights.Count > 16 ? $"{src}Run {run.RunNumber}" : "";
            _runHighlightPlots.Add(scatter);
        }

        _badges.Sort((a, b) => b.Selected.CompareTo(a.Selected));
        PositionRunBadges();
        UpdateLegendVisibility(_tracks.Count(track => track.IsVisible) > 1 || _runHighlightPlots.Count > 0);
        _wpfPlot.Refresh();
    }



    
    private void AddGateButton_Click(object sender, RoutedEventArgs e)
    {
        _gatePlaceMode = GatePlaceMode.Add;
        if (EmptyHint is not null)
            EmptyHint.Visibility = Visibility.Collapsed;
        StatusGate(Loc.T("Map.AddGateTip"));
    }

    private void DeleteGateButton_Click(object sender, RoutedEventArgs e)
    {
        if (GateStore.Instance.SelectedId is not Guid id)
        {
            StatusGate("Select a gate first");
            return;
        }
        GateStore.Instance.Remove(id);
        StatusGate("Gate deleted");
    }

    private void DeleteAllGatesButton_Click(object sender, RoutedEventArgs e)
    {
        GateStore.Instance.Clear();
        _gatePlaceMode = GatePlaceMode.None;
        StatusGate("All gates deleted");
    }

    internal static string GateLabel(GateDefinition g) =>
        g.HasHeading ? g.Name : $"[{Loc.T("Map.ReviewGate")}] {g.Name}";

    private void GateHeadingButton_Click(object sender, RoutedEventArgs e)
    {
        var gate = GateStore.Instance.Selected;
        if (gate is null) return;
        var title = $"{Loc.T("Map.GateHeading")} · {gate.Name}";
        var prompt = Loc.T("Map.GateHeadingPrompt");
        var text = PromptText(title, prompt,
            gate.HeadingDeg?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "");
        if (text is null) return;
        const System.Globalization.NumberStyles style = System.Globalization.NumberStyles.Float;
        if ((!double.TryParse(text, style, System.Globalization.CultureInfo.InvariantCulture, out var h) &&
             !double.TryParse(text, style, System.Globalization.CultureInfo.CurrentCulture, out h)) ||
            h is < -360 or > 360 || !GateStore.Instance.SetHeading(gate.Id, h))
        {
            StatusGate(prompt);
            return;
        }
        StatusGate($"{gate.Name} · {h:0.###}°");
    }

    private void RenameGateButton_Click(object sender, RoutedEventArgs e)
    {
        var gate = GateStore.Instance.Selected;
        if (gate is null)
        {
            StatusGate("Select a gate first");
            return;
        }

        var name = PromptText("Rename Gate", "Name:", gate.Name);
        if (name is null)
            return;
        if (!GateStore.Instance.Rename(gate.Id, name))
            StatusGate("Rename failed");
        else
            StatusGate($"Renamed to {name}");
    }

    private void GateWidthBox_LostFocus(object sender, RoutedEventArgs e) => ApplyGateWidthFromBox();

    private void GateWidthBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyGateWidthFromBox();
            e.Handled = true;
        }
    }

    private void ApplyGateWidthFromBox()
    {
        if (GateStore.Instance.SelectedId is not Guid id)
            return;
        if (!double.TryParse(GateWidthBox.Text.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var w) &&
            !double.TryParse(GateWidthBox.Text.Trim(), out w))
        {
            StatusGate("Width must be a number (meters)");
            return;
        }
        if (!GateStore.Instance.SetWidth(id, w))
            StatusGate("Width must be >= 0.5 m");
        else
            StatusGate($"Width = {w:0.##} m");
    }

    private void GateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGateComboChanged)
            return;
        if (GateCombo.SelectedItem is GateComboItem item)
            GateStore.Instance.Select(item.Id);
        SyncGateWidthBox();
    }

    private void ImportGatesButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Gates",
            Filter = "VBOX Test Suite (*.vbts)|*.vbts|All files (*.*)|*.*",
            DefaultExt = ".vbts",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true)
            return;

        try
        {
            var imported = VbtsGateImporter.ImportFile(dlg.FileName);
            if (imported.Count == 0)
            {
                MessageBox.Show(Window.GetWindow(this),
                    "No gates found in this file.",
                    "Import Gates", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (GateStore.Instance.Gates.Count > 0)
            {
                var ask = MessageBox.Show(Window.GetWindow(this),
                    $"Import {imported.Count} gate(s) and replace the current {GateStore.Instance.Gates.Count} gate(s)?",
                    "Import Gates",
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Question);
                if (ask != MessageBoxResult.OK)
                    return;
                GateStore.Instance.Clear();
            }

            foreach (var g in imported)
                GateStore.Instance.Add(g);

            SessionMemoryStore.LastImportedVbtsPath = dlg.FileName;

            StatusGate($"Imported {imported.Count} gate(s) from {System.IO.Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this),
                "Failed to import gates:\n" + ex.Message,
                "Import Gates", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    private void ExportGatesButton_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(Window.GetWindow(this),
            "Gate Export (.spl) is not implemented yet.",
            "Export Gates", MessageBoxButton.OK, MessageBoxImage.Information);

    private void StatusGate(string msg)
    {
        if (GateStatusText is not null)
        {
            GateStatusText.Text = msg;
            GateStatusText.Visibility = Visibility.Visible;
        }
        if (HoverTipText is not null)
            HoverTipText.Text = msg;
        if (HoverTip is not null)
            HoverTip.Visibility = Visibility.Visible;
    }

    private void InitBasemapUi()
    {
        if (BasemapSourceCombo is null)
            return;

        _suppressBasemapSourceChanged = true;
        try
        {
            BasemapSourceCombo.Items.Clear();
            Map3DSourceCombo.Items.Clear();
            var lang = Loc.Language;
            foreach (var src in MapTileSources.Presets)
            {
                BasemapSourceCombo.Items.Add(new BasemapSourceItem(src.Id, src.DisplayName(lang)));
                Map3DSourceCombo.Items.Add(new BasemapSourceItem(src.Id, src.DisplayName(lang)));
            }

            var prefs = AppearanceService.Preferences.Map;
            var match = BasemapSourceCombo.Items.Cast<BasemapSourceItem>()
                .FirstOrDefault(i => string.Equals(i.Id, prefs.SourceId, StringComparison.OrdinalIgnoreCase));
            BasemapSourceCombo.SelectedItem = match ?? BasemapSourceCombo.Items[0];
            Map3DSourceCombo.SelectedItem = Map3DSourceCombo.Items.Cast<BasemapSourceItem>()
                .FirstOrDefault(i => string.Equals(i.Id, prefs.SourceId, StringComparison.OrdinalIgnoreCase))
                ?? Map3DSourceCombo.Items[0];

            if (BasemapCheck is not null)
                BasemapCheck.IsChecked = prefs.BasemapEnabled;
        }
        finally
        {
            _suppressBasemapSourceChanged = false;
        }

        ApplyBasemapFromPreferences();
    }

    private void ApplyBasemapFromPreferences()
    {
        // Use the same workspace tint as the other panes while the map grid is visible.
        // Keep a solid backing beneath tiles, including while they are loading.
        MapSurface?.SetResourceReference(Border.BackgroundProperty,
            !AppearanceService.Preferences.Map.BasemapEnabled
                ? "WorkspaceInset"
                : "MapCanvasBackground");
        _tileLayer?.ApplyPreferences();
        _map3D?.SetImagery(AppearanceService.CurrentMapSource());
        // Basemap ON: hide coordinate grid so satellite imagery stays clean.
        if (GridOverlay is not null)
        {
            var basemapOn = AppearanceService.Preferences.Map.BasemapEnabled;
            GridOverlay.Visibility = basemapOn
                ? System.Windows.Visibility.Collapsed
                : System.Windows.Visibility.Visible;
            GridOverlay.Opacity = 1.0;
        }
    }

    private void ApplyLocalizedChrome()
    {
        // Title texts in XAML that we can reach by name where present.
        if (TitleText is not null)
            TitleText.Text = Loc.T("Map.Title");
        UpdateGateToolsLabel();
            ApplyMaximizeChrome();
        ShowGridDistances.Content = Loc.Language == Loc.ZhCn ? "网格距离标注" : "Grid distances";
        ZoomIn.ToolTip = Loc.Language == Loc.ZhCn ? "放大地图" : "Zoom in";
        ZoomOut.ToolTip = Loc.Language == Loc.ZhCn ? "缩小地图" : "Zoom out";
        if (Mode2DButton is not null)
            Mode2DButton.ToolTip = Loc.T("Map.Mode2DTip");
        if (Mode3DButton is not null)
            Mode3DButton.ToolTip = Loc.T("Map.Mode3DTip");
        if (AltitudeModeLabel is not null)
            AltitudeModeLabel.Text = Loc.T("Map.HeightMode");
        if (Map3DSourceLabel is not null)
            Map3DSourceLabel.Text = Loc.T("Map.Source");
        if (Map3DSourceCombo is not null)
            Map3DSourceCombo.ToolTip = Loc.T("Map.SourceTip");
        if (FitButton is not null)
        {
            FitButton.Content = Loc.T("Map.Fit");
            FitButton.ToolTip = Loc.T("Map.FitTip");
        }
        if (AltitudeModeCombo is not null && AltitudeModeCombo.Items.Count >= 2)
        {
            ((ComboBoxItem)AltitudeModeCombo.Items[0]).Content = Loc.T("Map.HeightRecorded");
            ((ComboBoxItem)AltitudeModeCombo.Items[1]).Content = Loc.T("Map.HeightGround");
        }
        if (AddGateButton is not null)
        {
            AddGateButton.Content = Loc.T("Map.AddGate");
            AddGateButton.ToolTip = Loc.T("Map.AddGateTip");
        }
        if (RenameGateButton is not null)
        {
            RenameGateButton.Content = Loc.T("Map.Rename");
            RenameGateButton.ToolTip = Loc.T("Map.RenameTip");
        }
        if (DeleteGateButton is not null)
        {
            DeleteGateButton.Content = Loc.T("Map.Delete");
            DeleteGateButton.ToolTip = Loc.T("Map.DeleteTip");
        }
        if (DeleteAllGatesButton is not null)
        {
            DeleteAllGatesButton.Content = Loc.T("Map.DeleteAll");
            DeleteAllGatesButton.ToolTip = Loc.T("Map.DeleteAllTip");
        }
        if (ImportGatesButton is not null)
        {
            ImportGatesButton.Content = Loc.T("Map.Import");
            ImportGatesButton.ToolTip = Loc.T("Map.ImportTip");
        }
        if (ExportGatesButton is not null)
        {
            ExportGatesButton.Content = Loc.T("Map.Export");
            ExportGatesButton.ToolTip = Loc.T("Map.ExportTip");
        }
        if (BasemapCheck is not null)
        {
            ChaseVehicleCheck.Content = Loc.T("Map.ChaseVehicle");
            ChaseVehicleCheck.ToolTip = Loc.T("Map.ChaseVehicleTip");
            FollowVehicleCheck.Content = Loc.T("Map.FollowVehicle");
            FollowVehicleCheck.ToolTip = Loc.T("Map.FollowVehicleTip");
            BasemapCheck.Content = Loc.T("Map.Basemap");
            BasemapCheck.ToolTip = Loc.T("Map.BasemapTip");
        }
        if (BasemapSourceCombo is not null)
        {
            BasemapSourceCombo.ToolTip = Loc.T("Map.SourceTip");
            var selectedId = (BasemapSourceCombo.SelectedItem as BasemapSourceItem)?.Id
                             ?? AppearanceService.Preferences.Map.SourceId;
            _suppressBasemapSourceChanged = true;
            try
            {
                BasemapSourceCombo.Items.Clear();
                foreach (var src in MapTileSources.Presets)
                    BasemapSourceCombo.Items.Add(new BasemapSourceItem(src.Id, src.DisplayName(Loc.Language)));
                BasemapSourceCombo.SelectedItem = BasemapSourceCombo.Items.Cast<BasemapSourceItem>()
                    .FirstOrDefault(i => i.Id == selectedId) ?? BasemapSourceCombo.Items[0];
                if (Map3DSourceCombo is not null)
                {
                    Map3DSourceCombo.Items.Clear();
                    foreach (var src in MapTileSources.Presets)
                        Map3DSourceCombo.Items.Add(new BasemapSourceItem(src.Id, src.DisplayName(Loc.Language)));
                    Map3DSourceCombo.SelectedItem = Map3DSourceCombo.Items.Cast<BasemapSourceItem>()
                        .FirstOrDefault(i => i.Id == selectedId) ?? Map3DSourceCombo.Items[0];
                }
            }
            finally
            {
                _suppressBasemapSourceChanged = false;
            }
        }
        if (GateCombo is not null)
            GateCombo.ToolTip = Loc.T("Map.SelectGate");
        if (GateHeadingButton is not null)
        {
            RefreshGateCombo();
            RefreshGateColorLegend();
            PushGatesTo3D();
        }
        if (GateWidthLabel is not null)
            GateWidthLabel.Text = Loc.T("Map.Width");
        if (GateWidthBox is not null)
            GateWidthBox.ToolTip = Loc.T("Map.WidthTip");
        if (EmptyHint is not null && EmptyHint.Children.Count >= 2)
        {
            if (EmptyHint.Children[0] is TextBlock t0)
                t0.Text = Loc.T("Map.Title");
            if (EmptyHint.Children[1] is TextBlock t1)
                t1.Text = Loc.T("Map.Waiting");
        }
    }

    private void BasemapCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (BasemapCheck is null)
            return;
        AppearanceService.SetMapBasemap(BasemapCheck.IsChecked == true);
        ApplyBasemapFromPreferences();
    }

    private void BasemapSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBasemapSourceChanged || BasemapSourceCombo?.SelectedItem is not BasemapSourceItem item)
            return;

        ApplyMapSourceSelection(item);
    }

    private void Map3DSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBasemapSourceChanged || Map3DSourceCombo?.SelectedItem is not BasemapSourceItem item)
            return;

        ApplyMapSourceSelection(item);
    }

    private void ApplyMapSourceSelection(BasemapSourceItem item)
    {

        string? customUrl = AppearanceService.Preferences.Map.CustomUrlTemplate;
        string? tiandituKey = AppearanceService.Preferences.Map.TiandituKey;

        if (item.Id == MapTileSources.CustomId)
        {
            customUrl = PromptText(
                Loc.T("Map.CustomUrl"),
                Loc.T("Map.CustomUrlPrompt"),
                customUrl ?? MapTileSources.Find(MapTileSources.DefaultId)!.UrlTemplate);
            if (customUrl is null)
            {
                RevertBasemapSelection();
                return;
            }
        }

        var preset = MapTileSources.Find(item.Id);
        if (preset?.NeedsTiandituKey == true && string.IsNullOrWhiteSpace(tiandituKey))
        {
            tiandituKey = PromptText(
                Loc.T("Map.TiandituKey"),
                Loc.T("Map.TiandituKeyPrompt"),
                "");
            if (string.IsNullOrWhiteSpace(tiandituKey))
            {
                RevertBasemapSelection();
                return;
            }
        }

        AppearanceService.SetMapSource(item.Id, customUrl, tiandituKey);
        _tileLayer?.SetSource(AppearanceService.CurrentMapSource());
        _tileLayer?.Invalidate(force: true);
        _map3D?.SetImagery(AppearanceService.CurrentMapSource());
        SyncMapSourceSelections(item.Id);
    }

    private void SyncMapSourceSelections(string sourceId)
    {
        _suppressBasemapSourceChanged = true;
        try
        {
            BasemapSourceCombo.SelectedItem = BasemapSourceCombo.Items.Cast<BasemapSourceItem>()
                .FirstOrDefault(i => i.Id == sourceId) ?? BasemapSourceCombo.Items[0];
            Map3DSourceCombo.SelectedItem = Map3DSourceCombo.Items.Cast<BasemapSourceItem>()
                .FirstOrDefault(i => i.Id == sourceId) ?? Map3DSourceCombo.Items[0];
        }
        finally
        {
            _suppressBasemapSourceChanged = false;
        }
    }

    private void RevertBasemapSelection()
    {
        _suppressBasemapSourceChanged = true;
        try
        {
            var prev = AppearanceService.Preferences.Map.SourceId;
            if (BasemapSourceCombo is not null)
            {
                BasemapSourceCombo.SelectedItem = BasemapSourceCombo.Items.Cast<BasemapSourceItem>()
                    .FirstOrDefault(i => i.Id == prev) ?? BasemapSourceCombo.Items[0];
            }
            if (Map3DSourceCombo is not null)
            {
                Map3DSourceCombo.SelectedItem = Map3DSourceCombo.Items.Cast<BasemapSourceItem>()
                    .FirstOrDefault(i => i.Id == prev) ?? Map3DSourceCombo.Items[0];
            }
        }
        finally
        {
            _suppressBasemapSourceChanged = false;
        }
    }

    private sealed class BasemapSourceItem
    {
        public string Id { get; }
        public string Name { get; }
        public BasemapSourceItem(string id, string name) { Id = id; Name = name; }
        public override string ToString() => Name;
    }


    private void RefreshGateCombo()
    {
        if (GateCombo is null)
            return;
        _suppressGateComboChanged = true;
        try
        {
            var selected = GateStore.Instance.SelectedId;
            GateCombo.Items.Clear();
            foreach (var g in GateStore.Instance.Gates)
            {
                var item = new GateComboItem(g.Id, GateLabel(g));
                GateCombo.Items.Add(item);
                if (selected == g.Id)
                    GateCombo.SelectedItem = item;
            }
            if (GateCombo.SelectedItem is null && GateCombo.Items.Count > 0)
                GateCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressGateComboChanged = false;
        }
        SyncGateWidthBox();
    }

    private void SyncGateWidthBox()
    {
        if (GateWidthBox is null)
            return;
        var g = GateStore.Instance.Selected;
        GateHeadingButton.IsEnabled = g is not null;
        GateHeadingButton.Content = Loc.T("Map.GateHeading") + (g is null ? "" :
            g.HasHeading ? $" {g.HeadingDeg:0.##}°" : " ?");
        GateHeadingButton.ToolTip = Loc.T(g is { HasHeading: false } ? "Map.ReviewHint" : "Map.GateHeadingPrompt");
        GateWidthBox.Text = g is null
            ? "20"
            : g.WidthMeters.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class GateComboItem
    {
        public Guid Id { get; }
        public string Name { get; }
        public GateComboItem(Guid id, string name) { Id = id; Name = name; }
        public override string ToString() => Name;
    }

    private static string? PromptText(string title, string label, string initial)
    {
        var win = new Window
        {
            Title = title,
            Width = 360,
            Height = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = ThemeBrushes.Panel()
        };
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = ThemeBrushes.TextSecondary(),
            Margin = new Thickness(0, 0, 0, 6)
        });
        var box = new TextBox
        {
            Text = initial,
            Height = 28,
            Background = ThemeBrushes.Card(),
            Foreground = ThemeBrushes.TextPrimary(),
            BorderBrush = ThemeBrushes.Border(),
            CaretBrush = ThemeBrushes.Accent(),
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 0, 6, 0)
        };
        root.Children.Add(box);
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var ok = new Button { Content = "OK", Width = 72, Height = 28, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = "Cancel", Width = 72, Height = 28, IsCancel = true };
        string? result = null;
        ok.Click += (_, _) => { result = box.Text; win.DialogResult = true; };
        row.Children.Add(ok);
        row.Children.Add(cancel);
        root.Children.Add(row);
        win.Content = root;
        win.Owner = Window.GetWindow(Application.Current.MainWindow);
        return win.ShowDialog() == true ? result : null;
    }

    private bool TryPlaceGateAtMouse(MouseButtonEventArgs e)
    {
        if (_gatePlaceMode != GatePlaceMode.Add)
            return false;
        if (_projection is null || !_hasData || _samples.Count == 0)
        {
            StatusGate("Need a track with valid GPS first");
            return true;
        }

        var pixel = _wpfPlot.GetPlotPixelPosition(e);
        var coordinates = _wpfPlot.Plot.GetCoordinates(
            pixel.X, pixel.Y, _wpfPlot.Plot.Axes.Bottom, _wpfPlot.Plot.Axes.Left);

        var width = GridOverlay.ActualWidth;
        var limits = _wpfPlot.Plot.Axes.GetLimits();
        var metersPerPixelX = width > 1 ? (limits.Right - limits.Left) / width : 1;
        var index = GatePlacement.Pick(_samples, _sampleTrackIndex, _selectedTrackSourceIndex,
            _projection, coordinates.X, coordinates.Y, metersPerPixelX * HoverPickPixels * 2);
        if (index == GatePlacement.Ambiguous)
        {
            StatusGate(Loc.T("Map.GateOverlap"));
            e.Handled = true;
            return true;
        }
        double lat, lon;
        double? heading = null;
        if (index >= 0)
        {
            var sample = _samples[index];
            lat = sample.Latitude;
            lon = sample.Longitude;
            heading = GatePlacement.EstimateHeading(_samples, index, _sampleTrackIndex);
        }
        else
        {
            (lat, lon) = _projection.ToLatLon(coordinates.X, coordinates.Y);
        }

        var widthM = 20.0;
        if (double.TryParse(GateWidthBox?.Text?.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedW) || double.TryParse(GateWidthBox?.Text?.Trim(), out parsedW))
            widthM = double.IsFinite(parsedW) ? Math.Max(0.5, parsedW) : 20;

        var gate = new GateDefinition
        {
            Name = "",
            Latitude = lat,
            Longitude = lon,
            WidthMeters = widthM,
            HeadingDeg = heading
        };
        GateStore.Instance.Add(gate);
        _gatePlaceMode = GatePlaceMode.None;
        StatusGate(!gate.HasHeading ? Loc.T("Map.ReviewHint") : $"{gate.Name} @ {lat:F6},{lon:F6}  W={widthM:0.##}m");
        e.Handled = true;
        return true;
    }

    private bool TrySelectGateAtMouse(MouseButtonEventArgs e)
    {
        if (_projection is null || GateStore.Instance.Gates.Count == 0)
            return false;

        var pixel = _wpfPlot.GetPlotPixelPosition(e);
        var coordinates = _wpfPlot.Plot.GetCoordinates(
            pixel.X, pixel.Y, _wpfPlot.Plot.Axes.Bottom, _wpfPlot.Plot.Axes.Left);
        var width = GridOverlay.ActualWidth;
        if (width < 1)
            return false;
        var limits = _wpfPlot.Plot.Axes.GetLimits();
        var metersPerPixelX = (limits.Right - limits.Left) / width;
        var threshold = metersPerPixelX * 10;

        Guid? bestId = null;
        var bestDist = threshold * threshold;
        foreach (var g in GateStore.Instance.Gates)
        {
            if (!g.IsValid) continue;
            var (lat0, lon0, lat1, lon1) = GateCrossing.GetGateEndpointsLatLon(g);
            var (x0, y0) = _projection.ToMeters(lat0, lon0);
            var (x1, y1) = _projection.ToMeters(lat1, lon1);
            var d2 = DistancePointToSegmentSq(coordinates.X, coordinates.Y, x0, y0, x1, y1);
            if (d2 < bestDist)
            {
                bestDist = d2;
                bestId = g.Id;
            }
        }

        if (bestId is null)
            return false;

        GateStore.Instance.Select(bestId);
        StatusGate(GateStore.Instance.Selected is { HasHeading: false } ? Loc.T("Map.ReviewHint")
            : $"Selected {GateStore.Instance.Selected?.Name}");
        e.Handled = true;
        return true;
    }

    private static double DistancePointToSegmentSq(
        double px, double py, double x0, double y0, double x1, double y1)
    {
        var vx = x1 - x0;
        var vy = y1 - y0;
        var len2 = vx * vx + vy * vy;
        if (len2 < 1e-12)
        {
            var dx = px - x0;
            var dy = py - y0;
            return dx * dx + dy * dy;
        }
        var t = ((px - x0) * vx + (py - y0) * vy) / len2;
        t = Math.Clamp(t, 0, 1);
        var qx = x0 + t * vx;
        var qy = y0 + t * vy;
        var ex = px - qx;
        var ey = py - qy;
        return ex * ex + ey * ey;
    }


    private void RefreshGateColorLegend()
    {
        if (GateLegendPanel is null || GateLegendItems is null)
            return;

        GateLegendItems.Items.Clear();
        var gates = GateStore.Instance.Gates;
        if (gates.Count == 0)
        {
            GateLegendPanel.Visibility = Visibility.Collapsed;
            return;
        }

        GateLegendPanel.Visibility = Visibility.Visible;
        foreach (var g in gates)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 1, 0, 1)
            };
            var swatch = new System.Windows.Shapes.Rectangle
            {
                Width = 14,
                Height = 4,
                RadiusX = 1,
                RadiusY = 1,
                Fill = (Brush)new BrushConverter().ConvertFromString(
                    string.IsNullOrWhiteSpace(g.ColorHex) ? "#3FBF6F" : g.ColorHex)!,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            var label = new TextBlock
            {
                Text = GateLabel(g),
                Foreground = ThemeBrushes.TextBright(),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 150
            };
            if (GateStore.Instance.SelectedId == g.Id)
                label.FontWeight = FontWeights.SemiBold;
            row.Children.Add(swatch);
            row.Children.Add(label);
            GateLegendItems.Items.Add(row);
        }
    }

    private void RedrawGates()
    {
        _gateAltitudes.Clear();
        foreach (var p in _gatePlots)
            _wpfPlot.Plot.Remove(p);
        _gatePlots.Clear();

        if (_projection is null)
        {
            RefreshGateColorLegend();
            PushGatesTo3D();
            _wpfPlot.Refresh();
            return;
        }

        var selectedId = GateStore.Instance.SelectedId;

        foreach (var g in GateStore.Instance.Gates)
        {
            if (!g.IsValid) continue;
            var (lat0, lon0, lat1, lon1) = GateCrossing.GetGateEndpointsLatLon(g);
            var (x0, y0) = _projection.ToMeters(lat0, lon0);
            var (x1, y1) = _projection.ToMeters(lat1, lon1);
            var xs = new[] { x0, x1 };
            var ys = new[] { y0, y1 };

            var isSelected = selectedId == g.Id;
            var color = string.IsNullOrWhiteSpace(g.ColorHex) ? "#3FBF6F" : g.ColorHex;

            // Dark underlay for visibility on track
            var under = _wpfPlot.Plot.Add.ScatterLine(xs, ys, ThemeBrushes.ScottPlot("SurfaceSunken", "#0A0E14").WithAlpha(0.9));
            under.LineWidth = isSelected ? 10f : 7f;
            under.MarkerStyle.IsVisible = false;
            under.LegendText = string.Empty; // keep gates out of UpperRight track legend
            _gatePlots.Add(under);

            var scatter = _wpfPlot.Plot.Add.ScatterLine(xs, ys, ScottPlot.Color.FromHex(color));
            scatter.LineWidth = isSelected ? 5.5f : 4.0f;
            scatter.MarkerStyle.IsVisible = false;
            scatter.LegendText = string.Empty;
            _gatePlots.Add(scatter);
        }

        // UpperRight = tracks/files/runs only; UpperLeft = WPF gate color legend.
        UpdateLegendVisibility(_tracks.Count(track => track.IsVisible) > 1 || _runHighlightPlots.Count > 0);
        RefreshGateColorLegend();
        _wpfPlot.Refresh();
        PushGatesTo3D();
    }

    private void PushGatesTo3D()
    {
        if (!_is3DMode || _map3D is null)
            return;

        var selectedId = GateStore.Instance.SelectedId;
        var dtos = new List<TrackMap3DController.GateDto>();
        foreach (var g in GateStore.Instance.Gates)
        {
            if (!g.IsValid)
                continue;
            var (lat0, lon0, lat1, lon1) = GateCrossing.GetGateEndpointsLatLon(g);
            // The live renderer resolves recorded heights against its current line;
            // the hidden 2D snapshot can belong to an earlier segment.
            var alt = _live3DTracks is null ? ResolveGateAltitudeMeters(g.Latitude, g.Longitude) : 0;
            var color = string.IsNullOrWhiteSpace(g.ColorHex) ? "#3FBF6F" : g.ColorHex;
            dtos.Add(new TrackMap3DController.GateDto(
                g.Id.ToString("N"),
                GateLabel(g),
                color,
                lat0, lon0, alt,
                lat1, lon1, alt,
                selectedId == g.Id));
        }
        _map3D.SetGates(dtos);
    }

    private double ResolveGateAltitudeMeters(double latitude, double longitude)
    {
        const double mPerDegLat = 111320.0;
        var mPerLon = mPerDegLat * Math.Cos(latitude * Math.PI / 180.0);
        var stride = Math.Max(1, _samples.Count / MaxDisplayPoints);
        var key = (latitude, longitude);
        int start = 0;
        double bestDist = double.PositiveInfinity, altitude = 0;
        if (_gateAltitudes.TryGetValue(key, out var previous) && previous.Stride == stride)
        {
            start = ((previous.Count + stride - 1) / stride) * stride;
            bestDist = previous.DistanceSq;
            altitude = previous.Altitude;
        }
        for (var i = start; i < _samples.Count; i += stride)
        {
            var sample = _samples[i];
            if (!TrackProjection.IsValidGps(sample))
                continue;
            var dx = (sample.Longitude - longitude) * mPerLon;
            var dy = (sample.Latitude - latitude) * mPerDegLat;
            var d2 = dx * dx + dy * dy;
            if (d2 >= bestDist)
                continue;
            bestDist = d2;
            altitude = double.IsFinite(sample.Altitude) ? sample.Altitude : 0;
        }
        _gateAltitudes[key] = (_samples.Count, stride, bestDist, altitude);
        return altitude;
    }

    private void PlaceGateAtSample(
        VehicleSample sample,
        int sampleIndex,
        IReadOnlyList<VehicleSample> trackSamples)
    {
        if (!TrackProjection.IsValidGps(sample))
        {
            StatusGate("Need a track with valid GPS first");
            return;
        }

        var widthM = 20.0;
        if (double.TryParse(GateWidthBox?.Text?.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedW) || double.TryParse(GateWidthBox?.Text?.Trim(), out parsedW))
            widthM = double.IsFinite(parsedW) ? Math.Max(0.5, parsedW) : 20;

        double? heading = GatePlacement.EstimateHeading(trackSamples, sampleIndex);
        var gate = new GateDefinition
        {
            Name = "",
            Latitude = sample.Latitude,
            Longitude = sample.Longitude,
            WidthMeters = widthM,
            HeadingDeg = heading
        };
        GateStore.Instance.Add(gate);
        _gatePlaceMode = GatePlaceMode.None;
        StatusGate(!gate.HasHeading ? Loc.T("Map.ReviewHint") : $"{gate.Name} @ {sample.Latitude:F6},{sample.Longitude:F6}  W={widthM:0.##}m");
    }

    private int FindNearestSample(
        double x,
        double y,
        double thresholdMeters)
    {
        var projection = _projection!;

        // Cap pick cost on multi-million-sample tracks (hover is coarse anyway).
        var stride = Math.Max(1, _samples.Count / MaxDisplayPoints);

        var bestIndex = -1;
        var bestDistanceSquared = thresholdMeters * thresholdMeters;

        for (var i = 0; i < _samples.Count; i += stride)
        {
            if (!TrackProjection.IsValidGps(_samples[i]))
                continue;

            var (sampleX, sampleY) = projection.ToMeters(
                _samples[i].Latitude,
                _samples[i].Longitude);

            var dx = sampleX - x;
            var dy = sampleY - y;

            var distanceSquared = dx * dx + dy * dy;

            if (distanceSquared < bestDistanceSquared)
            {
                bestDistanceSquared = distanceSquared;
                bestIndex = i;
            }
        }

        return bestIndex;
    }
}
