using System.IO;
using System.Text.Json;
using System.Diagnostics;
using System.Windows.Threading;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Map;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>
/// Owns the WebView2/Cesium boundary. The rest of the application continues to
/// deal only in VehicleSample objects and does not depend on Cesium concepts.
/// </summary>
internal sealed class TrackMap3DController
{
    private const int MaxPointsPerTrack = 20_000;
    private const string VirtualHost = "cmts-trackmap.local";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly WebView2CompositionControl _webView;
    private bool _initialized;
    private Task? _initializationTask;
    private TaskCompletionSource? _pageLoad;
    private bool _pageReady;
    private bool _active;
    private IReadOnlyList<TrackMapPanel.TrackLayer> _tracks = Array.Empty<TrackMapPanel.TrackLayer>();
    private IReadOnlyList<TrackMapPanel.TrackLayer> _sentSceneTracks = Array.Empty<TrackMapPanel.TrackLayer>();
    private long _sceneRevision;
    private int? _selectedTrackSourceIndex;
    private readonly Dictionary<VehicleSample, (int TrackId, int SampleIndex)> _sampleLocations =
        new(ReferenceEqualityComparer.Instance);
    private VehicleSample? _cursor;
    private IReadOnlyList<TrackMapPanel.CompareCursor> _compareCursors = Array.Empty<TrackMapPanel.CompareCursor>();
    private string _altitudeMode = "ground";
    private IReadOnlyList<GateDto> _gates = Array.Empty<GateDto>();
    private readonly Stopwatch _sendStopwatch = Stopwatch.StartNew();
    private readonly TrackUpdateGate _sceneGate = new();
    private readonly VehicleHeadingResolver _headingResolver = new();
    private LiveTrackGeometry? _liveGeometry;
    private readonly DispatcherTimer _livePoseTimer;
    private VehicleSample? _lastLiveSample;
    private double? _liveHeading;
    private long _livePoseId, _awaitingPose;
    private bool SingleLiveTrack => _tracks.Count == 1 && _tracks[0].IsLive && _tracks[0].IsVisible;
    public Func<VehicleSample?>? ReadLiveSample { get; init; }
    private MapTileSource _mapSource = MapTileSources.Resolve(MapTileSources.DefaultId, null);

