using System.IO;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;

namespace Chassis_Master_Test_Suite.Session;

/// <summary>
/// Local multi-device VBO writers used by Remote Rec● / Rec■.
/// Independent of the single-stream <see cref="RecordingSession"/> (right Start/Stop).
/// One file per vehicle/device id; mid-session add opens a new file, remove finalizes only that file.
/// </summary>
public sealed class MultiDeviceRecordingSession : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly Dictionary<string, RecordingOutput> _recorders = new(StringComparer.Ordinal);
    private readonly List<RecordingOutput> _outputs = [];
    private readonly List<Task> _allStops = [];
    private readonly Dictionary<string, Task<string?>> _deviceStops = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecordingReport> _openErrors = new(StringComparer.Ordinal);
    private readonly List<RecordingReport> _previousErrors = [];
    private readonly Func<string, string, VboRecorder> _create;
    private Task<IReadOnlyList<string>>? _stopping;
    private readonly HashSet<string> _closedThisSession = new(StringComparer.Ordinal);
    private bool _recording;
    private bool _disposed;

    public MultiDeviceRecordingSession()
        : this(Path.Combine(AppContext.BaseDirectory, "Recordings")) { }

    internal MultiDeviceRecordingSession(string directory)
        : this(directory, RecordingSession.CreateNamedRecorder) { }

    internal MultiDeviceRecordingSession(string directory, Func<string, string, VboRecorder> create)
    {
        _create = create ?? throw new ArgumentNullException(nameof(create));
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Directory is required.", nameof(directory));
        _directory = directory;
    }

    public bool IsRecording
    {
        get { lock (_gate) return _recording; }
    }

    // A later source switch should join an active drain, but must not
    // rethrow a previously reported failure from a completed session.
    internal bool HasPendingRecording
    {
        get { lock (_gate) return _recording || _stopping is { IsCompleted: false }; }
    }

    // Retain disconnected files and failures until a new session begins.
    public IReadOnlyList<RecordingReport> Reports
    {
        get
        {
            lock (_gate)
                return _outputs.SelectMany(o => o.Snapshot())
                    .Concat(_previousErrors).Concat(_openErrors.Values).ToArray();
        }
    }

    public IReadOnlyList<string> CurrentFilePaths
    {
        get
        {
            lock (_gate)
                return CurrentPathsUnlocked();
        }
    }

    public IReadOnlyList<string> Start(
        IEnumerable<(string DeviceId, string? Label)> devices,
        DateTime? now = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_recording)
            {
                if (_stopping is { IsCompleted: false })
                    throw new InvalidOperationException("Previous local recordings are still closing.");
                _recording = true;
                _stopping = null;
                _closedThisSession.Clear();
                _deviceStops.Clear();
                _outputs.Clear();
                _allStops.Clear();
                _openErrors.Clear();
                _previousErrors.Clear();
            }
            var stamp = now ?? DateTime.Now;
            var failures = new List<Exception>();
            foreach (var device in devices)
            {
                try { OpenDevice(device.DeviceId, device.Label, stamp); }
                catch (Exception ex) when (IsStorageError(ex)) { failures.Add(ex); }
            }
            if (failures.Count != 0) throw new AggregateException(failures);
            return CurrentPathsUnlocked();
        }
    }

    public string? EnsureDevice(string deviceId, string? label = null, DateTime? now = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_recording)
                return null;
            return OpenDevice(deviceId, label, now ?? DateTime.Now);
        }
    }

    private string? OpenDevice(string deviceId, string? label, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        var key = deviceId.Trim();
        _closedThisSession.Remove(key);
        _deviceStops.Remove(key);
        if (_openErrors.Remove(key, out var previous)) _previousErrors.Add(previous);
        return EnsureUnlocked(key, label, now);
    }

    public void TryWrite(VehicleSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        lock (_gate)
        {
            if (_disposed || !_recording)
                return;

            var key = LiveVehicleRoster.ResolveKey(sample);
            if (!_recorders.TryGetValue(key, out var recorder))
            {
                if (_closedThisSession.Contains(key))
                    return;
                if (!_openErrors.ContainsKey(key))
                {
                    try { EnsureUnlocked(key, sample.VehicleLabel, DateTime.Now); }
                    catch (Exception ex) when (IsStorageError(ex))
                    {
                        // Keep the source alive. Reports retain the failure, and
                        // an explicit reconnect can retry in a fresh segment.
                    }
                }
                if (_openErrors.TryGetValue(key, out var failure))
                {
                    _openErrors[key] = failure with
                    {
                        Received = failure.Received + 1,
                        Unconfirmed = failure.Unconfirmed + 1,
                        NetworkGaps = sample.NetworkGapBefore is long gap
                            ? RecordingGap.Add(failure.NetworkGaps ?? 0, failure.Received == 0 ? 0 : gap)
                            : failure.NetworkGaps
                    };
                    return;
                }
                recorder = _recorders[key];
            }

            recorder.Write(sample);
        }
    }

    public Task<string?> StopDeviceAsync(string deviceId)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return Task.FromResult<string?>(null);
            var key = deviceId.Trim();
            if (_deviceStops.TryGetValue(key, out var pending)) return pending;
            _closedThisSession.Add(key);
            if (!_recorders.Remove(key, out var recorder))
                return Task.FromResult<string?>(null);
            var stop = WaitPathAsync(recorder.StopAsync(), recorder.FilePath);
            _allStops.Add(stop);
            return _deviceStops[key] = stop;
        }
    }

    public Task<IReadOnlyList<string>> StopAsync()
    {
        lock (_gate)
        {
            if (_stopping is not null) return _stopping;
            _recording = false;
            var paths = CurrentPathsUnlocked();
            foreach (var key in _recorders.Keys.ToArray())
                StopDeviceAsync(key);
            // Includes already-detached devices and past generations of the
            // same device. Never report success before every writer closes.
            return _stopping = WaitAllAsync(_allStops.ToArray(),
                paths, _openErrors.Count + _previousErrors.Count);
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            _disposed = true;
        return new ValueTask(StopAsync());
    }

    internal static string BuildFileStem(DateTime now, string deviceId, string? label)
    {
        var idToken = SanitizeFileToken(deviceId);
        if (idToken.Length == 0)
            idToken = "device";
        var labelToken = SanitizeFileToken(label);
        if (labelToken.Length == 0 ||
            string.Equals(labelToken, idToken, StringComparison.OrdinalIgnoreCase))
            return $"CMTS_{now:yyyyMMdd_HHmmss}_{idToken}";
        return $"CMTS_{now:yyyyMMdd_HHmmss}_{labelToken}_{idToken}";
    }

    internal static string SanitizeFileToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        // Use a portable set so stems stay valid on Windows even if tests run on Linux CI.
        var invalid = Path.GetInvalidFileNameChars()
            .Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*'])
            .Distinct()
            .ToArray();
        var chars = value.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c <= 32 || Array.IndexOf(invalid, c) >= 0)
                chars[i] = '_';
        }

        var text = new string(chars);
        while (text.Contains("__", StringComparison.Ordinal))
            text = text.Replace("__", "_", StringComparison.Ordinal);
        text = text.Trim('_');
        const int maxLength = 40;
        if (text.Length > maxLength)
            text = text[..maxLength].Trim('_');
        return text;
    }

    private string? EnsureUnlocked(string deviceId, string? label, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return null;
        var key = deviceId.Trim();
        if (_recorders.TryGetValue(key, out var existing))
            return existing.FilePath;

        var stem = BuildFileStem(now, key, label);
        try
        {
            var output = new RecordingOutput(_create(_directory, stem), key);
            _recorders.Add(key, output);
            _outputs.Add(output);
            return output.FilePath;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _openErrors[key] = new RecordingReport(key, stem + ".vbo (not opened)", 0,
                0, 0, 0, 0, null, true, ex.GetType().Name);
            throw;
        }
    }

    private List<string> CurrentPathsUnlocked() =>
        _recorders.Values.Select(recorder => recorder.FilePath).ToList();

    private static async Task<string?> WaitPathAsync(Task stopping, string? path)
    {
        await stopping.ConfigureAwait(false);
        return path;
    }

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static async Task<IReadOnlyList<string>> WaitAllAsync(
        Task[] drains, List<string> paths, int openFailures)
    {
        await Task.WhenAll(drains).ConfigureAwait(false);
        if (openFailures > 0)
            throw new IOException($"Failed to open {openFailures} local recording(s).");
        return paths;
    }
}
