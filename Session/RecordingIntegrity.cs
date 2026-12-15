using System.IO;
using System.Text.Json;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;

namespace Chassis_Master_Test_Suite.Session;

/// <summary>
/// Counts belong to one vehicle within one output. Only a drained, flushed
/// and successfully closed file confirms storage. A failed close cannot
/// establish a durable prefix: even the last readable row may be partial.
/// NetworkGaps (null when unavailable) never enter the local balance.
/// </summary>
public sealed record RecordingReport(
    string VehicleId, string FileName, long Received, long Stored,
    long QueueRejected, long Unconfirmed, long InFlight, long? NetworkGaps,
    bool Closed, string? Error)
{
    public int Interruptions { get; init; }
    public bool Incomplete => Interruptions > 0 || (Closed && Received == 0) || Error is not null || QueueRejected > 0 || Unconfirmed > 0 || NetworkGaps > 0;

    public string Describe() =>
        $"{VehicleId} · {FileName} · {(Incomplete ? "不完整" : Closed ? "已关闭" : "录制中")} " +
        $"接收 {Received}，已确认 {Stored}，队列拒收 {QueueRejected}，未确认 {Unconfirmed}，" +
        $"在途 {InFlight}，网络缺号 {NetworkGaps?.ToString() ?? "N/A"}" +
        (Interruptions == 0 ? "" : $"，连接中断 {Interruptions}") +
        (Error is null ? "" : $"，错误 {Error}");
}

/// <summary>
/// One writer lifetime including sidecar persistence. Session locks serialize
/// admission and close. File I/O runs outside the admission lock.
/// </summary>
internal sealed class RecordingOutput
{
    private sealed class Counts
    {
        public long Received;
        public long Rejected;
        public long? Gaps;
        public int Interruptions;
        public bool Interrupted;
    }

    private readonly Dictionary<string, Counts> _rows = new(StringComparer.Ordinal);
    private VboRecorder? _writer;
    private readonly string? _pendingName;
    private Queue<VehicleSample>? _pending;
    internal const int OpeningCapacity = 10000;
    public Task Opened { get; } = Task.CompletedTask;
    private readonly string _initialId;
    private volatile string? _summaryError;
    private Task? _close;
    private string? _previousDevice;

    public RecordingOutput(VboRecorder writer, string initialId = "default")
    {
        _writer = writer;
        _initialId = initialId;
    }

    // Register the segment before returning to the source. Only the worker
    // touches the filesystem. Admission stays FIFO even during the handoff.
    public RecordingOutput(string id, string stem, object gate, Func<VboRecorder> create)
    {
        _initialId = id;
        _pending = new();
        _pendingName = stem + ".vbo";
        Opened = Task.Run(() =>
        {
            VboRecorder writer;
            try { writer = create(); }
            catch
            {
                lock (gate) _pending = null;
                throw;
            }
            while (true)
            {
                lock (gate)
                {
                    if (!_pending.TryDequeue(out var sample))
                    {
                        _pending = null;
                        _writer = writer;
                        return;
                    }
                    if (!writer.TryWrite(sample)) _rows[id].Rejected++;
                }
            }
        });
    }

    public string FilePath => _writer?.FilePath ?? _pendingName!;
    public bool HasPath => _writer is not null;
    public Task Completion => _close ?? _writer?.Completion ?? Opened;
    public long DroppedSamples => _writer?.DroppedSamples ?? 0;

    public void BreakContinuity() => _previousDevice = null;

    public void MarkInterrupted(string id)
    {
        if (_previousDevice != id || !_rows.TryGetValue(id, out var counts) || counts.Interrupted)
            return;
        counts.Interrupted = true;
        counts.Interruptions++;
    }

    public void Write(VehicleSample sample)
    {
        var id = LiveVehicleRoster.ResolveKey(sample);
        if (!_rows.TryGetValue(id, out var counts))
            _rows[id] = counts = new Counts();

        if (sample.NetworkGapBefore is long gap)
        {
            counts.Gaps ??= 0;
            if (id == _previousDevice)
                counts.Gaps = RecordingGap.Add(counts.Gaps.Value, gap);
        }

        _previousDevice = id;
        counts.Interrupted = false;
        counts.Received++;
        if (_writer is null)
        {
            if (_pending is null) return;
            if (_pending.Count < OpeningCapacity) _pending.Enqueue(sample);
            else counts.Rejected++;
        }
        else if (!_writer.TryWrite(sample))
            counts.Rejected++;
    }