    public TrackMap3DController(WebView2CompositionControl webView)
    {
        _webView = webView;
        _livePoseTimer = new DispatcherTimer(DispatcherPriority.Render, webView.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _livePoseTimer.Tick += (_, _) => SendLatestLivePose();
        webView.IsVisibleChanged += (_, _) => UpdateLiveTimer();
    }

    public event Action<string>? StatusChanged;
    public event Action? Ready;
    public event Action? ManualDrag;
    public event Action<IReadOnlyList<VehicleSample>, int, int>? SampleSelected;
    public event Action<Guid>? GateSelected;

    public Task EnsureInitializedAsync()
    {
        if (_pageReady)
        {
            StatusChanged?.Invoke(string.Empty);
            return Task.CompletedTask;
        }
        if (_initializationTask is { IsCompleted: false })
            return _initializationTask;
        return _initializationTask = InitializePageAsync();
    }

    private async Task InitializePageAsync()
    {
        try
        {
            await _webView.EnsureCoreWebView2Async().WaitAsync(TimeSpan.FromSeconds(30));
            if (!_initialized)
            {
                _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                _webView.CoreWebView2.ProcessFailed += (_, e) =>
                {
                    _pageReady = false;
                    UpdateLiveTimer();
                    _pageLoad?.TrySetException(new InvalidOperationException($"3D renderer stopped ({e.ProcessFailedKind})."));
                    StatusChanged?.Invoke($"3D renderer stopped ({e.ProcessFailedKind}). Switch to 2D and try again.");
                };
                _webView.CoreWebView2.NavigationCompleted += (_, e) =>
                {
                    if (!e.IsSuccess)
                        _pageLoad?.TrySetException(new InvalidOperationException($"3D page navigation failed: {e.WebErrorStatus}"));
                };
                _initialized = true;
            }

            var contentFolder = Path.Combine(AppContext.BaseDirectory, "Assets", "TrackMap3D");
            if (!Directory.Exists(contentFolder))
                throw new DirectoryNotFoundException($"3D map assets were not found: {contentFolder}");

            _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                VirtualHost,
                contentFolder,
                CoreWebView2HostResourceAccessKind.DenyCors);
            _pageLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Navigate explicitly on retries; assigning the same Source need not reload.
            _webView.CoreWebView2.Navigate($"https://{VirtualHost}/index.html");
            await _pageLoad.Task.WaitAsync(TimeSpan.FromSeconds(45));
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"3D map could not finish loading. Switch to 2D and back to retry.\n{ex.Message}");
        }
    }

    public void SetTracks(IReadOnlyList<TrackMapPanel.TrackLayer> tracks)
    {
        if (tracks.Count != _tracks.Count || tracks.Where((track, index) => index < _tracks.Count
            && (track.IsVisible != _tracks[index].IsVisible || track.SourceIndex != _tracks[index].SourceIndex)).Any())
            _sceneGate.Reset();
        _tracks = tracks;
        UpdateLiveTimer();
        if (!_active)
            return;

        var stamps = tracks.Select(track => new TrackUpdateStamp(
            track.Identity ?? track.Samples,
            track.Samples.Count > 0 ? track.Samples[0] : null,
            track.Samples.Count > 0 ? track.Samples[^1] : null,
            track.Samples.Count, track.Name, track.ColorHex, track.IsLive)).ToArray();
        // Endpoint references distinguish a rolling full buffer from unchanged
        // data even when Count remains constant. Snapshot containers are ignored.
        if (!_sceneGate.TryAccept(stamps, _sendStopwatch.ElapsedMilliseconds, SingleLiveTrack ? 200 : 1000))
            return;

        RebuildSampleLocations();
        SendScene(allowAppend: true);
    }

    public void SetActive(bool active)
    {
        _active = active;
        UpdateLiveTimer();
        if (active)
        {
            _sceneGate.Reset();
            RebuildSampleLocations();
            SendImagery();
            SendScene();
            SendGates();
            if (_compareCursors.Count > 0)
                SetCompareCursors(_compareCursors);
            else
                SetCursor(_cursor);
        }
    }

    public void Clear()
    {
        _tracks = Array.Empty<TrackMapPanel.TrackLayer>();
        _sentSceneTracks = Array.Empty<TrackMapPanel.TrackLayer>();
        _sceneRevision++;
        _liveGeometry = null;
        UpdateLiveTimer();
        _sampleLocations.Clear();
        _cursor = null;
        _compareCursors = Array.Empty<TrackMapPanel.CompareCursor>();
        _sceneGate.Reset();
        _gates = Array.Empty<GateDto>();
        Post(new { type = "clear" });
    }

    public void SetCursor(VehicleSample? sample, bool animateMap = false, VehicleSample? nextSample = null, double fraction = 0)
    {
        _lastLiveSample = null;
        _cursor = sample;
        _compareCursors = Array.Empty<TrackMapPanel.CompareCursor>();
        if (!_pageReady || !_active)
            return;

        Post(new
        {
            type = "cursor",
            transitionMs = animateMap ? 33 : 0,
            payload = ToCursorPoint(sample),
            next = nextSample is not null && sample is not null && nextSample.Timestamp > sample.Timestamp
                && nextSample.Timestamp - sample.Timestamp <= 10000 ? ToCursorPoint(nextSample) : null,
            fraction
        });
    }

    public void FinishCursorAnimation() => Post(new { type = "finishCursor" });

    private void UpdateLiveTimer()
    {
        bool enabled = _active && _pageReady && _webView.IsVisible && SingleLiveTrack;
        if (_livePoseTimer.IsEnabled == enabled) return;
        _livePoseTimer.IsEnabled = enabled;
        _awaitingPose = 0;
        _lastLiveSample = null;
        _liveHeading = null;
    }

    private void SendLatestLivePose()
    {
        if (_awaitingPose != 0 || _cursor is not null || _compareCursors.Count != 0) return;
        var sample = ReadLiveSample?.Invoke();
        if (sample is null || ReferenceEquals(sample, _lastLiveSample)) return;
        object? point = null;
        if (TrackProjection.IsValidGps(sample))
        {
            double heading = VehicleHeadingResolver.ResolveLive(sample, _lastLiveSample, _liveHeading);
            if (_lastLiveSample is { } last && last.Longitude == sample.Longitude && last.Latitude == sample.Latitude
                && last.Altitude.Equals(sample.Altitude) && heading == _liveHeading)
            {
                _lastLiveSample = sample;
                return;
            }
            _liveHeading = heading;
            // The latest fix may be newer than the slow polyline snapshot. It already
            // belongs to the single live source and never needs a history lookup.
            point = new { trackId = 0, live = true,
                longitude = sample.Longitude, latitude = sample.Latitude,
                altitude = double.IsFinite(sample.Altitude) ? sample.Altitude : 0, heading = _liveHeading };
        }
        else if (_lastLiveSample is not null && !TrackProjection.IsValidGps(_lastLiveSample))
        {
            _lastLiveSample = sample;
            return;
        }
        _lastLiveSample = sample;
        _awaitingPose = ++_livePoseId;
        Post(new { type = "liveCursor", id = _awaitingPose, payload = point });
    }

    public void SetCompareCursors(IReadOnlyList<TrackMapPanel.CompareCursor> cursors)
    {
        _lastLiveSample = null;
        _compareCursors = cursors ?? Array.Empty<TrackMapPanel.CompareCursor>();
        _cursor = null;
        if (!_pageReady || !_active)
            return;
        Post(new
        {
            type = "cursors",
            payload = _compareCursors.Select(cursor =>
                ToCursorPoint(cursor.Sample, cursor.ColorHex, cursor.RunNumber))
                .Where(point => point is not null)
                .ToArray()
        });
    }

    public void SetDisplay(string altitudeMode)
    {
        _altitudeMode = altitudeMode == "ground" ? "ground" : "recorded";
        if (_active)
        {
            // Force a full scene resend so JS recreates polylines when clamp/height mode changes.
            _sceneGate.Reset();
            RebuildSampleLocations();
            SendScene();
            SendGates();
            if (_compareCursors.Count > 0)
                SetCompareCursors(_compareCursors);
            else
                SetCursor(_cursor);
        }
    }

    public void SetGates(IReadOnlyList<GateDto> gates)
    {
        gates ??= Array.Empty<GateDto>();
        if (_gates.SequenceEqual(gates)) return;
        _gates = gates;
        if (_active)
            SendGates();
    }

    public void SetImagery(MapTileSource source)
    {
        _mapSource = source;
        if (_active)
            SendImagery();
    }

    private bool _followVehicle;
    public void SetFollowVehicle(bool enabled)
    {
        _followVehicle = enabled;
        Post(new { type = "followVehicle", enabled });
    }
    private bool _chaseVehicle;
    public void SetChaseVehicle(bool enabled)
    {
        _chaseVehicle = enabled;
        Post(new { type = "chaseVehicle", enabled });
    }
    public void Fit() => Post(new { type = "fit" });

    public void SetSelectedTrack(int sourceIndex)
    {
        _selectedTrackSourceIndex = sourceIndex;
        Post(new { type = "selectedTrack", trackId = SelectedTrackId });
    }

    private int SelectedTrackId
    {
        get
        {
            for (var i = 0; i < _tracks.Count; i++)
                if (_tracks[i].SourceIndex == _selectedTrackSourceIndex)
                    return i;
            return _selectedTrackSourceIndex is null && _tracks.Count > 0 ? 0 : -1;
        }
    }

    private void RebuildSampleLocations()
    {
        // Do not pre-index every sample: a multi-million-point NCOM track would
        // allocate a Dictionary with millions of entries and hitch the UI.
        // Cursor look-ups use Sequence (O(tracks)) with a small LRU cache.
        _sampleLocations.Clear();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var document = JsonDocument.Parse(e.WebMessageAsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var typeElement))
                return;

            switch (typeElement.GetString())
            {
                case "ready":
                    _pageReady = true;
                    UpdateLiveTimer();
                    _pageLoad?.TrySetResult();
                    SetFollowVehicle(_followVehicle);
                    SetChaseVehicle(_chaseVehicle);
#if DEBUG
                    // F5 acceptance: display actual Cesium frame rate, not the target cap.
                    Post(new { type = "diagnostics", showFps = true });
#endif
                    StatusChanged?.Invoke(string.Empty);
                    if (_active)
                    {
                        SendImagery();
                        SendScene();
                        SendGates();
                        if (_compareCursors.Count > 0)
                            SetCompareCursors(_compareCursors);
                        else
                            SetCursor(_cursor);
                    }
                    Ready?.Invoke();
                    break;
                case "liveCursorDrawn":
                    if (root.TryGetProperty("id", out var poseId) && poseId.TryGetInt64(out var id) && id == _awaitingPose)
                    {
                        _awaitingPose = 0;
                        if (_livePoseTimer.IsEnabled) SendLatestLivePose();
                    }
                    break;
                case "resyncTracks":
                    if (_active) SendScene();
                    break;
                case "status":
                    if (root.TryGetProperty("message", out var message))
                    {
                        if (!_pageReady && !string.IsNullOrWhiteSpace(message.GetString()))
                            _pageLoad?.TrySetException(new InvalidOperationException(message.GetString()));
                        StatusChanged?.Invoke(message.GetString() ?? string.Empty);
                    }
                    break;
                case "manualDrag":
                    _followVehicle = false;
                    ManualDrag?.Invoke();
                    break;
                case "sampleSelected":
                    if (root.TryGetProperty("trackId", out var trackIdElement)
                        && root.TryGetProperty("sampleIndex", out var sampleIndexElement)
                        && trackIdElement.TryGetInt32(out var trackId)
                        && sampleIndexElement.TryGetInt32(out var sampleIndex)
                        && root.TryGetProperty("sceneRevision", out var revisionElement)
                        && revisionElement.TryGetInt64(out var revision)
                        && revision == _sceneRevision
                        && trackId >= 0 && trackId < _sentSceneTracks.Count
                        && _sentSceneTracks[trackId].IsVisible)
                    {
                        // The live ring buffer can advance while geometry is
                        // throttled. Resolve against the scene actually sent.
                        var track = _sentSceneTracks[trackId];
                        SampleSelected?.Invoke(track.Samples,
                            track.SourceIndex >= 0 ? track.SourceIndex : trackId, sampleIndex);
                    }
                    break;
                case "gateSelected":
                    if (root.TryGetProperty("gateId", out var gateIdElement)
                        && Guid.TryParse(gateIdElement.GetString(), out var gateId)
                        && _gates.Any(gate => Guid.TryParse(gate.Id, out var existing) && existing == gateId))
                        GateSelected?.Invoke(gateId);
                    break;
            }
        }
        catch
        {
            // Ignore malformed messages from page code; no untrusted page is loaded here.
        }
    }

    private void SendScene(bool allowAppend = false)
    {
        if (!_pageReady)
            return;

        var previous = _sentSceneTracks;
        _sentSceneTracks = _tracks.ToArray();
        long baseRevision = _sceneRevision++;
        TrackDto[] payload;
        if (SingleLiveTrack)
        {
            var layer = _tracks[0];
            if (_liveGeometry is null || previous.Count != 1 || !previous[0].IsLive
                || !Equals(layer.Identity, previous[0].Identity) || layer.SourceIndex != previous[0].SourceIndex
                || layer.Name != previous[0].Name || layer.ColorHex != previous[0].ColorHex)
            {
                _liveGeometry = new LiveTrackGeometry(MaxPointsPerTrack);
                _liveHeading = null;
                _lastLiveSample = null;
            }
            int keep = _liveGeometry.Update(layer.Samples);
            if (allowAppend && keep > 0)
            {
                Post(new { type = "trackAppend", baseRevision, sceneRevision = _sceneRevision,
                    keep, points = _liveGeometry.PointsFrom(keep) });
                return;
            }
            payload = [new TrackDto(0, layer.Name, layer.ColorHex, _liveGeometry.HasAltitude,
                _liveGeometry.PointsFrom(0), IsLive: true)];
        }
        else
        {
            _liveGeometry = null;
            payload = _sentSceneTracks.Select((track, index) => BuildTrack(track, index)).ToArray();
        }

        Post(new
        {
            type = "tracks",
            payload = new
            {
                tracks = payload,
                selectedTrackId = SelectedTrackId,
                sceneRevision = _sceneRevision,
                altitudeMode = _altitudeMode
            }
        });
    }

    private void SendGates()
    {
        if (!_pageReady)
            return;
        Post(new
        {
            type = "gates",
            payload = _gates
        });
    }

    private void SendImagery()
    {
        var url = _mapSource.UrlTemplate
            .Replace("{Z}", "{z}", StringComparison.Ordinal)
            .Replace("{X}", "{x}", StringComparison.Ordinal)
            .Replace("{Y}", "{y}", StringComparison.Ordinal)
            .Replace("{S}", "{s}", StringComparison.Ordinal)
            .Replace("{Q}", "{q}", StringComparison.Ordinal);
        Post(new
        {
            type = "imagery",
            payload = new
            {
                id = _mapSource.Id,
                url,
                maximumLevel = _mapSource.MaxZoom,
                attribution = _mapSource.Attribution
            }
        });
    }

    private static TrackDto BuildTrack(TrackMapPanel.TrackLayer track, int index)
    {
        var valid = track.Samples
            .Select((sample, originalIndex) => (Sample: sample, OriginalIndex: originalIndex))
            .Where(item => TrackProjection.IsValidGps(item.Sample))
            .ToList();
        if (valid.Count == 0)
            return new TrackDto(index, track.Name, track.ColorHex, false, new List<double[]>(), IsVisible: track.IsVisible);

        var finiteAltitudes = valid
            .Select(item => item.Sample.Altitude)
            .Where(double.IsFinite)
            .ToArray();
        // Importers historically used 0 for a missing altitude. Until the data
        // model carries explicit provenance, an all-zero track is treated as no altitude.
        var hasAltitude = finiteAltitudes.Any(value => Math.Abs(value) > 0.01);
        var baseline = hasAltitude ? finiteAltitudes.Min() : 0.0;
        var indices = SelectIndices(valid.Count, MaxPointsPerTrack);
        var points = new List<double[]>(indices.Count);
        foreach (var i in indices)
        {
            var sample = valid[i].Sample;
            points.Add(new[]
            {
                sample.Longitude,
                sample.Latitude,
                double.IsFinite(sample.Altitude) ? sample.Altitude : 0.0,
                (double)valid[i].OriginalIndex
            });
        }

        return new TrackDto(
            index,
            string.IsNullOrWhiteSpace(track.Name) ? $"Track {index + 1}" : track.Name,
            string.IsNullOrWhiteSpace(track.ColorHex) ? "#42A5F5" : track.ColorHex,
            hasAltitude,
            points,
            baseline,
            track.IsVisible);
    }

    private static List<int> SelectIndices(int count, int maximum)
    {
        if (count <= maximum)
            return Enumerable.Range(0, count).ToList();

        var result = new List<int>(maximum) { 0 };
        var step = (count - 1.0) / (maximum - 1.0);
        for (var i = 1; i < maximum - 1; i++)
            result.Add((int)Math.Round(i * step));
        result.Add(count - 1);
        return result;
    }

    private object? ToCursorPoint(
        VehicleSample? sample,
        string? color = null,
        int? runNumber = null)
    {
        if (sample is null || !TrackProjection.IsValidGps(sample))
            return null;

        var location = _sampleLocations.TryGetValue(sample, out var found)
            ? found
            : FindSampleLocation(sample);
        if (location.Item1 >= 0 && location.Item1 < _tracks.Count && !_tracks[location.Item1].IsVisible)
            return null;
        return new
        {
            trackId = location.Item1,
            sampleIndex = location.Item2,
            longitude = sample.Longitude,
            latitude = sample.Latitude,
            altitude = double.IsFinite(sample.Altitude) ? sample.Altitude : 0.0,
            heading = ResolveCursorHeadingDeg(sample, location.Item1, location.Item2),
            color,
            runNumber
        };
    }

    /// <summary>
    /// Body heading when recorded; otherwise moving course with a stable heading at rest.
    /// </summary>
    private double ResolveCursorHeadingDeg(VehicleSample sample, int trackId, int sampleIndex)
    {
        var samples = trackId >= 0 && trackId < _tracks.Count ? _tracks[trackId].Samples : null;
        return _headingResolver.Resolve(sample, samples, sampleIndex);
    }

    private (int TrackId, int SampleIndex) FindSampleLocation(VehicleSample sample)
    {
        for (var trackId = 0; trackId < _tracks.Count; trackId++)
        {
            var samples = _tracks[trackId].Samples;
            // Importers assign Sequence = index in the track list; O(1) when true.
            if (sample.Sequence >= 0
                && sample.Sequence < samples.Count
                && ReferenceEquals(samples[(int)sample.Sequence], sample))
            {
                var location = (trackId, (int)sample.Sequence);
                CacheSampleLocation(sample, location);
                return location;
            }
        }

        // Rare fallback (trimmed history / mismatched Sequence): linear scan.
        for (var trackId = 0; trackId < _tracks.Count; trackId++)
        {
            var samples = _tracks[trackId].Samples;
            for (var sampleIndex = samples.Count - 1; sampleIndex >= 0; sampleIndex--)
            {
                if (!ReferenceEquals(samples[sampleIndex], sample))
                    continue;
                var location = (trackId, sampleIndex);
                CacheSampleLocation(sample, location);
                return location;
            }
        }

        return (-1, -1);
    }

    private void CacheSampleLocation(
        VehicleSample sample,
        (int TrackId, int SampleIndex) location)
    {
        // Keep the cache tiny so large offline tracks do not grow it unbounded.
        if (_sampleLocations.Count > 256)
            _sampleLocations.Clear();
        _sampleLocations[sample] = location;
    }

    private void Post(object value)
    {
        if (!_pageReady || _webView.CoreWebView2 is null)
            return;
        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(value, JsonOptions));
    }

    private sealed record TrackDto(
        int Id,
        string Name,
        string Color,
        bool HasAltitude,
        List<double[]> Points,
        double Baseline = 0.0,
        bool IsVisible = true,
        bool IsLive = false);

    public sealed record GateDto(
        string Id,
        string Name,
        string ColorHex,
        double Lat0,
        double Lon0,
        double Alt0,
        double Lat1,
        double Lon1,
        double Alt1,
        bool Selected);
}
