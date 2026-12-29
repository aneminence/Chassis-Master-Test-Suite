using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Communication;
using Chassis_Master_Test_Suite.Communication.GSpot;
using Chassis_Master_Test_Suite.Communication.Remote;
using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Localization;
using Chassis_Master_Test_Suite.Themes;
using Chassis_Master_Test_Suite.Recorder;
using Chassis_Master_Test_Suite.Recorder.OxTS;
using Chassis_Master_Test_Suite.Simulator;
using Chassis_Master_Test_Suite.Session;

namespace Chassis_Master_Test_Suite;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaSystemBackdropType = 38;
    private string? _startupWarning;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        nint hwnd,
        int attribute,
        ref int attributeValue,
        int attributeSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(
        nint hwnd,
        ref DwmMargins margins);

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmMargins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    private readonly DataBus _dataBus;

    /// <summary>
    /// 当前活动数据源（UDP / GSpot）所有权；Settings 完善前用顶部按钮切换。
    /// </summary>
    private readonly DataSourceSession _dataSourceSession;
    private readonly List<CMTSRemoteDataSource> _remoteLiveResetSources = new();




    // ============================================================
    // 录制（VBO）— 文件 / 状态机在 RecordingSession；UI 外观仍在本类。
    // ============================================================

    private readonly RecordingSession _recordingSession = new();
    private readonly MultiDeviceRecordingSession _multiDeviceRecording = new();

    private DispatcherTimer? _elapsedTimer;

    private CancellationTokenSource? _cancellationTokenSource;

    private const int MaxHistorySamples = 1_000_000;

    private readonly SampleHistoryBuffer _sampleHistory =
        new(MaxHistorySamples);

    /// <summary>
    /// 打开 VBO 离线回放后为 true：消费循环仍读总线，但不写入历史，
    /// 避免实时包污染 Replay 曲线 / Track Map。切回 live 源时清零。
    /// </summary>
    private volatile bool _historyOfflineMode;

    private long _sampleCount;

    /// <summary>最近一次成功加载 VBO 的可绘通道数（不含合成 Time）。</summary>
    private int _lastLoadedChannelCount;

    private readonly DispatcherTimer _uiTimer;

    private readonly PlaybackClock _playback = new();

    private readonly DispatcherTimer _playbackTimer;

    private bool _playbackApplying;

    // Keep the exact replay sample until a manual cursor/file change. Plot caches
    // are decimated for drawing and must not overwrite this pose on the 100 ms UI tick.
    private VehicleSample? _playbackCursorSample;

    private bool _playbackSliderDragging;

    private bool _playbackUpdatingUi;

    private bool _playbackResumeAfterScrub;

    private volatile VehicleSample? _latestSample;

    /// <summary>true = 线下模式（VBO）；false = 线上模式。</summary>
    private volatile bool _isOfflineMode;

    // Layout panel visibility (saved GridLengths restored when shown again)
    private bool _layoutShowDashboard = true;
    private bool _layoutShowTestResults = true;
    private bool _layoutShowMap = true;
    private bool _layoutShowChart = true;
    private readonly WorkspaceMaximizeState _workspaceMaximize = new();
    private static SolidColorBrush LayoutRegionActiveBg =>
        ThemeBrushes.Brush("LayoutActiveBackground");
    private static SolidColorBrush LayoutRegionActiveBorder =>
        ThemeBrushes.Brush("LayoutActiveBorder");
    private static SolidColorBrush LayoutRegionActiveFg =>
        ThemeBrushes.Brush("LayoutActiveForeground");
    private static SolidColorBrush LayoutRegionInactiveBg =>
        ThemeBrushes.Brush("LayoutInactiveBackground");
    private static SolidColorBrush LayoutRegionInactiveBorder =>
        ThemeBrushes.Brush("LayoutInactiveBorder");
    private static SolidColorBrush LayoutRegionInactiveFg =>
        ThemeBrushes.Brush("LayoutInactiveForeground");

    /// <summary>线下已打开的 VBO 集合（可多文件对比）。</summary>
    private readonly OfflineFileSet _offlineFiles = new();
    private readonly Dictionary<string, bool> _fileVisibilityMemory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IReadOnlyList<AnnotatedTestRun>, IReadOnlyList<AnnotatedTestRun>> _visibleRunCache =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _singleFileColorOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fileColorMemory =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>线上会话：第一条样本时间戳（毫秒）。</summary>
    private long? _liveSessionOriginMs;

    /// <summary>线上累计行驶距离（米）。</summary>
    private double _liveDistanceM;

    private VehicleSample? _livePreviousSample;

    private readonly LiveVehicleRoster _liveRoster = new();
    private int _liveDeviceChipSignature;
    private readonly Dictionary<string, LiveVehicleEnrichState> _liveVehicleEnrich = new(StringComparer.Ordinal);

    private sealed class LiveVehicleEnrichState
    {
        public long? OriginMs;
        public double DistanceM;
        public VehicleSample? Previous;
    }

    // ============================================================
    // Simulator
    // ============================================================

    private SimulatorWindow? _simulatorWindow;

    // ============================================================
    // Plot 系统
    // ============================================================

    private readonly List<PlotDefinition> _plots = new();

    private int _nextPlotNumber = 1;

    private const double PlotMinHeightPx = 120;

    /// <summary>Last known curves viewport height (ScrollViewer.ViewportHeight).</summary>
    private double _curvesViewportHeight = 280;

    /// <summary>When true and only one plot, keep that plot height = curves viewport.</summary>
    private bool _singlePlotFillsViewport = true;


    private bool _isRefreshingPlots;

    /// <summary>
    /// 当前驱动 Dashboard 冻结读数的曲线（有光标时）。
    /// Escape 清除光标后恢复实时。
    /// </summary>
    private PlotDefinition? _cursorSourcePlot;

    /// <summary>Cached gate crossing X on the current curves X-axis.</summary>
    private readonly List<(Guid Id, double X, string ColorHex)> _cachedGateXs = new();
    private bool _gateXCacheDirty = true;
    private string? _gateXCacheAxisId;
    private int _gateXCacheSampleCount;
    private int _gateXPendingPair = -1;
    private VehicleSample? _gateXFirst, _gateXLast;

    /// <summary>Throttle Dashboard/map cursor push while dragging the yellow scrubber.</summary>
    private DispatcherTimer? _cursorMapThrottleTimer;
    private bool _cursorMapUpdatePending;

    /// <summary>First X placed by the two-click measurement-region action.</summary>
    private double? _measureRegionStartX;

    /// <summary>KML working copies and independent cut marks, keyed by offline file id.</summary>
    private readonly Dictionary<Guid, KmlEditSession> _kmlEditSessions = new();
    private readonly Dictionary<Guid, OfflineCutSession> _offlineCutSessions = new();

    /// <summary>Test Results 标注：最近一次 Compute 的 run 与对应样本。</summary>
    private IReadOnlyList<AnnotatedTestRun> _annotatedRuns = Array.Empty<AnnotatedTestRun>();
    private IReadOnlyList<AnnotatedTestRun> _compareRuns = Array.Empty<AnnotatedTestRun>();
    private int? _selectedAnnotatedRun;

    /// <summary>
    /// 中键平移 / 右键缩放进行中：跳过 RefreshPlot，避免 10 Hz Clear 把手势锁死。
    /// </summary>
    private PlotDefinition? _manualAxisGesturePlot;
    private bool _syncingSharedX;
    private readonly CurveGesturePreview _gesturePreview = new();

    /// <summary>
    /// SuspendAutoScale 时程序化改勾选，不要顺带触发 RefreshAllPlots。
    /// </summary>
    private bool _suppressAutoScaleCheckboxRefresh;

    /// <summary>
    /// 曲线脏检查：与上次成功重建时历史尾指纹相同则跳过 Clear+重建。
    /// UI 改通道 / 轴 / 手势结束时置 <see cref="_forcePlotRebuild"/>。
    /// </summary>
    private int _lastPlotHistoryCount = -1;

    private long _lastPlotHistoryTimestamp;

    private long _lastPlotHistorySequence;

    /// <summary>通道/轴/视野变化时强制下一拍重建（即使样本指纹未变）。</summary>
    private bool _forcePlotRebuild = true;

    /// <summary>北京时间（Asia/Shanghai / China Standard Time）。</summary>
    private static readonly TimeZoneInfo BeijingTimeZone = ResolveBeijingTimeZone();

    private static TimeZoneInfo ResolveBeijingTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(
                OperatingSystem.IsWindows()
                    ? "China Standard Time"
                    : "Asia/Shanghai");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.CreateCustomTimeZone(
                "Beijing",
                TimeSpan.FromHours(8),
                "Beijing",
                "Beijing");
        }
    }


    public MainWindow()
    {
        var recording = new LiveRecordingRouter(_liveRoster, _recordingSession, _multiDeviceRecording);
        _dataBus = new DataBus(2000, sample =>
        {
            // Preserve the same offline exclusion as AcceptLiveSample.
            if (!_historyOfflineMode && !_isOfflineMode) recording.Record(sample);
        });
        _dataSourceSession = new DataSourceSession(_dataBus);

        InitializeComponent();
        DashboardPage.Initialize(DashboardPanelControl, TestResultsPanelControl, TrackMapPanelControl, CurvesPanelBorder);
        DashboardPage.MaximizeRequested += ToggleWorkspaceMaximize;
        LayoutMenuRoot.SubmenuOpened += (_, _) =>
        {
            UndoDockItem.IsEnabled = DashboardPage.CanUndo;
            LoadDockItem.IsEnabled = DockWorkspace.HasSavedLayout;
        };

        // P0 Test Results：注入历史快照提供者（Replay / 实时缓冲）
        TestResultsPanelControl.GetSamples = GetHistorySnapshot;
        TestResultsPanelControl.GetSampleSources = GetTestSampleSources;
        _offlineFiles.DataChanged += TestResultsPanelControl.InvalidateTimingSources;
        TestResultsPanelControl.ResultsAnnotated += OnTestResultsAnnotated;
        TestResultsPanelControl.SelectedRunChanged += OnTestResultRunSelected;
        TestResultsPanelControl.CheckedRunsChanged += OnTestResultCheckedRunsChanged;
        TestResultsPanelControl.SessionEditRequested += OnSessionEditRequested;
        TestResultsPanelControl.MathsChanged += OnMathsChanged;

        ApplyModeUi();

        InitializeAxisSelector();

        InitializePlotSystem();

        ChannelRegistry.Instance.AvailableChanged += (_, _) =>
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(RefreshChannelSelectorsFromRegistry);
                return;
            }

            RefreshChannelSelectorsFromRegistry();
        };

        TrackMapPanelControl.SampleSelected += ApplyCursorFromTrackSample;
        TrackMapPanelControl.ReadLiveSample = () =>
            !_isOfflineMode && !_historyOfflineMode && !IsCompareModeActive
            && _cursorSourcePlot?.CursorX is null && _liveRoster.Count <= 1 ? _latestSample : null;
        DashboardPanelControl.VehicleSummaryClicked += OnVehicleSummaryClicked;
        DashboardPanelControl.MaximizeToggleRequested += () => ToggleWorkspaceMaximize(WorkspacePanelKind.Dashboard);
        TestResultsPanelControl.MaximizeToggleRequested += () => ToggleWorkspaceMaximize(WorkspacePanelKind.TestResults);
        TrackMapPanelControl.MaximizeToggleRequested += () => ToggleWorkspaceMaximize(WorkspacePanelKind.Map);

        GateStore.Instance.Changed += (_, _) =>
        {
            InvalidateGateXCache();
            ScheduleSessionMemorySave();
            if (_restoringSession)
                return;
            foreach (var plot in _plots)
            {
                ApplyPlotOverlays(plot);
                plot.WpfPlot?.Refresh();
            }
        };
        MathsChannelStore.Instance.Changed += (_, _) =>
        {
            foreach (var plot in _plots) plot.LiveSeries = null;
            InvalidateGateXCache();
            // Persist maths immediately (not only debounced) so restart keeps formulas
            // even if the process is killed before the 800ms timer fires.
            if (!_restoringSession)
                SaveSessionMemory();
            else
                ScheduleSessionMemorySave();
        };

        // Keep telemetry visible while satellite tiles and layout continuously queue render work.
        _uiTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };

        _uiTimer.Tick += UiTimer_Tick;

        _playbackTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _playbackTimer.Tick += PlaybackTimer_Tick;
        InitializePlaybackSpeedCombo();
        HookPlaybackSliderInput();

        StartClock();

        Closing += MainWindow_Closing;

        Closed += MainWindow_Closed;


        ThemeManager.ThemeChanged += (_, _) =>
        {
            void RefreshThemeChrome()
            {
                ApplyNativeWindowStyle();

                foreach (var plot in _plots)
                {
                    if (plot.WpfPlot is null)
                        continue;
                    ApplyDarkPlotStyle(plot.WpfPlot);
                    plot.WpfPlot.Refresh();
                }

                RefreshAllPlots(force: true);
                SyncLayoutMapVisuals();
                UpdateConnectionStatusUi();
                UpdateRecordingStateUi(_recordingSession.State);
                RefreshThemeToggleUi();
            }

            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(RefreshThemeChrome);
                return;
            }

            RefreshThemeChrome();
        };

        Loc.LanguageChanged += (_, _) =>
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(ApplyLocalizedToolbar);
                return;
            }
            ApplyLocalizedToolbar();
        };
        ApplyLocalizedToolbar();
        UpdateKmlEditUi();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        InitializeWindowCaption();
        ApplyNativeWindowStyle();
    }

    private void ApplyNativeWindowStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero)
            return;

        var darkEnabled = ThemeManager.CurrentMode == AppThemeMode.Light ? 0 : 1;
        _ = DwmSetWindowAttribute(
            hwnd,
            DwmwaUseImmersiveDarkMode,
            ref darkEnabled,
            Marshal.SizeOf<int>());

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return;

        bool glassEnabled = (ThemeManager.CurrentMode is AppThemeMode.Dark or AppThemeMode.Glass)
            && ThemeManager.AllowsTransparency;
        var backdropType = glassEnabled ? (ThemeManager.CurrentMode == AppThemeMode.Glass ? 3 : 2) : 1;
        var backdropResult = DwmSetWindowAttribute(
            hwnd,
            DwmwaSystemBackdropType,
            ref backdropType,
            Marshal.SizeOf<int>());

        glassEnabled &= backdropResult >= 0;
        if (glassEnabled) Background = Brushes.Transparent;
        else SetResourceReference(BackgroundProperty, "AppBackground");

        var margins = new DwmMargins
        {
            Left = glassEnabled ? -1 : 0,
            Right = glassEnabled ? -1 : 0,
            Top = glassEnabled ? -1 : 0,
            Bottom = glassEnabled ? -1 : 0
        };
        if (DwmExtendFrameIntoClientArea(hwnd, ref margins) < 0)
        {
            glassEnabled = false;
            SetResourceReference(BackgroundProperty, "AppBackground");
        }

        if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } compositionTarget)
        {
            compositionTarget.BackgroundColor = glassEnabled
                ? Colors.Transparent
                : Colors.Black;
        }
    }

    // ============================================================
    // 顶部栏时钟（1 秒刷新）
    // ============================================================

    private DispatcherTimer? _clockTimer;

    private void StartClock()
    {
        UpdateClock();

        _clockTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };

        _clockTimer.Tick += (_, _) => UpdateClock();

        _clockTimer.Start();
    }

    private void UpdateClock()
    {
        if (ClockText is null)
            return;

        ClockText.Text = DateTime.Now.ToString(
            "yyyy-MM-dd HH:mm:ss");
    }


    // ============================================================
    // 录制状态机
    //
    // Stopped -> Recording <-> Paused -> Stopped
    //
    // 暂停时只是不写文件，
    // 实时曲线、数值显示和数据消费都照常运行。
    // ============================================================

    private async void RecordButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        switch (_recordingSession.State)
        {
            case RecordingState.Stopped:
                await ApplyRecordingStateAsync(
                    RecordingState.Recording);
                break;

            case RecordingState.Recording:
                await ApplyRecordingStateAsync(
                    RecordingState.Paused);
                break;

            case RecordingState.Paused:
                await ApplyRecordingStateAsync(
                    RecordingState.Recording);
                break;
        }
    }

    private async void StopRecordButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await ApplyRecordingStateAsync(
            RecordingState.Stopped);
    }

    /// <summary>
    /// 切换录制状态（委托 RecordingSession），并同步按钮外观和 Elapsed 计时器。
    /// </summary>
    private bool _recordingTransition;
    private Task _recordingUiTask = Task.CompletedTask;

    private Task ApplyRecordingStateAsync(RecordingState state)
    {
        if (_recordingTransition) return _recordingUiTask;
        return _recordingUiTask = ChangeRecordingStateAsync(state);
    }

    private async Task ChangeRecordingStateAsync(RecordingState state)
    {
        _recordingTransition = true;
        RecordButton.IsEnabled = false;
        StopRecordButton.IsEnabled = false;
        var path = _recordingSession.CurrentFilePath;
        try
        {
            await _recordingSession.ApplyStateAsync(state);
            if (state == RecordingState.Stopped && _recordingSession.Reports.Any(r => r.Incomplete))
                MessageBox.Show(this, string.Join("\n", _recordingSession.Reports.Select(r => r.Describe())),
                    "Recording", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"录制文件写入或关闭失败：\n{path}\n\n{error.Message}",
                "Recording", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _recordingTransition = false;
            RecordButton.IsEnabled = true;
            UpdateRecordingStateUi(_recordingSession.State);
        }
    }

    private void UpdateRecordingStateUi(RecordingState state)
    {
        switch (state)
        {
            case RecordingState.Stopped:
                _elapsedTimer?.Stop();

                RecordGlyphText.Text = "◉";
                RecordLabelText.Text = Loc.T("Toolbar.Focus");
                RecordGlyphText.Foreground = ThemeBrushes.Brush("TextSecondary");

                StopRecordButton.IsEnabled = false;

                ElapsedTimeText.Text = "--";
                break;

            case RecordingState.Recording:
                RecordGlyphText.Text = "❚❚";
                RecordLabelText.Text = Loc.T("Toolbar.RecordPause");
                RecordGlyphText.Foreground = ThemeBrushes.RecordActive();

                StopRecordButton.IsEnabled = true;

                StartElapsedTimer();
                break;

            case RecordingState.Paused:
                RecordGlyphText.Text = "▶";
                RecordLabelText.Text = Loc.T("Toolbar.RecordResume");

                StopRecordButton.IsEnabled = true;
                break;
        }
    }

    private void StartElapsedTimer()
    {
        if (_elapsedTimer is null)
        {
            _elapsedTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };

            _elapsedTimer.Tick += (_, _) => UpdateElapsedText();
        }

        _elapsedTimer.Start();
    }

    private void UpdateElapsedText()
    {
        if (ElapsedTimeText is null)
            return;

        if (_segmentClockActive && !_isOfflineMode && !_historyOfflineMode)
        {
            var time = TimeSpan.FromSeconds(_latestSample?.GetChannel(ChannelIds.ElapsedTest) ?? 0);
            ElapsedTimeText.Text = $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 100}";
            return;
        }

        if (_recordingSession.RecordingStartTimestamp is null ||
            _latestSample is null)
        {
            ElapsedTimeText.Text = "00:00:00.0";
            return;
        }

        var elapsed =
            TimeSpan.FromMilliseconds(
                _latestSample.Timestamp -
                _recordingSession.RecordingStartTimestamp.Value);

        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        ElapsedTimeText.Text =
            $"{(int)elapsed.TotalHours:00}:" +
            $"{elapsed.Minutes:00}:" +
            $"{elapsed.Seconds:00}." +
            $"{elapsed.Milliseconds / 100}";
    }


    // ============================================================
    // 离线回放：打开 VBO 文件
    // ============================================================

    /// <summary>
    /// 读取一个 VBO 文件并载入到历史缓冲区，
    /// 载入后曲线和数值显示都会立即刷新。
    ///
    /// 返回读到的样本数，失败时返回 0。
    /// </summary>

    /// <summary>
    /// Dispatch offline load by extension: VBO, KML/KMZ, or OxTS XCOM/NCOM.
    /// </summary>
    private CancellationTokenSource? _offlineImportCancellation;
    private string? _pendingPreferredXAxis;

    private int LoadOfflineTrackFile(string filePath)
    {
        try
        {
            var total = CommitOfflineTrack(OfflineTrackLoader.Load(filePath));
            if (total > 0) FinishOfflineImport();
            return total;
        }
        catch (Exception ex)
        {
            ShowOfflineImportError(filePath, ex);
            return 0;
        }
    }

    // Retain synchronous entry points for automation/embedding callers.
    // Interactive loading and startup restoration use the asynchronous batch path.
    public int LoadXcomFile(string filePath) => LoadOfflineTrackFile(filePath);
    public int LoadKmlFile(string filePath) => LoadOfflineTrackFile(filePath);
    public int LoadVboFile(string filePath) => LoadOfflineTrackFile(filePath);

    private int CommitOfflineTrack(OfflineTrackLoadResult loaded)
    {
        if (!_restoringSession && loaded.Warning is { } warning)
            MessageBox.Show(this, warning, "Offline import", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (!_isOfflineMode && !_historyOfflineMode && loaded.Tracks.Count > 0)
        {
            EndLiveSegment(enterOffline: true);
            ApplyModeUi();
        }
        if (loaded.Metadata is { } metadata)
        {
            SessionMetadata.Current = metadata;
            TestResultsPanelControl.RefreshSessionSummary();
        }
        var total = 0;
        var trackCount = 0;
        foreach (var track in loaded.Tracks)
        {
            var entry = _offlineFiles.Add(track.Path, track.Samples, track.Columns, track.Name,
                track.RememberColor ? ResolvePreferredFileColor(track.Path) : null,
                isVisible: !_fileVisibilityMemory.TryGetValue(track.Path, out var visible) || visible,
                preferredXAxis: track.PreferredXAxis);
            entry.ImportWarning = loaded.Warning;
            if (!string.IsNullOrWhiteSpace(track.PreferredXAxis))
                _pendingPreferredXAxis = track.PreferredXAxis;
            if (track.Kml is { } kml)
                _kmlEditSessions[entry.Id] = new KmlEditSession(kml);
            if (track.CutSession is { } cut)
                _offlineCutSessions[entry.Id] = cut;
            trackCount++;
            total += track.Samples.Count;
        }
        // Recognized empty simulator runs still enter offline mode.
        return total > 0 ? total : trackCount;
    }

    private void FinishOfflineImport()
    {
        ApplyOfflineDataset();
        UpdateKmlEditUi();
        _lastLoadedChannelCount = ChannelRegistry.Instance.AvailablePlotChannels.Count;
        SaveSessionMemory();
    }

    private void ShowOfflineImportError(string path, Exception error)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var title = ext is ".xcom" or ".ncom"
            ? "XCOM"
            : ext is ".kml" or ".kmz"
                ? "KML"
                : ext == ".csv"
                    ? "Simulator"
                    : "VBO";
        var prefix = title == "XCOM"
            ? "Failed to read OxTS file:"
            : title == "Simulator"
                ? "Failed to read simulator telemetry:"
                : $"无法读取 {title} 文件：";
        MessageBox.Show(this, $"{prefix}\n{path}\n\n{error.Message}", title,
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async Task<int> LoadOfflineTrackFilesAsync(IEnumerable<string> paths)
    {
        if (_offlineImportCancellation is not null) return 0;
        using var cancellation = new CancellationTokenSource();
        _offlineImportCancellation = cancellation;
        var wasEnabled = IsEnabled;
        var previousCursor = Cursor;
        IsEnabled = false;
        Cursor = Cursors.Wait;
        try
        {
            var files = paths.ToArray();
            var results = await Task.Run(() =>
            {
                var loaded = new List<(string Path, OfflineTrackLoadResult? Result, Exception? Error)>();
                foreach (var path in files)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    try { loaded.Add((path, OfflineTrackLoader.Load(path, cancellation.Token), null)); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) { loaded.Add((path, null, error)); }
                }
                return loaded;
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            var total = 0;
            // UI changes stay on the dispatcher and preserve file/stream order.
            foreach (var result in results)
            {
                if (result.Error is { } error) ShowOfflineImportError(result.Path, error);
                else if (result.Result is { } loaded) total += CommitOfflineTrack(loaded);
            }
            if (total > 0) FinishOfflineImport();
            return total;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return 0; }
        catch (Exception error)
        {
            MessageBox.Show(this, $"文件导入失败：\n{error.Message}", "Import",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return 0;
        }
        finally
        {
            _offlineImportCancellation = null;
            if (!_closingInProgress) IsEnabled = wasEnabled;
            Cursor = previousCursor;
        }
    }


    /// <summary>
    /// 按当前已打开线下文件重建通道目录、主历史、文件芯片 UI。
    /// </summary>
    private void ApplyOfflineDataset()
    {
        _visibleRunCache.Clear();
        _historyOfflineMode = true;

        if (_offlineFiles.Count == 0)
        {
            _sampleHistory.Clear();
            _latestSample = null;
            ChannelRegistry.Instance.SetLiveCore();
            RemergeMathsChannels();
            RefreshChannelSelectorsFromRegistry();
            RebuildOfflineFileChips();
            RefreshAllPlots(force: true);
            UpdateNumericDisplay();
            BindPlaybackToCurrentFile();
            return;
        }

        var columns = _offlineFiles.UnionColumns();
        ChannelRegistry.Instance.SetFromVboColumns(columns);
        RemergeMathsChannels();
        RefreshChannelSelectorsFromRegistry();
        if (_pendingPreferredXAxis is string preferredX &&
            ChannelRegistry.Instance.IsAvailable(preferredX))
        {
            XAxisSelector.SelectedValue = preferredX;
        }
        _pendingPreferredXAxis = null;

        _lastLoadedChannelCount = ChannelRegistry.Instance.AvailablePlotChannels.Count;

        // Offline history is the complete selected file. Do not copy it into
        // the bounded live buffer: long recordings would lose their beginning.
        var primary = _offlineFiles.Primary!;
        _sampleHistory.Clear();
        _latestSample = primary.Samples.Count > 0 ? primary.Samples[^1] : null;

        RebuildOfflineFileChips();
        RefreshAllPlots(force: true);
        UpdateNumericDisplay();
        BindPlaybackToCurrentFile();
    }



    private string? ResolvePreferredFileColor(string filePath)
    {
        if (_fileColorMemory.TryGetValue(filePath, out var hex))
            return hex;
        return null;
    }

    private void RebuildOfflineFileChips()
    {
        if (OfflineFilesPanel is null)
            return;

        ActiveFileCaption.Text = (_offlineFiles.Selected ?? _offlineFiles.Primary)?.DisplayName ?? "";
        ActiveFileCaption.Visibility = _isOfflineMode && ActiveFileCaption.Text.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateFilesLabel();
        if (ShouldShowLiveDeviceChips())
        {
            RebuildLiveDeviceChips();
            return;
        }

        OfflineFilesPanel.Children.Clear();

        var selectedId = _offlineFiles.Selected?.Id;

        foreach (var file in _offlineFiles.Files)
        {
            if (file.IsUnsavedCapture && !_isOfflineMode && !_historyOfflineMode) continue;
            var isSelected = file.Id == selectedId;
            var isDirty = (_kmlEditSessions.TryGetValue(file.Id, out var edit) && edit.IsDirty)
                || (_offlineCutSessions.TryGetValue(file.Id, out var cutEdit) && cutEdit.IsDirty);

            var chip = new Border
            {
                Background = isSelected
                    ? ThemeBrushes.Brush("ComboItemSelectedBackground")
                    : ThemeBrushes.Brush("LayoutInactiveBackground"),
                BorderBrush = _offlineFiles.Count == 1 && !_singleFileColorOverrides.Contains(file.FilePath)
                    ? ThemeBrushes.Brush("WorkspaceEdge")
                    : (Brush)new BrushConverter().ConvertFromString(file.ColorHex)!,
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 4, 2),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Tag = file.Id,
                ToolTip = file.IsUnsavedCapture ? Loc.T("Capture.Pending", file.DisplayName) : isSelected
                    ? $"Selected: {file.FilePath}" + (isDirty ? " · modified, not saved" : "")
                    : Loc.T("Curves.FocusFileTip", file.DisplayName)
            };

            chip.MouseLeftButtonUp += OfflineFileChip_Click;

            var row = new StackPanel { Orientation = Orientation.Horizontal };

            if (file.ImportWarning is { } warning)
            {
                chip.ToolTip += "\n\n" + warning;
                var indicator = new TextBlock { Text = "⚠ ", ToolTip = warning };
                System.Windows.Automation.AutomationProperties.SetHelpText(indicator, warning);
                row.Children.Add(indicator);
            }

            var visibility = new Button
            {
                Content = CreateFileVisibilityIcon(file.IsVisible),
                Width = 22,
                Height = 22,
                Padding = new Thickness(2),
                Margin = new Thickness(0, 0, 4, 0),
                Tag = file.Id,
                Style = TryFindResource("ToolButtonStyle") as Style,
                ToolTip = Loc.T(file.IsVisible ? "Curves.HideFileTip" : "Curves.ShowFileTip")
            };
            System.Windows.Automation.AutomationProperties.SetName(visibility,
                $"{visibility.ToolTip}: {file.DisplayName}");
            visibility.Click += OfflineFileVisibilityButton_Click;
            row.Children.Add(visibility);

            var name = new TextBlock
            {
                Text = file.IsUnsavedCapture ? Loc.T("Capture.Pending", file.DisplayName)
                    : file.DisplayName + (isDirty ? " *" : ""),
                Opacity = file.IsVisible ? 1.0 : 0.5,
                Foreground = (Brush)FindResource("TextPrimary"),
                FontSize = 11,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                MaxWidth = 140,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = true,
                Cursor = Cursors.IBeam,
                ToolTip = Loc.T("Curves.RenameFileTip")
            };
            var renameTarget = file;
            name.MouseLeftButtonDown += (_, ev) =>
            {
                if (ev.ClickCount != 2)
                    return;
                ev.Handled = true;
                BeginOfflineFileRename(chip, renameTarget);
            };
            row.Children.Add(name);

            if (file.IsUnsavedCapture)
            {
                var save = new Button
                {
                    Content = Loc.T("Capture.Save"), Tag = file.Id,
                    Style = TryFindResource("ToolButtonStyle") as Style
                };
                save.Click += SaveCaptureButton_Click;
                row.Children.Add(save);
            }

            var colorBtn = new Button
            {
                Content = "●",
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 2, 0),
                Tag = file.Id,
                Foreground = (Brush)new BrushConverter().ConvertFromString(file.ColorHex)!,
                Style = TryFindResource("ToolButtonStyle") as Style,
                ToolTip = Loc.T("Curves.ChangeColorTip")
            };
            colorBtn.Click += OfflineFileColorButton_Click;
            row.Children.Add(colorBtn);

            var close = new Button
            {
                Content = "×",
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                Tag = file.Id,
                Style = TryFindResource("ToolButtonStyle") as Style,
                ToolTip = file.IsUnsavedCapture ? Loc.T("Capture.Discard") : "Close this file"
            };
            close.Click += CloseOfflineFileChip_Click;
            row.Children.Add(close);

            chip.Child = row;
            OfflineFilesPanel.Children.Add(chip);
        }

        _liveDeviceChipSignature = LiveDeviceChipSignature();
    }

    private void UpdateFilesLabel()
    {
        if (FilesLabelText is null)
            return;
        FilesLabelText.Text = Loc.T(ShouldShowLiveDeviceChips() ? "Curves.Devices" : "Curves.Files");
    }

    private bool ShouldShowLiveDeviceChips() =>
        !_isOfflineMode && !_historyOfflineMode
        && (_liveRoster.Count > 0 || _dataSourceSession.Remotes.Count > 0);

    private void SeedLiveDevicesFromRemotes()
    {
        foreach (var remote in _dataSourceSession.Remotes)
        {
            var id = remote.DeviceId ?? remote.Options.ExpectedDeviceId;
            if (string.IsNullOrWhiteSpace(id))
                continue;
            var label = string.IsNullOrWhiteSpace(remote.DeviceLabel) ? id : remote.DeviceLabel!;
            _liveRoster.Ensure(id, label);
        }
    }

    private int LiveDeviceChipSignature()
    {
        var hash = new HashCode();
        hash.Add(_isOfflineMode);
        hash.Add(_historyOfflineMode);
        foreach (var remote in _dataSourceSession.Remotes)
            hash.Add(remote.DeviceId ?? remote.Endpoint);
        foreach (var vehicle in _liveRoster.Snapshot())
        {
            hash.Add(vehicle.Id);
            hash.Add(vehicle.Label);
            hash.Add(vehicle.ColorHex);
            hash.Add(vehicle.IsVisible);
            hash.Add(vehicle.IsFocus);
        }
        return hash.ToHashCode();
    }

    private void RequestLiveDeviceChipsRefresh()
    {
        var signature = LiveDeviceChipSignature();
        if (signature == _liveDeviceChipSignature)
            return;

        void apply() => RebuildOfflineFileChips();
        if (Dispatcher.CheckAccess())
            apply();
        else
            Dispatcher.BeginInvoke(apply);
    }

    private CMTSRemoteDataSource? FindRemoteByVehicleId(string id)
    {
        foreach (var remote in _dataSourceSession.Remotes)
        {
            if (string.Equals(remote.DeviceId, id, StringComparison.Ordinal))
                return remote;
            if (string.Equals(remote.Options.ExpectedDeviceId, id, StringComparison.Ordinal))
                return remote;
            if (string.Equals(remote.Endpoint, id, StringComparison.OrdinalIgnoreCase))
                return remote;
        }

        return null;
    }

    private void RebuildLiveDeviceChips()
    {
        OfflineFilesPanel.Children.Clear();

        var roster = _liveRoster.Snapshot();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<(string Id, string Label, string ColorHex, bool IsFocus, bool IsVisible, bool CanDisconnect)>();

        foreach (var vehicle in roster)
        {
            seen.Add(vehicle.Id);
            items.Add((
                vehicle.Id,
                vehicle.Label,
                vehicle.ColorHex,
                vehicle.IsFocus,
                vehicle.IsVisible,
                FindRemoteByVehicleId(vehicle.Id) is not null));
        }

        foreach (var remote in _dataSourceSession.Remotes)
        {
            var id = remote.DeviceId ?? remote.Options.ExpectedDeviceId ?? remote.Endpoint;
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                continue;
            var label = string.IsNullOrWhiteSpace(remote.DeviceLabel) ? id : remote.DeviceLabel!;
            items.Add((id, label, "#C8A34A", items.Count == 0, true, true));
        }

        foreach (var device in items)
        {
            var chip = new Border
            {
                Background = device.IsFocus
                    ? ThemeBrushes.Brush("ComboItemSelectedBackground")
                    : ThemeBrushes.Brush("LayoutInactiveBackground"),
                BorderBrush = (Brush)new BrushConverter().ConvertFromString(device.ColorHex)!,
                BorderThickness = new Thickness(device.IsFocus ? 2 : 1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 4, 2),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Tag = device.Id,
                ToolTip = device.IsFocus
                    ? Loc.T("Curves.FocusDeviceTip", device.Label)
                    : Loc.T("Curves.FocusDeviceTip", device.Label)
            };
            chip.MouseLeftButtonUp += LiveDeviceChip_Click;
            chip.MouseLeftButtonDown += (s, ev) =>
            {
                if (ev.ClickCount == 2)
                    LiveDeviceChip_DoubleClick(s!, ev);
            };
            chip.ContextMenu = CreateLiveDeviceContextMenu(device.Id, device.CanDisconnect);

            var row = new StackPanel { Orientation = Orientation.Horizontal };

            var visibility = new Button
            {
                Content = CreateFileVisibilityIcon(device.IsVisible),
                Width = 22,
                Height = 22,
                Padding = new Thickness(2),
                Margin = new Thickness(0, 0, 4, 0),
                Tag = device.Id,
                Style = TryFindResource("ToolButtonStyle") as Style,
                ToolTip = Loc.T(device.IsVisible ? "Curves.HideDeviceTip" : "Curves.ShowDeviceTip")
            };
            System.Windows.Automation.AutomationProperties.SetName(visibility,
                $"{visibility.ToolTip}: {device.Label}");
            visibility.Click += LiveDeviceVisibilityButton_Click;
            row.Children.Add(visibility);

            row.Children.Add(new TextBlock
            {
                Text = device.Label,
                Opacity = device.IsVisible ? 1.0 : 0.5,
                Foreground = (Brush)FindResource("TextPrimary"),
                FontSize = 11,
                FontWeight = device.IsFocus ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                MaxWidth = 140,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false,
                ToolTip = Loc.T("Curves.RenameDeviceTip")
            });

            var colorBtn = new Button
            {
                Content = "●",
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 2, 0),
                Tag = device.Id,
                Foreground = (Brush)new BrushConverter().ConvertFromString(device.ColorHex)!,
                Style = TryFindResource("ToolButtonStyle") as Style,
                ToolTip = Loc.T("Curves.ChangeDeviceColorTip")
            };
            colorBtn.Click += LiveDeviceColorButton_Click;
            row.Children.Add(colorBtn);

            if (device.CanDisconnect)
            {
                var close = new Button
                {
                    Content = "×",
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(0),
                    Tag = device.Id,
                    Style = TryFindResource("ToolButtonStyle") as Style,
                    ToolTip = Loc.T("Curves.DisconnectDeviceTip")
                };
                close.Click += LiveDeviceDisconnectButton_Click;
                row.Children.Add(close);
            }

            chip.Child = row;
            OfflineFilesPanel.Children.Add(chip);
        }

        _liveDeviceChipSignature = LiveDeviceChipSignature();
    }

    private ContextMenu CreateLiveDeviceContextMenu(string id, bool canDisconnect)
    {
        var menu = new ContextMenu
        {
            Background = ThemeBrushes.Brush("PanelBackground"),
            BorderBrush = ThemeBrushes.Brush("ToolButtonBorder"),
            BorderThickness = new Thickness(1)
        };
        var rename = new MenuItem
        {
            Header = Loc.T("Curves.RenameDevice"),
            Tag = id,
            Foreground = (Brush)FindResource("TextPrimary")
        };
        rename.Click += LiveDeviceRenameMenu_Click;
        menu.Items.Add(rename);
        if (canDisconnect)
        {
            var disconnect = new MenuItem
            {
                Header = Loc.T("Curves.DisconnectDeviceTip"),
                Tag = id,
                Foreground = (Brush)FindResource("TextPrimary")
            };
            disconnect.Click += LiveDeviceDisconnectButton_Click;
            menu.Items.Add(disconnect);
        }
        return menu;
    }

    private void LiveDeviceChip_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || sender is not Border { Tag: string id })
            return;
        if (!_liveRoster.TrySetFocus(id))
        {
            _liveRoster.Ensure(id);
            _liveRoster.TrySetFocus(id);
        }
        e.Handled = true;
        _latestSample = _liveRoster.GetFocusLatest();
        RebuildOfflineFileChips();
        RefreshAllPlots(force: true);
        UpdateNumericDisplay();
    }

    private void LiveDeviceChip_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border chip || chip.Tag is not string id)
            return;
        e.Handled = true;
        var label = _liveRoster.Snapshot().FirstOrDefault(v => v.Id == id).Label ?? id;
        BeginLiveDeviceRename(chip, id, label);
    }

    private void LiveDeviceRenameMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string id })
            return;
        foreach (var child in OfflineFilesPanel.Children.OfType<Border>())
        {
            if (child.Tag as string != id)
                continue;
            var label = _liveRoster.Snapshot().FirstOrDefault(v => v.Id == id).Label ?? id;
            BeginLiveDeviceRename(child, id, label);
            break;
        }
    }

    private void BeginLiveDeviceRename(Border chip, string id, string current)
    {
        if (chip.Child is not StackPanel row)
            return;

        var index = -1;
        for (var i = 0; i < row.Children.Count; i++)
        {
            if (row.Children[i] is TextBlock)
            {
                index = i;
                break;
            }
        }
        if (index < 0)
            return;

        var committed = false;
        TextBox? box = null;
        void Commit(bool accept)
        {
            if (committed)
                return;
            committed = true;
            if (accept && box is not null)
                _liveRoster.TryRename(id, box.Text);
            RebuildOfflineFileChips();
            if (accept)
            {
                RefreshAllPlots(force: true);
                UpdateNumericDisplay();
            }
        }

        box = new TextBox
        {
            Text = current,
            FontSize = 11,
            MinWidth = 80,
            MaxWidth = 160,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Padding = new Thickness(2, 0, 2, 0),
            Background = ThemeBrushes.Brush("ComboItemSelectedBackground"),
            Foreground = (Brush)FindResource("TextPrimary"),
            CaretBrush = (Brush)FindResource("TextPrimary"),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrushes.Brush("AccentBrush")
        };
        box.KeyDown += (_, ev) =>
        {
            if (ev.Key == Key.Enter)
            {
                Commit(true);
                ev.Handled = true;
            }
            else if (ev.Key == Key.Escape)
            {
                Commit(false);
                ev.Handled = true;
            }
        };
        box.LostKeyboardFocus += (_, _) => Commit(true);
        row.Children.RemoveAt(index);
        row.Children.Insert(index, box);
        box.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
    }

    private void BeginOfflineFileRename(Border chip, OfflineFileEntry file)
    {
        if (chip.Child is not StackPanel row)
            return;

        var index = -1;
        for (var i = 0; i < row.Children.Count; i++)
        {
            if (row.Children[i] is TextBlock)
            {
                index = i;
                break;
            }
        }
        if (index < 0 || row.Children[index] is TextBox)
            return;

        var committed = false;
        TextBox? box = null;
        void Commit(bool accept)
        {
            if (committed)
                return;
            committed = true;
            if (accept && box is not null)
                CommitOfflineFileRename(file, box.Text);
            else
                RebuildOfflineFileChips();
        }

        box = new TextBox
        {
            Text = file.DisplayName,
            FontSize = 11,
            MinWidth = 80,
            MaxWidth = 180,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Padding = new Thickness(2, 0, 2, 0),
            Background = ThemeBrushes.Brush("ComboItemSelectedBackground"),
            Foreground = (Brush)FindResource("TextPrimary"),
            CaretBrush = (Brush)FindResource("TextPrimary"),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrushes.Brush("AccentBrush"),
            ToolTip = Loc.T("Curves.RenameFileTip")
        };
        box.KeyDown += (_, ev) =>
        {
            if (ev.Key == Key.Enter)
            {
                Commit(true);
                ev.Handled = true;
            }
            else if (ev.Key == Key.Escape)
            {
                Commit(false);
                ev.Handled = true;
            }
        };
        box.LostKeyboardFocus += (_, _) => Commit(true);
        row.Children.RemoveAt(index);
        row.Children.Insert(index, box);
        box.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
    }

    private void CommitOfflineFileRename(OfflineFileEntry file, string requested)
    {
        var result = OfflineFileRename.Apply(_offlineFiles, file.Id, requested);
        if (result.Status == OfflineFileRenameStatus.Success &&
            !string.IsNullOrWhiteSpace(result.PreviousFilePath) &&
            !string.IsNullOrWhiteSpace(result.FilePath) &&
            !file.IsUnsavedCapture)
        {
            RetargetFileMemory(result.PreviousFilePath, result.FilePath);
        }

        RebuildOfflineFileChips();
        if (result.Status == OfflineFileRenameStatus.Success)
        {
            RefreshAllPlots(force: true);
            UpdateOfflineFileStatusLabels();
            UpdateNumericDisplay();
            SaveSessionMemory();
            return;
        }

        if (result.Status is OfflineFileRenameStatus.Unchanged)
            return;

        var message = result.Status switch
        {
            OfflineFileRenameStatus.InvalidName => Loc.T("Curves.RenameInvalid"),
            OfflineFileRenameStatus.Conflict => Loc.T("Curves.RenameConflict", result.ErrorDetail ?? requested),
            _ => Loc.T("Curves.RenameFailed", result.ErrorDetail ?? "")
        };
        MessageBox.Show(this, message, Loc.T("Curves.Files"), MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void RetargetFileMemory(string previousPath, string newPath)
    {
        if (string.Equals(previousPath, newPath, StringComparison.OrdinalIgnoreCase))
            return;
        if (_fileVisibilityMemory.Remove(previousPath, out var visible))
            _fileVisibilityMemory[newPath] = visible;
        if (_singleFileColorOverrides.Remove(previousPath))
            _singleFileColorOverrides.Add(newPath);
        if (_fileColorMemory.Remove(previousPath, out var color))
            _fileColorMemory[newPath] = color;
    }

    private void LiveDeviceVisibilityButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || !_liveRoster.ToggleVisibility(id))
            return;
        e.Handled = true;
        RebuildOfflineFileChips();
        RefreshAllPlots(force: true);
        UpdateNumericDisplay();
    }

    private void LiveDeviceColorButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;
        e.Handled = true;

        var menu = new ContextMenu
        {
            Background = ThemeBrushes.Brush("PanelBackground"),
            BorderBrush = ThemeBrushes.Brush("ToolButtonBorder"),
            BorderThickness = new Thickness(1)
        };

        var currentHex = _liveRoster.Snapshot().FirstOrDefault(v => v.Id == id).ColorHex;
        foreach (var hex in FileColorChoices)
        {
            var swatch = new System.Windows.Shapes.Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = (Brush)new BrushConverter().ConvertFromString(hex)!,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            var label = new TextBlock
            {
                Text = hex,
                VerticalAlignment = VerticalAlignment.Center
            };
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(swatch);
            header.Children.Add(label);

            var item = new MenuItem
            {
                Header = header,
                Tag = (id, hex),
                Style = TryFindResource("DarkMenuItemStyle") as Style,
                IsCheckable = true,
                IsChecked = !string.IsNullOrWhiteSpace(currentHex) &&
                            string.Equals(currentHex, hex, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += LiveDeviceColorMenuItem_Click;
            menu.Items.Add(item);
        }

        menu.PlacementTarget = (Button)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void LiveDeviceColorMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: (string id, string hex) })
            return;
        if (!_liveRoster.TrySetColor(id, hex))
            return;
        RebuildOfflineFileChips();
        RefreshAllPlots(force: true);
        UpdateNumericDisplay();
    }

    private async void LiveDeviceDisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id })
            return;
        e.Handled = true;
        await DisconnectLiveDeviceAsync(id);
    }

    private async Task DisconnectLiveDeviceAsync(string id)
    {
        var remote = FindRemoteByVehicleId(id);
        if (remote is not null)
        {
            await _dataSourceSession.DetachAsync(remote);
            HookAllRemoteLiveCurveResets();
            RefreshRemoteRecordButtons();
            UpdateRemoteButtonContent();
        }

        if (_multiDeviceRecording.IsRecording)
        {
            try { await _multiDeviceRecording.StopDeviceAsync(id); }
            catch (Exception error) { ShowLocalFileError(id, error); }
        }

        lock (_liveSegmentGate)
        {
            _liveRoster.Remove(id);
            _liveVehicleEnrich.Remove(id);
            _sampleHistory.RemoveWhere(sample =>
                string.Equals(
                    string.IsNullOrWhiteSpace(sample.VehicleId) ? "default" : sample.VehicleId.Trim(),
                    id,
                    StringComparison.Ordinal));
            _latestSample = _liveRoster.GetFocusLatest();
        }

        RebuildOfflineFileChips();
        RefreshAllPlots(force: true);
        UpdateNumericDisplay();
    }

    private static readonly string[] FileColorChoices =
    {
        "#E05252", "#C8A34A", "#4A9FD8", "#3FBF6F",
        "#C06AD8", "#E08A4A", "#5AC8C8", "#D8D84A",
        "#7EB6FF", "#FF7EB6", "#A0E060", "#FFB347"
    };

    private static FrameworkElement CreateFileVisibilityIcon(bool visible)
    {
        var brush = ThemeBrushes.Brush(visible ? "TextPrimary" : "TextSecondary");
        var canvas = new Canvas { Width = 16, Height = 16, IsHitTestVisible = false };
        canvas.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M1,8 C4,2 12,2 15,8 C12,14 4,14 1,8 Z M10,8 A2,2 0 1 1 6,8 A2,2 0 1 1 10,8"),
            Stroke = brush, StrokeThickness = 1.2
        });
        if (!visible)
            canvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = 2, Y1 = 2, X2 = 14, Y2 = 14, Stroke = brush, StrokeThickness = 1.6
            });
        return canvas;
    }

    private void OfflineFileVisibilityButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid id } || !_offlineFiles.ToggleVisibility(id))
            return;
        e.Handled = true;
        var file = _offlineFiles.Files.First(f => f.Id == id);
        if (!file.IsUnsavedCapture) _fileVisibilityMemory[file.FilePath] = file.IsVisible;
        _visibleRunCache.Clear();
        // Keep the cursor's X coordinate and recompute visible-file readouts.
        foreach (var plot in _plots)
            UpdateSelectionMeasure(plot);
        RebuildOfflineFileChips();
        RefreshAllPlots(force: true);
        ApplyRunAnnotationsToUi();
        UpdateNumericDisplay();
        SaveSessionMemory();
    }

    private void OfflineFileColorButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid id })
            return;
        e.Handled = true;

        var menu = new ContextMenu
        {
            Background = ThemeBrushes.Brush("PanelBackground"),
            BorderBrush = ThemeBrushes.Brush("ToolButtonBorder"),
            BorderThickness = new Thickness(1)
        };

        var file = _offlineFiles.Files.FirstOrDefault(f => f.Id == id);
        if (file is null) return;
        var currentHex = file.ColorHex;
        var reset = new MenuItem
        {
            Header = Loc.Language == Loc.ZhCn ? "单文件按通道配色" : "Use channel colors in single-file view",
            Style = TryFindResource("DarkMenuItemStyle") as Style,
            IsCheckable = true,
            IsChecked = !_singleFileColorOverrides.Contains(file.FilePath)
        };
        reset.Click += (_, _) =>
        {
            _singleFileColorOverrides.Remove(file.FilePath);
            RebuildOfflineFileChips();
            RefreshAllPlots(force: true);
            SaveSessionMemory();
        };
        menu.Items.Add(reset);
        menu.Items.Add(new Separator());
        foreach (var hex in FileColorChoices)
        {
            var swatch = new System.Windows.Shapes.Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = (Brush)new BrushConverter().ConvertFromString(hex)!,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            var label = new TextBlock
            {
                Text = hex,
                VerticalAlignment = VerticalAlignment.Center
            };
            var header = new StackPanel
            {
                Orientation = Orientation.Horizontal
            };
            header.Children.Add(swatch);
            header.Children.Add(label);

            var item = new MenuItem
            {
                Header = header,
                Tag = (id, hex),
                Style = TryFindResource("DarkMenuItemStyle") as Style,
                IsCheckable = true,
                IsChecked = !string.IsNullOrWhiteSpace(currentHex) &&
                            string.Equals(currentHex, hex, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += OfflineFileColorMenuItem_Click;
            menu.Items.Add(item);
        }

        menu.PlacementTarget = (Button)sender;
        menu.IsOpen = true;
    }

    private void OfflineFileColorMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ValueTuple<Guid, string> tagged })
            return;
        var (id, hex) = tagged;
        if (!_offlineFiles.SetColor(id, hex))
            return;

        var file = _offlineFiles.Files.First(f => f.Id == id);
        _singleFileColorOverrides.Add(file.FilePath);
        if (!file.IsUnsavedCapture)
            _fileColorMemory[file.FilePath] = file.ColorHex;

        RebuildOfflineFileChips();
        RefreshAllPlots(force: true);
        SaveSessionMemory();
    }


    private void OfflineFileChip_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: Guid id })
            return;

        // 点关闭按钮时不切换
        if (e.OriginalSource is DependencyObject source &&
            FindParentButton(source) is not null)
            return;

        if (_offlineFiles.Selected?.Id == id)
            return;

        SelectOfflineFileKeepingCursor(id);
        e.Handled = true;
    }

    private void ClearPlotCursors()
    {
        _playbackCursorSample = null;
        _cursorSourcePlot = null;
        foreach (var plot in _plots)
        {
            plot.CursorX = null;
            plot.SelectionX1 = null;
            plot.SelectionX2 = null;
            plot.IsSelectingRange = false;
            if (plot.WpfPlot is not null)
            {
                ApplyPlotOverlays(plot);
                plot.WpfPlot.Refresh();
            }
        }

        TrackMapPanelControl.SetCursorSample(null);
    }


    /// <summary>
    /// Focus an offline VBO (Dashboard / cursor / map). Curves stay multi-file overlay.
    /// Dashboard / Track Map / readouts update to the new file at the same cursor.
    /// </summary>
    private void SelectOfflineFileKeepingCursor(Guid id)
    {
        if (_offlineFiles.Selected?.Id == id)
            return;

        if (_offlineFiles.Selected is { } current && !ConfirmLeaveKmlEdit(current.Id))
            return;

        // Preserve absolute cursor X and selection across the file switch.
        double? cursorX = null;
        double? sel1 = null;
        double? sel2 = null;
        foreach (var plot in _plots)
        {
            if (cursorX is null && plot.CursorX is double cx)
                cursorX = cx;
            if (sel1 is null && plot.SelectionX1 is double s1)
                sel1 = s1;
            if (sel2 is null && plot.SelectionX2 is double s2)
                sel2 = s2;
        }

        _offlineFiles.Select(id);
        ApplyOfflineDataset();

        if (cursorX is double keepX)
        {
            foreach (var plot in _plots)
            {
                plot.SelectionX1 = sel1;
                plot.SelectionX2 = sel2;
            }

            var source = _plots.Count > 0 ? _plots[0] : null;
            SetSharedCursor(keepX, source);
            UpdateNumericDisplay();
        }
        UpdateKmlEditUi();
    }

    private static Button? FindParentButton(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Button button)
                return button;
            node = VisualTreeHelper.GetParent(node);
        }

        return null;
    }


    private void OnVehicleSummaryClicked(string displayName)
    {
        if (_isOfflineMode)
        {
            var file = _offlineFiles.Files.FirstOrDefault(f =>
                string.Equals(f.DisplayName, displayName, StringComparison.OrdinalIgnoreCase));
            if (file is null || _offlineFiles.Selected?.Id == file.Id)
                return;

            SelectOfflineFileKeepingCursor(file.Id);
            return;
        }

        // Online GSpot multi-vehicle: switch focus for plots / dashboard / trail.
        if (!_liveRoster.TrySetFocusByLabel(displayName))
            return;

        _latestSample = _liveRoster.GetFocusLatest();
        _forcePlotRebuild = true;
        UpdateNumericDisplay();
        RefreshAllPlots(force: true);
    }


    private void CloseOfflineFileChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid id })
            return;

        if (!ConfirmDiscardCaptures(_offlineFiles.Files.Count(f => f.Id == id && f.IsUnsavedCapture)) || !ConfirmLeaveKmlEdit(id))
            return;
        _kmlEditSessions.Remove(id);
        _offlineCutSessions.Remove(id);
        _offlineFiles.Remove(id);
        UpdatePendingCaptureCount();
        ApplyOfflineDataset();
        UpdateOfflineFileStatusLabels();
        UpdateKmlEditUi();
        SaveSessionMemory();
    }


    // ============================================================
    // 导航栏页面切换
    // ============================================================

    private void DashboardNavButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        ShowPage(dashboard: true);
    }


    private async void ReplayNavButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        await EnterOfflineModeAsync(stopOnline: true);
        ShowPage(dashboard: false);
    }


    private void ShowPage(bool dashboard)
    {
        DashboardPage.Visibility =
            dashboard
                ? Visibility.Visible
                : Visibility.Collapsed;

        ReplayPage.Visibility =
            dashboard
                ? Visibility.Collapsed
                : Visibility.Visible;

    }


    // ============================================================
    // Replay：打开 VBO 文件
    // ============================================================

    private ContextMenu HeaderMenu(Button anchor) => new()
    {
        PlacementTarget = anchor, Placement = PlacementMode.Bottom, VerticalOffset = 3
    };

    private void LoadOptions_Click(object sender, RoutedEventArgs e)
    {
        var menu = HeaderMenu(LoadOptions);
        string[] formats = ["VBO", "KML / KMZ", "OxTS XCOM / NCOM", "CMTS Simulator · CSV"];
        for (int i = 0; i < formats.Length; i++)
        {
            var item = new MenuItem { Header = formats[i], Tag = i + 2,
                Style = (Style)FindResource("DarkMenuItemStyle") };
            item.Click += OpenVboButton_Click;
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void AllRecordMenu_Click(object sender, RoutedEventArgs e) =>
        OpenRecordingActions(AllRecordMenu, RemoteRecordStartButton, RemoteRecordStopButton);

    private void FocusRecordOptions_Click(object sender, RoutedEventArgs e) =>
        OpenRecordingActions(FocusRecordOptions, RecordButton, StopRecordButton);

    private void OpenRecordingActions(Button anchor, Button primary, Button stop)
    {
        var menu = HeaderMenu(anchor);
        foreach (var button in new[] { primary, stop })
        {
            var item = new MenuItem
            {
                Header = button == stop ? Loc.T("Toolbar.RecordStop") :
                    button == RecordButton && _recordingSession.State != RecordingState.Stopped
                    ? RecordLabelText.Text : Loc.T("Toolbar.RecordStart"),
                Style = (Style)FindResource("DarkMenuItemStyle")
            };
            item.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsEnabled") { Source = button });
            item.Click += (_, _) =>
            {
                if (button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async void OpenVboButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        // 线下打开前自动停掉线上连接
        await EnterOfflineModeAsync(stopOnline: true);

        var preferredDirs = new[]
        {
            @"D:\CMTS",
            Path.Combine(AppContext.BaseDirectory, "Recordings"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        var initialDir = preferredDirs.FirstOrDefault(Directory.Exists)
            ?? AppContext.BaseDirectory;

        var dialog =
            new Microsoft.Win32.OpenFileDialog
            {
                Title = "Open VBO / KML / XCOM / Simulator file(s)",
                Filter =
                    "Track files (*.vbo;*.kml;*.kmz;*.xcom;*.ncom;*.csv)|*.vbo;*.kml;*.kmz;*.xcom;*.ncom;*.csv|" +
                    "VBO files (*.vbo)|*.vbo|" +
                    "KML/KMZ files (*.kml;*.kmz)|*.kml;*.kmz|" +
                    "OxTS XCOM / NCOM (*.xcom;*.ncom)|*.xcom;*.ncom|" +
                    "CMTS Simulator telemetry (*.csv)|*.csv|" +
                    "All files (*.*)|*.*",
                FilterIndex = sender is MenuItem { Tag: int filter } ? filter : 1,
                InitialDirectory = initialDir,
                Multiselect = true
            };

        if (dialog.ShowDialog(this) != true)
            return;

        var total = await LoadOfflineTrackFilesAsync(dialog.FileNames);

        if (total <= 0)
            return;

        ShowPage(dashboard: true);

        if (ReplayFileText is not null)
        {
            ReplayFileText.Text =
                _offlineFiles.Count == 1
                    ? _offlineFiles.Primary!.DisplayName
                    : $"{_offlineFiles.Count} files";
        }

        if (ReplayInfoText is not null)
        {
            ReplayInfoText.Text =
                $"{total} samples · {_lastLoadedChannelCount} channels · {_offlineFiles.Count} file(s)";
        }
    }


    private void CloseAllVboButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardCaptures(_offlineFiles.Files.Count(f => f.IsUnsavedCapture))) return;
        foreach (var id in _offlineFiles.Files.Select(f => f.Id).ToList())
        {
            if (!ConfirmLeaveKmlEdit(id))
                return;
        }
        _kmlEditSessions.Clear();
        _offlineCutSessions.Clear();
        _offlineFiles.Clear();
        UpdatePendingCaptureCount();
        ApplyOfflineDataset();
        UpdateKmlEditUi();
        UpdateOfflineFileStatusLabels();
        SaveSessionMemory();
    }


    private async void OnlineModeButton_Click(object sender, RoutedEventArgs e)
    {
        await EnterOnlineModeAsync();
    }


    private async void OfflineModeButton_Click(object sender, RoutedEventArgs e)
    {
        await EnterOfflineModeAsync(stopOnline: true);
    }


    private async void StopOnlineButton_Click(object sender, RoutedEventArgs e)
    {
        await StopOnlineConnectionAsync();
        UpdateConnectionStatusUi();
    }


    private async Task EnterOnlineModeAsync()
    {
        var wasOffline = _isOfflineMode;
        _isOfflineMode = false;
        ApplyModeUi();

        // Already online with live history: only refresh toolbar.
        if (!wasOffline && !_historyOfflineMode)
        {
            StopPlaybackUi();
            UpdateConnectionStatusUi();
            return;
        }

        // Switch display to live. Keep opened offline VBO files in memory
        // (VBTS-style): Offline tools hide, but switching back restores them.
        lock (_liveSegmentGate)
        {
            _historyOfflineMode = false;
            _sampleHistory.Clear();
            _latestSample = null;
            _liveSessionOriginMs = null;
            _liveDistanceM = 0;
            _livePreviousSample = null;
            _liveRoster.Clear();
            _liveVehicleEnrich.Clear();
        }

        ChannelRegistry.Instance.SetLiveCore();
        RefreshChannelSelectorsFromRegistry();
        RefreshAllPlots(force: true);
        UpdateNumericDisplay();
        StopPlaybackUi();

        SeedLiveDevicesFromRemotes();
        RebuildOfflineFileChips();
        UpdateConnectionStatusUi();
    }


    private async Task EnterOfflineModeAsync(bool stopOnline)
    {
        EndLiveSegment(enterOffline: true);
        ApplyModeUi();

        if (stopOnline)
            await StopOnlineConnectionAsync();

        // Restore preserved offline files into plots/Dashboard/TrackMap.
        // Opening Online must not clear _offlineFiles (VBTS-style).
        ApplyOfflineDataset();
        UpdateOfflineFileStatusLabels();
        UpdateConnectionStatusUi();
    }


    /// <summary>
    /// Refresh Replay page labels from the current offline file set.
    /// </summary>
    private void UpdateOfflineFileStatusLabels()
    {
        if (ReplayFileText is not null)
        {
            ReplayFileText.Text = _offlineFiles.Count == 0
                ? "No file loaded"
                : _offlineFiles.Count == 1
                    ? _offlineFiles.Primary!.DisplayName
                    : $"{_offlineFiles.Count} files";
        }

        if (ReplayInfoText is not null)
        {
            if (_offlineFiles.Count == 0)
            {
                ReplayInfoText.Text = "";
            }
            else
            {
                var total = _offlineFiles.Files.Sum(f => f.Samples.Count);
                ReplayInfoText.Text =
                    $"{total} samples · {_lastLoadedChannelCount} channels · {_offlineFiles.Count} file(s)";
            }
        }
    }


    private async Task StopOnlineConnectionAsync()
    {
        if (RemoteDeviceButton is not null)
            RemoteDeviceButton.Content = "Remote…";
        RefreshRemoteRecordButtons();
        try { await _dataSourceSession.StopAllAsync(); }
        finally
        {
            await FinishRemoteFilesAsync();
            RefreshRemoteRecordButtons();
        }

        if (_simulatorWindow is not null)
        {
            try { _simulatorWindow.Close(); } catch { /* ignore */ }
            _simulatorWindow = null;
        }
    }


    private void TopBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            ApplyTopBarDensity(e.NewSize.Width);
    }

    private void ApplyTopBarDensity(double width)
    {
        // Keep recording, Stop and the timer on one row. The source toolbar in
        // the flexible center column manages its own overflow independently.
        bool shortLabels = width < 1220;
        bool compact = width < 1600;
        bool narrow = width < 1370;
        ToolBar.SetOverflowMode(AppearanceTools, compact ? OverflowMode.Always : OverflowMode.Never);
        ToolBar.SetOverflowMode(ClockTools, narrow ? OverflowMode.Always : OverflowMode.Never);
        ClockDivider.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ClockTools.Margin = compact ? new Thickness(0, 0, 6, 0) : default;
        // Leave room for source overflow when a long connection name and Stop are both visible.
        ConnectionStatusText.MaxWidth = narrow ? 100 : Math.Clamp(width - 1472, 128, 168);
        OnlineModeButton.MinWidth = OfflineModeButton.MinWidth = compact ? 56 : 68;
        BrandDivider.Margin = compact ? new Thickness(6, 0, 4, 0) : new Thickness(12, 0, 10, 0);
        LayoutDivider.Margin = new Thickness(4, 0, compact ? 6 : 12, 0);
        ModeSwitch.Margin = new Thickness(0, 0, compact ? 6 : 14, 0);
        ElapsedLabelText.Visibility = shortLabels ? Visibility.Collapsed : Visibility.Visible;
        AllRecordText.Text = Loc.T(shortLabels ? "Toolbar.AllShort" : "Toolbar.RemoteAll");
    }

    private void ApplyModeUi()
    {
        if (OnlineModeButton is null || OfflineModeButton is null)
            return;

        RefreshRemoteRecordButtons();
        RecordAgainButton.Visibility = _isOfflineMode ? Visibility.Collapsed : Visibility.Visible;
        ClearOfflineButton.Visibility = _isOfflineMode ? Visibility.Visible : Visibility.Collapsed;

        // Mutual exclusive highlight. Online mode shows connected devices in the Files row.
        if (_isOfflineMode)
        {
            OnlineModeButton.Style = (Style)FindResource("NavButtonStyle");
            OfflineModeButton.Style = (Style)FindResource("NavButtonActiveStyle");

            if (OnlineToolsPanel is not null)
                OnlineToolsPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            OnlineModeButton.Style = (Style)FindResource("NavButtonActiveStyle");
            OfflineModeButton.Style = (Style)FindResource("NavButtonStyle");

            if (OnlineToolsPanel is not null)
                OnlineToolsPanel.Visibility = Visibility.Visible;
        }

        RebuildOfflineFileChips();
    }

    // ============================================================
    // Appearance: language + theme
    // ============================================================

    private void LangZh_Click(object sender, RoutedEventArgs e) =>
        AppearanceService.SetLanguage(Loc.ZhCn);

    private void LangEn_Click(object sender, RoutedEventArgs e) =>
        AppearanceService.SetLanguage(Loc.En);

    private void LanguageToggle_Click(object sender, RoutedEventArgs e)
    {
        // Left half of language split-button: zh-CN ↔ en
        var next = string.Equals(Loc.Language, Loc.En, StringComparison.OrdinalIgnoreCase)
            ? Loc.ZhCn
            : Loc.En;
        AppearanceService.SetLanguage(next);
    }

    private void LanguageMore_Click(object sender, RoutedEventArgs e)
    {
        if (LanguageMoreButton?.ContextMenu is null)
            return;

        LanguageMoreButton.ContextMenu.PlacementTarget = LanguageMoreButton;
        LanguageMoreButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        LanguageMoreButton.ContextMenu.IsOpen = true;
    }

    private void RefreshLanguageToggleUi()
    {
        if (LanguageToggleButton is null)
            return;

        var isEn = string.Equals(Loc.Language, Loc.En, StringComparison.OrdinalIgnoreCase);
        LanguageToggleButton.Content = Loc.T(isEn ? "Menu.Lang.ShortEn" : "Menu.Lang.ShortZh");
        LanguageToggleButton.ToolTip = Loc.T("Menu.LangToggleTip");
        LanguageToggleButton.FontWeight = FontWeights.Normal;

        if (LanguageSplitBorder is not null)
        {
            LanguageSplitBorder.Style = (Style)FindResource("ThemeSplitBorderActiveStyle");
            LanguageSplitBorder.Opacity = 1.0;
        }

        if (LanguageMoreButton is not null)
            LanguageMoreButton.ToolTip = Loc.T("Menu.LangMoreTip");
        if (LangMorePlaceholderItem is not null)
        {
            LangMorePlaceholderItem.Header = Loc.T("Menu.Lang.MorePlaceholder");
            LangMorePlaceholderItem.IsEnabled = false;
        }
    }

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        // Left half: Light ↔ Dark only. Named skins (IconGold / Custom) leave to Light.
        var next = ThemeManager.CurrentMode == AppThemeMode.Light
            ? AppThemeMode.Dark
            : AppThemeMode.Light;
        AppearanceService.SetTheme(next);
    }

    private void ThemeMore_Click(object sender, RoutedEventArgs e)
    {
        if (ThemeMoreButton?.ContextMenu is null)
            return;

        ThemeMoreButton.ContextMenu.PlacementTarget = ThemeMoreButton;
        ThemeMoreButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ThemeMoreButton.ContextMenu.IsOpen = true;
    }

    private void Material_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string material }) return;
        AppearanceService.SetWorkspaceMaterial(material);
        RefreshMaterialMenu();
    }

    private void RefreshMaterialMenu()
    {
        bool available = ThemeManager.CurrentMode is AppThemeMode.Dark or AppThemeMode.Glass
            && ThemeManager.AllowsTransparency;
        var current = ThemeManager.NormalizeMaterial(AppearanceService.Preferences.WorkspaceMaterial);
        foreach (var item in new[] { MaterialGoldItem, MaterialStoneItem, MaterialWoodItem, MaterialNoneItem })
        {
            string key = (string)item.Tag;
            item.Header = Loc.T("Menu.Material." + key);
            item.IsChecked = available && current == key;
            item.IsEnabled = available;
            item.ToolTip = available ? null : Loc.T("Menu.Material.Unavailable");
            ToolTipService.SetShowOnDisabled(item, true);
        }
    }

    private void ThemeIconGold_Click(object sender, RoutedEventArgs e)
    {
        AppearanceService.SetTheme(AppThemeMode.IconGold);
    }

    private void ThemeGlass_Click(object sender, RoutedEventArgs e)
    {
        AppearanceService.SetTheme(AppThemeMode.Glass);
    }

    // Custom theme is a placeholder in the other-themes menu (IsEnabled=false).
    private void ThemeCustom_Click(object sender, RoutedEventArgs e)
    {
        // Reserved for a future custom-color picker.
    }

    private void RefreshThemeToggleUi()
    {
        if (ThemeToggleButton is null)
            return;

        var mode = ThemeManager.CurrentMode;
        var isBinary = mode is AppThemeMode.Light or AppThemeMode.Dark;
        var showLight = mode == AppThemeMode.Light;

        // Label: current binary mode; when Custom, still show last Light/Dark target as Dark→toggle to Light.
        ThemeIcon.Text = showLight ? "\uE706" : "\uE708";
        ThemeToggleButton.Content = mode == AppThemeMode.Glass
            ? (Loc.Language == Loc.En ? "Glass" : "玻璃")
            : Loc.T(showLight ? "Menu.Theme.Light" : "Menu.Theme.Dark");
        ThemeToggleButton.ToolTip = Loc.T("Menu.ThemeToggleTip");
        ThemeToggleButton.FontWeight = FontWeights.Normal;

        if (ThemeSplitBorder is not null)
        {
            ThemeSplitBorder.Style = (Style)FindResource(
                isBinary ? "ThemeSplitBorderActiveStyle" : "ThemeSplitBorderStyle");
            ThemeSplitBorder.Opacity = isBinary ? 1.0 : 0.75;
        }

        if (ThemeMoreButton is not null)
            ThemeMoreButton.ToolTip = Loc.T("Menu.ThemeMoreTip");

        if (ThemeIconGoldItem is not null)
            ThemeIconGoldItem.IsChecked = mode == AppThemeMode.IconGold;
        if (ThemeGlassItem is not null)
            ThemeGlassItem.IsChecked = mode == AppThemeMode.Glass;
        RefreshMaterialMenu();
    }

    private void ApplyLocalizedToolbar()
    {
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(Loc.Language);
        Title = Loc.T("App.Title");
        WindowMinimize.ToolTip = Loc.T("Window.Minimize");
        WindowClose.ToolTip = Loc.T("Window.Close");
        UpdateMaximizeButton();

        if (LayoutMenuRoot is not null)
        {
            LayoutMenuRoot.Header = Loc.T("Menu.Layout");
            ColumnsDockItem.Header = Loc.T("Layout.Columns");
            UndoDockItem.Header = Loc.T("Layout.Undo");
            SaveDockItem.Header = Loc.T("Layout.Save");
            LoadDockItem.Header = Loc.T("Layout.Load");
            HeaderAddPlot.Content = Loc.T("Curves.AddPlot").TrimStart('+', ' ');
            HeaderChannels.Content = Loc.T("Layout.Channels") + "  ⌄";
            LayoutMenuRoot.ToolTip = Loc.T("Menu.LayoutTip");
        }
        if (LangZhItem is not null)
            LangZhItem.Header = Loc.T("Menu.Lang.Zh");
        if (LangEnItem is not null)
            LangEnItem.Header = Loc.T("Menu.Lang.En");
        if (ThemeMoreButton is not null)
            ThemeMoreButton.ToolTip = Loc.T("Menu.ThemeMoreTip");
        if (ThemeIconGoldItem is not null)
        {
            ThemeIconGoldItem.Header = Loc.T("Menu.Theme.IconGold");
            ThemeIconGoldItem.ToolTip = Loc.T("Menu.Theme.IconGoldTip");
        }
        if (ThemeGlassItem is not null)
        {
            ThemeGlassItem.Header = Loc.T("Menu.Theme.Glass");
            ThemeGlassItem.ToolTip = Loc.T("Menu.Theme.GlassTip");
        }
        if (ThemeCustomItem is not null)
        {
            ThemeCustomItem.Header = Loc.T("Menu.Theme.Custom");
            ThemeCustomItem.ToolTip = Loc.T("Menu.Theme.CustomTip");
            ThemeCustomItem.IsEnabled = false;
        }

        RefreshLanguageToggleUi();
        RefreshThemeToggleUi();

        SetText(LayoutCellDashboard, Loc.T("Layout.Dashboard"), Loc.T("Layout.ToggleDashboard"));
        SetText(LayoutCellTestResults, Loc.T("Layout.TestResults"), Loc.T("Layout.ToggleTestResults"));
        SetText(LayoutCellMap, Loc.T("Layout.Map"), Loc.T("Layout.ToggleMap"));
        SetText(LayoutCellChart, Loc.T("Layout.Chart"), Loc.T("Layout.ToggleChart"));
        SetText(LayoutCellReset, Loc.T("Layout.Reset"), Loc.T("Layout.ResetTip"));

        ApplyTopBarDensity(TopBar.ActualWidth);
        System.Windows.Automation.AutomationProperties.SetName(AllRecordMenu, Loc.T("Toolbar.RemoteAll"));
        System.Windows.Automation.AutomationProperties.SetName(PreferencesBar, Loc.T("Toolbar.Preferences"));
        AllRecordMenu.ToolTip = Loc.T("Toolbar.RemoteScope");
        RecordButton.ToolTip = FocusRecordOptions.ToolTip = Loc.T("Toolbar.FocusTip");
        LoadOptions.ToolTip = Loc.T("Toolbar.LoadByType");
        System.Windows.Automation.AutomationProperties.SetName(LoadOptions, (string)LoadOptions.ToolTip);
        System.Windows.Automation.AutomationProperties.SetName(FocusRecordOptions, Loc.T("Toolbar.Focus"));
        if (LoadVboButton is not null)
        {
            LoadVboButton.Content = Loc.T("Toolbar.Load");
            LoadVboButton.ToolTip = Loc.T("Toolbar.LoadTip");
        }
        if (OnlineModeButton is not null)
        {
            OnlineModeButton.Content = Loc.T("Toolbar.Online");
            OnlineModeButton.ToolTip = Loc.T("Toolbar.OnlineTip");
        }
        if (OfflineModeButton is not null)
        {
            OfflineModeButton.Content = Loc.T("Toolbar.Offline");
            OfflineModeButton.ToolTip = Loc.T("Toolbar.OfflineTip");
        }
        RecordAgainButton.Content = Loc.T("Capture.Restart");
        RecordAgainButton.ToolTip = Loc.T("Capture.RestartTip");
        UpdatePendingCaptureCount();
        if (ClearOfflineButton is not null)
        {
            ClearOfflineButton.Content = Loc.T("Toolbar.Clear");
            ClearOfflineButton.ToolTip = Loc.T("Toolbar.ClearTip");
        }
        if (UdpSourceButton is not null)
        {
            UdpSourceButton.Content = Loc.T("Toolbar.Udp");
            UdpSourceButton.ToolTip = Loc.T("Toolbar.UdpTip");
        }
        if (GSpotButton is not null)
        {
            GSpotButton.Content = Loc.T("Toolbar.GSpot");
            GSpotButton.ToolTip = Loc.T("Toolbar.GSpotTip");
        }
        if (SimulatorButton is not null)
            SimulatorButton.Content = Loc.T("Toolbar.Simulator");
        if (StopOnlineButton is not null)
        {
            StopOnlineButton.Content = Loc.T("Toolbar.Stop");
            StopOnlineButton.ToolTip = Loc.T("Toolbar.StopTip");
        }
        if (StopRecordButton is not null)
            StopRecordButton.Content = Loc.T("Toolbar.RecordStop");
        if (ElapsedLabelText is not null)
            ElapsedLabelText.Text = Loc.T("Toolbar.Elapsed");

        // Record Start/Pause/Resume follows current recording state machine.
        RefreshRecordLabelFromState();

        if (CurvesTitleText is not null)
            CurvesTitleText.Text = Loc.T("Curves.Title");
        SyncWorkspaceMaximizeChrome();
        if (XAxisLabelText is not null)
            XAxisLabelText.Text = Loc.T("Curves.XAxis");
        if (XAxisAutoScaleCheckBox is not null)
            XAxisAutoScaleCheckBox.Content = Loc.T("Curves.XAutoScale");
        if (FollowMinuteCheckBox is not null)
        {
            FollowMinuteCheckBox.Content = Loc.T("Curves.FollowMinute");
            FollowMinuteCheckBox.ToolTip = Loc.Language == Loc.ZhCn
                ? "在线模式下选择时间轴，退出试次对比后可用。" : "Available on the live time axis outside run comparison.";
        }
        if (AddGateAtCursorButton is not null)
        {
            AddGateAtCursorButton.Content = Loc.T("Curves.AddGate");
            AddGateAtCursorButton.ToolTip = Loc.T("Curves.AddGateTip");
        }
        if (ResetViewButton is not null)
            ResetViewButton.Content = Loc.T("Curves.ResetView");
        if (MarkRegionButton is not null)
        {
            MarkRegionButton.Content = _measureRegionStartX is null
                ? Loc.T("Curves.MarkRegion")
                : Loc.T("Curves.MarkFirst");
            MarkRegionButton.ToolTip = Loc.T("Curves.MarkRegionTip");
        }
        if (AddKmlMarkButton is not null)
        {
            AddKmlMarkButton.Content = Loc.T("Curves.AddMark");
            AddKmlMarkButton.ToolTip = Loc.T("Curves.AddMarkTip");
        }
        if (RemoveKmlMarkButton is not null)
        {
            RemoveKmlMarkButton.Content = Loc.T("Curves.RemoveMark");
            RemoveKmlMarkButton.ToolTip = Loc.T("Curves.RemoveMarkTip");
        }
        if (CutKmlButton is not null)
        {
            CutKmlButton.Content = Loc.T("Curves.Cut");
            CutKmlButton.ToolTip = Loc.T("Curves.CutTip");
        }
        if (PlaybackSpeedLabelText is not null)
            PlaybackSpeedLabelText.Text = Loc.T("Curves.PlaybackSpeed");
        if (PlaybackStopButton is not null)
            PlaybackStopButton.ToolTip = Loc.T("Curves.PlaybackStopTip");
        RefreshPlaybackBar();
        if (CutBeforeCursorItem is not null)
            CutBeforeCursorItem.Header = Loc.T("Curves.CutBefore");
        if (CutAfterCursorItem is not null)
            CutAfterCursorItem.Header = Loc.T("Curves.CutAfter");
        if (KmlModifiedText is not null)
            KmlModifiedText.Text = Loc.T("Curves.Modified");
        if (SaveKmlAsButton is not null)
        {
            SaveKmlAsButton.Content = Loc.T("Curves.SaveAs");
            SaveKmlAsButton.ToolTip = Loc.T("Curves.SaveAsTip");
        }
        RebuildOfflineFileChips();

        if (ReplayTitleText is not null)
            ReplayTitleText.Text = Loc.T("Replay.Title");
        if (ReplayHintText is not null)
            ReplayHintText.Text = Loc.T("Replay.Hint");
        if (ReplayPageOpenVboButton is not null)
            ReplayPageOpenVboButton.Content = Loc.T("Replay.OpenVbo");
        if (ReplayFileText is not null &&
            (string.IsNullOrWhiteSpace(ReplayFileText.Text) ||
             ReplayFileText.Text is "No file loaded" or "未加载文件"))
            ReplayFileText.Text = Loc.T("Replay.NoFile");

        RefreshPlotChromeLocalization();
        if (IsLoaded) RefreshAllPlots(force: true);
        UpdateConnectionStatusUi();
    }

    private void RefreshRecordLabelFromState()
    {
        if (RecordLabelText is null)
            return;
        RecordLabelText.Text = _recordingSession.State switch
        {
            RecordingState.Recording => Loc.T("Toolbar.RecordPause"),
            RecordingState.Paused => Loc.T("Toolbar.RecordResume"),
            _ => Loc.T("Toolbar.Focus")
        };
    }

    private void RefreshPlotChromeLocalization()
    {
        foreach (var plot in _plots)
        {
            if (plot.NameLabel is not null)
                plot.NameLabel.Text = Loc.T("Curves.PlotName");
            if (plot.AutoScaleYCheckBox is not null)
                plot.AutoScaleYCheckBox.Content = Loc.T("Curves.AutoY");
            if (plot.AddChannelButton is not null)
                UpdateRailLabels(plot);
            if (plot.AddPlotButton is not null)
                plot.AddPlotButton.Content = Loc.T("Curves.AddPlot");
            if (plot.RemovePlotButton is not null)
                plot.RemovePlotButton.Content = Loc.T("Curves.RemovePlot");
            if (plot.WpfPlot?.Plot.Axes.Bottom.TickGenerator is ElapsedTimeTickGenerator)
                plot.WpfPlot.Refresh();
        }
    }

    private static void SetText(Border? cell, string label, string tip)
    {
        if (cell is null)
            return;
        cell.ToolTip = tip;
        if (cell.Child is TextBlock tb)
            tb.Text = label;
    }

    // ============================================================

    private LayoutVisibilityFlags CurrentLayoutVisibility() =>
        new(_layoutShowDashboard, _layoutShowTestResults, _layoutShowMap, _layoutShowChart);

    private void ApplyVisibilityFlags(LayoutVisibilityFlags flags)
    {
        _layoutShowDashboard = flags.Dashboard;
        _layoutShowTestResults = flags.TestResults;
        _layoutShowMap = flags.Map;
        _layoutShowChart = flags.Chart;
    }

    private void ToggleWorkspaceMaximize(WorkspacePanelKind panel)
    {
        var next = _workspaceMaximize.Toggle(panel, CurrentLayoutVisibility());
        ApplyVisibilityFlags(next);
        ApplyLayoutVisibility();
        SyncLayoutMapVisuals();
    }

    private void CurvesMaximizeButton_Click(object sender, RoutedEventArgs e)
        => ToggleWorkspaceMaximize(WorkspacePanelKind.Chart);

    private void SyncWorkspaceMaximizeChrome()
    {
        var max = _workspaceMaximize.MaximizedPanel;
        DashboardPanelControl?.SetWorkspaceMaximized(max == WorkspacePanelKind.Dashboard);
        TestResultsPanelControl?.SetWorkspaceMaximized(max == WorkspacePanelKind.TestResults);
        TrackMapPanelControl?.SetWorkspaceMaximized(max == WorkspacePanelKind.Map);

        if (CurvesMaximizeButton is not null)
        {
            var chartMax = max == WorkspacePanelKind.Chart;
            CurvesMaximizeButton.Content = chartMax ? WorkspaceMaximizeIcons.CreateRestoreIcon() : WorkspaceMaximizeIcons.CreateExpandIcon();
            CurvesMaximizeButton.ToolTip = Loc.T(chartMax ? "Layout.RestoreTip" : "Layout.MaximizeTip");
        }
    }
    // Layout: VBTS-style panel map (Dashboard / Chart / Test Results / Map)
    // ============================================================

    private void LayoutRegion_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag)
            return;

        e.Handled = true;

        if (_workspaceMaximize.IsMaximized)
            ApplyVisibilityFlags(_workspaceMaximize.Exit());

        switch (tag)
        {
            case "Dashboard":
                _layoutShowDashboard = !_layoutShowDashboard;
                break;
            case "TestResults":
                _layoutShowTestResults = !_layoutShowTestResults;
                break;
            case "Map":
                _layoutShowMap = !_layoutShowMap;
                break;
            case "Chart":
                _layoutShowChart = !_layoutShowChart;
                break;
            default:
                return;
        }

        ApplyLayoutVisibility();
        SyncLayoutMapVisuals();
    }


    private void LayoutReset_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;

        _workspaceMaximize.Clear();
        _layoutShowDashboard = true;
        _layoutShowTestResults = true;
        _layoutShowMap = true;
        _layoutShowChart = true;

        DashboardPage.SetLayout(DockLayout.Default);
        ApplyLayoutVisibility();
        SyncLayoutMapVisuals();
    }

    private void ChangeDockLayout(object sender, RoutedEventArgs e)
    {
        if (sender == SaveDockItem)
        {
            try { DashboardPage.Save(); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            { MessageBox.Show(this, Loc.T("Layout.WriteError"), Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
            return;
        }
        try
        {
            if (sender == ColumnsDockItem) DashboardPage.SetLayout(DockLayout.Columns);
            else if (sender == UndoDockItem) DashboardPage.Undo();
            else if (sender == LoadDockItem) DashboardPage.Restore();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or
            System.IO.InvalidDataException or System.Text.Json.JsonException)
        {
            MessageBox.Show(this, Loc.T("Layout.ReadError"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_workspaceMaximize.IsMaximized) ApplyVisibilityFlags(_workspaceMaximize.Exit());
        if (sender != UndoDockItem) ApplyVisibilityFlags(new(true, true, true, true));
        ApplyLayoutVisibility();
        SyncLayoutMapVisuals();
    }

    private void ApplyLayoutVisibility()
    {
        DashboardPanelControl.Visibility = _layoutShowDashboard ? Visibility.Visible : Visibility.Collapsed;
        TestResultsPanelControl.Visibility = _layoutShowTestResults ? Visibility.Visible : Visibility.Collapsed;
        TrackMapPanelControl.Visibility = _layoutShowMap ? Visibility.Visible : Visibility.Collapsed;
        CurvesPanelBorder.Visibility = _layoutShowChart ? Visibility.Visible : Visibility.Collapsed;
        DashboardPage.InvalidateMeasure();
        SyncWorkspaceMaximizeChrome();
    }

    private void SyncLayoutMapVisuals()
    {
        SetLayoutRegionVisual(LayoutCellDashboard, _layoutShowDashboard);
        SetLayoutRegionVisual(LayoutCellTestResults, _layoutShowTestResults);
        SetLayoutRegionVisual(LayoutCellMap, _layoutShowMap);
        SetLayoutRegionVisual(LayoutCellChart, _layoutShowChart);
        SyncWorkspaceMaximizeChrome();
    }


    private static void SetLayoutRegionVisual(Border? cell, bool active)
    {
        if (cell is null)
            return;

        if (active)
        {
            cell.Background = LayoutRegionActiveBg;
            cell.BorderBrush = LayoutRegionActiveBorder;
            cell.BorderThickness = new Thickness(1.5);
            cell.Opacity = 1.0;
        }
        else
        {
            cell.Background = LayoutRegionInactiveBg;
            cell.BorderBrush = LayoutRegionInactiveBorder;
            cell.BorderThickness = new Thickness(1);
            cell.Opacity = 0.72;
        }

        if (cell.Child is TextBlock label)
        {
            label.Foreground = active
                ? LayoutRegionActiveFg
                : LayoutRegionInactiveFg;
            label.FontWeight = active
                ? FontWeights.SemiBold
                : FontWeights.Normal;
        }
    }


    // Keep channel selection synchronized with live and offline sources.
    private void SanitizePlotChannelSelections()
    {
        // Online switches ChannelRegistry to live-core (narrower set), but opened VBOs stay in _offlineFiles.
        // Do not clobber VBO-only plot channel picks to Speed; Offline restore must keep them.
        if (_offlineFiles.Count > 0 && !_isOfflineMode)
            return;

        var fallback = ChannelRegistry.Instance.DefaultPlotChannelId;
        var remoteLive = _dataSourceSession.Remotes.Count > 0;

        foreach (var plot in _plots)
        {
            foreach (var channel in plot.Channels)
            {
                if (string.Equals(channel.ChannelId, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
                {
                    channel.ChannelId = fallback;
                    continue;
                }

                if (ChannelRegistry.Instance.IsAvailable(channel.ChannelId))
                    continue;

                // Remote reconnect: SetLiveCore then progressive MergeRemoteKeys.
                // Keep remembered vehicle.* (etc.) picks while keys are temporarily not Available;
                // CreateChannelControl already injects orphan entries for display.
                // Still drop phone.* / sats (filtered from Remote Available).
                if (remoteLive &&
                    ChannelRegistry.IsRemoteCurvesAvailableKey(channel.ChannelId))
                    continue;

                channel.ChannelId = fallback;
            }
        }
    }


    /// <summary>
    /// 按 ChannelRegistry.Available 重建 X 轴与各 Plot 的 Channel 下拉。
    /// </summary>
    private void RefreshChannelSelectorsFromRegistry()
    {
        SanitizePlotChannelSelections();
        InitializeAxisSelector();
        RefreshPlotContainer();
    }


    private void InitializeAxisSelector()
    {
        var available = ChannelRegistry.Instance.Available.ToList();

        XAxisSelector.ItemTemplate = (DataTemplate)FindResource("WorkspaceChannel");
        XAxisSelector.SelectedValuePath = nameof(ChannelInfo.Id);
        XAxisSelector.ItemsSource = available;

        var selectedId = ChannelIds.AxisTime;
        if (XAxisSelector.SelectedValue is string current &&
            available.Any(c => string.Equals(c.Id, current, StringComparison.OrdinalIgnoreCase)))
        {
            selectedId = current;
        }

        XAxisSelector.SelectedValue = selectedId;
    }


    private void AxisSelector_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (!IsInitialized)
            return;

        // X unit changed (Time OADate ↔ Distance m, …): drop locked limits from the prior unit.
        foreach (var plot in _plots)
            plot.LockedLimits = null;

        RefreshAllPlots(force: true);
        ScheduleSessionMemorySave();
    }


    private bool CanFollowLastMinute =>
        !_isOfflineMode && !_historyOfflineMode && !IsCompareModeActive &&
        (XAxisSelector.SelectedValue is null || Equals(XAxisSelector.SelectedValue, ChannelIds.AxisTime));

    private void UpdateFollowMinuteAvailability()
    {
        FollowMinuteCheckBox.IsEnabled = CanFollowLastMinute;
        if (!FollowMinuteCheckBox.IsEnabled && FollowMinuteCheckBox.IsChecked == true)
            XAxisAutoScaleCheckBox.IsChecked = true;
    }

    private void CurveXMode_Changed(
        object sender,
        RoutedEventArgs e)
    {
        if (!IsInitialized || _suppressAutoScaleCheckboxRefresh)
            return;

        if (sender is CheckBox { IsChecked: true } selected)
        {
            var other = selected == FollowMinuteCheckBox ? XAxisAutoScaleCheckBox : FollowMinuteCheckBox;
            _suppressAutoScaleCheckboxRefresh = true;
            try { other.IsChecked = false; }
            finally { _suppressAutoScaleCheckboxRefresh = false; }
        }
        else
        {
            // Leaving either automatic mode freezes the currently displayed window.
            CaptureLockedLimitsFromPlots();
        }

        RefreshAllPlots(force: true);
        ScheduleSessionMemorySave();
    }


    // ============================================================
    // Plot 初始化
    // ============================================================

    private void InitializePlotSystem()
    {
        if (PlotScrollViewer is not null)
            PlotScrollViewer.SizeChanged += PlotScrollViewer_SizeChanged;

        AddPlot();
    }

    private void PlotScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PlotScrollViewer is null)
            return;

        if (PlotScrollViewer.ViewportHeight > 50)
            _curvesViewportHeight = PlotScrollViewer.ViewportHeight;

        if (_restoringSession)
            return;

        if (_plots.Count == 1 && _singlePlotFillsViewport)
            ApplySinglePlotFillHeight(rebuild: false);
    }

    private double GetViewportFillHeight()
    {
        var h = PlotScrollViewer?.ViewportHeight ?? 0;
        if (h < 50)
            h = _curvesViewportHeight;
        if (h < 50)
            h = 280;
        return Math.Max(PlotMinHeightPx, h);
    }

    private void ApplySinglePlotFillHeight(bool rebuild)
    {
        if (_plots.Count != 1)
            return;

        var target = GetViewportFillHeight();
        if (Math.Abs(_plots[0].HeightPx - target) < 1.5)
            return;

        _plots[0].HeightPx = target;
        if (rebuild)
            RefreshPlotContainer();
        else
            ApplyPlotHeightsToRows();
    }

    private void ApplyPlotHeightsToRows()
    {
        if (PlotContainer.RowDefinitions.Count == 0 || _plots.Count == 0)
            return;

        for (var i = 0; i < _plots.Count; i++)
        {
            var row = i * 2;
            if (row >= PlotContainer.RowDefinitions.Count)
                break;
            SetPlotRowSize(PlotContainer.RowDefinitions[row], i);
        }
    }


    // ============================================================
    // 添加 Plot
    // ============================================================


    private void MarkRegionButton_Click(object sender, RoutedEventArgs e)
    {
        var cursorX = _plots.Select(p => p.CursorX).FirstOrDefault(x => x is not null);
        if (cursorX is not double x)
        {
            MessageBox.Show(this,
                Loc.Language == Loc.ZhCn ? "请先在曲线上点击，放置黄色光标。" : "Click a curve first to place the yellow cursor.",
                Loc.T("Curves.MarkRegion"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_measureRegionStartX is null)
        {
            _measureRegionStartX = x;
            foreach (var plot in _plots)
            {
                plot.SelectionX1 = x;
                plot.SelectionX2 = null;
                ApplyPlotOverlays(plot);
                plot.WpfPlot?.Refresh();
            }
        }
        else
        {
            var start = _measureRegionStartX.Value;
            _measureRegionStartX = null;
            foreach (var plot in _plots)
            {
                plot.SelectionX1 = start;
                plot.SelectionX2 = x;
                ApplyPlotOverlays(plot);
                plot.WpfPlot?.Refresh();
            }
            foreach (var plot in _plots)
                UpdateSelectionMeasure(plot);
            foreach (var plot in _plots)
            {
                ApplyPlotOverlays(plot);
                plot.WpfPlot?.Refresh();
            }
        }

        ApplyLocalizedToolbar();
    }

    private void AddKmlMarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetSelectedCutTarget(out var entry, out var kml, out var offline))
        {
            ShowCutSelectionRequired();
            return;
        }

        var cursorX = _plots.Select(p => p.CursorX).FirstOrDefault(x => x is not null);
        if (cursorX is not double x)
        {
            MessageBox.Show(this,
                Loc.Language == Loc.ZhCn ? "请先在曲线上点击，放置黄色光标。" : "Click a curve first to place the yellow cursor.",
                Loc.T("Curves.AddMark"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var index = FindNearestSampleIndex(entry.Samples, x);
        if (kml is not null) kml.AddMark(index);
        else offline!.AddMark(index);
        RefreshAllPlots(force: true);
        UpdateKmlEditUi();
    }

    private void RemoveKmlMarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetSelectedCutTarget(out _, out var kml, out var offline))
        {
            ShowCutSelectionRequired();
            return;
        }
        var removed = kml?.RemoveSelectedMark() ?? offline!.RemoveSelectedMark();
        if (!removed)
        {
            MessageBox.Show(this,
                Loc.Language == Loc.ZhCn ? "请先选择一个独立标记。" : "Select an independent mark first.",
                Loc.T("Curves.RemoveMark"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        RefreshAllPlots(force: true);
        UpdateKmlEditUi();
    }

    private void CutKmlButton_Click(object sender, RoutedEventArgs e)
    {
        if (CutKmlButton.ContextMenu is null)
            return;
        CutKmlButton.ContextMenu.PlacementTarget = CutKmlButton;
        CutKmlButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        CutKmlButton.ContextMenu.IsOpen = true;
    }

    private void CutKmlMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string modeText } ||
            !Enum.TryParse<KmlCutMode>(modeText, out var mode))
            return;

        CutSelectedTrack(mode);
    }

    private void CutSelectedTrack(KmlCutMode mode)
    {
        if (!TryGetSelectedCutTarget(out var selected, out var kml, out var offline))
        {
            ShowCutSelectionRequired();
            return;
        }

        var hasMark = kml?.SelectedMarkId is not null || offline?.SelectedMarkId is not null;
        if (!hasMark)
        {
            MessageBox.Show(this,
                Loc.Language == Loc.ZhCn ? "请先添加或选择一个独立标记。" : "Add or select an independent mark first.",
                Loc.T("Curves.Cut"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            if (kml is not null)
            {
                kml.Cut(mode);
                ApplyKmlWorkingTrack(selected, kml);
            }
            else
            {
                offline!.Cut(mode);
                ApplyOfflineWorkingTrack(selected, offline);
            }
            SetSharedCursor(null, null);
            UpdateKmlEditUi();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                (Loc.Language == Loc.ZhCn ? "无法裁剪：\n" : "Could not cut:\n") + ex.Message,
                Loc.T("Curves.Cut"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveKmlAsButton_Click(object sender, RoutedEventArgs e) => SaveSelectedTrackAs();

    private bool SaveSelectedTrackAs()
    {
        if (!TryGetSelectedCutTarget(out var selected, out _, out _))
        {
            ShowCutSelectionRequired();
            return false;
        }
        return SaveTrackAs(selected.Id);
    }

    private bool SaveTrackAs(Guid entryId)
    {
        var entry = _offlineFiles.Files.FirstOrDefault(f => f.Id == entryId);
        if (entry is null)
            return false;

        if (_kmlEditSessions.TryGetValue(entryId, out var kml))
            return SaveKmlAs(entry, kml);
        if (_offlineCutSessions.TryGetValue(entryId, out var offline))
            return SaveOfflineCutAs(entry, offline);
        return false;
    }

    private bool SaveKmlAs(OfflineFileEntry entry, KmlEditSession session)
    {
        var directory = Path.GetDirectoryName(entry.FilePath) ?? AppContext.BaseDirectory;
        var stem = Path.GetFileNameWithoutExtension(entry.FilePath);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.Language == Loc.ZhCn ? "另存编辑后的 KML" : "Save edited KML as",
            Filter = "KML files (*.kml)|*.kml",
            DefaultExt = ".kml",
            AddExtension = true,
            InitialDirectory = directory,
            FileName = stem + "-edited.kml"
        };
        if (dialog.ShowDialog(this) != true)
            return false;
        if (string.Equals(Path.GetFullPath(dialog.FileName), Path.GetFullPath(entry.FilePath), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this,
                Loc.Language == Loc.ZhCn ? "为保护原始文件，请选择新的文件名或保存位置。" : "Choose a new name or location to preserve the source file.",
                Loc.T("Curves.SaveAs"), MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        try
        {
            KmlTrackCutter.ExportFile(session.WorkingTrack, dialog.FileName);
            session.MarkSaved();
            _offlineFiles.UpdateIdentity(entry.Id, dialog.FileName, session.WorkingTrack.Name);
            RebuildOfflineFileChips();
            UpdateKmlEditUi();
            SaveSessionMemory();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                (Loc.Language == Loc.ZhCn ? "无法保存 KML：\n" : "Could not save KML:\n") + ex.Message,
                Loc.T("Curves.SaveAs"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private bool SaveOfflineCutAs(OfflineFileEntry entry, OfflineCutSession session)
    {
        var sourcePath = session.PhysicalSourcePath;
        var directory = Path.GetDirectoryName(sourcePath) ?? AppContext.BaseDirectory;
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var ext = session.Format switch
        {
            OfflineCutFormat.Vbo => ".vbo",
            OfflineCutFormat.Ncom => ".ncom",
            OfflineCutFormat.Xcom => ".xcom",
            _ => Path.GetExtension(sourcePath)
        };
        var filter = session.Format switch
        {
            OfflineCutFormat.Vbo => "VBO files (*.vbo)|*.vbo",
            OfflineCutFormat.Ncom => "NCOM files (*.ncom)|*.ncom",
            OfflineCutFormat.Xcom => "XCOM files (*.xcom)|*.xcom",
            _ => "All files (*.*)|*.*"
        };
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.Language == Loc.ZhCn ? "另存裁剪后的文件" : "Save cut file as",
            Filter = filter,
            DefaultExt = ext,
            AddExtension = true,
            InitialDirectory = directory,
            FileName = stem + "-edited" + ext
        };
        if (dialog.ShowDialog(this) != true)
            return false;
        if (string.Equals(Path.GetFullPath(dialog.FileName), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this,
                Loc.Language == Loc.ZhCn ? "为保护原始文件，请选择新的文件名或保存位置。" : "Choose a new name or location to preserve the source file.",
                Loc.T("Curves.SaveAs"), MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        try
        {
            switch (session.Format)
            {
                case OfflineCutFormat.Vbo:
                    VboTrackCutter.Export(session, dialog.FileName);
                    break;
                case OfflineCutFormat.Ncom:
                    NcomTrackCutter.Export(session, dialog.FileName);
                    break;
                case OfflineCutFormat.Xcom:
                    XcomTrackCutter.Export(session, dialog.FileName);
                    break;
                default:
                    throw new InvalidOperationException("Unsupported cut format.");
            }

            session.MarkSaved();
            var newIdentity = session.Format == OfflineCutFormat.Xcom
                ? $"{dialog.FileName}#{session.XcomSerial}-{session.XcomStreamKind}"
                : dialog.FileName;
            _offlineFiles.UpdateIdentity(entry.Id, newIdentity, entry.DisplayName);
            // Reload cut session from the newly saved file so further edits keep working.
            try
            {
                OfflineCutSession refreshed = session.Format switch
                {
                    OfflineCutFormat.Vbo => VboTrackCutter.Load(dialog.FileName).Session,
                    OfflineCutFormat.Ncom => NcomTrackCutter.Load(dialog.FileName),
                    OfflineCutFormat.Xcom => XcomTrackCutter.Load(dialog.FileName, session.XcomSerial, session.XcomStreamKind),
                    _ => session
                };
                _offlineCutSessions[entry.Id] = refreshed;
            }
            catch
            {
                // Keep the in-memory session if reload fails.
            }
            RebuildOfflineFileChips();
            UpdateKmlEditUi();
            SaveSessionMemory();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                (Loc.Language == Loc.ZhCn ? "无法保存裁剪文件：\n" : "Could not save the cut file:\n") + ex.Message,
                Loc.T("Curves.SaveAs"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private bool ConfirmLeaveKmlEdit(Guid entryId)
    {
        var dirtyKml = _kmlEditSessions.TryGetValue(entryId, out var kml) && kml.IsDirty;
        var dirtyOffline = _offlineCutSessions.TryGetValue(entryId, out var offline) && offline.IsDirty;
        if (!dirtyKml && !dirtyOffline)
            return true;

        var entry = _offlineFiles.Files.FirstOrDefault(f => f.Id == entryId);
        if (entry is null)
            return true;

        var message = Loc.Language == Loc.ZhCn
            ? $"“{entry.DisplayName}”已修改但尚未保存。\n\n是：另存为\n否：放弃修改\n取消：继续编辑"
            : $"“{entry.DisplayName}” has unsaved changes.\n\nYes: Save As\nNo: Discard\nCancel: Continue editing";
        var result = MessageBox.Show(this, message, Loc.T("Curves.Modified"),
            MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        if (result == MessageBoxResult.Cancel)
            return false;
        if (result == MessageBoxResult.Yes)
            return SaveTrackAs(entryId);

        try
        {
            if (dirtyKml)
            {
                var original = KmlTrackImporter.ImportFile(entry.FilePath);
                kml!.Reset(original);
                ApplyKmlWorkingTrack(entry, kml);
                return true;
            }

            var reloaded = OfflineTrackLoader.Load(
                offline!.Format == OfflineCutFormat.Xcom
                    ? offline.PhysicalSourcePath
                    : entry.FilePath.Contains('#') ? offline.PhysicalSourcePath : entry.FilePath);
            var track = offline.Format == OfflineCutFormat.Xcom
                ? reloaded.Tracks.FirstOrDefault(t => t.CutSession?.XcomSerial == offline.XcomSerial)
                : reloaded.Tracks.FirstOrDefault();
            if (track?.CutSession is null)
                throw new InvalidOperationException("Could not reload the original cut session.");
            _offlineCutSessions[entryId] = track.CutSession;
            ApplyOfflineWorkingTrack(entry, track.CutSession);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                (Loc.Language == Loc.ZhCn ? "无法恢复原始文件：\n" : "Could not restore the original file:\n") + ex.Message,
                Loc.T("Curves.Modified"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private bool TryGetSelectedKmlEdit(out OfflineFileEntry entry, out KmlEditSession session)
    {
        entry = _offlineFiles.Selected!;
        if (entry is not null && _kmlEditSessions.TryGetValue(entry.Id, out session!))
            return true;
        entry = null!;
        session = null!;
        return false;
    }

    private bool TryGetSelectedCutTarget(
        out OfflineFileEntry entry,
        out KmlEditSession? kml,
        out OfflineCutSession? offline)
    {
        entry = _offlineFiles.Selected!;
        kml = null;
        offline = null;
        if (entry is null)
            return false;
        if (_kmlEditSessions.TryGetValue(entry.Id, out var k))
        {
            kml = k;
            return true;
        }
        if (_offlineCutSessions.TryGetValue(entry.Id, out var o))
        {
            offline = o;
            return true;
        }
        entry = null!;
        return false;
    }

    private int FindNearestSampleIndex(IReadOnlyList<VehicleSample> samples, double x)
    {
        var xChannel = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        var bestIndex = 0;
        var bestDistance = double.PositiveInfinity;
        for (var i = 0; i < samples.Count; i++)
        {
            var distance = Math.Abs(GetAxisValue(samples[i], xChannel) - x);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    private void ApplyKmlWorkingTrack(OfflineFileEntry entry, KmlEditSession session)
    {
        var raw = KmlTrackImporter.ToVehicleSamples(session.WorkingTrack);
        var samples = SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(raw));
        var columns = samples.Count > 0 ? samples[0].Channels.Keys.ToList() : new List<string>();
        _offlineFiles.UpdateData(entry.Id, samples, columns);
        ApplyOfflineDataset();
        RefreshMeasuredOverlaysAfterCut();
        SaveSessionMemory();
    }

    private void ApplyOfflineWorkingTrack(OfflineFileEntry entry, OfflineCutSession session)
    {
        _offlineFiles.UpdateData(entry.Id, session.WorkingSamples.ToList(), session.Columns.ToList());
        ApplyOfflineDataset();
        RefreshMeasuredOverlaysAfterCut();
        SaveSessionMemory();
    }

    private void RefreshMeasuredOverlaysAfterCut()
    {
        var measuredPlots = _plots.Where(p => p.SelectionX1 is not null && p.SelectionX2 is not null).ToList();
        if (measuredPlots.Count > 0)
        {
            foreach (var measuredPlot in measuredPlots)
                UpdateSelectionMeasure(measuredPlot);
            foreach (var plot in _plots)
            {
                ApplyPlotOverlays(plot);
                plot.WpfPlot?.Refresh();
            }
        }
    }

    private void ShowCutSelectionRequired() => MessageBox.Show(this,
        Loc.Language == Loc.ZhCn
            ? "请先在文件列表中选中一个可裁剪轨迹（KML/KMZ、VBO、NCOM 或 XCOM）。"
            : "Select a cuttable track (KML/KMZ, VBO, NCOM, or XCOM) in the file list first.",
        Loc.T("Curves.Cut"), MessageBoxButton.OK, MessageBoxImage.Information);

    private void ShowKmlSelectionRequired() => ShowCutSelectionRequired();

    private void UpdateKmlEditUi()
    {
        var hasSession = TryGetSelectedCutTarget(out _, out var kml, out var offline);
        var dirty = (kml?.IsDirty ?? false) || (offline?.IsDirty ?? false);
        var hasMark = kml?.SelectedMarkId is not null || offline?.SelectedMarkId is not null;
        if (KmlModifiedText is not null)
            KmlModifiedText.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        if (SaveKmlAsButton is not null)
            SaveKmlAsButton.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        if (AddKmlMarkButton is not null)
            AddKmlMarkButton.IsEnabled = hasSession;
        if (RemoveKmlMarkButton is not null)
            RemoveKmlMarkButton.IsEnabled = hasSession && hasMark;
        if (CutKmlButton is not null)
            CutKmlButton.IsEnabled = hasSession && hasMark;
        RebuildOfflineFileChips();
    }


    private void PlotCommandHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width < 570 && PlotCommandHost.Children.Contains(PlotActions))
        {
            PlotCommandHost.Children.Remove(PlotActions);
            PlotTools.Items.Insert(1, PlotActions);
        }
        else if (e.NewSize.Width >= 570 && PlotTools.Items.Contains(PlotActions))
        {
            PlotTools.Items.Remove(PlotActions);
            PlotCommandHost.Children.Insert(0, PlotActions);
        }
    }

    private void HeaderAddPlot_Click(object sender, RoutedEventArgs e) => AddPlot();

    private void HeaderChannels_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = HeaderChannels, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        for (int i = 0; i < _plots.Count; i++)
        {
            var plot = _plots[i];
            var item = new MenuItem { Header = $"{i + 1}  {plot.Name}  ·  {Loc.T("Curves.AddChannel")}", Style = (Style)FindResource("DarkMenuItemStyle") };
            item.Click += (_, _) => AddChannel(plot);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.IsOpen = true;
    }

    private void AddPlot()
    {
        var isFirst = _plots.Count == 0;
        var height = isFirst
            ? GetViewportFillHeight()
            : Math.Max(PlotMinHeightPx, Math.Min(360, GetViewportFillHeight() * 0.55));

        if (!isFirst)
            _singlePlotFillsViewport = false;

        var plot = new PlotDefinition
        {
            Name = $"Plot {_nextPlotNumber++}",
            AutoScaleY = true,
            HeightPx = height
        };

        plot.Channels.Add(
            new ChannelDefinition
            {
                ChannelId = ChannelRegistry.Instance.DefaultPlotChannelId
            });

        _plots.Add(plot);

        RefreshPlotContainer();

        RefreshAllPlots(force: true);
        ScheduleSessionMemorySave();
    }


    // ============================================================
    // 删除 Plot
    // ============================================================

    private void RemovePlot(
        PlotDefinition plot)
    {
        if (!_plots.Contains(plot))
            return;

        _plots.Remove(plot);

        if (ReferenceEquals(_cursorSourcePlot, plot))
        {
            _playbackCursorSample = null;
            _cursorSourcePlot = null;
            UpdateNumericDisplay();
        }

        if (_plots.Count == 1)
            _singlePlotFillsViewport = false;

        RefreshPlotContainer();

        RefreshAllPlots(force: true);
        ScheduleSessionMemorySave();
    }


    // ============================================================
    // 重建 Plot UI
    // ============================================================

    // ============================================================
    // ScottPlot 深色主题
    //
    // 注意：ScottPlot 5.1.59 里 Plot.Style / PlotStyler 已标记过时，
    // 官方推荐用 Plot.SetStyle(PlotStyle)。这里用非过时的写法。
    // ============================================================

    private void ApplyDarkPlotStyle(
        ScottPlot.WPF.WpfPlot wpfPlot)
    {
        var scottPlot =
            wpfPlot.Plot;

        scottPlot.SetStyle(
            new ScottPlot.PlotStyle
            {
                // One tinted WPF surface behind the readout and the chart. No per-frame blur.
                FigureBackgroundColor = ScottPlot.Colors.Transparent,
                DataBackgroundColor = ScottPlot.Colors.Transparent,

                // 坐标轴 / 刻度文字（DateTimeTicksBottom 会冲掉，见 ApplyAxisLabelColors）
                AxisColor =
                    ThemeBrushes.ScottPlot("TextBright", "#C3CBD8"),

                // 网格线
                GridMajorLineColor =
                    ThemeBrushes.ScottPlot("PlotGridLineBrush", "#232C38"),

                // 图例
                LegendBackgroundColor =
                    ThemeBrushes.ScottPlot("PanelBackground", "#12171E"),

                LegendFontColor =
                    ThemeBrushes.ScottPlot("TextBright", "#C3CBD8"),

                LegendOutlineColor =
                    ThemeBrushes.ScottPlot("BorderBrushSoft", "#1E2530"),

                // 曲线配色
                Palette =
                    new ScottPlot.Palettes.Dark()
            });

        ApplyAxisLabelColors(scottPlot);
    }


    /// <summary>
    /// DateTimeTicksBottom() 会把 TickLabelStyle.ForeColor 重置为黑色，
    /// 所以每次套深色主题 / 切时间轴后都要显式刷一遍浅色刻度。
    /// </summary>
    private static void ApplyAxisLabelColors(ScottPlot.Plot scottPlot)
    {
        var tickColor =
            ThemeBrushes.ScottPlot("TextBright", "#C3CBD8");

        var axisLabelColor =
            ThemeBrushes.ScottPlot("TextSecondary", "#8A94A6");

        SharedCurveAxis.Configure(scottPlot);
        scottPlot.Axes.Top.FrameLineStyle.Color = ScottPlot.Colors.Transparent;
        scottPlot.Axes.Right.FrameLineStyle.Color = ScottPlot.Colors.Transparent;
        scottPlot.Axes.Left.FrameLineStyle.Color = scottPlot.Axes.Bottom.FrameLineStyle.Color =
            ThemeBrushes.ScottPlot("BorderBrushSoft", "#484B50");
        foreach (var axis in scottPlot.Axes.GetAxes())
        {
            axis.TickLabelStyle.ForeColor = tickColor;
            axis.Label.ForeColor = axisLabelColor;
            axis.Label.FontSize = 12;
            axis.Label.FontName = "Microsoft YaHei UI";
            axis.Label.Bold = false;
        }
    }


    // Stored heights are the user's requests. Spare viewport space belongs to the
    // last row, never to a gutter above the X axis or to the saved session.
    private void SetPlotRowSize(RowDefinition row, int index)
    {
        var last = index == _plots.Count - 1;
        var fill = _plots.Count == 1 && _singlePlotFillsViewport;
        SharedCurveAxis.SizeRow(row, _plots[index].HeightPx, PlotMinHeightPx, last, fill);
    }

    private void RefreshPlotContainer()
    {
        SharedXAxis.Clear();
        PlotContainer.Children.Clear();
        PlotContainer.RowDefinitions.Clear();
        PlotContainer.ColumnDefinitions.Clear();

        if (_plots.Count == 0)
            return;

        if (_plots.Count == 1 && _singlePlotFillsViewport)
            _plots[0].HeightPx = GetViewportFillHeight();

        for (var i = 0; i < _plots.Count; i++)
        {
            var row = new RowDefinition();
            SetPlotRowSize(row, i);
            PlotContainer.RowDefinitions.Add(row);
            var last = i == _plots.Count - 1;
            var plotControl = CreatePlotControl(_plots[i], last);
            Grid.SetRow(plotControl, PlotContainer.RowDefinitions.Count - 1);
            PlotContainer.Children.Add(plotControl);

            // Keep the final resize target inside the lower plot margin.
            var thumb = CreatePlotHeightThumb(_plots[i], row);
            if (last)
            {
                thumb.VerticalAlignment = VerticalAlignment.Bottom;
            }
            else
                PlotContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(thumb, PlotContainer.RowDefinitions.Count - 1);
            PlotContainer.Children.Add(thumb);
        }
    }

    private Thumb CreatePlotHeightThumb(PlotDefinition plot, RowDefinition plotRow)
    {
        var thumb = new Thumb
        {
            Height = 6, Tag = "PlotHeight", Cursor = Cursors.SizeNS,
            Style = (Style)FindResource("DockSplitter"), Focusable = true,
            ToolTip = Loc.Language == Loc.ZhCn ? "拖动或按 ↑ ↓ 调整图高" : "Drag or use ↑ ↓ to resize plot"
        };
        System.Windows.Automation.AutomationProperties.SetName(thumb, (string)thumb.ToolTip);
        void Resize(double height)
        {
            var next = Math.Max(PlotMinHeightPx, height);
            if (Math.Abs(next - plot.HeightPx) < .5) return;
            plot.HeightPx = next;
            _singlePlotFillsViewport = false;
            ApplyPlotHeightsToRows();
        }

        double origin = 0, heightBefore = 0, requestBefore = 0;
        bool fillBefore = false;
        thumb.DragStarted += (_, _) =>
        {
            origin = Mouse.GetPosition(PlotContainer).Y;
            heightBefore = plotRow.ActualHeight;
            requestBefore = plot.HeightPx;
            fillBefore = _singlePlotFillsViewport;
        };
        thumb.DragDelta += (_, _) => Resize(heightBefore + Mouse.GetPosition(PlotContainer).Y - origin);
        thumb.DragCompleted += (_, e) =>
        {
            if (e.Canceled)
            {
                plot.HeightPx = requestBefore;
                _singlePlotFillsViewport = fillBefore;
                ApplyPlotHeightsToRows();
                return;
            }
            ScheduleSessionMemorySave();
        };
        thumb.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Up or Key.Down)) return;
            Resize(plotRow.ActualHeight + (e.Key == Key.Up ? -8 : 8));
            ScheduleSessionMemorySave();
            e.Handled = true;
        };
        return thumb;
    }

    // ============================================================
    // 创建单个 Plot UI
    // ============================================================

    private FrameworkElement CreatePlotControl(PlotDefinition plot, bool last)
    {
        var outerBorder = new Border
        {
            BorderThickness =
                new Thickness(1),

            CornerRadius =
                new CornerRadius(4),

            Margin =
                new Thickness(0, 0, 0, 0),

            Padding = new Thickness(8, 5, 8, last ? 0 : 5),

            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        // DynamicResource so Light/Dark swap updates plot chrome (not a one-shot ThemeBrushes assign).
        outerBorder.SetResourceReference(Border.BackgroundProperty, "WorkspaceInset");
        outerBorder.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");


        var root = new Grid();


        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        var editor = new StackPanel();
        var header = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 8, 0, 0) };

        var removePlotButton = new Button
        {
            Content = Loc.T("Curves.RemovePlot"),
            Height = 26,
            Margin = new Thickness(0, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        removePlotButton.SetResourceReference(
            FrameworkElement.StyleProperty,
            "DangerButtonStyle");
        removePlotButton.Click += (_, _) => RemovePlot(plot);
        DockPanel.SetDock(removePlotButton, Dock.Right);
        header.Children.Add(removePlotButton);
        plot.RemovePlotButton = removePlotButton;

        var addPlotButton = new Button
        {
            Content = Loc.T("Curves.AddPlot"),
            Height = 26,
            Margin = new Thickness(8, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        addPlotButton.SetResourceReference(
            FrameworkElement.StyleProperty,
            "ToolButtonStyle");
        addPlotButton.Click += (_, _) => AddPlot();
        DockPanel.SetDock(addPlotButton, Dock.Right);
        header.Children.Add(addPlotButton);
        plot.AddPlotButton = addPlotButton;

        // Wrap: Plot Name | name box | Auto Y | + Channel | channel chips...
        var chrome = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var nameLabel = new TextBlock
        {
            Text = Loc.T("Curves.PlotName"),
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 4)
        };
        nameLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        chrome.Children.Add(nameLabel);
        plot.NameLabel = nameLabel;

        var nameTextBox = new TextBox
        {
            Text = plot.Name,
            Width = 160,
            Height = 28,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 4)
        };
        nameTextBox.SetResourceReference(
            FrameworkElement.StyleProperty,
            "DarkTextBoxStyle");
        nameTextBox.TextChanged += (_, _) =>
        {
            plot.Name = nameTextBox.Text;
            RefreshPlotTitle(plot);
            ScheduleSessionMemorySave();
        };
        chrome.Children.Add(nameTextBox);

        var autoScaleCheckBox = new CheckBox
        {
            Content = Loc.T("Curves.AutoY"),
            IsChecked = plot.AutoScaleY,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 4)
        };
        autoScaleCheckBox.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        plot.AutoScaleYCheckBox = autoScaleCheckBox;
        autoScaleCheckBox.Checked += (_, _) =>
        {
            plot.AutoScaleY = true;
            if (!_suppressAutoScaleCheckboxRefresh)
                RefreshPlot(plot);
            ScheduleSessionMemorySave();
        };
        autoScaleCheckBox.Unchecked += (_, _) =>
        {
            plot.AutoScaleY = false;
            if (plot.WpfPlot is not null)
                plot.LockedLimits = plot.WpfPlot.Plot.Axes.GetLimits();
            ScheduleSessionMemorySave();
        };


        var addChannelButton = new Button
        {
            Content = Loc.T("Curves.AddChannel"),
            Height = 26,
            Margin = new Thickness(0, 0, 8, 4)
        };
        addChannelButton.SetResourceReference(
            FrameworkElement.StyleProperty,
            "ToolButtonStyle");
        addChannelButton.Click += (_, _) => AddChannel(plot);
        plot.AddChannelButton = addChannelButton;
        editor.Children.Add(chrome);
        ComboBox? primary = null;
        foreach (var channel in plot.Channels)
        {
            var chip = CreateChannelControl(plot, channel, primary == null, out var selector);
            primary ??= selector;
            editor.Children.Add(chip);
        }
        editor.Children.Add(header);
        root.Children.Add(CreatePlotRail(plot, editor, primary));

        // ScottPlot
        // ========================================================

        var wpfPlot =
            new ScottPlot.WPF.WpfPlot();

        // Fill the plot row; height comes from outer Grid + drag thumb.
        wpfPlot.MinHeight = 80;
        wpfPlot.VerticalAlignment = VerticalAlignment.Stretch;
        wpfPlot.HorizontalAlignment = HorizontalAlignment.Stretch;

        ApplyDarkPlotStyle(wpfPlot);

        plot.WpfPlot = wpfPlot;
        plot.CursorLayer = new CurveCursorLayer(wpfPlot);
        wpfPlot.Plot.RenderManager.RenderFinished += (_, _) =>
        {
            if (!Dispatcher.CheckAccess() || plot.WpfPlot != wpfPlot) return;
            // Zoom, resize and live samples can all change the data-to-screen transform.
            plot.CursorLayer.InvalidateVisual();
            if (_manualAxisGesturePlot is null || _manualAxisGesturePlot == plot)
                PublishCursorAxis(plot);
        };
        wpfPlot.Focusable = true;
        wpfPlot.SizeChanged += (_, _) => UpdateLegendSpace(plot);

        AttachPlotInteraction(plot, wpfPlot);


        Grid.SetColumn(
            wpfPlot,
            1);

        root.Children.Add(wpfPlot);
        Grid.SetColumn(plot.CursorLayer, 1);
        root.Children.Add(plot.CursorLayer);


        outerBorder.Child = root;

        return outerBorder;
    }


    // ============================================================
    // 创建 Channel UI
    // ============================================================

    private FrameworkElement CreateChannelControl(
        PlotDefinition plot,
        ChannelDefinition channel, bool primary, out ComboBox selector)
    {
        var chip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 4)
        };

        var comboBox = new ComboBox
        {
            ItemTemplate = (DataTemplate)FindResource("WorkspaceChannel"),
            SelectedValuePath = nameof(ChannelInfo.Id),
            ItemsSource = ChannelRegistry.Instance.AvailablePlotChannels,
            SelectedValue = channel.ChannelId,
            Width = 170,
            Height = 28,
            VerticalContentAlignment = System.Windows.VerticalAlignment.Center
        };

        if (comboBox.SelectedValue is null)
        {
            // Channel not in current ItemsSource (e.g. Online live-core while VBO picks preserved).
            // Keep the model ChannelId and temporarily inject the orphan so the combo can display it.
            if (!string.IsNullOrWhiteSpace(channel.ChannelId) &&
                ChannelRegistry.Instance.TryGet(channel.ChannelId, out var orphanInfo))
            {
                var list = ChannelRegistry.Instance.AvailablePlotChannels.ToList();
                if (!list.Any(c => string.Equals(c.Id, orphanInfo.Id, StringComparison.OrdinalIgnoreCase)))
                    list.Insert(0, orphanInfo);
                comboBox.ItemsSource = list;
                comboBox.SelectedValue = channel.ChannelId;
            }
            else
            {
                channel.ChannelId = ChannelRegistry.Instance.DefaultPlotChannelId;
                comboBox.SelectedValue = channel.ChannelId;
            }
        }

        var unitText = new TextBlock
        {
            Text = GetSignalUnit(channel.ChannelId),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 4, 0),
            MinWidth = 36
        };
        unitText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

        comboBox.SelectionChanged += (_, _) =>
        {
            if (comboBox.SelectedValue is string channelId)
            {
                channel.ChannelId = channelId;
                unitText.Text = GetSignalUnit(channelId);
                UpdateRailLabels(plot);
                RefreshPlot(plot);
                ScheduleSessionMemorySave();
            }
        };

        selector = comboBox;
        if (primary)
        {
            var label = new ContentControl { Width = 170, ContentTemplate = comboBox.ItemTemplate,
                VerticalAlignment = VerticalAlignment.Center };
            label.SetBinding(ContentControl.ContentProperty,
                new System.Windows.Data.Binding("SelectedItem") { Source = comboBox });
            label.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
            chip.Children.Add(label);
        }
        else chip.Children.Add(comboBox);
        chip.Children.Add(unitText);

        var removeButton = new Button
        {
            Content = "x",
            Width = 26,
            Height = 26,
            FontSize = 12,
            Padding = new Thickness(0),
            ToolTip = "Remove channel"
        };
        removeButton.SetResourceReference(
            FrameworkElement.StyleProperty,
            "DangerButtonStyle");
        removeButton.Click += (_, _) => RemoveChannel(plot, channel);
        chip.Children.Add(removeButton);

        return chip;
    }


    // ============================================================

    private void AddChannel(
        PlotDefinition plot)
    {
        plot.Channels.Add(
            new ChannelDefinition
            {
                ChannelId =
                    ChannelRegistry.Instance.DefaultPlotChannelId
            });

        RefreshPlotContainer();

        RefreshAllPlots(force: true);
        ScheduleSessionMemorySave();
    }


    // ============================================================
    // 删除 Channel
    // ============================================================

    private void RemoveChannel(
        PlotDefinition plot,
        ChannelDefinition channel)
    {
        if (!plot.Channels.Contains(channel))
            return;

        plot.Channels.Remove(channel);

        RefreshPlotContainer();

        RefreshAllPlots(force: true);
        ScheduleSessionMemorySave();
    }


    // ============================================================
    // 刷新所有 Plot
    // ============================================================

    private readonly Dictionary<(Guid File, string Axis, bool Elapsed), PlotXAxisData> _offlinePlotXCache = new();

    private void RefreshAllPlots(bool force = false)
    {
        if (_isRefreshingPlots)
            return;

        _isRefreshingPlots = true;

        try
        {
            UpdateFollowMinuteAvailability();
            // One stable active list for all plots and map/cursor synchronization.
            var history = GetHistorySnapshot();

            // 手动平移/缩放时不要 Clear+重建，否则像「缩放被锁定」
            if (_manualAxisGesturePlot is null)
            {
                var rebuild =
                    force
                    || _forcePlotRebuild
                    || IsPlotHistoryDirty(history);

                if (rebuild)
                {
                    foreach (var plot in _plots)
                    {
                        RefreshPlot(plot, history);
                    }

                    AlignCurveRanges();
                    RememberPlotHistoryFingerprint(history);
                    _forcePlotRebuild = false;
                }
            }
            else if (force)
            {
                // 手势进行中来的强制请求延后到松手后下一拍
                _forcePlotRebuild = true;
            }

            // 轨迹图：线下多文件叠轨；线上单轨（Snapshot）。
            RefreshTrackMap(history);
        }
        finally
        {
            _isRefreshingPlots = false;
        }
    }


    private bool IsPlotHistoryDirty(
        IReadOnlyList<VehicleSample> history)
    {
        if (history.Count != _lastPlotHistoryCount)
            return true;

        if (history.Count == 0)
            return _lastPlotHistoryCount != 0;

        var last = history[^1];
        return last.Timestamp != _lastPlotHistoryTimestamp
            || last.Sequence != _lastPlotHistorySequence;
    }


    private void RememberPlotHistoryFingerprint(
        IReadOnlyList<VehicleSample> history)
    {
        _lastPlotHistoryCount = history.Count;
        if (history.Count == 0)
        {
            _lastPlotHistoryTimestamp = 0;
            _lastPlotHistorySequence = 0;
            return;
        }

        var last = history[^1];
        _lastPlotHistoryTimestamp = last.Timestamp;
        _lastPlotHistorySequence = last.Sequence;
    }


    private void RefreshTrackMap(
        IReadOnlyList<VehicleSample>? liveSnapshot = null)
    {
        if ((_isOfflineMode || _historyOfflineMode) && _offlineFiles.Count > 0)
        {
            var layers = _offlineFiles.Files
                .Select((f, index) => new Controls.TrackMapPanel.TrackLayer(
                    f.DisplayName,
                    f.ColorHex,
                    f.Samples, IsVisible: f.IsVisible, SourceIndex: index))
                .ToList();
            var selectedIndex = _offlineFiles.Files.ToList().FindIndex(f => f.Id == _offlineFiles.Primary?.Id);
            TrackMapPanelControl.SetSelectedTrack(selectedIndex);
            TrackMapPanelControl.SetTracks(layers);
            TrackMapPanelControl.SetRunHighlights(
                GetVisibleRuns(_annotatedRuns),
                VisibleSelectedRunNumber);
            return;
        }

        var snapshot = liveSnapshot ?? GetHistorySnapshot();
        var liveLayers = GetLiveVehicleLayers(snapshot);
        if (UseLiveVehicleLayers())
        {
            var layers = liveLayers
                .Select((layer, index) => new Controls.TrackMapPanel.TrackLayer(
                    layer.Label,
                    layer.ColorHex,
                    layer.Samples,
                    IsVisible: true,
                    SourceIndex: index))
                .ToList();
            TrackMapPanelControl.SetTracks(layers);
            TrackMapPanelControl.SetRunHighlights(
                _annotatedRuns,
                _selectedAnnotatedRun);
            return;
        }

        TrackMapPanelControl.SetTrack(snapshot);
        TrackMapPanelControl.SetRunHighlights(
            _annotatedRuns,
            _selectedAnnotatedRun);
    }


    // ============================================================
    // 刷新单个 Plot
    // ============================================================

    private void RefreshPlot(
        PlotDefinition plot)
    {
        RefreshPlot(plot, GetHistorySnapshot());
        AlignCurveRanges();
    }


    private void RefreshPlot(
        PlotDefinition plot,
        IReadOnlyList<VehicleSample> history)
    {
        if (plot.WpfPlot is null)
            return;


        var selectedXSignal =
            XAxisSelector.SelectedValue
                is string xSignal
                ? xSignal
                : ChannelIds.AxisTime;


        var scottPlot = plot.WpfPlot.Plot;
        UpdateRailInk(plot);
        plot.DataRange = null;
        if (!IsCompareModeActive && plot.RailTitle != null) plot.RailTitle.ToolTip = plot.Name;
        var limits = plot.LockedLimits ?? scottPlot.Axes.GetLimits();
        var follow = FollowMinuteCheckBox.IsChecked == true && CanFollowLastMinute && history.Count > 0;
        if (follow)
        {
            var right = GetAxisValue(history[^1], ChannelIds.AxisTime);
            limits = new ScottPlot.AxisLimits(right - TimeSpan.FromMinutes(1).TotalDays, right,
                limits.Bottom, limits.Top);
        }

        RebuildCurve(plot, history, selectedXSignal, limits);
        // Empty plots and the first sample can return before the normal axis setup.
        if (follow && plot.LastXs is null)
        {
            ApplyDateTimeAxisIfNeeded(plot, selectedXSignal);
            scottPlot.Axes.SetLimitsX(limits.Left, limits.Right);
            plot.DataRange = (limits.Left, limits.Right);
        }
        plot.WpfPlot.Refresh();
    }

    private void RebuildCurve(PlotDefinition plot, IReadOnlyList<VehicleSample> history,
        string selectedXSignal, ScottPlot.AxisLimits previousLimits)
    {
        var scottPlot = plot.WpfPlot!.Plot;
        var selectedChannels = plot.Channels.ToList();


        if (!_isOfflineMode && !_historyOfflineMode && !IsCompareModeActive && !UseLiveVehicleLayers()
            && selectedXSignal == ChannelIds.AxisTime
            && selectedChannels.Count == 1 && history.Count >= 2)
        {
            RefreshLiveTimeCurve(plot, history, selectedChannels[0].ChannelId, previousLimits);
            return;
        }

        plot.LiveSeries = null;
        plot.LiveScatter = null;
        scottPlot.Clear();
        // A hidden/empty series can return before ApplyPlotOverlays.
        plot.CursorLayer?.Update(null, null, null, null);

        plot.LastXs = null;
        plot.LastSamples = null;
        plot.LastChannelSeries.Clear();
        UpdateRailValue(plot, null);
        plot.IsTimeAxis = string.Equals(selectedXSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase);

        if ((_isOfflineMode || _historyOfflineMode) && _offlineFiles.VisibleCount == 0)
        {
            ClearCompareEdgeLegend(scottPlot);
            ApplyDarkPlotStyle(plot.WpfPlot);
            scottPlot.XLabel(GetAxisLabel(selectedXSignal));
            ApplyDateTimeAxisIfNeeded(plot, selectedXSignal);
            RefreshPlotTitle(plot);
            return;
        }


        // ========================================================
        // 数据不足
        // ========================================================


        // Multi-run compare: X = seconds from each run start (checked rows).
        if (IsCompareModeActive)
        {
            DrawCompareOverlay(plot, scottPlot, selectedChannels, previousLimits);
            return;
        }

        // Leaving / not in compare: drop any edge legend panels from a prior compare view.
        ClearCompareEdgeLegend(scottPlot);

        if (!(_isOfflineMode || _historyOfflineMode))
        {
            var liveLayers = GetLiveVehicleLayers(history);
            if (UseLiveVehicleLayers())
            {
                if (liveLayers.Count >= 1)
                {
                    DrawLiveVehicleOverlay(
                        plot,
                        scottPlot,
                        selectedChannels,
                        selectedXSignal,
                        previousLimits,
                        liveLayers);
                    return;
                }

                ApplyDarkPlotStyle(plot.WpfPlot);
                ApplyPlotOverlays(plot);
                RefreshPlotTitle(plot);
                return;
            }
        }

        if (history.Count < 2)
        {
            ApplyDarkPlotStyle(plot.WpfPlot);
            ApplyPlotOverlays(plot);
            RefreshPlotTitle(plot);
            return;
        }


        // ========================================================
        // 没有 Channel
        // ========================================================

        if (selectedChannels.Count == 0)
        {
            scottPlot.Title(
                $"{plot.Name} - No Channel");

            scottPlot.XLabel(
                GetAxisLabel(selectedXSignal));

            scottPlot.YLabel(
                "Value");

            ApplyDarkPlotStyle(plot.WpfPlot);
            ApplyDateTimeAxisIfNeeded(plot, selectedXSignal);
            ApplyPlotOverlays(plot);
            return;
        }




        // ========================================================
        // 可见窗口 + 降采样下标（各通道共用，保证 LastXs / LastSamples 对齐）
        // ========================================================

        var autoX =
            XAxisAutoScaleCheckBox.IsChecked == true;

        double GetXAt(int index) =>
            GetAxisValue(history[index], selectedXSignal);

        var (visStart, visEnd) =
            PlotDownsampler.FindVisibleIndexRange(
                history.Count,
                GetXAt,
                previousLimits.Left,
                previousLimits.Right,
                useFullRange: autoX);

        if (visEnd - visStart < 2)
        {
            visStart = 0;
            visEnd = history.Count;
        }

        // min-max 按首通道 Y 选点，保留尖峰；其余通道复用同一批下标
        var primaryChannelId = selectedChannels[0].ChannelId;
        double GetPrimaryY(int index) =>
            GetSignalValue(history[index], primaryChannelId);

        var indices =
            PlotDownsampler.BuildDownsampleIndices(
                visStart,
                visEnd,
                GetPrimaryY,
                PlotDownsampler.MaxPlotPoints);

        if (indices.Length < 2)
        {
            ApplyDarkPlotStyle(plot.WpfPlot);
            ApplyPlotOverlays(plot);
            RefreshPlotTitle(plot);
            return;
        }

        var xs =
            PlotDownsampler.ExtractXs(
                history,
                indices,
                sample => GetAxisValue(sample, selectedXSignal));



        // Channel 曲线
        // ========================================================

        double minY =
            double.MaxValue;

        double maxY =
            double.MinValue;


        // 线下多文件：同一通道叠多条曲线（按文件着色）
        // File focus and visibility are independent. Only visible files contribute
        // geometry and automatic bounds; every file retains its original data.
        // X policy: if all files' time windows overlap within 2h, use absolute Beijing time;
        // otherwise use elapsed seconds from each file's first sample so curves superimpose.
        if ((_isOfflineMode || _historyOfflineMode) && _offlineFiles.Count > 1)
        {
            foreach (var key in _offlinePlotXCache.Keys
                .Where(key => key.Axis != selectedXSignal || !_offlineFiles.Files.Any(file => file.Id == key.File)).ToArray())
                _offlinePlotXCache.Remove(key);
            var focusId = _offlineFiles.Selected?.Id;
            var useElapsedTime = ShouldUseElapsedTimeOverlay(selectedXSignal);

            double minX = double.MaxValue, maxX = double.MinValue;
            foreach (var file in _offlineFiles.VisibleFiles)
            {
                if (file.Samples.Count < 2) continue;
                var cacheKey = (file.Id, selectedXSignal, useElapsedTime);
                if (!_offlinePlotXCache.TryGetValue(cacheKey, out var axis)
                    || !ReferenceEquals(axis.Samples, file.Samples))
                {
                    var origin = file.Samples[0].Timestamp;
                    axis = new PlotXAxisData(file.Samples, sample => useElapsedTime
                        ? (sample.Timestamp - origin) / 1000.0
                        : GetAxisValue(sample, selectedXSignal));
                    _offlinePlotXCache[cacheKey] = axis;
                }
                minX = Math.Min(minX, axis.Min);
                maxX = Math.Max(maxX, axis.Max);
                foreach (var channel in selectedChannels)
                {
                    // Each channel chooses its own extrema; shared indices from
                    // the first channel would hide spikes in the other channels.
                    var (fileXs, fileYs) = axis.BuildSeries(
                        sample => GetSignalValue(sample, channel.ChannelId),
                        previousLimits.Left, previousLimits.Right, autoX);
                    foreach (var value in fileYs)
                    {
                        if (!double.IsFinite(value)) continue;
                        minY = Math.Min(minY, value);
                        maxY = Math.Max(maxY, value);
                    }
                    var focused = focusId is Guid fid && file.Id == fid;
                    var scatter = scottPlot.Add.Scatter(fileXs, fileYs);
                    scatter.Color = ScottPlot.Color.FromHex(file.ColorHex);
                    scatter.LegendText =
                        $"{GetSignalDisplayName(channel.ChannelId)} · {file.DisplayName}";
                    scatter.LinePattern = CurveInk.Pattern(selectedChannels.IndexOf(channel));
                    scatter.LineWidth = focused ? 2.4f : 1.35f;
                    scatter.MarkerSize = 0;
                    if (!focused)
                        scatter.Color = ScottPlot.Color.FromHex(file.ColorHex).WithAlpha(0.74);
                }
            }

            // Cursor / Dashboard track focused file; X matches what was plotted.
            if (useElapsedTime && history.Count >= 2)
            {
                var t0 = history[0].Timestamp;
                plot.LastXs = new double[indices.Length];
                for (var ii = 0; ii < indices.Length; ii++)
                    plot.LastXs[ii] = (history[indices[ii]].Timestamp - t0) / 1000.0;
            }
            else
            {
                plot.LastXs = xs;
            }
            plot.LastSamples = PlotDownsampler.ExtractSamples(history, indices);
            plot.LastChannelSeries.Clear();
            foreach (var channel in selectedChannels)
            {
                var ys = PlotDownsampler.ExtractYs(
                    history, indices, sample => GetSignalValue(sample, channel.ChannelId));
                plot.LastChannelSeries.Add((channel.ChannelId, ys));
            }
            if (_offlineFiles.Primary is { IsVisible: false })
            {
                plot.LastXs = null;
                plot.LastSamples = null;
                plot.LastChannelSeries.Clear();
            }

            // Axis label + datetime ticks
            if (useElapsedTime)
            {
                plot.IsTimeAxis = false;
                scottPlot.Title("");
                scottPlot.YLabel("Value");
                scottPlot.Legend.IsVisible = selectedChannels.Count > 1 || _offlineFiles.Count > 2;
                ApplyDarkPlotStyle(plot.WpfPlot);
                ApplyElapsedTimeAxis(plot, "Curves.ElapsedOverlayAxis");
                var limitXs = double.IsFinite(minX) && double.IsFinite(maxX) ? new[] { minX, maxX } : xs;
                ApplyAxisLimitsAfterRebuild(plot, scottPlot, limitXs, minY, maxY, previousLimits);
                ApplyPlotOverlays(plot);
                return;
            }
            else
            {
                // Absolute time: limits must span ALL files, not just primary xs
                var limitXs = double.IsFinite(minX) && double.IsFinite(maxX) ? new[] { minX, maxX } : xs;
                // Fall through to shared title/limits below using limitXs — stash on plot via local replace of xs
                xs = limitXs;
            }
        }
        else
        {
            foreach (var channel in selectedChannels)
            {
                var ys =
                    PlotDownsampler.ExtractYs(
                        history,
                        indices,
                        sample => GetSignalValue(sample, channel.ChannelId));

                for (var i = 0; i < ys.Length; i++)
                {
                    var value = ys[i];

                    if (value < minY)
                        minY = value;

                    if (value > maxY)
                        maxY = value;
                }

                var scatter =
                    scottPlot.Add.Scatter(
                        xs,
                        ys);

                scatter.LegendText =
                    $"{GetSignalDisplayName(channel.ChannelId)} " +
                    $"({GetSignalUnit(channel.ChannelId)})";

                scatter.LineWidth = 1.8f;
                scatter.MarkerSize = 0;

                scatter.Color = ScottPlot.Color.FromHex(ChannelInk(channel.ChannelId));
                scatter.LinePattern = CurveInk.Pattern(selectedChannels.IndexOf(channel));

                plot.LastChannelSeries.Add(
                    (channel.ChannelId, ys));
            }

            plot.LastXs = xs;
            // 与降采样后的 LastXs 对齐，供光标 / Dashboard 冻结；非全量历史。
            plot.LastSamples =
                PlotDownsampler.ExtractSamples(history, indices);
        }


        // ========================================================
        // 标题 / 坐标轴
        // ========================================================

        scottPlot.Title("");


        scottPlot.XLabel(
            GetAxisLabel(selectedXSignal));


        scottPlot.YLabel("");
        scottPlot.Legend.IsVisible = selectedChannels.Count > 1 ||
            ((_isOfflineMode || _historyOfflineMode) && _offlineFiles.Count > 2);


        // ScottPlot 5 的 Clear() 会把样式复位，
        // 所以每次重建曲线后都重新套一遍深色主题。
        //
        // 重要：DateTimeTicksBottom() 会替换 Bottom 轴并按数据 AutoScale，
        // 必须先装时间轴，再 SetLimits；否则 10Hz 刷新会把手动平移/缩放冲掉。
        ApplyDarkPlotStyle(
            plot.WpfPlot);

        ApplyDateTimeAxisIfNeeded(
            plot,
            selectedXSignal);

        ApplyAxisLimitsAfterRebuild(
            plot,
            scottPlot,
            xs,
            minY,
            maxY,
            previousLimits);

        ApplyPlotOverlays(plot);
    }



    // ============================================================
    // 更新 Plot 标题
    // ============================================================

    private void RefreshLiveTimeCurve(PlotDefinition plot, IReadOnlyList<VehicleSample> history,
        string channelId, ScottPlot.AxisLimits previousLimits)
    {
        var control = plot.WpfPlot!;
        var chart = control.Plot;
        if (plot.LiveSeries?.ChannelId != channelId)
        {
            plot.LiveSeries = new LiveCurveSeries(channelId);
            plot.LiveScatter = null;
        }
        var series = plot.LiveSeries;
        int buckets = Math.Clamp((int)control.ActualWidth, 256, 2048);
        var (start, end) = PlotDownsampler.FindVisibleIndexRange(history.Count,
            i => GetAxisValue(history[i], ChannelIds.AxisTime), previousLimits.Left, previousLimits.Right,
            useFullRange: XAxisAutoScaleCheckBox.IsChecked == true);
        if (end - start < 2) (start, end) = (0, history.Count);
        series.Update(history, buckets, sample => GetSignalValue(sample, channelId), start, end - start);
        if (plot.LiveScatter is null || !chart.GetPlottables().Contains(plot.LiveScatter))
        {
            chart.Clear();
            ClearCompareEdgeLegend(chart);
            plot.IsTimeAxis = true;
            plot.LiveScatter = chart.Add.Scatter(series.X, series.Y);
            plot.LiveScatter.LineWidth = 1.8f;
            plot.LiveScatter.MarkerSize = 0;
            chart.Legend.IsVisible = false;
            ApplyDarkPlotStyle(control);
            ApplyDateTimeAxisIfNeeded(plot, ChannelIds.AxisTime);
        }
        chart.Title("");
        chart.XLabel(GetAxisLabel(ChannelIds.AxisTime));
        chart.YLabel("");
        plot.LiveScatter.Color = ScottPlot.Color.FromHex(ChannelInk(channelId));
        plot.LiveScatter.LegendText = $"{GetSignalDisplayName(channelId)} ({GetSignalUnit(channelId)})";
        plot.LastXs = series.X.ToArray();
        plot.LastSamples = series.Samples.ToArray();
        plot.LastChannelSeries.Clear();
        plot.LastChannelSeries.Add((channelId, series.Y.ToArray()));
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var y in series.Y)
        {
            if (!double.IsFinite(y)) continue;
            min = Math.Min(min, y);
            max = Math.Max(max, y);
        }
        if (min > max) { min = 0; max = 1; }
        ApplyAxisLimitsAfterRebuild(plot, chart, plot.LastXs, min, max, previousLimits);
        ApplyPlotOverlays(plot);
        control.Refresh();
    }

    private void RefreshPlotTitle(
        PlotDefinition plot)
    {
        if (plot.WpfPlot is null)
            return;

        UpdateRailLabels(plot);
        plot.WpfPlot.Plot.Title("");

        plot.WpfPlot.Refresh();
    }


    // ============================================================
    // 曲线交互：北京时间轴 / 光标 / 横向选区 / 左上角读数
    // ============================================================

    /// <summary>
    /// Keep the yellow scrubber on the same X across every plot.
    /// Clicking / dragging on one plot updates CursorX + overlays on all.
    /// </summary>
    private void SetSharedCursor(
        double? cursorX,
        PlotDefinition? source,
        bool refreshOverlays = true)
    {
        if (!_playbackApplying)
            _playbackCursorSample = null;
        _cursorSourcePlot = cursorX is null ? null : source;

        foreach (var plot in _plots)
            plot.CursorX = cursorX;

        if (!refreshOverlays)
        {
            SyncPlaybackFromCursor();
            return;
        }

        // Pointer motion and playback change only the cursor, never the underlying trace.
        if (source is not null && (_playbackApplying || source.IsDraggingCursor))
        {
            foreach (var plot in _plots)
                UpdateCurveCursor(plot);
            PublishCursorAxis(source);
            SyncPlaybackFromCursor();
            return;
        }

        foreach (var plot in _plots)
        {
            if (plot.WpfPlot is null)
                continue;
            ApplyPlotOverlays(plot);
            plot.WpfPlot.Refresh();
        }

        SyncPlaybackFromCursor();
    }

    private void InvalidateGateXCache() => _gateXCacheDirty = true;

    private void EnsureGateXCache()
    {
        var samples = GetGatePlotSamples();
        var xChannel = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        bool appended = !_gateXCacheDirty && _gateXCacheAxisId == xChannel && _gateXCacheSampleCount > 0
            && samples.Count >= _gateXCacheSampleCount && ReferenceEquals(samples[0], _gateXFirst)
            && ReferenceEquals(samples[_gateXCacheSampleCount - 1], _gateXLast);
        if (appended && samples.Count == _gateXCacheSampleCount) return;
        if (!appended) _cachedGateXs.Clear();
        // Pending exact hits all lie in the trailing stationary suffix. Retry
        // from the earliest one so an appended departure can confirm the hit.
        int firstPair = !appended ? 1 : _gateXPendingPair > 0 ? _gateXPendingPair : _gateXCacheSampleCount;
        _gateXPendingPair = -1;
        foreach (var gate in GateStore.Instance.Gates)
        {
            if (!gate.IsValid)
                continue;
            if (appended && _cachedGateXs.Any(hit => hit.Id == gate.Id)) continue;
            if (!TryFindGateCrossingX(gate, samples, xChannel, firstPair, out var x, out var pending))
            {
                if (pending > 0 && (_gateXPendingPair < 0 || pending < _gateXPendingPair))
                    _gateXPendingPair = pending;
                continue;
            }
            var colorHex = string.IsNullOrWhiteSpace(gate.ColorHex) ? "#3FBF6F" : gate.ColorHex;
            _cachedGateXs.Add((gate.Id, x, colorHex));
        }

        _gateXCacheDirty = false;
        _gateXCacheAxisId = xChannel;
        _gateXCacheSampleCount = samples.Count;
        _gateXFirst = samples.Count == 0 ? null : samples[0];
        _gateXLast = samples.Count == 0 ? null : samples[^1];
    }

    private void ScheduleCursorMapUpdate()
    {
        _cursorMapUpdatePending = true;
        if (_cursorMapThrottleTimer is null)
        {
            _cursorMapThrottleTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(40)
            };
            _cursorMapThrottleTimer.Tick += (_, _) =>
            {
                if (!_cursorMapUpdatePending)
                {
                    _cursorMapThrottleTimer.Stop();
                    return;
                }
                _cursorMapUpdatePending = false;
                UpdateNumericDisplay();
            };
        }
        if (!_cursorMapThrottleTimer.IsEnabled)
            _cursorMapThrottleTimer.Start();
    }

    private void FlushCursorMapUpdate()
    {
        _cursorMapUpdatePending = false;
        _cursorMapThrottleTimer?.Stop();
        UpdateNumericDisplay();
    }


    private void BeginCurveDrag(PlotDefinition plot, double x)
    {
        plot.IsDraggingCursor = true;
        SetSharedCursor(x, plot);
        ScheduleCursorMapUpdate();
    }

    private void FinishCurveDrag(PlotDefinition plot, double? finalX)
    {
        if (!plot.IsDraggingCursor) return;
        if (finalX is double x)
            SetSharedCursor(x, plot);
        plot.IsDraggingCursor = false;
        if (plot.WpfPlot?.IsMouseCaptured == true)
            plot.WpfPlot.ReleaseMouseCapture();
        FlushCursorMapUpdate();
    }

    private void AttachPlotInteraction(
        PlotDefinition plot,
        ScottPlot.WPF.WpfPlot wpfPlot)
    {
        ConfigurePlotMouseBindings(wpfPlot, PlotScrollViewer);

        wpfPlot.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle ||
                e.ChangedButton == MouseButton.Right)
            {
                Keyboard.Focus(wpfPlot);
                // 立刻取消 Auto，并在手势期间跳过 RefreshPlot
                SuspendAutoScaleForUserInteraction(plot);
                BeginManualAxisGesture(plot);
            }
        };

        wpfPlot.PreviewMouseLeftButtonDown += (_, e) =>
        {
            Keyboard.Focus(wpfPlot);
            var x = GetPlotMouseX(wpfPlot, e);
            if (x is null)
                return;

            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
                TrySelectKmlMarkAtX(plot, wpfPlot, x.Value, out var selectedMarkX))
            {
                SetSharedCursor(selectedMarkX, plot);
                UpdateNumericDisplay();
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                plot.IsSelectingRange = true;
                plot.IsDraggingCursor = false;
                plot.SelectionX1 = x;
                plot.SelectionX2 = x;
                wpfPlot.UserInputProcessor.Disable();
                ApplyPlotOverlays(plot);
                wpfPlot.Refresh();
                e.Handled = true;
            }
            else
            {
                // Capture the pointer across plot boundaries and keep ScottPlot out of the left drag.
                wpfPlot.CaptureMouse();
                BeginCurveDrag(plot, x.Value);
                e.Handled = true;
                return;
            }

            UpdateNumericDisplay();
        };

        wpfPlot.PreviewMouseMove += (_, e) =>
        {
            if (!plot.IsDraggingCursor) return;
            e.Handled = true;
            var x = GetPlotMouseX(wpfPlot, e);
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                FinishCurveDrag(plot, x);
                return;
            }
            if (x is not double cx || cx == plot.CursorX) return;
            SetSharedCursor(cx, plot);
            ScheduleCursorMapUpdate();
        };

        wpfPlot.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!plot.IsDraggingCursor) return;
            FinishCurveDrag(plot, GetPlotMouseX(wpfPlot, e));
            e.Handled = true;
        };
        wpfPlot.LostMouseCapture += (_, _) =>
        {
            if (!wpfPlot.IsMouseCaptured)
                FinishCurveDrag(plot, null);
            if (_manualAxisGesturePlot != plot) return;
            // ScottPlot can release capture before handling its final mouse-up.
            // Let that event finish first, but also recover from interrupted drags.
            Dispatcher.InvokeAsync(() =>
            {
                if (_manualAxisGesturePlot == plot && !wpfPlot.IsMouseCaptureWithin)
                    EndManualAxisGesture();
            }, System.Windows.Threading.DispatcherPriority.Input);
        };

        wpfPlot.MouseMove += (_, e) =>
        {
            if (_manualAxisGesturePlot == plot &&
                (e.MiddleButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed))
                SyncSharedXAxis(plot);

            if (!plot.IsSelectingRange ||
                e.LeftButton != MouseButtonState.Pressed)
                return;

            var x = GetPlotMouseX(wpfPlot, e);
            if (x is null)
                return;

            plot.SelectionX2 = x;
            ApplyPlotOverlays(plot);
            wpfPlot.Refresh();
            e.Handled = true;
        };

        wpfPlot.MouseUp += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle ||
                e.ChangedButton == MouseButton.Right)
            {
                if (_manualAxisGesturePlot == plot) EndManualAxisGesture();
                return;
            }

            if (e.ChangedButton != MouseButton.Left)
                return;

            if (!plot.IsSelectingRange)
                return;

            var x = GetPlotMouseX(wpfPlot, e);
            if (x is not null)
                plot.SelectionX2 = x;

            plot.IsSelectingRange = false;
            wpfPlot.UserInputProcessor.Enable();

            // 选区过窄则视为点击，清除高亮
            if (plot.SelectionX1 is double a &&
                plot.SelectionX2 is double b &&
                Math.Abs(b - a) < 1e-12)
            {
                plot.SelectionX1 = null;
                plot.SelectionX2 = null;
            }


            UpdateSelectionMeasure(plot);
            // 松手后把光标放到选区终点（或点击位置），并同步到所有 Plot
            if (plot.SelectionX2 is double endX)
                SetSharedCursor(endX, plot);
            else
            {
                ApplyPlotOverlays(plot);
                wpfPlot.Refresh();
            }

            UpdateNumericDisplay();
        };

        wpfPlot.MouseLeave += (_, _) =>
        {
            // 子控件仍捕获鼠标时，跨过绘图区边缘也继续拖动。
            if (_manualAxisGesturePlot == plot && !wpfPlot.IsMouseCaptureWithin)
                EndManualAxisGesture();

            if (!wpfPlot.IsMouseCaptured)
                FinishCurveDrag(plot, null);

            if (!plot.IsSelectingRange)
                return;

            plot.IsSelectingRange = false;
            wpfPlot.UserInputProcessor.Enable();
        };

        wpfPlot.KeyDown += (_, e) =>
        {
            if (e.Key == Key.C &&
                Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                CopyMeasureToClipboard();
                e.Handled = true;
                return;
            }

            if (e.Key != Key.Escape)
                return;

            FinishCurveDrag(plot, null);

            if (_playback.IsPlaying)
            {
                PausePlayback();
                e.Handled = true;
                return;
            }

            plot.SelectionX1 = null;
            plot.SelectionX2 = null;
            foreach (var p in _plots)
                p.MeasureText = null;
            plot.IsSelectingRange = false;
            plot.IsDraggingCursor = false;
            wpfPlot.UserInputProcessor.Enable();
            SetSharedCursor(null, null);
            UpdateNumericDisplay();
        };
    }


    /// <summary>
    /// 左键 = 竖线光标；中键 = 平移；右键 = 缩放（保持 ScottPlot 默认右键拖拽缩放）。
    /// 关掉默认「中键单击自动缩放 / 中键拖拽缩放矩形」，否则拖动像被锁死。
    /// </summary>
    internal static void ConfigurePlotMouseBindings(
        ScottPlot.WPF.WpfPlot wpfPlot, ScrollViewer plotList)
    {
        var processor = wpfPlot.UserInputProcessor;

        // 先清掉左键平移（会 RemoveAll MouseDragPan）
        processor.LeftClickDragPan(enable: false);

        // 中键默认：单击 Autoscale、拖拽 ZoomRectangle —— 正是「缩放被锁定」的来源
        processor.RemoveAll<ScottPlot.Interactivity.UserActionResponses.MouseDragZoomRectangle>();
        processor.RemoveAll<ScottPlot.Interactivity.UserActionResponses.SingleClickAutoscale>();
        // Even after a click, the wheel belongs to the list. Consume it at both
        // ends as well, without changing auto-scale, follow mode or axis limits.
        processor.RemoveAll<ScottPlot.Interactivity.UserActionResponses.MouseWheelZoom>();
        wpfPlot.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            if (plotList.ScrollableHeight > 0)
                plotList.ScrollToVerticalOffset(Math.Clamp(
                    plotList.VerticalOffset - e.Delta, 0, plotList.ScrollableHeight));
        };
        processor.DoubleLeftClickBenchmark(false);

        // 中键拖拽 = 平移
        processor.UserActionResponses.Add(
            new ScottPlot.Interactivity.UserActionResponses.MouseDragPan(
                ScottPlot.Interactivity.StandardMouseButtons.Middle));

        // 右键拖拽 = 缩放（与原先默认一致）
        processor.RightClickDragZoom(enable: true);
    }


    private void BeginManualAxisGesture(PlotDefinition plot)
    {
        if (_manualAxisGesturePlot == plot) return;
        if (_manualAxisGesturePlot is not null) EndManualAxisGesture();
        _manualAxisGesturePlot = plot;
        foreach (var row in _plots)
            if (row.WpfPlot is { } view && IsCurveInView(view))
                _gesturePreview.Show(view.Plot, view.ActualWidth);
    }

    private void EndManualAxisGesture()
    {
        if (_manualAxisGesturePlot is not { } source) return;
        _gesturePreview.Restore();
        SyncSharedXAxis(source);
        _manualAxisGesturePlot = null;
        // Rebuild from the full history on the next UI tick, even for unchanged files.
        _forcePlotRebuild = true;
        foreach (var row in _plots)
            if (row.WpfPlot is { } view && IsCurveInView(view)) view.Refresh();
    }

    private bool IsCurveInView(ScottPlot.WPF.WpfPlot view)
    {
        double height = PlotScrollViewer.ViewportHeight;
        if (!view.IsVisible || height <= 0) return false;
        double top = view.TranslatePoint(new Point(), PlotScrollViewer).Y;
        if (top >= height || top + view.ActualHeight <= 0) return false;
        if (top >= 0 && top + view.ActualHeight <= height) return true;
        // A clipped row may expose only the padding above or below its grid.
        return !PlotViewport.TryGet(view, PlotScrollViewer, out var viewport) ||
               (viewport.Bounds.Top < height && viewport.Bounds.Bottom > 0);
    }

    // Downsampling, missing channels and per-run filtering may yield different extrema.
    // Share their union on auto-fit, and the existing viewport on a manual X lock.
    private void AlignCurveRanges()
    {
        double left = double.PositiveInfinity, right = double.NegativeInfinity;
        foreach (var plot in _plots)
        {
            if (plot.DataRange is not { } range || !double.IsFinite(range.Left) ||
                !double.IsFinite(range.Right) || range.Right <= range.Left) continue;
            left = Math.Min(left, range.Left);
            right = Math.Max(right, range.Right);
            if (XAxisAutoScaleCheckBox.IsChecked != true) break;
        }
        if (left >= right) return;
        foreach (var plot in _plots)
        {
            if (plot.WpfPlot is not { } view) continue;
            var limits = view.Plot.Axes.GetLimits();
            if (left == limits.Left && right == limits.Right) continue;
            view.Plot.Axes.SetLimitsX(left, right);
            if (plot.LockedLimits is { } held)
                plot.LockedLimits = new ScottPlot.AxisLimits(left, right, held.Bottom, held.Top);
            view.Refresh();
        }
    }

    private void SyncSharedXAxis(PlotDefinition source)
    {
        if (_syncingSharedX || source.WpfPlot is null) return;
        var src = source.WpfPlot.Plot.Axes.GetLimits();
        if (!double.IsFinite(src.Left) || !double.IsFinite(src.Right) || src.Right <= src.Left)
            return;

        _syncingSharedX = true;
        try
        {
            source.LockedLimits = src;
            source.DataRange = (src.Left, src.Right);
            foreach (var row in _plots)
            {
                if (row == source || row.WpfPlot is not { } view) continue;
                var current = view.Plot.Axes.GetLimits();
                bool changed = current.Left != src.Left || current.Right != src.Right;
                var limits = new ScottPlot.AxisLimits(src.Left, src.Right, current.Bottom, current.Top);
                row.LockedLimits = limits;
                row.DataRange = (src.Left, src.Right);
                if (!changed) continue;

                // The annotations are already in data coordinates. A viewport
                // change does not invalidate gates, run spans, cut marks or cursor data.
                view.Plot.Axes.SetLimitsX(src.Left, src.Right);
                if (_manualAxisGesturePlot is null || IsCurveInView(view))
                    view.Refresh();
            }
        }
        finally
        {
            _syncingSharedX = false;
        }
    }


    private void CaptureLockedLimitsFromPlots()
    {
        PlotDefinition? xSource = null;
        foreach (var plot in _plots)
        {
            if (plot.WpfPlot is null)
                continue;

            var limits = plot.WpfPlot.Plot.Axes.GetLimits();
            if (double.IsInfinity(limits.Left) ||
                double.IsInfinity(limits.Right) ||
                double.IsNaN(limits.Left) ||
                double.IsNaN(limits.Right) ||
                limits.Right <= limits.Left)
            {
                continue;
            }

            plot.LockedLimits = limits;
            xSource ??= plot;
        }

        // Ensure every plot locks the same X span (Y remains per-plot).
        if (xSource is not null)
            SyncSharedXAxis(xSource);
    }


    /// <summary>
    /// 用户手动平移/缩放时关掉 Auto X / Auto Y；
    /// 只有再次勾选才会恢复自动缩放。
    /// </summary>
    private void SuspendAutoScaleForUserInteraction(
        PlotDefinition plot)
    {
        _suppressAutoScaleCheckboxRefresh = true;
        try
        {
            FollowMinuteCheckBox.IsChecked = false;
            if (XAxisAutoScaleCheckBox.IsChecked == true)
                XAxisAutoScaleCheckBox.IsChecked = false;

            if (plot.AutoScaleY)
            {
                plot.AutoScaleY = false;
                if (plot.AutoScaleYCheckBox is not null)
                    plot.AutoScaleYCheckBox.IsChecked = false;
            }
        }
        finally
        {
            _suppressAutoScaleCheckboxRefresh = false;
        }

        // 取消 Auto 的瞬间锁定当前视图，防止下一帧按数据重算
        if (plot.WpfPlot is not null)
        {
            var limits = plot.WpfPlot.Plot.Axes.GetLimits();
            if (!(double.IsInfinity(limits.Left) ||
                  double.IsInfinity(limits.Right) ||
                  double.IsNaN(limits.Left) ||
                  double.IsNaN(limits.Right) ||
                  limits.Right <= limits.Left))
            {
                plot.LockedLimits = limits;
            }
        }

        _forcePlotRebuild = true;
    }



    // ============================================================
    // 离线真实时间播放：驱动共享光标，仪表盘 / 地图 / 曲线同步。
    // ============================================================

    private static long PlaybackWallMs() => Environment.TickCount64;

    private static string FormatPlaybackSpeed(double speed)
    {
        if (Math.Abs(speed - Math.Round(speed)) < 1e-9)
            return $"{speed:0}x";
        return $"{speed:0.##}x";
    }

    private void InitializePlaybackSpeedCombo()
    {
        if (PlaybackSpeedCombo is null)
            return;

        _playbackUpdatingUi = true;
        try
        {
            PlaybackSpeedCombo.Items.Clear();
            var selected = 1.0;
            foreach (var speed in PlaybackClock.StandardSpeeds)
            {
                var item = new ComboBoxItem
                {
                    Content = FormatPlaybackSpeed(speed),
                    Tag = speed
                };
                PlaybackSpeedCombo.Items.Add(item);
                if (Math.Abs(speed - selected) < 1e-9)
                    PlaybackSpeedCombo.SelectedItem = item;
            }
        }
        finally
        {
            _playbackUpdatingUi = false;
        }
    }

    private void BindPlaybackToCurrentFile()
    {
        _playbackCursorSample = null;
        var offline = _isOfflineMode || _historyOfflineMode;
        var file = offline ? (_offlineFiles.Selected ?? _offlineFiles.Primary) : null;
        _playback.SetSamples(file?.Samples, resetPosition: true);
        if (!_playback.CanPlay)
            _playbackTimer.Stop();
        RefreshPlaybackBar();
    }

    private void StopPlaybackUi()
    {
        _playbackCursorSample = null;
        _playback.Pause();
        _playbackTimer.Stop();
        _playback.SetSamples(null);
        RefreshPlaybackBar();
    }

    private void PausePlayback()
    {
        _playback.Pause();
        _playbackTimer.Stop();
        TrackMapPanelControl.Finish3DCursorAnimation();
        RefreshPlaybackBar();
    }

    private void StartPlayback()
    {
        if (!_playback.CanPlay)
            return;

        _playback.Play(PlaybackWallMs());
        _playbackTimer.Start();
        ApplyPlaybackCursor();
        RefreshPlaybackBar();
    }

    private void PlaybackPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_playback.IsPlaying)
            PausePlayback();
        else
            StartPlayback();
    }

    private void PlaybackStopButton_Click(object sender, RoutedEventArgs e)
    {
        _playback.Stop();
        _playbackTimer.Stop();
        ApplyPlaybackCursor();
        RefreshPlaybackBar();
    }

    private void PlaybackSpeedCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_playbackUpdatingUi)
            return;
        if (PlaybackSpeedCombo?.SelectedItem is not ComboBoxItem item)
            return;
        if (item.Tag is not double speed)
            return;

        _playback.SetSpeed(speed, PlaybackWallMs());
    }

    private void HookPlaybackSliderInput()
    {
        if (PlaybackSlider is null)
            return;

        // IsMoveToPointEnabled marks the preview click handled, so the XAML
        // instance handlers would miss it. Listen with HandledEventsToo.
        PlaybackSlider.AddHandler(
            PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(PlaybackSlider_PreviewMouseDown),
            handledEventsToo: true);
        PlaybackSlider.AddHandler(
            PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler(PlaybackSlider_PreviewMouseUp),
            handledEventsToo: true);
        PlaybackSlider.MouseMove += PlaybackSlider_MouseMove;
    }

    private void PlaybackSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || PlaybackSlider is null)
            return;

        _playbackSliderDragging = true;
        _playbackResumeAfterScrub = _playback.IsPlaying;
        if (_playback.IsPlaying)
        {
            _playback.Pause();
            _playbackTimer.Stop();
            TrackMapPanelControl.Finish3DCursorAnimation();
        }

        ApplyPlaybackSliderPoint();
        if (!PlaybackSlider.IsMouseCaptured)
            PlaybackSlider.CaptureMouse();
    }

    private void PlaybackSlider_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_playbackSliderDragging || PlaybackSlider is null || e.LeftButton != MouseButtonState.Pressed)
            return;

        ApplyPlaybackSliderPoint();
    }

    private void PlaybackSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e) =>
        FinishPlaybackScrub();

    private void PlaybackSlider_LostMouseCapture(object sender, MouseEventArgs e) =>
        FinishPlaybackScrub();

    private void FinishPlaybackScrub()
    {
        if (!_playbackSliderDragging)
            return;

        _playbackSliderDragging = false;
        if (PlaybackSlider is not null && PlaybackSlider.IsMouseCaptured)
            PlaybackSlider.ReleaseMouseCapture();

        SeekPlaybackFromSlider();
        ApplyPlaybackCursor();
        if (_playbackResumeAfterScrub && _playback.CanPlay)
        {
            _playback.Play(PlaybackWallMs());
            _playbackTimer.Start();
        }

        _playbackResumeAfterScrub = false;
        RefreshPlaybackBar();
    }

    private void PlaybackSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_playbackUpdatingUi)
            return;

        SeekPlaybackFromSlider();
        ApplyPlaybackCursor();
        RefreshPlaybackBarPosition();
    }

    private void ApplyPlaybackSliderPoint()
    {
        if (PlaybackSlider is null)
            return;
        if (PlaybackSlider.Template?.FindName("PART_Track", PlaybackSlider) is not Track track)
            return;
        if (track.ActualWidth <= 0)
            return;

        // ValueFromPoint is a delta from the current thumb center. Using it after a
        // value change (or on every mouse move before layout) applies the offset
        // twice and the playhead jumps away from the click. Map X absolutely.
        var x = Mouse.GetPosition(track).X;
        var thumbWidth = track.Thumb?.ActualWidth ?? 0;
        var usable = Math.Max(1.0, track.ActualWidth - thumbWidth);
        var t = Math.Clamp((x - thumbWidth / 2.0) / usable, 0, 1);
        if (PlaybackSlider.IsDirectionReversed)
            t = 1 - t;

        PlaybackSlider.Value = PlaybackSlider.Minimum + t * (PlaybackSlider.Maximum - PlaybackSlider.Minimum);
    }

    private void SeekPlaybackFromSlider()
    {
        if (!_playback.CanPlay || PlaybackSlider is null)
            return;

        _playback.SeekToProgress(PlaybackSlider.Value, PlaybackWallMs());
    }

    private void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        // A playing file must not pull the pointer back between drag events.
        if (_cursorSourcePlot?.IsDraggingCursor == true) return;
        _playback.Tick(PlaybackWallMs());
        ApplyPlaybackCursor(animateMap: _playback.IsPlaying);
        RefreshPlaybackBarPosition();
        if (!_playback.IsPlaying)
        {
            _playbackTimer.Stop();
            TrackMapPanelControl.Finish3DCursorAnimation();
            RefreshPlaybackBar();
        }
    }

    private void ApplyPlaybackCursor(bool animateMap = false)
    {
        var sample = _playback.CurrentSample;
        if (sample is null)
            return;

        var xSignal = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        var cursorX = GetPlaybackAxisValue(sample, xSignal);

        _playbackCursorSample = sample;
        _playbackApplying = true;
        try
        {
            var source = _plots.Count > 0 ? _plots[0] : null;
            SetSharedCursor(cursorX, source);
            // Dashboard resolves the exact replay sample; send the map pose only once.
            UpdateNumericDisplay(updateMap: false);
            TrackMapPanelControl.SetCursorSample(
                (_isOfflineMode || _historyOfflineMode) && _offlineFiles.Primary is { IsVisible: false }
                    ? null : sample,
                animateMap: animateMap, nextSample: _playback.NextSample, fraction: _playback.SampleFraction);
        }
        finally
        {
            _playbackApplying = false;
        }
    }

    private void SyncPlaybackFromCursor()
    {
        if (_playbackApplying || !_playback.CanPlay)
            return;

        var xSignal = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        double? cursorX = null;
        foreach (var plot in _plots)
        {
            if (plot.CursorX is double cx)
            {
                cursorX = cx;
                break;
            }
        }

        if (cursorX is not double x ||
            !TryGetPlaybackTimestampFromAxisX(x, xSignal, out var timestamp))
        {
            return;
        }

        _playback.SeekToTimestamp(timestamp, PlaybackWallMs());
        RefreshPlaybackBarPosition();
    }

    /// <summary>
    /// Plot X for the current playback instant. Time / Test Elapsed stay continuous
    /// so the cursor can sit exactly on the clicked time, not the nearest sample.
    /// </summary>
    private double GetPlaybackAxisValue(VehicleSample sample, string xSignal)
    {
        if (string.Equals(xSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
        {
            return DateTimeOffset
                .FromUnixTimeMilliseconds(_playback.CurrentTimestampMs)
                .UtcDateTime
                .ToOADate();
        }

        if (string.Equals(xSignal, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase))
        {
            var elapsedAtSample = GetAxisValue(sample, xSignal);
            return elapsedAtSample + (_playback.CurrentTimestampMs - sample.Timestamp) / 1000.0;
        }

        return GetAxisValue(sample, xSignal);
    }

    private bool TryGetPlaybackTimestampFromAxisX(double cursorX, string xSignal, out long timestamp)
    {
        if (string.Equals(xSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
        {
            var utc = DateTime.SpecifyKind(DateTime.FromOADate(cursorX), DateTimeKind.Utc);
            timestamp = new DateTimeOffset(utc).ToUnixTimeMilliseconds();
            return true;
        }

        if (string.Equals(xSignal, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase))
        {
            var originMs = _playback.StartTimestampMs;
            if (_playback.CurrentSample is { } sample)
            {
                var elapsedAtSample = GetAxisValue(sample, xSignal);
                originMs = sample.Timestamp - (long)Math.Round(elapsedAtSample * 1000.0);
            }

            timestamp = originMs + (long)Math.Round(cursorX * 1000.0);
            return true;
        }

        if (TryGetCursorSample() is { } snapped)
        {
            timestamp = snapped.Timestamp;
            return true;
        }

        timestamp = 0;
        return false;
    }

    private void RefreshPlaybackBar()
    {
        if (PlaybackBar is null)
            return;

        var visible = (_isOfflineMode || _historyOfflineMode) && _playback.CanPlay;
        PlaybackBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (PlaybackPlayButton is not null)
        {
            PlaybackPlayButton.ToolTip = _playback.IsPlaying
                ? Loc.T("Curves.PlaybackPauseTip")
                : Loc.T("Curves.PlaybackPlayTip");
            if (PlaybackPlayIcon is not null)
                PlaybackPlayIcon.Visibility = _playback.IsPlaying ? Visibility.Collapsed : Visibility.Visible;
            if (PlaybackPauseIcon is not null)
                PlaybackPauseIcon.Visibility = _playback.IsPlaying ? Visibility.Visible : Visibility.Collapsed;
        }

        if (PlaybackStopButton is not null)
        {
            PlaybackStopButton.IsEnabled = visible;
            PlaybackStopButton.ToolTip = Loc.T("Curves.PlaybackStopTip");
        }

        if (PlaybackPlayButton is not null)
            PlaybackPlayButton.IsEnabled = visible;

        if (PlaybackSpeedCombo is not null)
            PlaybackSpeedCombo.IsEnabled = visible;
        if (PlaybackSlider is not null)
            PlaybackSlider.IsEnabled = visible;

        RefreshPlaybackBarPosition();
    }

    private void RefreshPlaybackBarPosition()
    {
        if (PlaybackTimeText is not null)
            PlaybackTimeText.Text = _playback.CanPlay
                ? _playback.FormatPositionLabel()
                : "0:00.0 / 0:00.0";

        if (PlaybackSlider is null || _playbackSliderDragging)
            return;

        _playbackUpdatingUi = true;
        try
        {
            PlaybackSlider.Value = _playback.Progress;
        }
        finally
        {
            _playbackUpdatingUi = false;
        }
    }


    /// <summary>
    /// Track Map 点选轨迹点 → 同步曲线光标、Dashboard、车辆标记。
    /// </summary>
    private void ApplyCursorFromTrackSample(VehicleSample sample, int trackIndex)
    {
        // 点到某条轨迹时，切换 Dashboard 到对应线下文件
        if (_isOfflineMode &&
            trackIndex >= 0 &&
            trackIndex < _offlineFiles.Count)
        {
            var file = _offlineFiles.Files[trackIndex];
            if (_offlineFiles.Selected?.Id != file.Id)
            {
                _offlineFiles.Select(file.Id);
                _sampleHistory.Clear();
                _latestSample = file.Samples.Count > 0 ? file.Samples[^1] : null;
                RebuildOfflineFileChips();
                RefreshAllPlots(force: true);
            }
        }

        var selectedXSignal =
            XAxisSelector.SelectedValue is string xSignal
                ? xSignal
                : ChannelIds.AxisTime;

        var cursorX = IsCompareModeActive
            ? GetCompareAxisValueForMapSample(sample, trackIndex, selectedXSignal)
            : GetAxisValue(sample, selectedXSignal);

        var source = _plots.Count > 0 ? _plots[0] : null;
        SetSharedCursor(cursorX, source);

        // 立刻刷新 Dashboard + 地图标记（不等下一帧 UI 定时器）
        DashboardPanelControl.SetValues(
            speedKph: sample.SpeedKph,
            longitudinalAcceleration: sample.LongitudinalAcceleration,
            lateralAcceleration: sample.LateralAcceleration,
            yawRate: sample.YawRate,
            steeringAngleDeg: 0.0,
            cursorFrozen: true);

        TrackMapPanelControl.SetCursorSample(sample);
    }

    /// <summary>
    /// Compare plots use a lap-relative X axis. A map click supplies an absolute
    /// sample, so translate it through the matching checked lap before moving
    /// the shared plot cursor. Otherwise the cursor lands outside the overlaid
    /// 0..lap-duration/distance range and appears not to respond.
    /// </summary>
    private double GetCompareAxisValueForMapSample(
        VehicleSample sample,
        int trackIndex,
        string xSignal)
    {
        Guid? sourceFileId = null;
        if (_isOfflineMode && trackIndex >= 0 && trackIndex < _offlineFiles.Count)
            sourceFileId = _offlineFiles.Files[trackIndex].Id;

        AnnotatedTestRun? matchedRun = null;
        var matchedIndex = -1;
        var bestTimestampDelta = long.MaxValue;
        foreach (var annotated in _compareRuns)
        {
            if (sourceFileId is Guid id && annotated.SourceFileId is Guid runId && id != runId)
                continue;

            var samples = annotated.Samples;
            if (samples.Count == 0)
                continue;
            var start = Math.Clamp(annotated.Result.StartSampleIndex, 0, samples.Count - 1);
            var end = Math.Clamp(annotated.Result.EndSampleIndex, 0, samples.Count - 1);
            if (end < start)
                (start, end) = (end, start);

            for (var i = start; i <= end; i++)
            {
                if (ReferenceEquals(samples[i], sample))
                    return GetRelativeCompareAxisValue(annotated, i, xSignal);

                var delta = Math.Abs(samples[i].Timestamp - sample.Timestamp);
                if (delta >= bestTimestampDelta)
                    continue;
                bestTimestampDelta = delta;
                matchedRun = annotated;
                matchedIndex = i;
            }
        }

        return matchedRun is not null && matchedIndex >= 0
            ? GetRelativeCompareAxisValue(matchedRun, matchedIndex, xSignal)
            : GetAxisValue(sample, xSignal);
    }

    private static double GetRelativeCompareAxisValue(
        AnnotatedTestRun annotated,
        int sampleIndex,
        string xSignal)
    {
        var samples = annotated.Samples;
        var start = Math.Clamp(annotated.Result.StartSampleIndex, 0, samples.Count - 1);
        sampleIndex = Math.Clamp(sampleIndex, start, samples.Count - 1);
        if (string.Equals(xSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
            return (samples[sampleIndex].Timestamp - annotated.Result.StartTimestampMs) / 1000.0;

        var value = GetSignalValue(samples[sampleIndex], xSignal);
        var relativeNumeric = string.Equals(xSignal, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase)
            || string.Equals(xSignal, ChannelIds.DistanceTraveled, StringComparison.OrdinalIgnoreCase);
        return relativeNumeric ? value - GetSignalValue(samples[start], xSignal) : value;
    }


    private static double? GetPlotMouseX(
        ScottPlot.WPF.WpfPlot wpfPlot,
        MouseEventArgs e)
    {
        try
        {
            var pos = e.GetPosition(wpfPlot);
            if (PlotViewport.TryGet(wpfPlot, wpfPlot, out var view))
                return view.UnprojectX(pos.X);
            var pixel = new ScottPlot.Pixel(
                (float)(pos.X * wpfPlot.DisplayScale),
                (float)(pos.Y * wpfPlot.DisplayScale));
            return wpfPlot.Plot.GetCoordinates(pixel).X;
        }
        catch
        {
            return null;
        }
    }


    /// <summary>
    /// 在 Clear + DateTimeTicksBottom 之后应用轴范围。
    /// Auto 勾选：按数据；未勾选：绝不从数据重算，沿用 Locked / previous。
    /// </summary>
    private void ApplyAxisLimitsAfterRebuild(
        PlotDefinition plot,
        ScottPlot.Plot scottPlot,
        double[] xs,
        double minY,
        double maxY,
        ScottPlot.AxisLimits previousLimits)
    {
        var autoX =
            XAxisAutoScaleCheckBox.IsChecked == true;
        var autoY =
            plot.AutoScaleY;

        double left;
        double right;
        double bottom;
        double top;

        if (autoX)
        {
            var minX = xs.Min();
            var maxX = xs.Max();
            if (maxX <= minX)
                maxX = minX + 1;

            var xPadding = (maxX - minX) * 0.02;
            if (xPadding <= 0)
                xPadding = 1;

            left = minX - xPadding;
            right = maxX + xPadding;
        }
        else
        {
            // Auto X 关闭：不从数据重算
            left = previousLimits.Left;
            right = previousLimits.Right;

            // 防御：无效范围时退回数据（仅首次/损坏状态）
            if (double.IsInfinity(left) ||
                double.IsInfinity(right) ||
                double.IsNaN(left) ||
                double.IsNaN(right) ||
                right <= left)
            {
                var minX = xs.Min();
                var maxX = xs.Max();
                if (maxX <= minX)
                    maxX = minX + 1;
                var xPadding = (maxX - minX) * 0.02;
                if (xPadding <= 0)
                    xPadding = 1;
                left = minX - xPadding;
                right = maxX + xPadding;
            }
        }

        if (autoY)
        {
            if (maxY <= minY)
                maxY = minY + 1;

            var yPadding = (maxY - minY) * 0.05;
            if (yPadding <= 0)
                yPadding = 1;

            bottom = minY - yPadding;
            top = maxY + yPadding;
        }
        else
        {
            // Auto Y 关闭：不从数据重算
            bottom = previousLimits.Bottom;
            top = previousLimits.Top;

            if (double.IsInfinity(bottom) ||
                double.IsInfinity(top) ||
                double.IsNaN(bottom) ||
                double.IsNaN(top) ||
                top <= bottom)
            {
                if (maxY <= minY)
                    maxY = minY + 1;
                var yPadding = (maxY - minY) * 0.05;
                if (yPadding <= 0)
                    yPadding = 1;
                bottom = minY - yPadding;
                top = maxY + yPadding;
            }
        }

        scottPlot.Axes.SetLimits(left, right, bottom, top);
        plot.DataRange = (left, right);

        // Auto 全关时锁定当前范围，供下一帧 10Hz Refresh 使用
        if (!autoX && !autoY)
        {
            plot.LockedLimits =
                scottPlot.Axes.GetLimits();
        }
        else if (autoX && autoY)
        {
            plot.LockedLimits = null;
        }
        else
        {
            // 单轴 Auto：仍保存当前完整范围，关闭那一轴时用
            plot.LockedLimits =
                scottPlot.Axes.GetLimits();
        }
    }


    private void ApplyDateTimeAxisIfNeeded(
        PlotDefinition plot,
        string selectedXSignal)
    {
        if (plot.WpfPlot is null)
            return;

        if (string.Equals(selectedXSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
        {
            var axis =
                plot.WpfPlot.Plot.Axes.DateTimeTicksBottom();

            if (axis.TickGenerator is
                ScottPlot.TickGenerators.DateTimeAutomatic tickGen)
            {
                tickGen.LabelFormatter = FormatBeijingTickLabel;
            }
        }
        else if (string.Equals(selectedXSignal, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase))
        {
            ApplyElapsedTimeAxis(plot, "Curves.ElapsedAxis");
        }
        else
        {
            // Leaving Time: DateTimeTicksBottom() replaced Bottom with DateTimeXAxis.
            // Only swapping TickGenerator to NumericAutomatic throws
            // "Date axis must have a ITickGenerator generator" on render and exits the app
            // (Time → Test Elapsed / Distance). Fully restore a numeric bottom axis.
            plot.WpfPlot.Plot.Axes.NumericTicksBottom();
        }

        // DateTimeTicksBottom 会把刻度字重置成黑色，必须再刷浅色
        // Replacing the ScottPlot axis also replaces its label.
        if (plot.WpfPlot.Plot.Axes.Bottom.TickGenerator is not ElapsedTimeTickGenerator)
            plot.WpfPlot.Plot.XLabel(GetAxisLabel(selectedXSignal));
        ApplyAxisLabelColors(plot.WpfPlot.Plot);
    }


    private static void ApplyElapsedTimeAxis(PlotDefinition plot, string labelKey)
    {
        if (plot.WpfPlot is null)
            return;
        var scottPlot = plot.WpfPlot.Plot;
        // Restore the complete numeric axis when entering from absolute Time mode.
        scottPlot.Axes.NumericTicksBottom();
        scottPlot.Axes.Bottom.TickGenerator = new ElapsedTimeTickGenerator(
            pattern => scottPlot.XLabel(Loc.T(labelKey, pattern)));
        var limits = scottPlot.Axes.GetLimits();
        scottPlot.XLabel(Loc.T(labelKey,
            ElapsedTimeAxisFormat.ForRange(limits.Left, limits.Right, double.NaN).Pattern));
        ApplyAxisLabelColors(scottPlot);
    }


    private static string FormatBeijingTickLabel(DateTime dt)
    {
        // OADate 按 UTC 存；刻度显示为北京时间
        var utc = DateTime.SpecifyKind(dt, DateTimeKind.Utc);

        // 旧秒表时间戳会落在 1970；显示为经过时间，避免误导
        if (utc.Year < 2000)
        {
            var elapsedMs = (long)Math.Round(
                (utc - DateTime.UnixEpoch).TotalMilliseconds);
            if (elapsedMs < 0)
                elapsedMs = 0;
            var ts = TimeSpan.FromMilliseconds(elapsedMs);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}h{ts.Minutes:D2}m"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }

        var beijing =
            TimeZoneInfo.ConvertTimeFromUtc(utc, BeijingTimeZone);

        if (beijing.Hour == 0 &&
            beijing.Minute == 0 &&
            beijing.Second == 0)
        {
            return beijing.ToString("MM-dd");
        }

        if (beijing.Second == 0)
            return beijing.ToString("HH:mm");

        return beijing.ToString("HH:mm:ss");
    }


    private static string[] RunAnnotationPalette =>
    [
        "#3FBF6F", "#4A9FD8", "#C06AD8", "#E08A4A",
        "#5AC8C8", "#E05252", "#D8D84A", ThemeBrushes.Hex("AccentBrush", "#C8A34A")
    ];

    private void OnTestResultsAnnotated(IReadOnlyList<AnnotatedTestRun> runs)
    {
        _annotatedRuns = runs ?? Array.Empty<AnnotatedTestRun>();
        _selectedAnnotatedRun = _annotatedRuns.Count > 0 ? _annotatedRuns[0].RunNumber : null;
        DashboardPanelControl.ApplyTestResults(_annotatedRuns, _selectedAnnotatedRun);
        // Fresh compute clears compare checks until user re-checks.
        if (_compareRuns.Count > 0 && _compareRuns.All(c => _annotatedRuns.Any(a => a.RunNumber == c.RunNumber)))
        {
            // keep compare if still present
        }
        else
        {
            _compareRuns = Array.Empty<AnnotatedTestRun>();
        }
        ApplyRunAnnotationsToUi();
        RefreshAllPlotsForCompareMode();
    }

    private void OnTestResultRunSelected(int? runNumber)
    {
        _selectedAnnotatedRun = runNumber;
        DashboardPanelControl.ApplyTestResults(_annotatedRuns, _selectedAnnotatedRun);
        ApplyRunAnnotationsToUi();
    }

    private void OnTestResultCheckedRunsChanged(IReadOnlyList<AnnotatedTestRun> checkedRuns)
    {
        var wasCompare = _compareRuns.Count >= 2;
        _compareRuns = checkedRuns ?? Array.Empty<AnnotatedTestRun>();
        var nowCompare = _compareRuns.Count >= 2;

        // Compare uses run-relative seconds; normal mode uses absolute/elapsed axes.
        // Drop locked limits whenever compare mode toggles so the first view can autofit.
        if (wasCompare != nowCompare)
        {
            foreach (var plot in _plots)
            {
                plot.LockedLimits = null;
                if (!nowCompare && plot.WpfPlot is not null)
                    ClearCompareEdgeLegend(plot.WpfPlot.Plot);
            }
        }

        RefreshAllPlotsForCompareMode();
        ApplyRunAnnotationsToUi();
    }

    private void RefreshAllPlotsForCompareMode()
    {
        UpdateFollowMinuteAvailability();
        _forcePlotRebuild = true;
        var history = GetHistorySnapshot();
        foreach (var plot in _plots)
            RefreshPlot(plot, history);
        AlignCurveRanges();
    }

    private bool IsCompareModeActive => _compareRuns.Count >= 2;

    private bool IsRunVisible(AnnotatedTestRun run) =>
        !(_isOfflineMode || _historyOfflineMode)
        || run.SourceFileId is not Guid id
        || _offlineFiles.Files.FirstOrDefault(file => file.Id == id)?.IsVisible != false;

    private IReadOnlyList<AnnotatedTestRun> GetVisibleRuns(IReadOnlyList<AnnotatedTestRun> runs)
    {
        if (!(_isOfflineMode || _historyOfflineMode) || _offlineFiles.VisibleCount == _offlineFiles.Count)
            return runs;
        if (_visibleRunCache.TryGetValue(runs, out var cached))
            return cached;
        if (_visibleRunCache.Count >= 2)
            _visibleRunCache.Clear();
        var visible = runs.Where(IsRunVisible).ToArray();
        IReadOnlyList<AnnotatedTestRun> result = visible.Length == runs.Count ? runs : visible;
        _visibleRunCache[runs] = result;
        return result;
    }

    private int? VisibleSelectedRunNumber => _selectedAnnotatedRun is int number
        && _annotatedRuns.Any(run => run.RunNumber == number && IsRunVisible(run))
            ? number : null;

    private void ApplyRunAnnotationsToUi()
    {
        foreach (var plot in _plots)
        {
            ApplyPlotOverlays(plot);
            plot.WpfPlot?.Refresh();
        }

        // Map: when comparing, highlight checked runs; else all annotated with focus.
        var mapRuns = IsCompareModeActive ? _compareRuns : _annotatedRuns;
        TrackMapPanelControl.SetRunHighlights(GetVisibleRuns(mapRuns), VisibleSelectedRunNumber);
    }

    private void DrawCompareOverlay(
        PlotDefinition plot,
        ScottPlot.Plot scottPlot,
        List<ChannelDefinition> selectedChannels,
        ScottPlot.AxisLimits previousLimits)
    {
        if (plot.WpfPlot is null) return;
        ApplyDarkPlotStyle(plot.WpfPlot);
        scottPlot.Title("");
        var xSignal = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        var useTimestampTime = string.Equals(
            xSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase);
        var useRelativeElapsed = string.Equals(
            xSignal, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase);
        var useRelativeDistance = string.Equals(
            xSignal, ChannelIds.DistanceTraveled, StringComparison.OrdinalIgnoreCase);
        var useRelativeNumericAxis = useRelativeElapsed || useRelativeDistance;
        plot.IsTimeAxis = false;
        scottPlot.XLabel(useTimestampTime
            ? "Run time (s)"
            : useRelativeElapsed
                ? "Lap elapsed (s)"
            : useRelativeDistance
                ? (Loc.Language == Loc.ZhCn ? "单圈距离 (m)" : "Lap distance (m)")
                : GetAxisLabel(xSignal));
        scottPlot.YLabel("Value");

        if (useTimestampTime || useRelativeElapsed)
            ApplyElapsedTimeAxis(plot, useTimestampTime ? "Curves.RunTimeAxis" : "Curves.LapElapsedAxis");
        else
        {
            scottPlot.Axes.NumericTicksBottom();
            scottPlot.XLabel(useRelativeDistance
                ? (Loc.Language == Loc.ZhCn ? "单圈距离 (m)" : "Lap distance (m)")
                : GetAxisLabel(xSignal));
            ApplyAxisLabelColors(scottPlot);
        }

        double minY = double.MaxValue;
        double maxY = double.MinValue;
        double minX = double.MaxValue;
        double maxX = 0;

        var channels = selectedChannels.Count > 0
            ? selectedChannels
            : new List<ChannelDefinition>
            {
                new ChannelDefinition { ChannelId = ChannelIds.Velocity }
            };

        foreach (var annotated in _compareRuns.Where(IsRunVisible))
        {
            var run = annotated.Result;
            var samples = annotated.Samples;
            if (samples.Count < 2)
                continue;

            var i0 = Math.Clamp(run.StartSampleIndex, 0, samples.Count - 1);
            var i1 = Math.Clamp(run.EndSampleIndex, 0, samples.Count - 1);
            if (i1 < i0)
                (i0, i1) = (i1, i0);

            var xOrigin = useRelativeNumericAxis
                ? GetSignalValue(samples[i0], xSignal)
                : 0.0;
            var colorHex = string.IsNullOrWhiteSpace(annotated.ColorHex)
                ? RunAnnotationPalette[(run.RunNumber - 1) % RunAnnotationPalette.Length]
                : annotated.ColorHex;

            foreach (var channel in channels)
            {
                var xs = new List<double>();
                var ys = new List<double>();
                for (var i = i0; i <= i1; i++)
                {
                    var x = useTimestampTime
                        ? (samples[i].Timestamp - run.StartTimestampMs) / 1000.0
                        : GetSignalValue(samples[i], xSignal) - (useRelativeNumericAxis ? xOrigin : 0.0);
                    var y = GetSignalValue(samples[i], channel.ChannelId);
                    if (double.IsNaN(y) || double.IsInfinity(y))
                        continue;
                    xs.Add(x);
                    ys.Add(y);
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                }

                if (xs.Count < 2)
                    continue;

                var scatter = scottPlot.Add.Scatter(xs.ToArray(), ys.ToArray());
                scatter.Color = ScottPlot.Color.FromHex(colorHex);
                scatter.LinePattern = CurveInk.Pattern(channels.IndexOf(channel));
                scatter.LineWidth = 2f;
                scatter.MarkerSize = 0;
                var chName = GetSignalDisplayName(channel.ChannelId);
                var src = string.IsNullOrWhiteSpace(annotated.SourceLabel) ? "file" : annotated.SourceLabel;
                scatter.LegendText = $"{src} · Run {run.RunNumber} · {chName}";
            }
        }

        if (minY > maxY)
        {
            minY = 0;
            maxY = 1;
        }

        // Legend outside the data area (right edge) so it never covers traces.
        // Remove prior LegendPanels — Clear() does not, and rebuilds would stack them.
        ApplyCompareEdgeLegend(scottPlot);
        UpdateLegendSpace(plot);

        // Respect Auto X/Y + LockedLimits (same as normal mode). Never force-fit every frame.
        if (minX > maxX)
        {
            minX = 0;
            maxX = 0.1;
        }
        var limitXs = new[]
        {
            useTimestampTime || useRelativeNumericAxis ? Math.Min(0, minX) : minX,
            maxX > minX ? maxX : minX + 0.1
        };
        ApplyAxisLimitsAfterRebuild(plot, scottPlot, limitXs, minY, maxY, previousLimits);

        plot.LastXs = Array.Empty<double>();
        plot.LastSamples = Array.Empty<VehicleSample>();
        plot.LastChannelSeries.Clear();
    }

    /// <summary>
    /// Place compare legend on the figure's right edge (outside data area).
    /// </summary>
    private static void UpdateLegendSpace(PlotDefinition plot)
    {
        if (plot.WpfPlot is not { } view) return;
        foreach (var legend in view.Plot.Axes.GetPanels().OfType<ScottPlot.Panels.LegendPanel>())
        {
            // Never take the entire plot away when docking in a narrow column.
            legend.IsVisible = view.ActualWidth >= 480;
            if (plot.RailTitle != null)
                plot.RailTitle.ToolTip = string.Join("\n", view.Plot.GetPlottables()
                    .OfType<ScottPlot.Plottables.Scatter>().Select(line => line.LegendText));
        }
    }

    private static void ApplyCompareEdgeLegend(ScottPlot.Plot scottPlot)
    {
        foreach (var panel in scottPlot.Axes.GetPanels())
        {
            if (panel is ScottPlot.Panels.LegendPanel legendPanel)
                scottPlot.Axes.Remove(legendPanel);
        }

        scottPlot.HideLegend();
        var legend = scottPlot.ShowLegend(ScottPlot.Edge.Right);
        // Different channel names must not shift the time grid between compare rows.
        legend.MinimumSize = legend.MaximumSize = 205;
        legend.Legend.FontSize = 10;
        legend.Legend.FontColor = ThemeBrushes.ScottPlot("TextBright", "#C3CBD8");
        legend.Legend.BackgroundColor = ThemeBrushes.ScottPlot("PanelBackground", "#12171E").WithAlpha(0.88);
        legend.Legend.OutlineColor = ThemeBrushes.ScottPlot("BorderBrushSoft", "#1E2530");
        legend.Legend.ShadowColor = ScottPlot.Colors.Transparent;
    }

    /// <summary>
    /// Drop edge legend panels when leaving compare so normal in-plot legend returns.
    /// </summary>
    private static void ClearCompareEdgeLegend(ScottPlot.Plot scottPlot)
    {
        foreach (var panel in scottPlot.Axes.GetPanels())
        {
            if (panel is ScottPlot.Panels.LegendPanel legendPanel)
                scottPlot.Axes.Remove(legendPanel);
        }
    }

    private void DrawRunAnnotationsOnPlot(PlotDefinition plot, ScottPlot.Plot scottPlot)
    {
        if (IsCompareModeActive)
            return; // compare mode draws normalized overlays in RefreshPlot

        if (_annotatedRuns.Count == 0)
            return;

        var xSignal = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;

        foreach (var annotated in _annotatedRuns.Where(IsRunVisible))
        {
            var run = annotated.Result;
            if (!TryGetRunAxisRange(annotated, xSignal, out var left, out var right))
                continue;

            var colorHex = string.IsNullOrWhiteSpace(annotated.ColorHex)
                ? RunAnnotationPalette[(run.RunNumber - 1) % RunAnnotationPalette.Length]
                : annotated.ColorHex;
            var selected = _selectedAnnotatedRun is int sel && sel == run.RunNumber;
            var dim = _selectedAnnotatedRun is not null && !selected;
            var fillAlpha = selected ? 0.28 : (dim ? 0.08 : 0.16);
            var lineAlpha = selected ? 0.95 : (dim ? 0.35 : 0.65);

            var span = scottPlot.Add.HorizontalSpan(left, right);
            span.FillColor = ScottPlot.Color.FromHex(colorHex).WithAlpha(fillAlpha);
            span.LineColor = ScottPlot.Color.FromHex(colorHex).WithAlpha(lineAlpha);
            span.LineWidth = selected ? 2 : 1;

            if (!selected)
                continue;

            var v1 = scottPlot.Add.VerticalLine(left);
            v1.LineColor = ScottPlot.Color.FromHex(colorHex);
            v1.LineWidth = 1.5f;
            v1.LinePattern = ScottPlot.LinePattern.DenselyDashed;

            var v2 = scottPlot.Add.VerticalLine(right);
            v2.LineColor = ScottPlot.Color.FromHex(colorHex);
            v2.LineWidth = 1.5f;
            v2.LinePattern = ScottPlot.LinePattern.DenselyDashed;

            // A selected trial already has its detail in the results pane.
            if (plot != _plots.FirstOrDefault()) continue;
            var labelText = string.IsNullOrWhiteSpace(annotated.SourceLabel)
                ? $"Run {run.RunNumber}"
                : $"{annotated.SourceLabel} · Run {run.RunNumber}";
            var label = scottPlot.Add.Annotation(labelText, ScottPlot.Alignment.UpperRight);
            label.LabelFontSize = 14;
            label.LabelFontColor = ScottPlot.Color.FromHex(colorHex);
            label.LabelBackgroundColor = ThemeBrushes.ScottPlot("CardBackground").WithAlpha(0.7);
            label.LabelBorderColor = ScottPlot.Color.FromHex(colorHex);
            label.OffsetX = 10;
            label.OffsetY = 8;
        }
    }

    private bool TryGetRunAxisRange(
        AnnotatedTestRun annotated,
        string xSignal,
        out double left,
        out double right)
    {
        left = 0;
        right = 0;
        var samples = annotated.Samples;
        var n = samples.Count;
        if (n == 0)
            return false;

        var run = annotated.Result;
        var i0 = Math.Clamp(run.StartSampleIndex, 0, n - 1);
        var i1 = Math.Clamp(run.EndSampleIndex, 0, n - 1);
        left = GetAxisValue(samples[i0], xSignal);
        right = GetAxisValue(samples[i1], xSignal);
        if (right < left)
            (left, right) = (right, left);
        return Math.Abs(right - left) > 1e-12;
    }

    private void ApplyPlotOverlays(PlotDefinition plot)
    {
        if (plot.WpfPlot is null)
            return;

        var scottPlot = plot.WpfPlot.Plot;

        // 清掉旧的交互层（曲线本身在 RefreshPlot 里重建；
        // 这里在 Clear 之后调用时图上还没有 overlay）
        // 若被 Mouse 事件单独调用，需先移除旧 overlay。
        RemovePlotOverlays(scottPlot);

        DrawRunAnnotationsOnPlot(plot, scottPlot);
        DrawKmlEditMarks(plot, scottPlot);
        DrawGateLinesOnPlot(plot, scottPlot);

        // Region markers remain visible after the yellow cursor moves away.
        if (plot.SelectionX1 is double marker1)
        {
            var line = scottPlot.Add.VerticalLine(marker1);
            line.LineColor = ThemeBrushes.ScottPlot("SuccessBrush");
            line.LineWidth = 1.5f;
        }
        if (plot.SelectionX2 is double marker2 &&
            (plot.SelectionX1 is not double marker1Value || Math.Abs(marker2 - marker1Value) > 1e-12))
        {
            var line = scottPlot.Add.VerticalLine(marker2);
            line.LineColor = ThemeBrushes.ScottPlot("SuccessBrush");
            line.LineWidth = 1.5f;
        }

        // 横向选区高亮（X 方向）
        if (plot.SelectionX1 is double sx1 &&
            plot.SelectionX2 is double sx2 &&
            Math.Abs(sx2 - sx1) > 1e-12)
        {
            var left = Math.Min(sx1, sx2);
            var right = Math.Max(sx1, sx2);
            var span = scottPlot.Add.HorizontalSpan(left, right);
            span.FillColor =
                ThemeBrushes.ScottPlot("AccentBrush").WithAlpha(0.16);
            span.LineColor =
                ThemeBrushes.ScottPlot("AccentBrush").WithAlpha(0.55);
            span.LineWidth = 1;

            if (!string.IsNullOrEmpty(plot.MeasureText))
            {
                var manno = scottPlot.Add.Annotation(
                    plot.MeasureText,
                    ScottPlot.Alignment.LowerLeft);
                manno.LabelFontSize = 13;
                manno.LabelFontColor = ThemeBrushes.ScottPlot("AccentBrush");
                manno.LabelBackgroundColor =
                    ThemeBrushes.ScottPlot("CardBackground").WithAlpha(0.78);
                manno.LabelBorderColor = ThemeBrushes.ScottPlot("BorderBrushSoft");
                manno.OffsetX = 10;
                manno.OffsetY = 10;
            }
        }

        UpdateCurveCursor(plot);
    }

    private void UpdateCurveCursor(PlotDefinition plot)
    {
        var x = plot.CursorX;
        var y = UpdateRailValue(plot, x);
        var readout = x.HasValue && plot.LastChannelSeries.Count > 1
            ? BuildCursorReadout(plot, x.Value) : null;
        plot.CursorLayer?.Update(x, IsCompareModeActive ? null : y,
            plot.RailInk is { Length: > 0 } ? plot.RailValue?.Foreground : null, readout);
    }

    private void PublishCursorAxis(PlotDefinition plot)
    {
        if (plot.WpfPlot is not { } view) return;
        var x = IsCompareModeActive ? null : plot.CursorX;
        var label = "";
        if (x is double value)
        {
            if (view.Plot.Axes.Bottom.TickGenerator is ElapsedTimeTickGenerator)
            {
                var limits = view.Plot.Axes.GetLimits();
                label = ElapsedTimeAxisFormat.ForCursorBadge(limits.Left, limits.Right).Format(value);
            }
            else
                label = FormatAxisValue(value, plot).Replace("X = ", "").Split(" (")[0];
        }
        SharedXAxis.Publish(view, x, label);
    }

    private void DrawKmlEditMarks(PlotDefinition plot, ScottPlot.Plot scottPlot)
    {
        if (!TryGetSelectedCutTarget(out var entry, out var kml, out var offline))
            return;
        if (!entry.IsVisible)
            return;

        var xChannel = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        var marks = kml is not null
            ? kml.Marks.Select(m => (m.Id, m.SampleIndex, Selected: kml.SelectedMarkId == m.Id))
            : offline!.Marks.Select(m => (m.Id, m.SampleIndex, Selected: offline.SelectedMarkId == m.Id));
        foreach (var mark in marks)
        {
            if (mark.SampleIndex < 0 || mark.SampleIndex >= entry.Samples.Count)
                continue;
            var x = GetAxisValue(entry.Samples[mark.SampleIndex], xChannel);
            var line = scottPlot.Add.VerticalLine(x);
            line.LineColor = mark.Selected
                ? ThemeBrushes.ScottPlot("AccentBrush")
                : ThemeBrushes.ScottPlot("TextSecondary");
            line.LineWidth = mark.Selected ? 3f : 1.5f;
            line.LinePattern = mark.Selected ? ScottPlot.LinePattern.Solid : ScottPlot.LinePattern.Dashed;
        }
    }



    private void DrawGateLinesOnPlot(PlotDefinition plot, ScottPlot.Plot scottPlot)
    {
        if (GateStore.Instance.Gates.Count == 0)
            return;

        EnsureGateXCache();
        if (_cachedGateXs.Count == 0)
            return;

        var selectedId = GateStore.Instance.SelectedId;
        foreach (var (id, x, colorHex) in _cachedGateXs)
        {
            var line = scottPlot.Add.VerticalLine(x);
            line.LineColor = ScottPlot.Color.FromHex(colorHex);
            line.LineWidth = selectedId == id ? 3.0f : 1.8f;
            line.LinePattern = ScottPlot.LinePattern.Solid;
        }
    }

    private IReadOnlyList<VehicleSample> GetGatePlotSamples()
    {
        return GetHistorySnapshot();
    }

    private static bool TryFindGateCrossingX(
        GateDefinition gate,
        IReadOnlyList<VehicleSample> samples,
        string xChannel,
        int firstPair,
        out double x, out int pending)
    {
        x = 0;
        pending = -1;
        for (var i = firstPair; i < samples.Count; i++)
        {
            var a = samples[i - 1];
            var b = samples[i];
            if (!GateCrossing.TryCrossPair(gate, samples, i, out var t, out var confirmedAt))
            {
                if (confirmedAt >= 0) continue;
                pending = i;
                return false;
            }
            var xa = GetAxisValue(a, xChannel);
            var xb = GetAxisValue(b, xChannel);
            if (!double.IsFinite(xa) || !double.IsFinite(xb))
                continue;
            x = xa + (xb - xa) * t;
            return true;
        }
        return false;
    }

    private void AddGateAtCursorButton_Click(object sender, RoutedEventArgs e)
    {
        var cursorX = _plots.Select(p => p.CursorX).FirstOrDefault(x => x is not null);
        if (cursorX is not double x)
        {
            MessageBox.Show(
                Loc.T("Curves.AddGateTip"),
                Loc.T("Curves.AddGate"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var samples = GetGatePlotSamples();
        if (samples.Count < 2)
        {
            MessageBox.Show(
                "Need a track with valid GPS first.",
                Loc.T("Curves.AddGate"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var index = FindNearestSampleIndex(samples, x);
        var sample = samples[index];
        if (!Controls.TrackProjection.IsValidGps(sample))
        {
            MessageBox.Show(
                "Cursor sample has no valid GPS.",
                Loc.T("Curves.AddGate"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var heading = Controls.GatePlacement.EstimateHeading(samples, index);

        GateStore.Instance.Add(new GateDefinition
        {
            Name = "",
            Latitude = sample.Latitude,
            Longitude = sample.Longitude,
            WidthMeters = 20,
            HeadingDeg = heading
        });
    }

    private bool TrySelectKmlMarkAtX(
        PlotDefinition plot,
        ScottPlot.WPF.WpfPlot wpfPlot,
        double clickX,
        out double selectedX)
    {
        selectedX = 0;
        if (!TryGetSelectedCutTarget(out var entry, out var kml, out var offline))
            return false;
        var markCount = kml?.Marks.Count ?? offline!.Marks.Count;
        if (markCount == 0)
            return false;

        var xChannel = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        var limits = wpfPlot.Plot.Axes.GetLimits();
        var tolerance = Math.Abs(limits.Right - limits.Left) * 8 / Math.Max(1, wpfPlot.ActualWidth);
        Guid? nearestId = null;
        var nearestDistance = double.PositiveInfinity;
        var marks = kml is not null
            ? kml.Marks.Select(m => (m.Id, m.SampleIndex))
            : offline!.Marks.Select(m => (m.Id, m.SampleIndex));
        foreach (var mark in marks)
        {
            if (mark.SampleIndex < 0 || mark.SampleIndex >= entry.Samples.Count)
                continue;
            var markX = GetAxisValue(entry.Samples[mark.SampleIndex], xChannel);
            var distance = Math.Abs(markX - clickX);
            if (distance < nearestDistance)
            {
                nearestId = mark.Id;
                nearestDistance = distance;
                selectedX = markX;
            }
        }

        if (nearestId is null || nearestDistance > tolerance)
            return false;
        if (kml is not null) kml.SelectMark(nearestId.Value);
        else offline!.SelectMark(nearestId.Value);
        UpdateKmlEditUi();
        return true;
    }



    private static void RemovePlotOverlays(ScottPlot.Plot scottPlot)
    {
        // RefreshPlot 每次 Clear() 后没有旧 overlay；
        // 鼠标拖动时需要去掉上一帧自己加的 span/line/annotation。
        var toRemove = scottPlot.GetPlottables()
            .Where(p =>
                p is ScottPlot.Plottables.VerticalLine
                    or ScottPlot.Plottables.HorizontalSpan
                    or ScottPlot.Plottables.Annotation)
            .ToList();

        foreach (var p in toRemove)
            scottPlot.Remove(p);
    }


    private string BuildCursorReadout(
        PlotDefinition plot,
        double cursorX)
    {
        if (plot.LastXs is null ||
            plot.LastXs.Length == 0 ||
            plot.LastChannelSeries.Count == 0)
        {
            return FormatAxisValue(cursorX, plot);
        }

        var index = FindNearestIndex(plot.LastXs, cursorX);


        var lines = new List<string>();

        foreach (var (signal, ys) in plot.LastChannelSeries)
        {
            if (index < 0 || index >= ys.Length)
                continue;

            var name = GetSignalDisplayName(signal);
            var unit = GetSignalUnit(signal);
            lines.Add($"{name}  {ys[index]:0.###} {unit}");
        }

        return string.Join("\n", lines);
    }


    private static string FormatAxisValue(
        double x,
        PlotDefinition plot)
    {
        if (plot.WpfPlot?.Plot.Axes.Bottom.TickGenerator is ElapsedTimeTickGenerator)
        {
            var limits = plot.WpfPlot.Plot.Axes.GetLimits();
            var format = ElapsedTimeAxisFormat.ForReadout(limits.Left, limits.Right);
            return $"X = {format.Format(x)} ({format.Pattern})";
        }
        if (!plot.IsTimeAxis)
            return $"X = {x:0.###}";

        try
        {
            var utc = DateTime.SpecifyKind(
                DateTime.FromOADate(x),
                DateTimeKind.Utc);

            // 旧 Simulator 用秒表毫秒当 Timestamp，会落在 1970 附近。
            // 墙钟修好后不应再出现；这里仍给出可读回退，避免再显示 1970。
            if (utc.Year < 2000)
            {
                var elapsedMs = (long)Math.Round(
                    (utc - DateTime.UnixEpoch).TotalMilliseconds);
                if (elapsedMs < 0)
                    elapsedMs = 0;
                var ts = TimeSpan.FromMilliseconds(elapsedMs);
                return ts.TotalHours >= 1
                    ? $"{(int)ts.TotalHours}h{ts.Minutes:D2}m{ts.Seconds:D2}s"
                    : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}";
            }

            var beijing =
                TimeZoneInfo.ConvertTimeFromUtc(utc, BeijingTimeZone);
            return beijing.ToString("yyyy-MM-dd HH:mm:ss.fff");
        }
        catch
        {
            return $"X = {x:0.###}";
        }
    }


    private static int FindNearestIndex(
        double[] xs,
        double x)
    {
        if (xs.Length == 1)
            return 0;

        var i = Array.BinarySearch(xs, x);
        if (i >= 0)
            return i;

        i = ~i;
        if (i <= 0)
            return 0;
        if (i >= xs.Length)
            return xs.Length - 1;

        return (x - xs[i - 1]) <= (xs[i] - x)
            ? i - 1
            : i;
    }


    private static double GetAxisValue(
        VehicleSample sample,
        string channelId)
    {
        if (string.Equals(channelId, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
        {
            // UTC 瞬间 → OADate，供 DateTime 轴使用
            var utc =
                DateTimeOffset
                    .FromUnixTimeMilliseconds(sample.Timestamp)
                    .UtcDateTime;
            return utc.ToOADate();
        }

        return GetSignalValue(sample, channelId);
    }


    private static string GetAxisLabel(string channelId)
    {
        if (string.Equals(channelId, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
            return Loc.Language == Loc.ZhCn ? "时间（北京时间）" : "Time (Beijing)";

        var name = ChannelCaption.Text(channelId, GetSignalDisplayName(channelId));
        var unit = GetSignalUnit(channelId);
        return string.IsNullOrEmpty(unit) ? name : $"{name} ({unit})";
    }


    // ============================================================
    // 获取历史数据
    // ============================================================


    private IReadOnlyList<VehicleSample> GetHistorySnapshotForAnalysis()
    {
        var snap = GetHistorySnapshot();
        return MathsEnricher.Apply(snap, MathsChannelStore.Instance.Definitions);
    }

    private void RemergeMathsChannels()
    {
        _offlinePlotXCache.Clear();
        var maths = MathsChannelStore.Instance.Definitions
            .Select(d => (
                d.Id,
                string.IsNullOrWhiteSpace(d.DisplayName) ? d.Id : d.DisplayName,
                d.Unit ?? ""))
            .ToList();
        ChannelRegistry.Instance.SyncMathsChannels(maths);
    }

    private void OnSessionEditRequested()
    {
        var meta = SessionMetadata.Current.Clone();
        if (SessionEditDialog.Show(this, meta) == true)
        {
            SessionMetadata.Current = meta;
            TestResultsPanelControl.RefreshSessionSummary();
        }
    }

    private void OnMathsChanged()
    {
        RemergeMathsChannels();
        RefreshChannelSelectorsFromRegistry();
        RefreshAllPlots(force: true);
    }

    private void UpdateSelectionMeasure(PlotDefinition plot)
    {
        if (plot.SelectionX1 is not double x1 || plot.SelectionX2 is not double x2 ||
            Math.Abs(x2 - x1) < 1e-12)
        {
            plot.MeasureText = null;
            return;
        }

        var xSignal = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        var channelIds = plot.Channels.Select(c => c.ChannelId).Distinct().ToList();
        if (channelIds.Count == 0)
        {
            plot.MeasureText = null;
            return;
        }

        var measures = BuildSelectionMeasures(xSignal, x1, x2, channelIds);
        if (measures.Count == 0)
        {
            plot.MeasureText = null;
            return;
        }

        plot.MeasureText = FormatSelectionMeasures(measures, x1, x2,
            plot.WpfPlot?.Plot.Axes.Bottom.TickGenerator is ElapsedTimeTickGenerator
                ? ElapsedTimeAxisFormat.ForReadout(x1, x2)
                : null);
    }

    private List<(string Label, SelectionMeasure.Result Measure)> BuildSelectionMeasures(
        string xSignal,
        double x1,
        double x2,
        IReadOnlyList<string> channelIds)
    {
        var result = new List<(string, SelectionMeasure.Result)>();

        if (IsCompareModeActive)
        {
            foreach (var run in _compareRuns.Where(IsRunVisible))
            {
                var source = run.Samples;
                if (source.Count == 0)
                    continue;
                var start = Math.Clamp(run.Result.StartSampleIndex, 0, source.Count - 1);
                var end = Math.Clamp(run.Result.EndSampleIndex, start, source.Count - 1);
                var samples = source.Skip(start).Take(end - start + 1).ToList();
                if (samples.Count == 0)
                    continue;
                var origin = string.Equals(xSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase)
                    ? 0.0
                    : GetSignalValue(samples[0], xSignal);
                var relativeNumeric = string.Equals(xSignal, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(xSignal, ChannelIds.DistanceTraveled, StringComparison.OrdinalIgnoreCase);
                double GetX(VehicleSample s) => string.Equals(xSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase)
                    ? (s.Timestamp - run.Result.StartTimestampMs) / 1000.0
                    : GetSignalValue(s, xSignal) - (relativeNumeric ? origin : 0.0);
                var measure = SelectionMeasure.Compute(samples, GetX, x1, x2, channelIds);
                if (measure is not null)
                    result.Add(($"{run.SourceLabel} · Run {run.Result.RunNumber}", measure));
            }
            return result;
        }

        if (_isOfflineMode && _offlineFiles.Count > 0)
        {
            var useElapsedTime = ShouldUseElapsedTimeOverlay(xSignal);
            foreach (var file in _offlineFiles.VisibleFiles)
            {
                var samples = MathsEnricher.Apply(file.Samples, MathsChannelStore.Instance.Definitions);
                if (samples.Count == 0)
                    continue;
                var t0 = samples[0].Timestamp;
                double GetX(VehicleSample s) => useElapsedTime
                    ? (s.Timestamp - t0) / 1000.0
                    : GetAxisValue(s, xSignal);
                var measure = SelectionMeasure.Compute(samples, GetX, x1, x2, channelIds);
                if (measure is not null)
                    result.Add((file.DisplayName, measure));
            }
            return result;
        }

        var history = GetHistorySnapshotForAnalysis();
        var liveMeasure = SelectionMeasure.Compute(
            history, s => GetAxisValue(s, xSignal), x1, x2, channelIds);
        if (liveMeasure is not null)
            result.Add((string.Empty, liveMeasure));
        return result;
    }

    private bool ShouldUseElapsedTimeOverlay(string xSignal)
    {
        // Keep the coordinate convention stable while toggling layer visibility.
        // Visible layers alone determine drawn geometry and automatic bounds.
        if (_offlineFiles.Count <= 1 ||
            !string.Equals(xSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
            return false;
        long min = long.MaxValue;
        long max = long.MinValue;
        foreach (var file in _offlineFiles.Files)
        {
            if (file.Samples.Count < 2)
                continue;
            min = Math.Min(min, Math.Min(file.Samples[0].Timestamp, file.Samples[^1].Timestamp));
            max = Math.Max(max, Math.Max(file.Samples[0].Timestamp, file.Samples[^1].Timestamp));
        }
        return max > min && max - min > 2L * 60 * 60 * 1000;
    }

    private static string FormatSelectionMeasures(
        IReadOnlyList<(string Label, SelectionMeasure.Result Measure)> measures,
        double x1,
        double x2,
        ElapsedTimeAxisFormat? elapsedFormat)
    {
        var range = elapsedFormat is { } format
            ? $"{format.Format(Math.Min(x1, x2))}..{format.Format(Math.Max(x1, x2))} ({format.Pattern})"
            : $"{Math.Min(x1, x2):0.###}..{Math.Max(x1, x2):0.###}";
        var lines = new List<string>
        {
            $"Measure [{range}]"
        };
        var showLabels = measures.Count > 1;
        foreach (var (label, measure) in measures)
        {
            foreach (var stats in measure.Channels)
            {
                var name = ChannelRegistry.Instance.GetDisplayName(stats.ChannelId);
                var prefix = !showLabels || string.IsNullOrWhiteSpace(label) ? name : $"{label} · {name}";
                lines.Add($"{prefix}  min={stats.Min:0.###}  max={stats.Max:0.###}  avg={stats.Avg:0.###}  n={stats.Count}");
            }
        }
        return string.Join("\n", lines);
    }

    private void CopyMeasureToClipboard()
    {
        var text = _cursorSourcePlot?.MeasureText
            ?? _plots.Select(p => p.MeasureText).FirstOrDefault(t => !string.IsNullOrEmpty(t));
        if (string.IsNullOrEmpty(text))
            return;
        try { Clipboard.SetText(text); }
        catch { /* ignore clipboard races */ }
    }

    private IReadOnlyList<VehicleSample> GetHistorySnapshot()
    {
        return ActiveSampleHistory.GetSnapshot(
            _historyOfflineMode || _isOfflineMode, _offlineFiles, _sampleHistory);
    }

    private readonly record struct LivePlotLayer(
        string Id,
        string Label,
        string ColorHex,
        IReadOnlyList<VehicleSample> Samples,
        bool IsFocus);

    private IReadOnlyList<LivePlotLayer> GetLiveVehicleLayers(
        IReadOnlyList<VehicleSample> history)
    {
        if (_isOfflineMode || _historyOfflineMode || history.Count == 0)
            return Array.Empty<LivePlotLayer>();

        if (!UseLiveVehicleLayers()) return Array.Empty<LivePlotLayer>();

        var groups = new Dictionary<string, List<VehicleSample>>(StringComparer.Ordinal);
        foreach (var sample in history)
        {
            var id = string.IsNullOrWhiteSpace(sample.VehicleId)
                ? "_default"
                : sample.VehicleId.Trim();
            if (!groups.TryGetValue(id, out var list))
            {
                list = new List<VehicleSample>();
                groups[id] = list;
            }
            list.Add(sample);
        }

        var roster = _liveRoster.Snapshot();
        var useLayers = roster.Count > 1 || roster.Any(vehicle => !vehicle.IsVisible);
        if (!useLayers && groups.Count <= 1)
            return Array.Empty<LivePlotLayer>();

        var layers = new List<LivePlotLayer>(groups.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vehicle in roster)
        {
            if (!vehicle.IsVisible)
                continue;
            if (!groups.TryGetValue(vehicle.Id, out var samples) || samples.Count < 2)
                continue;
            seen.Add(vehicle.Id);
            layers.Add(new LivePlotLayer(
                vehicle.Id,
                vehicle.Label,
                vehicle.ColorHex,
                samples,
                vehicle.IsFocus));
        }

        foreach (var kv in groups)
        {
            if (seen.Contains(kv.Key) || kv.Value.Count < 2)
                continue;
            layers.Add(new LivePlotLayer(kv.Key, kv.Key, "#C8A34A", kv.Value, false));
        }

        return layers;
    }

    private bool UseLiveVehicleLayers()
    {
        if (_isOfflineMode || _historyOfflineMode)
            return false;
        if (_liveRoster.Count > 1)
            return true;
        return _liveRoster.Snapshot().Any(vehicle => !vehicle.IsVisible);
    }

    private void DrawLiveVehicleOverlay(
        PlotDefinition plot,
        ScottPlot.Plot scottPlot,
        IReadOnlyList<ChannelDefinition> selectedChannels,
        string selectedXSignal,
        ScottPlot.AxisLimits previousLimits,
        IReadOnlyList<LivePlotLayer> layers)
    {
        if (plot.WpfPlot is null) return;
        if (selectedChannels.Count == 0)
        {
            scottPlot.Title($"{plot.Name} - No Channel");
            scottPlot.XLabel(GetAxisLabel(selectedXSignal));
            scottPlot.YLabel("Value");
            ApplyDarkPlotStyle(plot.WpfPlot);
            ApplyDateTimeAxisIfNeeded(plot, selectedXSignal);
            ApplyPlotOverlays(plot);
            return;
        }

        var autoX = XAxisAutoScaleCheckBox.IsChecked == true;
        double minY = double.MaxValue, maxY = double.MinValue;
        double minX = double.MaxValue, maxX = double.MinValue;
        var focus = layers.FirstOrDefault(layer => layer.IsFocus);
        if (focus.Samples is null || focus.Samples.Count == 0)
            focus = layers[0];

        foreach (var layer in layers)
        {
            if (layer.Samples.Count < 2)
                continue;
            var axis = new PlotXAxisData(
                layer.Samples,
                sample => GetAxisValue(sample, selectedXSignal));
            minX = Math.Min(minX, axis.Min);
            maxX = Math.Max(maxX, axis.Max);
            for (var channelIndex = 0; channelIndex < selectedChannels.Count; channelIndex++)
            {
                var channel = selectedChannels[channelIndex];
                var (xs, ys) = axis.BuildSeries(
                    sample => GetSignalValue(sample, channel.ChannelId),
                    previousLimits.Left,
                    previousLimits.Right,
                    autoX);
                foreach (var value in ys)
                {
                    if (!double.IsFinite(value))
                        continue;
                    minY = Math.Min(minY, value);
                    maxY = Math.Max(maxY, value);
                }

                var scatter = scottPlot.Add.Scatter(xs, ys);
                var color = ScottPlot.Color.FromHex(layer.ColorHex);
                scatter.Color = layer.IsFocus ? color : color.WithAlpha(0.55);
                scatter.LegendText =
                    $"{GetSignalDisplayName(channel.ChannelId)} · {layer.Label}";
                scatter.LinePattern = CurveInk.Pattern(channelIndex);
                scatter.LineWidth = layer.IsFocus ? 2.4f : 1.35f;
                scatter.MarkerSize = 0;
            }
        }

        var focusHistory = focus.Samples;
        plot.LastChannelSeries.Clear();
        if (focusHistory.Count >= 2)
        {
            double GetXAt(int index) => GetAxisValue(focusHistory[index], selectedXSignal);
            var (visStart, visEnd) = PlotDownsampler.FindVisibleIndexRange(
                focusHistory.Count,
                GetXAt,
                previousLimits.Left,
                previousLimits.Right,
                useFullRange: autoX);
            if (visEnd - visStart < 2)
            {
                visStart = 0;
                visEnd = focusHistory.Count;
            }

            var primaryChannelId = selectedChannels[0].ChannelId;
            double GetPrimaryY(int index) =>
                GetSignalValue(focusHistory[index], primaryChannelId);
            var indices = PlotDownsampler.BuildDownsampleIndices(
                visStart,
                visEnd,
                GetPrimaryY,
                PlotDownsampler.MaxPlotPoints);
            if (indices.Length >= 2)
            {
                plot.LastXs = PlotDownsampler.ExtractXs(
                    focusHistory,
                    indices,
                    sample => GetAxisValue(sample, selectedXSignal));
                plot.LastSamples = PlotDownsampler.ExtractSamples(focusHistory, indices);
                foreach (var channel in selectedChannels)
                {
                    plot.LastChannelSeries.Add((
                        channel.ChannelId,
                        PlotDownsampler.ExtractYs(
                            focusHistory,
                            indices,
                            sample => GetSignalValue(sample, channel.ChannelId))));
                }
            }
            else
            {
                plot.LastXs = null;
                plot.LastSamples = null;
            }
        }
        else
        {
            plot.LastXs = null;
            plot.LastSamples = null;
        }

        scottPlot.Title("");
        scottPlot.XLabel(GetAxisLabel(selectedXSignal));
        scottPlot.YLabel("Value");
        scottPlot.Legend.IsVisible = true;
        ApplyDarkPlotStyle(plot.WpfPlot);
        ApplyDateTimeAxisIfNeeded(plot, selectedXSignal);
        var limitXs = double.IsFinite(minX) && double.IsFinite(maxX)
            ? new[] { minX, maxX }
            : plot.LastXs ?? Array.Empty<double>();
        ApplyAxisLimitsAfterRebuild(plot, scottPlot, limitXs, minY, maxY, previousLimits);
        ApplyPlotOverlays(plot);
    }

    private IReadOnlyList<SampleSource> GetTestSampleSources()
    {
        if (_isOfflineMode && _offlineFiles.Count > 0)
        {
            return _offlineFiles.Files
                .Select(f => new SampleSource
                {
                    Id = f.Id,
                    Label = f.DisplayName,
                    ColorHex = f.ColorHex,
                    Samples = f.Samples
                })
                .ToList();
        }

        var live = GetHistorySnapshot();
        if (live.Count == 0)
            return Array.Empty<SampleSource>();

        var liveLayers = GetLiveVehicleLayers(live);
        if (UseLiveVehicleLayers())
        {
            return liveLayers
                .Select(layer => new SampleSource
                {
                    Label = layer.Label,
                    ColorHex = layer.ColorHex,
                    Samples = layer.Samples
                })
                .ToList();
        }

        return new[]
        {
            new SampleSource
            {
                Label = "Live",
                ColorHex = ThemeBrushes.Hex("AccentBrush", "#C8A34A"),
                Samples = live
            }
        };
    }



    // ============================================================
    // Signal 数值
    // ============================================================

    private static double GetSignalValue(
        VehicleSample sample,
        string channelId)
    {
        if (string.Equals(channelId, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
            return sample.Timestamp / 1000.0;

        if (sample.Channels.ContainsKey(channelId))
            return sample.Channels[channelId];

        foreach (var def in MathsChannelStore.Instance.Definitions)
        {
            if (!string.Equals(def.Id, channelId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (MathsExpression.TryEvaluate(
                    def.Expression,
                    name => sample.GetChannel(name),
                    out var value,
                    out _))
                return value;
            break;
        }

        return sample.GetChannel(channelId);
    }


    // ============================================================
    // Signal 名称
    // ============================================================

    private static string GetSignalDisplayName(
        string channelId)
    {
        if (string.Equals(channelId, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
            return "Time";

        return ChannelRegistry.Instance.GetDisplayName(channelId);
    }


    // ============================================================
    // Signal 单位
    // ============================================================

    private static string GetSignalUnit(
        string channelId)
    {
        if (string.Equals(channelId, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase))
            return "Beijing";

        return ChannelRegistry.Instance.GetUnit(channelId);
    }


    // ============================================================
    // Reset
    // ============================================================

    private void ResetViewButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        _playbackCursorSample = null;
        XAxisAutoScaleCheckBox.IsChecked =
            true;


        foreach (var plot in _plots)
        {
            plot.AutoScaleY = true;
            plot.CursorX = null;
            plot.SelectionX1 = null;
            plot.SelectionX2 = null;
            plot.IsSelectingRange = false;
        }


        RefreshPlotContainer();

        RefreshAllPlots(force: true);
    }


    // ============================================================
    // 数据源切换（UDP / GSpot）
    // ============================================================

    private async void GSpotButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_isOfflineMode)
            await EnterOnlineModeAsync();

        var roomDefault =
            Environment.GetEnvironmentVariable("CMTS_GSPOT_ROOM")
            ?? "";
        var pwDefault =
            Environment.GetEnvironmentVariable("CMTS_GSPOT_PASSWORD")
            ?? "";
        var cNumDefault =
            Environment.GetEnvironmentVariable("CMTS_GSPOT_CNUM");

        if (!TryPromptGSpotOptions(
                roomDefault,
                pwDefault,
                cNumDefault,
                out var options) ||
            options is null)
        {
            return;
        }

        // 先探测连接；只有真正 Connected 才替换当前数据源。
        // 失败时保留原来的 UDP/GSpot，避免「假成功」把可用源切掉。
        var previous = _dataSourceSession.Current;
        var next = _dataSourceSession.CreateGSpot(options);
        GSpotButton.IsEnabled = false;
        UdpSourceButton.IsEnabled = false;

        try
        {
            await next.StartAsync();

            // StartAsync 立即返回；必须等到 Connected，或首轮失败进入 Reconnecting。
            var connected = await DataSourceSession.WaitForConnectedAsync(
                next,
                TimeSpan.FromSeconds(20));

            if (!connected)
            {
                var err = next.LastError
                          ?? "超时：未能进入 Connected（可能卡在 Connecting/Reconnecting）。";

                try
                {
                    await next.StopAsync();
                }
                catch
                {
                    try { next.Dispose(); } catch { /* ignore */ }
                }

                // previous 从未被停掉
                MessageBox.Show(
                    this,
                    "GSpot 连接失败，已保持原数据源不变。\n\n" +
                    $"房间: {options.RoomId}\n" +
                    $"原因: {err}\n\n" +
                    "请核对房间号/密码；Filter cNum 请先留空。\n" +
                    "并请供应商确认同房间在官方客户端能看到实时数据。",
                    "GSpot",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            // 连接成功：再停旧源、提交切换
            await _dataSourceSession.CommitConnectedAsync(previous, next);
            EnterLiveSourceMode();
            GSpotButton.Content = "GSpot●";

            MessageBox.Show(
                this,
                "GSpot WebSocket 已连接。\n" +
                $"房间: {options.RoomId}\n" +
                "若房间内无在线车辆推流，Rx 仍可能保持 0（事件推送，非固定 100 Hz）。\n" +
                "Lost/OOO 对 GSpot 无意义，显示为 0。",
                "GSpot",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            try
            {
                await next.StopAsync();
            }
            catch
            {
                try { next.Dispose(); } catch { /* ignore */ }
            }

            MessageBox.Show(
                this,
                "GSpot 连接失败，已保持原数据源不变。\n\n" +
                ex.Message,
                "GSpot",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            GSpotButton.IsEnabled = true;
            UdpSourceButton.IsEnabled = true;
        }
    }


    private async void RemoteDeviceButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_isOfflineMode)
            await EnterOnlineModeAsync();

        // Prefill: env vars win when set; else last successful connection from app-preferences.json.
        var saved = AppPreferencesStore.Load().Remote;
        var hostDefault =
            Environment.GetEnvironmentVariable("CMTS_REMOTE_HOST")
            ?? saved?.Host
            ?? "";
        var tokenDefault =
            Environment.GetEnvironmentVariable("CMTS_REMOTE_TOKEN")
            ?? saved?.Token
            ?? "";
        var portDefault =
            Environment.GetEnvironmentVariable("CMTS_REMOTE_PORT")
            ?? (saved is { Port: > 0 and <= 65535 }
                ? saved.Port.ToString()
                : null)
            ?? "8787";
        var pathDefault =
            Environment.GetEnvironmentVariable("CMTS_REMOTE_PATH")
            ?? (string.IsNullOrWhiteSpace(saved?.Path) ? null : saved!.Path)
            ?? "/cmts/v1";

        var maxHz = 100;
        var maxHzEnv = Environment.GetEnvironmentVariable("CMTS_REMOTE_MAX_HZ");
        if (int.TryParse(maxHzEnv, out var parsedMaxHz) && parsedMaxHz > 0)
            maxHz = parsedMaxHz;

        if (!TryPromptRemoteOptions(
                hostDefault,
                portDefault,
                pathDefault,
                tokenDefault,
                maxHz,
                out var optionList) ||
            optionList.Count == 0)
        {
            return;
        }

        if (RemoteDeviceButton is not null)
            RemoteDeviceButton.IsEnabled = false;
        if (GSpotButton is not null)
            GSpotButton.IsEnabled = false;
        if (UdpSourceButton is not null)
            UdpSourceButton.IsEnabled = false;

        var hadRemotes = _dataSourceSession.Remotes.Count > 0;
        var connected = new List<CMTSRemoteDataSource>();
        var failures = new List<string>();

        try
        {
            foreach (var options in optionList)
            {
                if (_dataSourceSession.IsRemoteEndpointAttached(options))
                {
                    failures.Add($"{options.BuildWebSocketUrl()}: already connected");
                    continue;
                }

                var next = _dataSourceSession.CreateRemote(options);
                try
                {
                    await next.StartAsync();
                    var ok = await DataSourceSession.WaitForConnectedAsync(
                        next,
                        TimeSpan.FromSeconds(20));
                    if (!ok)
                    {
                        var err = next.LastError
                                  ?? "Timeout: not Connected (check Android WS server).";
                        try { await next.StopAsync(); }
                        catch
                        {
                            try { next.Dispose(); } catch { /* ignore */ }
                        }

                        failures.Add($"{options.BuildWebSocketUrl()}: {err}");
                        continue;
                    }

                    await _dataSourceSession.AttachConnectedRemoteAsync(next);
                    SaveLastSuccessfulRemoteConnection(options, next.DeviceId, next.DeviceLabel);
                    connected.Add(next);
                }
                catch (Exception ex)
                {
                    try { await next.StopAsync(); }
                    catch
                    {
                        try { next.Dispose(); } catch { /* ignore */ }
                    }

                    failures.Add($"{options.BuildWebSocketUrl()}: {ex.Message}");
                }
            }

            if (connected.Count > 0)
            {
                if (!hadRemotes)
                {
                    EnterLiveSourceMode();
                }
                else
                {
                    HookAllRemoteLiveCurveResets();
                    foreach (var remote in _dataSourceSession.Remotes)
                        ChannelRegistry.Instance.MergeRemoteKeys(remote.SnapshotSeenChannelIds());
                    RefreshChannelSelectorsFromRegistry();
                    RefreshRemoteRecordButtons();
                    UpdateRemoteButtonContent();
                    SeedLiveDevicesFromRemotes();
                    RebuildOfflineFileChips();
                    SyncMultiDeviceLocalRecorders();
                }

                if (GSpotButton is not null)
                    GSpotButton.Content = "GSpot…";

                var lines = connected
                    .Select(r => $"{r.DeviceLabel ?? r.DeviceId ?? "(pending)"}  {r.Endpoint}")
                    .ToList();
                var message =
                    $"Connected {connected.Count} device(s).\n" +
                    string.Join("\n", lines);
                if (failures.Count > 0)
                    message += "\n\nFailed:\n" + string.Join("\n", failures);
                message += "\n\nUse Rec● / Rec■ for remote record.start / record.stop.";

                MessageBox.Show(
                    this,
                    message,
                    "CMTS Remote",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(
                    this,
                    "CMTS Remote connect failed; previous source kept.\n\n" +
                    string.Join("\n", failures) +
                    "\n\nAndroid must serve ws://IP:8787/cmts/v1 (protocol v0.1).",
                    "CMTS Remote",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            if (RemoteDeviceButton is not null)
                RemoteDeviceButton.IsEnabled = true;
            if (GSpotButton is not null)
                GSpotButton.IsEnabled = true;
            if (UdpSourceButton is not null)
                UdpSourceButton.IsEnabled = true;
            RefreshRemoteRecordButtons();
            UpdateRemoteButtonContent();
        }
    }

    private bool _remoteRecordTransition;

    private async void RemoteRecordStartButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_remoteRecordTransition || _multiDeviceRecording.IsClosing) return;
        var remotes = _dataSourceSession.Remotes
            .Where(r => r.State == DataSourceState.Connected)
            .ToList();
        if (remotes.Count == 0)
        {
            MessageBox.Show(
                this,
                "Connect Remote device first.",
                "CMTS Remote",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _remoteRecordTransition = true;
        RefreshRemoteRecordButtons();
        try
        {
            var lines = new List<string>();
            IReadOnlyList<string> localPaths = Array.Empty<string>();
            try
            {
                localPaths = _multiDeviceRecording.Start(
                    remotes
                        .Select(TryGetRemoteIdentity)
                        .Where(id => id is not null)
                        .Select(id => id!.Value));
            }
            catch (AggregateException localEx) when (_multiDeviceRecording.IsRecording)
            {
                lines.Add(Loc.T("Remote.LocalStartFailed", localEx.Message));
                localPaths = _multiDeviceRecording.CurrentFilePaths;
            }

            foreach (var remote in remotes)
            {
                var name = remote.DeviceLabel ?? remote.DeviceId ?? remote.Endpoint;
                try
                {
                    if (!_multiDeviceRecording.HasOpenDevice(remote.DeviceId ?? remote.Options.ExpectedDeviceId))
                    {
                        lines.Add($"{name}: record.start skipped (local file unavailable)");
                        continue;
                    }
                    var status = await remote.StartRecordingAsync();
                    lines.Add($"{name}: record.start → {status.State} ok={status.Ok} fileId={status.FileId ?? "-"}");
                }
                catch (Exception remoteEx)
                {
                    lines.Add($"{name}: record.start failed: {remoteEx.Message}");
                }
            }

            if (localPaths.Count > 0)
            {
                lines.Add("");
                lines.Add(Loc.T("Remote.LocalFiles"));
                lines.AddRange(localPaths);
            }

            MessageBox.Show(
                this,
                string.Join("\n", lines),
                "CMTS Remote",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                "record.start failed:\n" + ex.Message,
                "CMTS Remote",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _remoteRecordTransition = false;
            RefreshRemoteRecordButtons();
        }
    }

    private async void RemoteRecordStopButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_remoteRecordTransition) return;
        var remotes = _dataSourceSession.Remotes
            .Where(r => r.State == DataSourceState.Connected)
            .ToList();
        if (remotes.Count == 0 && !_multiDeviceRecording.IsRecording)
        {
            MessageBox.Show(
                this,
                "Connect Remote device first.",
                "CMTS Remote",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        _remoteRecordTransition = true;
        RefreshRemoteRecordButtons();
        try
        {
            var lines = new List<string>();
            foreach (var remote in remotes)
            {
                var name = remote.DeviceLabel ?? remote.DeviceId ?? remote.Endpoint;
                try
                {
                    var status = await remote.StopRecordingAsync();
                    lines.Add($"{name}: record.stop → {status.State} ok={status.Ok} reason={status.Reason ?? "-"}");
                }
                catch (Exception remoteEx)
                {
                    lines.Add($"{name}: record.stop failed: {remoteEx.Message}");
                }
            }

            IReadOnlyList<string> localPaths = Array.Empty<string>();
            try
            {
                localPaths = await _multiDeviceRecording.StopAsync();
            }
            catch (Exception localEx)
            {
                lines.Add(Loc.T("Remote.LocalStopFailed", localEx.Message));
            }

            if (localPaths.Count > 0)
            {
                lines.Add("");
                lines.Add(Loc.T("Remote.LocalFilesClosed"));
                lines.AddRange(localPaths);
            }

            var reports = _multiDeviceRecording.Reports;
            lines.AddRange(reports.Select(r => r.Describe()));
            MessageBox.Show(
                this,
                string.Join("\n", lines),
                "CMTS Remote",
                MessageBoxButton.OK,
                reports.Any(r => r.Incomplete) ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                "record.stop failed:\n" + ex.Message,
                "CMTS Remote",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _remoteRecordTransition = false;
            RefreshRemoteRecordButtons();
        }
    }

    private (string DeviceId, string? Label)? TryGetRemoteIdentity(CMTSRemoteDataSource remote)
    {
        var id = remote.DeviceId ?? remote.Options.ExpectedDeviceId;
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var label = remote.DeviceLabel;
        foreach (var vehicle in _liveRoster.Snapshot())
        {
            if (string.Equals(vehicle.Id, id, StringComparison.Ordinal))
            {
                label = vehicle.Label;
                break;
            }
        }

        return (id, string.IsNullOrWhiteSpace(label) ? id : label);
    }

    private void SyncMultiDeviceLocalRecorders()
    {
        if (!_multiDeviceRecording.IsRecording)
            return;

        foreach (var remote in _dataSourceSession.Remotes)
        {
            if (remote.State != DataSourceState.Connected)
                continue;
            var identity = TryGetRemoteIdentity(remote);
            if (identity is null)
                continue;
            try { _multiDeviceRecording.EnsureDevice(identity.Value.DeviceId, identity.Value.Label); }
            catch (Exception error) { ShowLocalFileError(identity.Value.DeviceId, error); }
        }
    }

    private static void SaveLastSuccessfulRemoteConnection(CMTSRemoteOptions options, string? deviceId, string? deviceLabel)
    {
        try
        {
            var prefs = AppPreferencesStore.Load();
            prefs.Remote = new RemoteConnectionPreferences
            {
                DeviceId = deviceId,
                DeviceLabel = deviceLabel,
                Host = options.Host.Trim(),
                Port = options.Port,
                Path = string.IsNullOrWhiteSpace(options.Path) ? "/cmts/v1" : options.Path,
                Token = options.Token ?? ""
            };
            prefs.RemoteHistory ??= new();
            prefs.RemoteHistory.RemoveAll(d => d.DeviceId == deviceId);
            if (!string.IsNullOrEmpty(deviceId)) prefs.RemoteHistory.Insert(0, prefs.Remote);
            prefs.RemoteHistory = prefs.RemoteHistory.Take(20).ToList();
            AppPreferencesStore.Save(prefs);
        }
        catch
        {
            // Best-effort; connect already succeeded.
        }
    }

    private bool TryPromptRemoteOptions(
        string hostDefault,
        string portDefault,
        string pathDefault,
        string tokenDefault,
        int maxHz,
        out IReadOnlyList<CMTSRemoteOptions> optionList)
    {
        optionList = Array.Empty<CMTSRemoteOptions>();

        var dialog = new Window
        {
            Title = "CMTS 局域网设备连接",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            Width = 600,
            Height = Math.Min(540, SystemParameters.WorkArea.Height - 40),
            MinHeight = 360,
            MaxHeight = SystemParameters.WorkArea.Height,
            Background = (Brush)FindResource("AppBackground"),
            ShowInTaskbar = false
        };

        var root = new Grid { Margin = new Thickness(16) };
        for (var i = 0; i < 8; i++)
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var pasteBox = new TextBox
        {
            Text = "",
            Margin = new Thickness(0, 4, 0, 10),
            Style = TryFindResource("DarkTextBoxStyle") as Style,
            ToolTip = "Paste cmts://IP:8787/cmts/v1?token=... (or IP / token only)"
        };
        var hostBox = new TextBox
        {
            Text = hostDefault,
            Margin = new Thickness(0, 4, 0, 10),
            Style = TryFindResource("DarkTextBoxStyle") as Style
        };
        var portBox = new TextBox
        {
            Text = portDefault,
            Margin = new Thickness(0, 4, 0, 10),
            Style = TryFindResource("DarkTextBoxStyle") as Style
        };
        var pathBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(pathDefault) ? "/cmts/v1" : pathDefault,
            Margin = new Thickness(0, 4, 0, 10),
            Style = TryFindResource("DarkTextBoxStyle") as Style
        };
        var tokenBox = new TextBox
        {
            Text = tokenDefault,
            Margin = new Thickness(0, 4, 0, 10),
            Style = TryFindResource("DarkTextBoxStyle") as Style
        };

        void AddLabeled(int row, string label, UIElement field)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = (Brush)FindResource("TextSecondary"),
                FontSize = 12
            });
            stack.Children.Add(field);
            Grid.SetRow(stack, row);
            root.Children.Add(stack);
        }

        void ApplyPaste(string? raw, bool warnIfInvalid)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;
            if (!CMTSRemoteConnectionUri.TryParse(raw, out var parsed))
            {
                if (warnIfInvalid &&
                    parsed.Kind == CMTSRemoteConnectionUri.ConnectionPasteKind.Invalid)
                {
                    MessageBox.Show(
                        dialog,
                        "Unrecognized connection string.\n" +
                        "Use cmts://IP:8787/cmts/v1?token=..., or paste IP / token only.",
                        "CMTS Remote",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                return;
            }

            var host = hostBox.Text ?? "";
            var port = portBox.Text ?? "";
            var pathVal = pathBox.Text ?? "";
            var token = tokenBox.Text ?? "";
            CMTSRemoteConnectionUri.ApplyTo(parsed, ref host, ref port, ref pathVal, ref token);
            hostBox.Text = host;
            portBox.Text = port;
            pathBox.Text = pathVal;
            tokenBox.Text = token;
        }

        pasteBox.LostKeyboardFocus += (_, _) => ApplyPaste(pasteBox.Text, warnIfInvalid: false);
        pasteBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                ApplyPaste(pasteBox.Text, warnIfInvalid: true);
                ke.Handled = true;
            }
        };
        // Detect accidental paste of full URI into the host field.
        hostBox.LostKeyboardFocus += (_, _) =>
        {
            var t = (hostBox.Text ?? "").Trim();
            if (t.StartsWith("cmts://", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            {
                ApplyPaste(t, warnIfInvalid: false);
            }
        };

        AddLabeled(0, "粘贴连接串", pasteBox);
        AddLabeled(1, "手机 IP 地址", hostBox);
        AddLabeled(2, "端口（默认 8787）", portBox);
        AddLabeled(3, "路径（默认 /cmts/v1）", pathBox);
        AddLabeled(4, "旧版设备配对码（当前版本无需填写）", tokenBox);

        var hint = new TextBlock
        {
            Text = "自动搜索失败时，可填写手机 IP 地址手动连接。旧版设备可粘贴手机连接串。",
            Foreground = (Brush)FindResource("TextMuted"),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 12),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(hint, 5);
        root.Children.Add(hint);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var applyPasteBtn = new Button
        {
            Content = "Apply paste",
            Width = 100,
            Height = 32,
            Margin = new Thickness(0, 0, 8, 0),
            Style = TryFindResource("ToolButtonStyle") as Style
        };
        var ok = new Button
        {
            Content = "连接设备",
            Width = 88,
            Height = 32,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true,
            Style = TryFindResource("PrimaryButtonStyle") as Style
        };
        var cancel = new Button
        {
            Content = "取消",
            Width = 88,
            Height = 32,
            IsCancel = true,
            Style = TryFindResource("ToolButtonStyle") as Style
        };
        var connectionStatus = new TextBlock { Foreground = (Brush)FindResource("TextSecondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 8) };
        using var discoveryCts = new CancellationTokenSource();
        var advanced = new Expander { Header = "高级：手动连接", IsExpanded = false, Foreground = (Brush)FindResource("TextPrimary") };
        CMTSDiscoveredDevice? selectedDevice = null;
        var chosen = new List<CMTSRemoteOptions>();
        var history = AppPreferencesStore.Load().RemoteHistory ?? new();
        var devices = new ListBox { Height = 160, Margin = new Thickness(0, 6, 0, 6), SelectionMode = SelectionMode.Extended, Background = (Brush)FindResource("AppBackground"), Foreground = (Brush)FindResource("TextPrimary") };
        applyPasteBtn.Click += (_, _) => ApplyPaste(pasteBox.Text, warnIfInvalid: true);
        ok.Click += (_, _) =>
        {
            if (!ok.IsEnabled) return;
            // One more apply in case user pasted and hit Connect without blur.
            ApplyPaste(pasteBox.Text, warnIfInvalid: false);

            var host = (hostBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(host))
            {
                MessageBox.Show(
                    dialog,
                    "请输入手机 IP 地址。",
                    "CMTS Remote",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // Host field may still hold a full URI if Apply did not run.
            if (host.StartsWith("cmts://", StringComparison.OrdinalIgnoreCase) ||
                host.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            {
                ApplyPaste(host, warnIfInvalid: true);
                host = (hostBox.Text ?? "").Trim();
            }

            if (!int.TryParse((portBox.Text ?? "").Trim(), out var port) ||
                port <= 0 ||
                port > 65535)
            {
                MessageBox.Show(
                    dialog,
                    "端口必须介于 1 和 65535。",
                    "CMTS Remote",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var pathVal = (pathBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(pathVal))
                pathVal = "/cmts/v1";
            if (!pathVal.StartsWith('/'))
                pathVal = "/" + pathVal;

            var selected = devices.SelectedItems.OfType<CMTSDiscoveredDevice>().ToList();
            if (selected.Count > 1)
            {
                chosen.Clear();
                foreach (var device in selected)
                {
                    var savedToken = history.FirstOrDefault(h => h.DeviceId == device.DeviceId)?.Token ?? "";
                    if (device.AuthRequired && string.IsNullOrWhiteSpace(savedToken))
                    {
                        connectionStatus.Text = $"{device.DisplayName} 需要手动配对，已跳过；请单独连接。";
                        continue;
                    }

                    chosen.Add(new CMTSRemoteOptions
                    {
                        ExpectedDeviceId = device.DeviceId,
                        Host = device.Host,
                        Port = device.Port,
                        Token = savedToken,
                        Path = device.Path,
                        MaxHz = maxHz
                    });
                }

                if (chosen.Count == 0)
                    return;
                dialog.DialogResult = true;
                return;
            }

            if (selectedDevice?.AuthRequired == true && string.IsNullOrWhiteSpace(tokenBox.Text))
            {
                connectionStatus.Text = "此旧版设备需要手动配对，请在高级连接中粘贴手机连接串。";
                advanced.IsExpanded = true;
                tokenBox.BringIntoView();
                tokenBox.Focus();
                return;
            }
            chosen.Clear();
            chosen.Add(new CMTSRemoteOptions
            {
                ExpectedDeviceId = selectedDevice?.Host == host && selectedDevice.Port == port && selectedDevice.Path == pathVal ? selectedDevice.DeviceId : null,
                Host = host,
                Port = port,
                Token = (tokenBox.Text ?? "").Trim(),
                Path = pathVal,
                MaxHz = maxHz
            });
            dialog.DialogResult = true;
        };
        applyPasteBtn.Visibility = Visibility.Collapsed;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);


        var discoveryPanel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var search = new Button { Content = "自动搜索局域网设备 / 刷新", Height = 32, Style = TryFindResource("ToolButtonStyle") as Style };
        var discoveryStatus = new TextBlock { Text = "可按住 Ctrl 多选后点击连接；双击仍连接单台。", Foreground = (Brush)FindResource("TextSecondary"), TextWrapping = TextWrapping.Wrap };
        discoveryPanel.Children.Add(search);
        discoveryPanel.Children.Add(devices);
        discoveryPanel.Children.Add(discoveryStatus);
        var manual = new StackPanel();
        var fields = root.Children.Cast<UIElement>().ToArray();
        root.Children.Clear();
        foreach (var field in fields) manual.Children.Add(field);
        advanced.Content = manual;
        Grid.SetRow(discoveryPanel, 0);
        Grid.SetRow(advanced, 1);
        root.Children.Add(discoveryPanel);
        root.Children.Add(advanced);
        devices.SelectionChanged += (_, _) =>
        {
            if (devices.SelectedItem is not CMTSDiscoveredDevice d) return;
            selectedDevice = d;
            hostBox.Text = d.Host;
            portBox.Text = d.Port.ToString();
            pathBox.Text = d.Path;
            tokenBox.Text = d.AuthRequired ? history.FirstOrDefault(h => h.DeviceId == d.DeviceId)?.Token ?? "" : "";
            pasteBox.Text = "";
            connectionStatus.Text = string.IsNullOrWhiteSpace(tokenBox.Text)
                ? $"已选择 {d.DisplayName}（{d.Host}）。双击即可连接。"
                : $"已选择 {d.DisplayName}，配对信息已载入。点击连接设备或双击列表项。";
        };
        devices.MouseDoubleClick += (_, e) =>
        {
            if (devices.SelectedItem is not CMTSDiscoveredDevice ||
                ItemsControl.ContainerFromElement(devices, e.OriginalSource as DependencyObject) is not ListBoxItem) return;
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        };
        async Task SearchDevices()
        {
            search.IsEnabled = false;
            discoveryStatus.Text = "正在搜索…";
            try
            {
                var found = await CMTSLanDiscovery.SearchAsync(
                    history.Select(h => h.Host ?? "").Append(hostDefault), discoveryCts.Token, includeSubnetFallback: true);
                devices.ItemsSource = found.OrderByDescending(d => history.Any(h => h.DeviceId == d.DeviceId)).ToArray();
                discoveryStatus.Text = found.Count == 0 ? "未发现设备；可输入 IP 与 token 手动连接。" : $"发现 {found.Count} 台设备；可按住 Ctrl 多选后点击连接。";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { discoveryStatus.Text = "搜索失败：" + ex.Message; }
            finally { search.IsEnabled = true; }
        }
        search.Click += async (_, _) => await SearchDevices();
        dialog.Loaded += async (_, _) => await SearchDevices();
        dialog.Closed += (_, _) => discoveryCts.Cancel();
        var layout = new DockPanel { LastChildFill = true };
        var footer = new StackPanel { Margin = new Thickness(16, 0, 16, 12) };
        footer.Children.Add(connectionStatus);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = layout;
        devices.Focus();
        var okResult = dialog.ShowDialog() == true;
        optionList = chosen;
        return okResult && chosen.Count > 0;
    }

    private async void UdpSourceButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_isOfflineMode)
            await EnterOnlineModeAsync();

        try
        {
            // 已是 UDP 且正在监听：提示即可。
            // Faulted（例如端口占用）时允许原地重试 StartAsync。
            if (_dataSourceSession.Current is UdpReceiver existingUdp)
            {
                if (existingUdp.State == DataSourceState.Connected)
                {
                    MessageBox.Show(
                        this,
                        "当前已是 UDP 数据源。",
                        "UDP",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }

                try
                {
                    await existingUdp.StartAsync();
                    EnterLiveSourceMode();
                    GSpotButton.Content = "GSpot…";
                    MessageBox.Show(
                        this,
                        "UDP 已重新监听。",
                        "UDP",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                catch (Exception retryEx)
                {
                    var detail = !string.IsNullOrWhiteSpace(existingUdp.LastError)
                        ? existingUdp.LastError
                        : retryEx.Message;
                    MessageBox.Show(
                        this,
                        "UDP 重试失败:\n" + detail,
                        "UDP",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }

                return;
            }

            var next = _dataSourceSession.CreateUdpReceiver();
            await SwitchDataSourceAsync(next);
            GSpotButton.Content = "GSpot…";
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                "切回 UDP 失败:\n" + ex.Message,
                "UDP",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async Task FinishRemoteFilesAsync()
    {
        if (!_multiDeviceRecording.HasPendingRecording) return;
        try
        {
            await _multiDeviceRecording.StopAsync();
            var losses = _multiDeviceRecording.Reports.Where(r => r.Incomplete).ToArray();
            if (losses.Length > 0)
                MessageBox.Show(this, string.Join("\n", losses.Select(r => r.Describe())),
                    "CMTS Remote", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception error)
        {
            var losses = _multiDeviceRecording.Reports.Where(r => r.Incomplete).Select(r => r.Describe());
            ShowLocalFileError(string.Join("\n", losses), error);
        }
    }

    private async Task SwitchDataSourceAsync(IDataSource next)
    {
        await FinishRemoteFilesAsync();
        await _dataSourceSession.SwitchAsync(next);
        EnterLiveSourceMode();
    }

    /// <summary>
    /// 切回 UDP / GSpot 等实时源：恢复通道目录，并允许消费循环再写历史。
    /// </summary>
    private void EnterLiveSourceMode()
    {
        _historyOfflineMode = false;
        // Live Remote/UDP/GSpot: drop any plot cursor so Dashboard tracks _latestSample
        // continuously (VBTS freeze only applies after the user places a new cursor).
        ClearPlotCursors();
        lock (_liveSegmentGate)
        {
            _liveRoster.Clear();
            _liveVehicleEnrich.Clear();
            _liveSessionOriginMs = null;
            _liveDistanceM = 0;
            _livePreviousSample = null;
            _latestSample = null;
        }

        ChannelRegistry.Instance.SetLiveCore();

        // Remote connect waits for Connected first; samples may already have called
        // MergeRemoteKeys. SetLiveCore above would wipe them — restore vehicle-facing
        // extras (phone.* filtered out of Snapshot / Merge).
        HookAllRemoteLiveCurveResets();
        foreach (var remote in _dataSourceSession.Remotes)
            ChannelRegistry.Instance.MergeRemoteKeys(remote.SnapshotSeenChannelIds());

        RefreshChannelSelectorsFromRegistry();
        RefreshRemoteRecordButtons();
        UpdateRemoteButtonContent();
        SeedLiveDevicesFromRemotes();
        RebuildOfflineFileChips();
        SyncMultiDeviceLocalRecorders();
    }

    private void HookAllRemoteLiveCurveResets()
    {
        var remotes = _dataSourceSession.Remotes;
        for (var i = _remoteLiveResetSources.Count - 1; i >= 0; i--)
        {
            var old = _remoteLiveResetSources[i];
            if (remotes.Contains(old))
                continue;
            old.LiveCurveResetRequested -= OnRemoteLiveCurveResetRequested;
            old.StateChanged -= OnRemoteStateChangedForLocalRecording;
            _remoteLiveResetSources.RemoveAt(i);
        }

        foreach (var remote in remotes)
        {
            if (_remoteLiveResetSources.Contains(remote))
                continue;
            remote.LiveCurveResetRequested += OnRemoteLiveCurveResetRequested;
            remote.StateChanged += OnRemoteStateChangedForLocalRecording;
            _remoteLiveResetSources.Add(remote);
        }
    }

    private void OnRemoteLiveCurveResetRequested(object? sender, EventArgs e)
    {
        var deviceId = (sender as CMTSRemoteDataSource)?.DeviceId;
        Dispatcher.BeginInvoke(() => ClearLiveCurveBuffersForRemoteZero(deviceId));
    }

    private async void OnRemoteStateChangedForLocalRecording(object? sender, DataSourceState state)
    {
        if (sender is not CMTSRemoteDataSource remote)
            return;
        var identity = TryGetRemoteIdentity(remote);
        if (identity is null) return;
        var id = identity.Value.DeviceId;
        try
        {
            // Establish the boundary immediately on the connection's thread.
            // A busy dispatcher must not delay closing/reopening until after
            // the first samples from the next connection arrive.
            if (state == DataSourceState.Connected)
                await _multiDeviceRecording.EnsureDeviceAsync(id, identity.Value.Label).ConfigureAwait(false);
            else
            {
                _recordingSession.MarkInterrupted(id);
                if (_multiDeviceRecording.IsRecording)
                    await _multiDeviceRecording.StopDeviceAsync(id, interrupted: true).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(() => ShowLocalFileError(id, error));
        }
    }

    private void ShowLocalFileError(string id, Exception error)
    {
        if (!_closingInProgress)
            MessageBox.Show(this, $"本地录制不完整：{id}\n{error.Message}", "CMTS Remote",
                MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>
    /// Android explicit zero (<c>stream.reset</c> / <c>device.zero</c>): wipe live history
    /// so Curves restart from the tare point. Waiting for ~0 samples alone leaves old points.
    /// </summary>
    private void ClearLiveCurveBuffersForRemoteZero(string? deviceId = null)
    {
        if (_historyOfflineMode || _isOfflineMode)
            return;

        // Must clear plot cursors: otherwise TryGetCursorSample freezes Dashboard on a
        // pre-zero (or first post-zero) point while curves keep appending live samples.
        ClearPlotCursors();

        lock (_liveSegmentGate)
        {
            var clearAll = string.IsNullOrWhiteSpace(deviceId) || _liveRoster.Count <= 1;
            if (clearAll)
            {
                _sampleHistory.Clear();
                _latestSample = null;
                _liveSessionOriginMs = null;
                _liveDistanceM = 0;
                _livePreviousSample = null;
                _liveRoster.Clear();
                _liveVehicleEnrich.Clear();
            }
            else
            {
                var id = deviceId!;
                _sampleHistory.RemoveWhere(s =>
                    string.Equals(s.VehicleId, id, StringComparison.Ordinal));
                _liveRoster.Remove(id);
                _liveVehicleEnrich.Remove(id);
                if (string.Equals(_latestSample?.VehicleId, id, StringComparison.Ordinal))
                {
                    _latestSample = _liveRoster.GetFocusLatest();
                    var focus = _liveRoster.GetFocusLatest();
                    _livePreviousSample = focus;
                    _liveSessionOriginMs = focus?.Timestamp;
                    _liveDistanceM = 0;
                }
            }
        }
        _forcePlotRebuild = true;
        RefreshAllPlots(force: true);
        // Force gauges to "--" immediately; do not leave stale pre-zero numbers.
        DashboardPanelControl.ApplyLiveSample(_latestSample);
        UpdateNumericDisplay();
    }

    /// <summary>
    /// 临时接线用的房间/密码对话框（Settings 页就绪前）。
    /// 也可用环境变量 CMTS_GSPOT_ROOM / CMTS_GSPOT_PASSWORD / CMTS_GSPOT_CNUM。
    /// </summary>

    private void RefreshRemoteRecordButtons()
    {
        var on = _dataSourceSession.Remotes.Any(r => r.State == DataSourceState.Connected);
        if (AllRecordMenu is not null)
            AllRecordMenu.IsEnabled = !_remoteRecordTransition && (on || _multiDeviceRecording.IsRecording);
        if (RemoteRecordStartButton is not null)
            RemoteRecordStartButton.IsEnabled = on && !_remoteRecordTransition && !_multiDeviceRecording.IsClosing;
        if (RemoteRecordStopButton is not null)
            RemoteRecordStopButton.IsEnabled = !_remoteRecordTransition && (on || _multiDeviceRecording.IsRecording);
    }

    private void UpdateRemoteButtonContent()
    {
        if (RemoteDeviceButton is null)
            return;
        var count = _dataSourceSession.Remotes.Count;
        RemoteDeviceButton.Content = count switch
        {
            0 => "Remote…",
            1 => "Remote●",
            _ => $"Remote●{count}"
        };
    }
    private bool TryPromptGSpotOptions(
        string roomDefault,
        string passwordDefault,
        string? cNumDefault,
        out GSpotOptions? options)
    {
        options = null;

        // SizeToContent + MinHeight：避免固定 Height 被标题栏吃掉后裁掉底部按钮。
        var dialog = new Window
        {
            Title = "Connect GSpot",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Width = 380,
            MinHeight = 300,
            SizeToContent = SizeToContent.Height,
            Background = (Brush)FindResource("AppBackground"),
            ShowInTaskbar = false
        };

        var root = new Grid { Margin = new Thickness(16, 16, 16, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var roomBox = new TextBox
        {
            Text = roomDefault,
            Margin = new Thickness(0, 4, 0, 10),
            Style = TryFindResource("DarkTextBoxStyle") as Style
        };
        var pwBox = new PasswordBox
        {
            Margin = new Thickness(0, 4, 0, 10),
            Style = TryFindResource("DarkPasswordBoxStyle") as Style
        };
        if (!string.IsNullOrEmpty(passwordDefault))
            pwBox.Password = passwordDefault;

        var cNumBox = new TextBox
        {
            Text = cNumDefault ?? "",
            Margin = new Thickness(0, 4, 0, 10),
            Style = TryFindResource("DarkTextBoxStyle") as Style
        };

        void AddLabeled(int row, string label, UIElement field)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = (Brush)FindResource("TextSecondary"),
                FontSize = 12
            });
            stack.Children.Add(field);
            Grid.SetRow(stack, row);
            root.Children.Add(stack);
        }

        AddLabeled(0, "Room ID", roomBox);
        AddLabeled(1, "Password", pwBox);
        AddLabeled(2, "Filter cNum (optional — empty = all cars)", cNumBox);

        var hint = new TextBlock
        {
            Text = "Base: weixin.jichexiaozi.com/transponder\nLeave Filter empty to monitor ALL cars; click Dashboard chips to focus.",
            Foreground = (Brush)FindResource("TextMuted"),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(hint, 3);
        root.Children.Add(hint);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0)
        };
        var ok = new Button
        {
            Content = "Connect",
            Width = 88,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true,
            IsEnabled = true,
            Style = TryFindResource("ToolButtonStyle") as Style
        };
        var cancel = new Button
        {
            Content = "Cancel",
            Width = 88,
            IsCancel = true,
            IsEnabled = true,
            Style = TryFindResource("ToolButtonStyle") as Style
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 4);
        root.Children.Add(buttons);

        dialog.Content = root;

        var accepted = false;
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(roomBox.Text))
            {
                MessageBox.Show(
                    dialog,
                    "请填写 Room ID。",
                    "GSpot",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            accepted = true;
            dialog.DialogResult = true;
            dialog.Close();
        };
        cancel.Click += (_, _) =>
        {
            dialog.DialogResult = false;
            dialog.Close();
        };

        var result = dialog.ShowDialog();
        if (result != true || !accepted)
            return false;

        options = new GSpotOptions
        {
            RoomId = roomBox.Text.Trim(),
            Password = pwBox.Password,
            FilterCNum = string.IsNullOrWhiteSpace(cNumBox.Text)
                ? null
                : cNumBox.Text.Trim(),
            AcceptAllVehicles = string.IsNullOrWhiteSpace(cNumBox.Text)
        };
        return true;
    }

    // ============================================================
    // Simulator
    // ============================================================

    private async void SimulatorButton_Click(
        object sender,
        RoutedEventArgs e)
    {
        // 如果 Simulator 已经打开
        if (_simulatorWindow != null)
        {
            if (_simulatorWindow.WindowState ==
                WindowState.Minimized)
            {
                _simulatorWindow.WindowState =
                    WindowState.Normal;
            }

            _simulatorWindow.Activate();

            return;
        }


        // ========================================================
        // 创建 Simulator
        // ========================================================

        var source = new SimulatorDataSource(_dataBus);
        try
        {
            await SwitchDataSourceAsync(source);
        }
        catch (Exception ex)
        {
            source.Dispose();
            MessageBox.Show(this, ex.Message, "Simulator", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        var window = new SimulatorWindow(source.Simulator);
        _simulatorWindow = window;
        source.StateChanged += (_, state) =>
        {
            if (state is DataSourceState.Disconnected or DataSourceState.Faulted)
                Dispatcher.InvokeAsync(() => { if (window.IsLoaded) window.Close(); });
        };
        _simulatorWindow.Closed += async (_, _) =>
        {
            await source.StopAsync();
            UpdateConnectionStatusUi();
        };

        // 建立主窗口与 Simulator 的 Owner 关系
        _simulatorWindow.Owner =
            this;


        _simulatorWindow.Closed +=
            (_, _) =>
            {
                _simulatorWindow =
                    null;
            };


        _simulatorWindow.Show();
    }


    // ============================================================
    // 实时数据显示
    // ============================================================

    private void UiTimer_Tick(
        object? sender,
        EventArgs e)
    {
        if (!_recordingTransition && _recordingSession.State != RecordingState.Stopped
            && (_recordingSession.Completion.IsFaulted || _recordingSession.Completion.IsCanceled))
            _ = ApplyRecordingStateAsync(RecordingState.Stopped);
        UpdateNumericDisplay();

        UpdateNetworkDisplay();

        RefreshAllPlots();

        RecordAgainButton.IsEnabled = !_isOfflineMode && !_historyOfflineMode && HasLiveCapture;
        if (_segmentClockActive) UpdateElapsedText();

        // Live Test Results: append a row when a run reaches its end condition.
        if (!(_isOfflineMode || _historyOfflineMode))
            TestResultsPanelControl.PollLiveResults();
    }


    private void UpdateNumericDisplay(bool updateMap = true)
    {
        var compareCursors = TryGetCompareCursorSamples();
        var cursorSample = compareCursors.Count > 0
            ? compareCursors[0].Sample
            : TryGetCursorSample();

        var sample =
            cursorSample ?? _latestSample;

        if (sample is null)
        {
            // Live gap / post-reset: clear gauges instead of leaving last frozen numbers.
            DashboardPanelControl.ApplyLiveSample(null);
            DashboardPanelControl.SetMultiVehicleSummary(
                Array.Empty<(string, string, double)>());
            if (updateMap)
                TrackMapPanelControl.SetCursorSample(null);
            return;
        }

        // ------------------------------------------------------------
        // 有曲线光标时 Dashboard 冻结为选中点（对齐 VBTS）；
        // Escape 清除光标后恢复实时。
        //
        // 注意：VehicleSample 目前没有 SteeringAngleDeg 字段，
        // 也没有对应的 UDP 数据字段，所以方向盘角度暂时显示 0。
        // ------------------------------------------------------------

        var enriched = MathsEnricher.ApplyOne(
            sample,
            MathsChannelStore.Instance.Definitions);
        var track = (_offlineFiles.Selected ?? _offlineFiles.Primary)?.Samples;
        string cursorLabel = "";
        double progress = 0;
        if (cursorSample is not null && _isOfflineMode && track is { Count: > 1 })
        {
            var elapsed = Math.Max(0, sample.Timestamp - track[0].Timestamp);
            progress = (double)elapsed / Math.Max(1, track[^1].Timestamp - track[0].Timestamp);
            var tenths = (long)Math.Round(elapsed / 100.0);
            cursorLabel = $"{tenths / 600}:{tenths / 10 % 60:00}.{tenths % 10}";
        }
        DashboardPanelControl.ApplyLiveSample(enriched, cursorSample is not null, cursorLabel, progress);

        // Multi-vehicle summary: offline files OR live GSpot roster.
        if (_isOfflineMode && _offlineFiles.Count > 0)
        {
            var selected = _offlineFiles.Selected;
            var summary = _offlineFiles.Files
                .Select(f =>
                {
                    var s = f.Samples.Count > 0 ? f.Samples[^1] : null;
                    if (cursorSample is not null &&
                        selected is not null &&
                        f.Id == selected.Id)
                        s = cursorSample;
                    return (
                        f.DisplayName,
                        f.ColorHex,
                        s?.SpeedKph ?? 0.0);
                })
                .ToList();
            DashboardPanelControl.SetMultiVehicleSummary(
                summary,
                selected?.DisplayName);
        }
        else if (!_isOfflineMode && _liveRoster.Count > 0)
        {
            var roster = _liveRoster.Snapshot();
            var summary = roster
                .Where(v => v.IsVisible)
                .Select(v => (
                    v.Label,
                    v.ColorHex,
                    v.Latest?.SpeedKph ?? 0.0))
                .ToList();
            string? focusLabel = null;
            foreach (var v in roster)
            {
                if (!v.IsFocus)
                    continue;
                focusLabel = v.Label;
                break;
            }
            focusLabel ??= roster.Count > 0 ? roster[0].Label : null;
            DashboardPanelControl.SetMultiVehicleSummary(
                summary,
                focusLabel);
        }
        else
        {
            DashboardPanelControl.SetMultiVehicleSummary(
                Array.Empty<(string, string, double)>());
        }

        // The playback tick sends its map pose separately with animation metadata.
        if (!updateMap)
            return;

        // Track Map markers: compare runs, live multi-car, or single cursor.
        if (IsCompareModeActive)
        {
            TrackMapPanelControl.SetCompareCursorSamples(compareCursors);
        }
        else if (!_isOfflineMode && _liveRoster.Count > 1)
        {
            var liveCursors = BuildLiveVehicleCursors(cursorSample);
            TrackMapPanelControl.SetCompareCursorSamples(liveCursors);
        }
        else
        {
            TrackMapPanelControl.SetCursorSample(
                (_isOfflineMode || _historyOfflineMode) && _offlineFiles.Primary is { IsVisible: false }
                    ? null : cursorSample);
        }
    }

    private IReadOnlyList<TrackMapPanel.CompareCursor> BuildLiveVehicleCursors(
        VehicleSample? focusOverride)
    {
        var roster = _liveRoster.Snapshot();
        if (roster.Count == 0)
            return Array.Empty<TrackMapPanel.CompareCursor>();

        var list = new List<TrackMapPanel.CompareCursor>(roster.Count);
        var run = 1;
        foreach (var v in roster)
        {
            if (!v.IsVisible)
                continue;
            var sample = v.IsFocus && focusOverride is not null
                ? focusOverride
                : v.Latest;
            if (sample is null)
                continue;
            if (!Controls.TrackProjection.IsValidGps(sample))
                continue;

            list.Add(new TrackMapPanel.CompareCursor(
                sample,
                v.ColorHex,
                run++));
        }

        return list;
    }

    private IReadOnlyList<TrackMapPanel.CompareCursor> TryGetCompareCursorSamples()
    {
        if (!IsCompareModeActive || _cursorSourcePlot?.CursorX is not double cursorX)
            return Array.Empty<TrackMapPanel.CompareCursor>();

        var xSignal = XAxisSelector.SelectedValue as string ?? ChannelIds.AxisTime;
        var relativeTimestamp = string.Equals(xSignal, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase);
        var relativeElapsed = string.Equals(xSignal, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase);
        var relativeDistance = string.Equals(xSignal, ChannelIds.DistanceTraveled, StringComparison.OrdinalIgnoreCase);
        var relativeNumericAxis = relativeElapsed || relativeDistance;
        var result = new List<TrackMapPanel.CompareCursor>(_compareRuns.Count);

        foreach (var annotated in _compareRuns.Where(IsRunVisible))
        {
            var run = annotated.Result;
            var samples = annotated.Samples;
            if (samples.Count == 0)
                continue;
            var i0 = Math.Clamp(run.StartSampleIndex, 0, samples.Count - 1);
            var i1 = Math.Clamp(run.EndSampleIndex, i0, samples.Count - 1);
            var origin = relativeNumericAxis ? GetSignalValue(samples[i0], xSignal) : 0.0;
            var bestIndex = -1;
            var bestDelta = double.PositiveInfinity;
            for (var i = i0; i <= i1; i++)
            {
                var x = relativeTimestamp
                    ? (samples[i].Timestamp - run.StartTimestampMs) / 1000.0
                    : GetSignalValue(samples[i], xSignal) - (relativeNumericAxis ? origin : 0.0);
                if (!double.IsFinite(x))
                    continue;
                var delta = Math.Abs(x - cursorX);
                if (delta >= bestDelta)
                    continue;
                bestDelta = delta;
                bestIndex = i;
            }
            if (bestIndex < 0)
                continue;
            result.Add(new TrackMapPanel.CompareCursor(
                samples[bestIndex],
                annotated.ColorHex,
                run.RunNumber));
        }
        return result;
    }


    /// <summary>
    /// 取当前光标最近邻样本；无光标或无缓存时返回 null。
    /// </summary>
    private VehicleSample? TryGetCursorSample()
    {
        if ((_isOfflineMode || _historyOfflineMode) && _playbackCursorSample is not null)
            return _playbackCursorSample;

        var plot = _cursorSourcePlot;
        if (plot is null ||
            plot.CursorX is not double cursorX ||
            plot.LastXs is null ||
            plot.LastXs.Length == 0 ||
            plot.LastSamples is null ||
            plot.LastSamples.Length == 0)
        {
            return null;
        }

        var index = FindNearestIndex(plot.LastXs, cursorX);
        if (index < 0 || index >= plot.LastSamples.Length)
            return null;

        return plot.LastSamples[index];
    }


    private void UpdateNetworkDisplay()
    {
        var remotes = _dataSourceSession.Remotes;
        if (remotes.Count > 1)
        {
            var received = remotes.Sum(r => r.Stats.Received);
            var valid = remotes.Sum(r => r.Stats.Valid);
            var lost = remotes.Aggregate(0L, (n, r) => RecordingGap.Add(n, r.Stats.Lost));
            var ooo = remotes.Sum(r => r.Stats.OutOfOrder);
            if (ReceivedPacketsText is not null)
                ReceivedPacketsText.Text = received.ToString();
            if (ValidPacketsText is not null)
                ValidPacketsText.Text = valid.ToString();
            UpdateLossDisplay(lost);
            if (OutOfOrderPacketsText is not null)
                OutOfOrderPacketsText.Text = ooo.ToString();
            UpdateConnectionStatusUi(remotes[0]);
            return;
        }

        var source =
            _dataSourceSession.Current;

        if (source is null)
        {
            if (ReceivedPacketsText is not null)
                ReceivedPacketsText.Text = "0";
            if (ValidPacketsText is not null)
                ValidPacketsText.Text = "0";
            UpdateLossDisplay(0);
            if (OutOfOrderPacketsText is not null)
                OutOfOrderPacketsText.Text = "0";
            UpdateConnectionStatusUi();
            return;
        }

        var stats = source.Stats;

        ReceivedPacketsText.Text =
            stats.Received.ToString();

        ValidPacketsText.Text =
            stats.Valid.ToString();

        UpdateLossDisplay(stats.Lost);

        OutOfOrderPacketsText.Text =
            stats.OutOfOrder.ToString();

        UpdateConnectionStatusUi(source);
    }

    private void UpdateLossDisplay(long networkLost)
    {
        if (LostPacketsText is null) return;
        var status = RecordingStatus.Format(networkLost, _dataBus, _recordingSession.Reports,
            _multiDeviceRecording.Reports);
        LostPacketsText.Text = status.Label;
        LostPacketsText.ToolTip = status.Detail;
    }

    private void UpdateConnectionStatusUi()
    {
        if (_isOfflineMode)
        {
            if (ConnectionStatusText is not null)
            {
                ConnectionStatusText.Text =
                    _offlineFiles.Count > 0
                        ? Loc.T("Toolbar.OfflineState")
                        : Loc.T("Status.Offline");
                ConnectionStatusText.ToolTip = Loc.T("Status.OfflineFiles", _offlineFiles.Count);
            }

            if (ConnectionDot is not null)
            {
                try
                {
                    ConnectionDot.Fill = ThemeBrushes.TextSecondary();
                }
                catch { /* ignore */ }
            }

            return;
        }

        if (_dataSourceSession.Current is null)
        {
            if (ConnectionStatusText is not null)
            {
                ConnectionStatusText.Text = Loc.T("Status.Stopped");
                ConnectionStatusText.ToolTip = Loc.T("Status.StoppedTip");
            }

            if (ConnectionDot is not null)
            {
                try
                {
                    ConnectionDot.Fill = ThemeBrushes.TextSecondary();
                }
                catch { /* ignore */ }
            }

            return;
        }

        UpdateConnectionStatusUi(_dataSourceSession.Current);
    }

    private void UpdateConnectionStatusUi(IDataSource source)
    {
        if (ConnectionStatusText is null || ConnectionDot is null)
            return;

        var (label, color) = source.State switch
        {
            DataSourceState.Connected =>
                (Loc.T("Status.Online"), ThemeBrushes.Hex("SuccessBrush", "#3FBF6F")),
            DataSourceState.Connecting =>
                (Loc.T("Status.Connecting"), ThemeBrushes.Hex("AccentBrush", "#C8A34A")),
            DataSourceState.Reconnecting =>
                (Loc.T("Status.Reconnecting"), ThemeBrushes.Hex("AccentBrush", "#C8A34A")),
            DataSourceState.Faulted =>
                (Loc.T("Status.Faulted"), ThemeBrushes.Hex("RecordActiveForeground", "#E08A8A")),
            _ =>
                (Loc.T("Status.Offline"), ThemeBrushes.Hex("TextSecondary", "#8A94A6"))
        };

        // UDP 无真实会话：保持 Online 语义（绑定成功即视为就绪）
        if (source is UdpReceiver &&
            source.State is DataSourceState.Connected
                or DataSourceState.Disconnected)
        {
            // UdpReceiver StartAsync 后即 Connected；未启动则 Offline
            if (source.State == DataSourceState.Connected)
            {
                label = Loc.T("Status.Online");
                color = ThemeBrushes.Hex("SuccessBrush", "#3FBF6F");
            }
        }

        var remoteCount = _dataSourceSession.Remotes.Count;
        if (remoteCount > 1 &&
            source.State is DataSourceState.Connected
                or DataSourceState.Connecting
                or DataSourceState.Reconnecting)
        {
            label = $"{Loc.T("Status.Online")} · {remoteCount}";
        }

        ConnectionStatusText.Text = label;
        if (remoteCount > 1)
        {
            ConnectionStatusText.ToolTip = string.Join(
                Environment.NewLine,
                _dataSourceSession.Remotes.Select(r =>
                    $"{r.DeviceLabel ?? r.DeviceId ?? r.Endpoint} · {r.State}"));
        }
        else if (source is GSpotDataSource gspot &&
            !string.IsNullOrWhiteSpace(gspot.LastError) &&
            source.State is DataSourceState.Reconnecting
                or DataSourceState.Faulted)
        {
            ConnectionStatusText.ToolTip =
                $"{source.Name}: {gspot.LastError}";
        }
        else
        {
            ConnectionStatusText.ToolTip =
                $"{source.Name} · {source.State}";
        }

        try
        {
            ConnectionDot.Fill =
                (Brush)new BrushConverter().ConvertFromString(color)!;
        }
        catch
        {
            // ignore brush parse
        }
    }


    // ============================================================
    // 数据消费
    // ============================================================

    private async Task ConsumeDataAsync(
        CancellationToken cancellationToken)
    {
        var reader =
            _dataBus.Reader;

        while (true)
        {
            bool hasData;

            try
            {
                // WaitToReadAsync 在通道正常完成时返回 false，
                // 只有真正取消时才抛 OperationCanceledException。
                hasData =
                    await reader.WaitToReadAsync(
                        cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // 程序关闭：正常退出。
                break;
            }

            if (!hasData)
            {
                // DataBus 已 Complete，队列中不再有新数据。
                break;
            }

            while (reader.TryRead(
                       out var sample))
            {
                AcceptLiveSample(sample);
                Interlocked.Increment(ref _sampleCount);
            }
        }
    }


    private void AcceptLiveSample(VehicleSample sample)
    {
        lock (_liveSegmentGate)
        {
            if (_historyOfflineMode || _isOfflineMode) return;

            var vehicleKey = _liveRoster.Upsert(sample);
            RequestLiveDeviceChipsRefresh();
            if (!_liveVehicleEnrich.TryGetValue(vehicleKey, out var enrich))
            {
                enrich = new LiveVehicleEnrichState();
                _liveVehicleEnrich[vehicleKey] = enrich;
            }

            enrich.OriginMs ??= sample.Timestamp;
            var distance = enrich.DistanceM;
            sample = SampleEnricher.EnrichLive(
                sample,
                enrich.OriginMs.Value,
                ref distance,
                enrich.Previous);
            enrich.DistanceM = distance;
            enrich.Previous = sample;
            _liveRoster.Upsert(sample);

            var focusId = _liveRoster.FocusId;
            var isFocus = focusId is null ||
                string.Equals(vehicleKey, focusId, StringComparison.Ordinal);

            if (isFocus)
            {
                // Keep legacy single-vehicle enrich mirrors for any remaining callers.
                _liveSessionOriginMs = enrich.OriginMs;
                _liveDistanceM = enrich.DistanceM;
                _livePreviousSample = enrich.Previous;
                _latestSample = sample;
            }

            _sampleHistory.Add(sample);
            _currentCapture.Append(vehicleKey, sample);

            // Both recorders already received the source sample before this
            // display queue. Never write a second time from the display leg.
        }
    }


    // ============================================================
    // 程序启动
    // ============================================================

    internal async Task InitializeStartupAsync(IProgress<double> progress)
    {
        SyncLayoutMapVisuals();
        progress.Report(62);

        _cancellationTokenSource =
            new CancellationTokenSource();


        // ========================================================
        // UDP Sender
        //
        // 数据源由用户选择；Simulator 直接发布到 DataBus。
        // ========================================================

        // Startup stays disconnected until the user selects a source.
        progress.Report(79);


        // ========================================================
        // Recorder
        //
        // 不在启动时创建文件。
        // 顶部栏的 ● Start 按钮会创建文件并开始记录，
        // ■ Stop 会关闭文件。
        //
        // 关闭窗口时由 MainWindow_Closed 统一 Dispose。
        // ========================================================


        // ========================================================
        // 启动数据消费
        // ========================================================

        _ = Task.Run(() =>
            ConsumeDataAsync(
                _cancellationTokenSource.Token));
        progress.Report(84);


        // ========================================================
        // UI Timer
        // ========================================================

        _uiTimer.Start();
        progress.Report(87);

        // Restore last session (VBO/KML/KMZ / gates / Test Results / maths) when files still exist.
        try
        {
            await RestoreSessionMemoryAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Session restore failed: " + ex);
        }
        progress.Report(94);
    }

    internal void ShowStartupWarningIfAny()
    {
        if (string.IsNullOrWhiteSpace(_startupWarning))
            return;

        var warning = _startupWarning;
        _startupWarning = null;
        MessageBox.Show(
            this,
            warning,
            "UDP",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }


    // ============================================================
    // 程序关闭
    // ============================================================

    private bool _closingInProgress;
    private bool _allowClose;

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_closingInProgress || _savingCapture) return;
        var pending = _offlineFiles.Files.Count(f => f.IsUnsavedCapture);
        if (_segmentClockActive && !_isOfflineMode && HasLiveCapture) pending++;
        if (!ConfirmDiscardCaptures(pending)) return;
        foreach (var id in _offlineFiles.Files.Select(f => f.Id).ToList())
            if (!ConfirmLeaveKmlEdit(id)) return;

        _closingInProgress = true;
        _offlineImportCancellation?.Cancel();
        IsEnabled = false;
        _uiTimer.Stop();
        var path = _recordingSession.CurrentFilePath;
        var localPaths = _multiDeviceRecording.CurrentFilePaths;
        try
        {
            await _recordingUiTask;
            // Drain both independent queues even if one disk operation fails.
            await Task.WhenAll(_recordingSession.DisposeAsync().AsTask(),
                _multiDeviceRecording.DisposeAsync().AsTask());
            var losses = _recordingSession.Reports.Concat(_multiDeviceRecording.Reports)
                .Where(r => r.Incomplete).ToArray();
            if ((path is not null || localPaths.Count > 0) && losses.Length > 0)
                MessageBox.Show(this, string.Join("\n", losses.Select(r => r.Describe())),
                    "Recording", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception error)
        {
            var shown = string.Join("\n", _recordingSession.Reports.Concat(_multiDeviceRecording.Reports)
                .Where(r => r.Incomplete).Select(r => r.Describe()));
            MessageBox.Show(this, $"录制文件关闭失败：\n{shown}\n\n{error.Message}",
                "Recording", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _allowClose = true;
            // Dispose may finish synchronously: do not re-enter Close while
            // WPF is still dispatching the original Closing event.
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void MainWindow_Closed(
        object? sender,
        EventArgs e)
    {
        try { SaveSessionMemory(); } catch { /* best-effort */ }

        _uiTimer.Stop();
        _playbackTimer.Stop();


        // ========================================================
        // 关闭 Simulator
        // ========================================================

        if (_simulatorWindow != null)
        {
            _simulatorWindow.Close();

            _simulatorWindow = null;
        }


        // ========================================================
        // 关闭顺序很重要
        //
        // 1. 先 Stop / Dispose 数据源，
        //    让接收循环通过 ObjectDisposedException 自然退出。
        // 2. 再 Complete DataBus，
        //    让数据消费循环通过 WaitToReadAsync 返回 false 退出。
        // 3. 最后取消 CancellationTokenSource。
        //
        // 这样关闭过程中不会产生 OperationCanceledException。
        // ========================================================

        // StopAsync 内部会 Dispose；这里同步 Dispose 即可，
        // 关闭窗口时不必阻塞等待接收循环收尾。
        foreach (var remote in _remoteLiveResetSources.ToArray())
        {
            remote.LiveCurveResetRequested -= OnRemoteLiveCurveResetRequested;
            remote.StateChanged -= OnRemoteStateChangedForLocalRecording;
        }
        _remoteLiveResetSources.Clear();
        _dataSourceSession.Dispose();


        _dataBus.Complete();


        // 正常情况下，接收循环和数据消费循环
        // 已经通过上面两步自然退出。
        //
        // 这里再调用一次 Cancel() 只是兜底，
        // 保证异常场景下消费循环不会残留。
        // 若循环已经退出，则不会产生任何异常。
        _cancellationTokenSource?.Cancel();


        // ========================================================
        // 释放资源
        // ========================================================

        // RecordingSession has already drained asynchronously in Closing.





        _cancellationTokenSource?.Dispose();
    }


    // ============================================================
    // Plot 数据结构
    // ============================================================

    private sealed class PlotDefinition
    {
        public string Name { get; set; } = "";

        public bool AutoScaleY { get; set; }

        public List<ChannelDefinition> Channels { get; }
            = new();

        public ScottPlot.WPF.WpfPlot? WpfPlot { get; set; }

        /// <summary>Plot panel height in pixels (stacked; may overflow curves viewport).</summary>
        public double HeightPx { get; set; } = 280;


        /// <summary>光标 X（与当前轴同一单位；Time 轴为 OADate）。</summary>
        public double? CursorX { get; set; }

        public CurveCursorLayer? CursorLayer { get; set; }

        /// <summary>横向选区起止（可空表示无选区）。</summary>
        public double? SelectionX1 { get; set; }

        public double? SelectionX2 { get; set; }

        /// <summary>Per-plot statistics for the active measurement region.</summary>
        public string? MeasureText { get; set; }

        public bool IsSelectingRange { get; set; }

        /// <summary>左键按住拖动竖线光标中。</summary>
        public bool IsDraggingCursor { get; set; }

        /// <summary>曲线标题栏 Auto Y 复选框，便于手动缩放时同步关闭。</summary>
        public CheckBox? AutoScaleYCheckBox { get; set; }

        public Button? EditButton { get; set; }
        public TextBlock? RailTitle { get; set; }
        public string? RailInk { get; set; }
        public TextBlock? RailValue { get; set; }
        public TextBlock? RailUnit { get; set; }
        public TextBlock? NameLabel { get; set; }
        public Button? AddChannelButton { get; set; }
        public Button? AddPlotButton { get; set; }
        public Button? RemovePlotButton { get; set; }

        /// <summary>
        /// Auto 关闭时锁定的轴范围；10Hz Refresh 不得从数据重算覆盖。
        /// </summary>
        public ScottPlot.AxisLimits? LockedLimits { get; set; }
        public (double Left, double Right)? DataRange { get; set; }

        /// <summary>最近一次绘制的 X / 各通道 Y，供光标插值。</summary>
        public LiveCurveSeries? LiveSeries { get; set; }
        public ScottPlot.Plottables.Scatter? LiveScatter { get; set; }
        public double[]? LastXs { get; set; }

        /// <summary>与 LastXs 对齐的样本缓存，供 Dashboard 冻结读数。</summary>
        public VehicleSample[]? LastSamples { get; set; }

        public List<(string ChannelId, double[] Ys)> LastChannelSeries { get; }
            = new();

        public bool IsTimeAxis { get; set; }
    }

    // ============================================================
    // Channel 数据结构
    // ============================================================

    private sealed class ChannelDefinition
    {
        /// <summary>通道 Id（见 ChannelIds / ChannelRegistry）。</summary>
        public string ChannelId { get; set; } = ChannelIds.Velocity;
    }


    // ============================================================
    // Session memory (%LocalAppData%\CMTS\session-memory.json)
    // ============================================================

    private DispatcherTimer? _sessionSaveTimer;
    private bool _restoringSession;

    private void ScheduleSessionMemorySave()
    {
        if (_restoringSession)
        {
            // Drop any pending save queued before restore started (would write empty maths).
            _sessionSaveTimer?.Stop();
            return;
        }
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ScheduleSessionMemorySave);
            return;
        }

        _sessionSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _sessionSaveTimer.Tick -= SessionSaveTimer_Tick;
        _sessionSaveTimer.Tick += SessionSaveTimer_Tick;
        _sessionSaveTimer.Stop();
        _sessionSaveTimer.Start();
    }

    private void SessionSaveTimer_Tick(object? sender, EventArgs e)
    {
        _sessionSaveTimer?.Stop();
        SaveSessionMemory();
    }

    private void SaveSessionMemory()
    {
        if (_restoringSession)
            return;

        var snap = new SessionMemorySnapshot
        {
            IsOfflineMode = _isOfflineMode,
            ActiveVboPath = _offlineFiles.Selected is { IsUnsavedCapture: false } selected ? selected.FilePath : null,
            LastVbtsPath = SessionMemoryStore.LastImportedVbtsPath,
            SelectedGateId = GateStore.Instance.SelectedId,
            AnalysisStartGateId = GateStore.Instance.AnalysisStartId,
            AnalysisEndGateId = GateStore.Instance.AnalysisEndId,
            TestResults = TestResultsPanelControl?.CaptureSettings(),
            Curves = CaptureCurvesSettings(),
        };

        // Offline overlays: VBO and KML/KMZ paths share VboFiles for backward-compatible JSON.
        foreach (var f in _offlineFiles.Files)
        {
            if (f.IsUnsavedCapture) continue;
            snap.VboFiles.Add(f.FilePath);
            snap.FileColors[f.FilePath] = f.ColorHex;
            snap.FileVisibility[f.FilePath] = f.IsVisible;
            _fileVisibilityMemory[f.FilePath] = f.IsVisible;
            _fileColorMemory[f.FilePath] = f.ColorHex;
        }

        foreach (var kv in _fileColorMemory)
        {
            if (!snap.FileColors.ContainsKey(kv.Key))
                snap.FileColors[kv.Key] = kv.Value;
        }
        snap.SingleFileColorOverrides = _singleFileColorOverrides.Where(snap.FileColors.ContainsKey).ToList();
        foreach (var kv in _fileVisibilityMemory)
            snap.FileVisibility.TryAdd(kv.Key, kv.Value);

        foreach (var g in GateStore.Instance.Gates)
            snap.Gates.Add(SessionMemoryStore.FromGate(g));

        foreach (var m in MathsChannelStore.Instance.Definitions)
            snap.MathsChannels.Add(SessionMemoryStore.FromMaths(m));

        SessionMemoryStore.Save(snap);
    }

    private async Task RestoreSessionMemoryAsync()
    {
        var snap = SessionMemoryStore.Load();
        if (snap is null)
            return;

        _sessionSaveTimer?.Stop();
        _restoringSession = true;
        try
        {
            if (snap.MathsChannels.Count > 0)
            {
                var defs = snap.MathsChannels
                    .Where(m => !string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Expression))
                    .Select(SessionMemoryStore.ToMaths)
                    .ToList();
                if (defs.Count > 0)
                {
                    if (!MathsChannelStore.Instance.TryReplaceAll(defs, out var mathsError))
                    {
                        System.Diagnostics.Debug.WriteLine(
                            "Session maths restore failed: " + mathsError);
                    }
                    else
                    {
                        RemergeMathsChannels();
                        RefreshChannelSelectorsFromRegistry();
                    }
                }
            }

            if (snap.Gates.Count > 0)
            {
                var gates = snap.Gates.Select(SessionMemoryStore.ToGate).ToList();
                GateStore.Instance.ReplaceAll(
                    gates,
                    selectedId: snap.SelectedGateId,
                    analysisStartId: snap.AnalysisStartGateId,
                    analysisEndId: snap.AnalysisEndGateId);
            }
            else if (!string.IsNullOrWhiteSpace(snap.LastVbtsPath) &&
                     File.Exists(snap.LastVbtsPath))
            {
                try
                {
                    var imported = VbtsGateImporter.ImportFile(snap.LastVbtsPath);
                    GateStore.Instance.Clear();
                    foreach (var g in imported)
                        GateStore.Instance.Add(g);
                    SessionMemoryStore.LastImportedVbtsPath = snap.LastVbtsPath;
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(snap.LastVbtsPath))
                SessionMemoryStore.LastImportedVbtsPath = snap.LastVbtsPath;

            if (snap.FileColors is { Count: > 0 })
            {
                foreach (var kv in snap.FileColors)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        _fileColorMemory[kv.Key] = kv.Value;
                }
            }

            if (snap.SingleFileColorOverrides != null)
                _singleFileColorOverrides.UnionWith(snap.SingleFileColorOverrides.Where(p => !string.IsNullOrEmpty(p) && _fileColorMemory.ContainsKey(p)));

            foreach (var pair in snap.FileVisibility)
                if (!string.IsNullOrWhiteSpace(pair.Key))
                    _fileVisibilityMemory[pair.Key] = pair.Value;

            var existing = snap.VboFiles
                .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (existing.Count > 0)
            {
                await EnterOfflineModeAsync(stopOnline: true);
                // VboFiles list holds all offline tracks (VBO and KML/KMZ).
                await LoadOfflineTrackFilesAsync(existing);
                if (_closingInProgress) return;

                if (!string.IsNullOrWhiteSpace(snap.ActiveVboPath))
                {
                    var hit = _offlineFiles.Files.FirstOrDefault(f =>
                        string.Equals(f.FilePath, snap.ActiveVboPath, StringComparison.OrdinalIgnoreCase));
                    if (hit is not null && _offlineFiles.Selected?.Id != hit.Id)
                        SelectOfflineFileKeepingCursor(hit.Id);
                }

                UpdateOfflineFileStatusLabels();
                ShowPage(dashboard: true);
            }

            if (snap.TestResults is not null)
                TestResultsPanelControl.ApplySettings(snap.TestResults);

            // VBO load rebuilds ChannelRegistry; re-merge maths so selectors / plots see them.
            if (MathsChannelStore.Instance.Definitions.Count > 0)
            {
                RemergeMathsChannels();
                RefreshChannelSelectorsFromRegistry();
            }

            ApplyCurvesSettings(snap.Curves);
        }
        finally
        {
            _sessionSaveTimer?.Stop();
            _restoringSession = false;
        }
    }

    private CurvesSettingsDto CaptureCurvesSettings()
    {
        var dto = new CurvesSettingsDto
        {
            XAxisChannelId = XAxisSelector.SelectedValue as string,
            XAutoScale = XAxisAutoScaleCheckBox.IsChecked == true,
            FollowLastMinute = FollowMinuteCheckBox.IsChecked == true,
            SinglePlotFillsViewport = _singlePlotFillsViewport && _plots.Count <= 1
        };

        foreach (var plot in _plots)
        {
            dto.Plots.Add(new PlotSettingsDto
            {
                Name = plot.Name,
                AutoScaleY = plot.AutoScaleY,
                HeightPx = plot.HeightPx > 0 ? plot.HeightPx : GetViewportFillHeight(),
                ChannelIds = plot.Channels
                    .Select(c => c.ChannelId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .ToList()
            });
        }

        return dto;
    }

    private void ApplyCurvesSettings(CurvesSettingsDto? curves)
    {
        if (curves is null || curves.Plots is null || curves.Plots.Count == 0)
        {
            // Keep the default single plot created at init; fill viewport once laid out.
            _singlePlotFillsViewport = true;
            Dispatcher.BeginInvoke(
                () => ApplySinglePlotFillHeight(rebuild: false),
                System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }

        _plots.Clear();
        _nextPlotNumber = 1;
        _singlePlotFillsViewport = curves.SinglePlotFillsViewport && curves.Plots.Count == 1;

        foreach (var p in curves.Plots)
        {
            var plot = new PlotDefinition
            {
                Name = string.IsNullOrWhiteSpace(p.Name)
                    ? $"Plot {_nextPlotNumber}"
                    : p.Name,
                AutoScaleY = p.AutoScaleY,
                HeightPx = p.HeightPx >= PlotMinHeightPx
                    ? p.HeightPx
                    : GetViewportFillHeight()
            };

            if (plot.Name.StartsWith("Plot ", StringComparison.Ordinal) &&
                int.TryParse(plot.Name.AsSpan("Plot ".Length), out var n) &&
                n >= _nextPlotNumber)
            {
                _nextPlotNumber = n + 1;
            }

            var ids = p.ChannelIds ?? new List<string>();
            foreach (var id in ids.Where(x => !string.IsNullOrWhiteSpace(x)))
                plot.Channels.Add(new ChannelDefinition { ChannelId = id });

            if (plot.Channels.Count == 0)
            {
                plot.Channels.Add(new ChannelDefinition
                {
                    ChannelId = ChannelRegistry.Instance.DefaultPlotChannelId
                });
            }

            _plots.Add(plot);
        }

        if (_nextPlotNumber <= _plots.Count)
            _nextPlotNumber = _plots.Count + 1;

        if (!string.IsNullOrWhiteSpace(curves.XAxisChannelId))
        {
            try { XAxisSelector.SelectedValue = curves.XAxisChannelId; }
            catch { /* channel may not exist yet */ }
        }

        FollowMinuteCheckBox.IsChecked = curves.FollowLastMinute && CanFollowLastMinute;
        XAxisAutoScaleCheckBox.IsChecked = FollowMinuteCheckBox.IsChecked != true &&
            (curves.XAutoScale || curves.FollowLastMinute);

        RefreshPlotContainer();
        RefreshAllPlots(force: true);

        if (_singlePlotFillsViewport)
        {
            Dispatcher.BeginInvoke(
                () => ApplySinglePlotFillHeight(rebuild: false),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

}
