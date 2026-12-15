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

    internal bool IsClosing
    {
        get { lock (_gate) return _stopping is { IsCompleted: false }; }
    }

    internal bool HasOpenDevice(string? id)
    {
        lock (_gate)
            return _recording && id is not null && _recorders.TryGetValue(id.Trim(), out var output)
                && output.HasPath;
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
                return _outputs.SelectMany(o => o.Snapshot()).ToArray();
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
        RecordingOutput[] starting;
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
            }
            var stamp = now ?? DateTime.Now;
            starting = devices.Select(d => OpenDevice(d.DeviceId, d.Label, stamp))
                .OfType<RecordingOutput>().ToArray();
        }
        // Explicit starts keep their synchronous path/error contract.
        Task.WaitAll(starting.Select(o => o.Opened).ToArray());
        return CurrentFilePaths;
    }

    public string? EnsureDevice(string deviceId, string? label = null, DateTime? now = null) =>
        EnsureDeviceAsync(deviceId, label, now).GetAwaiter().GetResult();

    public async Task<string?> EnsureDeviceAsync(string deviceId, string? label = null, DateTime? now = null)
    {
        RecordingOutput? output;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_recording) return null;
            output = OpenDevice(deviceId, label, now ?? DateTime.Now);
        }
        if (output is null) return null;
        await output.Opened.ConfigureAwait(false);
        return output.FilePath;
    }

    private RecordingOutput? OpenDevice(string deviceId, string? label, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        var key = deviceId.Trim();
        _closedThisSession.Remove(key);
        _deviceStops.Remove(key);
        if (_recorders.TryGetValue(key, out var current))
        {
            if (!current.Opened.IsFaulted) return current;
            _allStops.Add(current.StopAsync());
        }
        var stem = BuildFileStem(now, key, label);
        var output = new RecordingOutput(key, stem, _gate, () => _create(_directory, stem));
        _recorders[key] = output;
        _outputs.Add(output);
        return output;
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
                recorder = OpenDevice(key, sample.VehicleLabel, DateTime.Now)!;
            }
            recorder.Write(sample);
        }
    }

    public Task<string?> StopDeviceAsync(string deviceId, bool interrupted = false)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return Task.FromResult<string?>(null);
            var key = deviceId.Trim();
            if (_deviceStops.TryGetValue(key, out var pending)) return pending;
            _closedThisSession.Add(key);
            if (!_recorders.Remove(key, out var recorder))
                return Task.FromResult<string?>(null);
            if (interrupted) recorder.MarkInterrupted(key);
            var stop = WaitPathAsync(recorder);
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
            var active = _recorders.Values.ToArray();
            foreach (var key in _recorders.Keys.ToArray())
                StopDeviceAsync(key);
            // Includes already-detached devices and past generations of the
            // same device. Never report success before every writer closes.
            return _stopping = WaitAllAsync(_allStops.ToArray(), active);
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

    private List<string> CurrentPathsUnlocked() =>
        _recorders.Values.Where(o => o.HasPath).Select(o => o.FilePath).ToList();

    private static async Task<string?> WaitPathAsync(RecordingOutput output)
    {
        await output.StopAsync().ConfigureAwait(false);
        return output.FilePath;
    }

    private static async Task<IReadOnlyList<string>> WaitAllAsync(
        Task[] drains, RecordingOutput[] active)
    {
        await Task.WhenAll(drains).ConfigureAwait(false);
        return active.Select(o => o.FilePath).ToArray();
    }
}