    public RecordingReport[] Snapshot()
    {
        var completion = _writer?.Completion ?? Opened;
        var status = completion.Status;
        var done = status == TaskStatus.RanToCompletion;
        var fault = status is TaskStatus.Faulted or TaskStatus.Canceled;
        var error = _summaryError ?? FailureName(completion);
        var closed = Opened.IsFaulted || _close is { IsCompleted: true };
        RecordingReport Row(string id, Counts c)
        {
            var accepted = c.Received - c.Rejected;
            return new(id, Path.GetFileName(FilePath) + (Opened.IsFaulted ? " (not opened)" : ""), c.Received,
                done ? accepted : 0, c.Rejected, fault ? accepted : 0,
                done || fault ? 0 : accepted, c.Gaps, closed, error) { Interruptions = c.Interruptions };
        }

        return _rows.Count == 0
            ? [Row(_initialId, new Counts())]
            : _rows.Select(p => Row(p.Key, p.Value)).ToArray();
    }

    public Task StopAsync() => _close ??= CloseAsync();

    private async Task CloseAsync()
    {
        await Opened.ConfigureAwait(false);
        await FinishAsync(_writer!.StopAsync()).ConfigureAwait(false);
    }

    private static string? FailureName(Task task) => task.IsCanceled
        ? nameof(OperationCanceledException)
        : task.Exception?.GetBaseException().GetType().Name;

    private async Task FinishAsync(Task drain)
    {
        try
        {
            await drain.ConfigureAwait(false);
        }
        finally
        {
            // No further admission after Stop. Never overwrite an existing
            // report, and never replace the original I/O exception.
            try
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                var reports = Snapshot().Select(r => r with { Closed = true }).ToArray();
                await using var stream = new FileStream(FilePath + ".integrity.json",
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                await JsonSerializer.SerializeAsync(stream, reports).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _summaryError = "integrity.json: " + ex.GetType().Name +
                    (drain.IsCompletedSuccessfully ? "" : "; VBO: " + FailureName(drain));
                if (drain.IsCompletedSuccessfully) throw;
            }
        }
    }
}

/// <summary>Fan out before the lossy display queue; there is no second write on display consumption.</summary>
internal sealed class LiveRecordingRouter(
    LiveVehicleRoster roster, RecordingSession focused, MultiDeviceRecordingSession remote)
{
    public void Record(VehicleSample sample)
    {
        if (focused.IsRecording)
        {
            var id = LiveVehicleRoster.ResolveKey(sample);
            if (roster.FocusId is null)
                roster.Ensure(id, sample.VehicleLabel);
            if (string.Equals(id, roster.FocusId, StringComparison.Ordinal))
                focused.TryWriteIfRecording(sample);
        }
        remote.TryWrite(sample);
    }
}

internal static class RecordingStatus
{
    public static (string Label, string Detail) Format(long networkLost, DataBus bus,
        IReadOnlyList<RecordingReport> focused, IReadOnlyList<RecordingReport> remote)
    {
        var detail = new List<string> { $"当前数据源网络缺号 {networkLost}（不计入本地损失）" };
        var evictions = bus.EvictedByDevice;
        var rejected = bus.RejectedPublishCount;
        var label = networkLost.ToString();
        if (evictions.Count != 0 || rejected > 0)
        {
            label += $" D{evictions.Values.Sum() + rejected}";
            detail.Add($"显示总线累计淘汰：{string.Join("，", evictions.Select(x => $"{x.Key}: {x.Value}"))}；关闭后拒收 {rejected}");
        }
        Add("右侧 Start", "R", focused);
        Add("左侧 Remote Rec", "M", remote);
        return (label, string.Join("\n", detail));

        void Add(string name, string tag, IReadOnlyList<RecordingReport> reports)
        {
            var rejectedRows = reports.Sum(r => r.QueueRejected);
            if (reports.Any(r => r.Incomplete))
                label += $" {tag}!" + (rejectedRows > 0 ? rejectedRows : "");
            foreach (var row in reports)
                detail.Add($"{name}: {row.Describe()}");
        }
    }
}
