using System.Text.Json;
using Chassis_Master_Test_Suite.Communication.Remote;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;
using Chassis_Master_Test_Suite.Session;

namespace ChassisMasterTestSuite.Tests;

public class RecordingIntegrityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cmts-integrity-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static VehicleSample S(string id, int n, long? gap = 0) => new()
    {
        VehicleId = id, Sequence = n, Timestamp = 1700000000000L + n * 10, SpeedKph = n,
        NetworkGapBefore = gap
    };

    [Theory]
    [InlineData(151, 50)]
    [InlineData(1, 0)]
    public async Task Reconnect_RecordsBoundaryAndRebasesOnlyOnRollback(int resumed, int missing)
    {
        await using var left = new MultiDeviceRecordingSession(_dir);
        await using var right = new RecordingSession(() => RecordingSession.CreateDefaultRecorder(_dir, DateTime.Now));
        var bus = new DataBus(8, new LiveRecordingRouter(new LiveVehicleRoster(), right, left).Record);
        using var remote = new CMTSRemoteDataSource(bus, new CMTSRemoteOptions { Host = "localhost" });
        void Send(int seq) => remote.HandleIncoming(JsonSerializer.Serialize(new
        {
            v = 1, type = "stream.sample", deviceId = "A",
            payload = new { seq, measureTimeMs = 1700000000000L + seq * 10L, speedKph = seq }
        }));

        left.Start([("A", null)]);
        right.ApplyState(RecordingState.Recording);
        Send(100);
        right.MarkInterrupted("A");
        right.MarkInterrupted("A"); // Multiple state changes during one outage.
        var old = await left.StopDeviceAsync("A", interrupted: true);
        remote.BeginSequenceWindow();
        var opening = left.EnsureDeviceAsync("A");
        Send(resumed);
        Send(resumed + 1);
        await opening;
        await Task.WhenAll(left.StopAsync(), right.StopAsync());

        Assert.Equal(missing, remote.Stats.Lost);
        Assert.Equal(0, remote.Stats.OutOfOrder);
        var focused = Assert.Single(right.Reports);
        Assert.Equal(missing, focused.NetworkGaps);
        foreach (var row in new[] { focused, left.Reports.Single(r => r.FileName == Path.GetFileName(old)) })
        {
            Assert.True(row.Incomplete);
            Assert.Equal(1, row.Interruptions);
            var json = File.ReadAllText(Path.Combine(_dir, row.FileName + ".integrity.json"));
            Assert.Equal(row, Assert.Single(JsonSerializer.Deserialize<RecordingReport[]>(json)!));
        }
        Assert.False(left.Reports.Single(r => r.Stored == 2).Incomplete);
    }

    [Fact]
    public async Task BlockedOpen_IsBoundedAndDoesNotBlockOtherDevicesOrLoseStop()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var left = new MultiDeviceRecordingSession(_dir, (dir, stem) =>
        {
            if (stem.EndsWith("_A", StringComparison.Ordinal))
            {
                entered.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            }
            return RecordingSession.CreateNamedRecorder(dir, stem);
        });
        left.Start([("B", null)]);
        var bus = new DataBus(4, left.TryWrite);
        try
        {
            var first = Task.Run(() => bus.TryPublish(S("A", 1)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await Task.Run(() => bus.TryPublish(S("B", 1))).WaitAsync(TimeSpan.FromSeconds(5)));
            for (int i = 2; i <= RecordingOutput.OpeningCapacity + 1; i++)
                left.TryWrite(S("A", i));
            Assert.Equal(1, left.Reports.Single(r => r.VehicleId == "A").QueueRejected);
            var stop = left.StopAsync();
            Assert.False(stop.IsCompleted);
            Assert.True(left.HasPendingRecording);
            Assert.True(left.IsClosing);
            Assert.Throws<InvalidOperationException>(() => left.Start([("B", null)]));
            release.Set();
            var paths = await stop.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(2, paths.Count);
            Assert.False(left.HasPendingRecording);
            Assert.False(left.IsClosing);
            Assert.Equal(1, left.Reports.Single(r => r.VehicleId == "B").Stored);
            var a = left.Reports.Single(r => r.VehicleId == "A");
            CheckBalance(a);
            Assert.Equal(RecordingOutput.OpeningCapacity, a.Stored);
            Assert.Equal(1, a.QueueRejected);
            Assert.True(a.Incomplete);
            left.Start([("B", null)]);
            await left.StopAsync();
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task DisplayOverflow_RemoteAndFocusedRecordingsStayIndependent()
    {
        var roster = new LiveVehicleRoster();
        await using var left = new MultiDeviceRecordingSession(_dir);
        await using var right = new RecordingSession(() => RecordingSession.CreateDefaultRecorder(_dir, DateTime.Now));
        var bus = new DataBus(2, new LiveRecordingRouter(roster, right, left).Record);
        left.Start([("A", "A"), ("B", "B")]);
        right.ApplyState(RecordingState.Recording);
        foreach (var s in new[] { S("A",1), S("B",1), S("B",2), S("A",5,3) })
            Assert.True(bus.TryPublish(s));
        Assert.Equal(2, bus.DroppedPublishCount);
        Assert.Equal(1, bus.EvictedByDevice["A"]);
        Assert.Equal(1, bus.EvictedByDevice["B"]);
        Assert.Equal(4, left.Reports.Sum(r => r.InFlight));
        Assert.Equal(2, right.Reports.Single().InFlight);
        await Task.WhenAll(left.StopAsync(), right.StopAsync());
        var a = left.Reports.Single(r => r.VehicleId == "A");
        var b = left.Reports.Single(r => r.VehicleId == "B");
        Assert.Equal(3, a.NetworkGaps);
        Assert.Equal(2, a.Stored);
        Assert.True(a.Incomplete);
        Assert.Equal(2, b.Stored);
        Assert.False(b.Incomplete);
        Assert.Equal(2, right.Reports.Single().Stored);
        Assert.Equal("A", right.Reports.Single().VehicleId);
        foreach (var r in left.Reports.Concat(right.Reports))
        {
            CheckBalance(r);
            var path = Path.Combine(_dir, r.FileName);
            Assert.Equal(r.Stored, new VboReader(path).ReadAll().Count);
            var saved = JsonSerializer.Deserialize<RecordingReport[]>(File.ReadAllText(path + ".integrity.json"));
            Assert.Equal(r, Assert.Single(saved!));
        }
        bus.Complete();
        Assert.False(bus.TryPublish(S("B", 3)));
        Assert.Equal(1, bus.RejectedPublishCount);
        Assert.Equal(3, bus.DroppedPublishCount);
        Assert.Equal(4, left.Reports.Sum(r => r.Received));
    }

    [Fact]
    public async Task SlowWriter_ReconnectAndRepeatedStop_WaitForOldOutput()
    {
        var slow = new SlowStream();
        var first = true;
        var left = new MultiDeviceRecordingSession(_dir, (dir, stem) =>
        {
            if (stem.EndsWith("_A", StringComparison.Ordinal) && first)
            {
                first = false;
                return new VboRecorder(Path.Combine(dir, "blocked.vbo"), null, slow, capacity: 2);
            }
            return RecordingSession.CreateNamedRecorder(dir, stem);
        });
        try
        {
            left.Start([("A", null), ("B", null)]);
            var sent = await BlockWriter(slow, i => left.TryWrite(S("A", i)));
            for (var i = 0; i < 100; i++) left.TryWrite(S("A", i));
            var closing = left.StopDeviceAsync("A");
            await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var again = left.StopDeviceAsync("A");
            left.TryWrite(S("A", 777));
            var path = left.EnsureDevice("A");
            left.TryWrite(S("A", 888));
            left.TryWrite(S("B", 1));
            var stop = left.StopAsync();
            var second = left.StopAsync();
            Assert.False(again.IsCompleted);
            Assert.False(stop.IsCompleted);
            Assert.False(second.IsCompleted);
            slow.Release.Set();
            await Task.WhenAll(closing, again, stop, second).WaitAsync(TimeSpan.FromSeconds(5));
            var reports = left.Reports;
            Assert.Equal(3, reports.Count);
            var old = reports.Single(r => r.FileName == "blocked.vbo");
            Assert.Equal(sent + 100, old.Received);
            Assert.True(old.QueueRejected > 0);
            Assert.True(old.Incomplete);
            Assert.Equal(old.Stored, CountRows(slow));
            Assert.Equal(1, reports.Single(r => r.VehicleId == "B").Stored);
            Assert.Equal(888, new VboReader(path!).ReadAll().Single().SpeedKph);
            Assert.All(reports, CheckBalance);
            Assert.False(reports.Single(r => r.FileName == Path.GetFileName(path)).Incomplete);
        }
        finally { slow.Release.Set(); await left.DisposeAsync(); }
    }

    [Fact]
    public async Task StopFlushFailure_MarksAcceptedRowsUnconfirmed_HealthyDeviceStillDrains()
    {
        var left = new MultiDeviceRecordingSession(_dir, (dir, stem) =>
            stem.EndsWith("_A", StringComparison.Ordinal)
                ? new VboRecorder(Path.Combine(dir, "fault.vbo"), null, new FailingStream())
                : RecordingSession.CreateNamedRecorder(dir, stem));
        left.Start([("A", null), ("B", null)]);
        left.TryWrite(S("A", 1));
        left.TryWrite(S("B", 1));
        await Assert.ThrowsAsync<IOException>(() => left.StopAsync());
        await Assert.ThrowsAsync<IOException>(() => left.StopAsync());
        var a = left.Reports.Single(r => r.VehicleId == "A");
        Assert.True(a.Incomplete);
        Assert.Equal(1, a.Unconfirmed);
        Assert.Equal(0, a.Stored);
        Assert.NotNull(a.Error);
        Assert.Equal(1, left.Reports.Single(r => r.VehicleId == "B").Stored);
        Assert.All(left.Reports, CheckBalance);
    }

    [Fact]
    public async Task FocusSwitchPauseAndRestart_AccountPerVehicleAndFile()
    {
        var right = new RecordingSession(() => RecordingSession.CreateDefaultRecorder(_dir, DateTime.Now));
        right.ApplyState(RecordingState.Recording);
        right.TryWriteIfRecording(S("A",1));
        right.ApplyState(RecordingState.Paused);
        right.TryWriteIfRecording(S("A",2));
        right.ApplyState(RecordingState.Recording);
        right.TryWriteIfRecording(S("B",1));
        await right.StopAsync();
        right.TryWriteIfRecording(S("A",3));
        Assert.Equal(2, right.Reports.Count);
        Assert.All(right.Reports, r => { CheckBalance(r); Assert.Equal(1, r.Stored); });
        var previous = right.Reports.First().FileName;
        right.ApplyState(RecordingState.Recording);
        right.TryWriteIfRecording(S("A",4));
        await right.StopAsync();
        Assert.NotEqual(previous, right.Reports.Single().FileName);
        Assert.Equal(1, right.Reports.Single().Stored);
        Assert.True(File.Exists(Path.Combine(_dir, previous + ".integrity.json")));
    }

    [Fact]
    public async Task RemoteIngress_TracksSourceHolesSeparatelyFromDisplayAndStorage()
    {
        await using var left = new MultiDeviceRecordingSession(_dir);
        await using var right = new RecordingSession(() => RecordingSession.CreateDefaultRecorder(_dir, DateTime.Now));
        var bus = new DataBus(2, new LiveRecordingRouter(new LiveVehicleRoster(), right, left).Record);
        using var a = new CMTSRemoteDataSource(bus, new CMTSRemoteOptions { Host = "localhost" });
        using var b = new CMTSRemoteDataSource(bus, new CMTSRemoteOptions { Host = "localhost" });
        left.Start([("A", null), ("B", null)]);
        right.ApplyState(RecordingState.Recording);
        foreach (var (id, seq) in new[] { ("A", 1), ("B", 1), ("B", 2), ("A", 4), ("A", 2), ("A", 5) })
        {
            var json = JsonSerializer.Serialize(new
            {
                v = 1, type = "stream.sample", deviceId = id,
                payload = new { seq, measureTimeMs = 1700000000000L + seq * 10L, speedKph = seq }
            });
            (id == "A" ? a : b).HandleIncoming(json);
        }
        await Task.WhenAll(left.StopAsync(), right.StopAsync());
        Assert.Equal(2, a.Stats.Lost);
        Assert.Equal(1, a.Stats.OutOfOrder);
        Assert.Equal(0, b.Stats.Lost);
        Assert.Equal(4, bus.DroppedPublishCount);
        Assert.Equal(2, bus.EvictedByDevice["A"]);
        Assert.Equal(2, bus.EvictedByDevice["B"]);
        foreach (var report in left.Reports.Concat(right.Reports))
        {
            CheckBalance(report);
            var isA = report.VehicleId == "A";
            Assert.Equal(isA ? 2 : 0, report.NetworkGaps);
            Assert.Equal(isA, report.Incomplete);
            var rows = new VboReader(Path.Combine(_dir, report.FileName)).ReadAll();
            Assert.Equal(isA ? new double[] { 1, 4, 2, 5 } : [1, 2], rows.Select(r => r.SpeedKph));
        }
        Assert.Equal(4, Assert.Single(right.Reports).Stored);
    }

    [Fact]
    public void SequenceHoles_DoNotRecountLatePacketsOrWrap()
    {
        ulong? high = null;
        Assert.Equal(0, RecordingGap.Observe(ref high, 1, out _));
        Assert.Equal(2, RecordingGap.Observe(ref high, 4, out _));
        Assert.Equal(0, RecordingGap.Observe(ref high, 2, out var late));
        Assert.True(late);
        Assert.Equal(0, RecordingGap.Observe(ref high, 5, out _));
        Assert.Equal(long.MaxValue, RecordingGap.Observe(ref high, ulong.MaxValue, out _));
        Assert.Equal(0, RecordingGap.Observe(ref high, ulong.MaxValue, out _));
        Assert.Equal(long.MaxValue, RecordingGap.Add(1, long.MaxValue));
    }

    [Fact]
    public async Task FailedAutoOpen_ReportsUnstoredAndDoesNotInterruptOtherLegs()
    {
        var fail = true;
        var left = new MultiDeviceRecordingSession(_dir, (dir, stem) =>
            fail && stem.EndsWith("_A", StringComparison.Ordinal)
                ? throw new IOException("simulated access failure")
                : RecordingSession.CreateNamedRecorder(dir, stem));
        await using var right = new RecordingSession(() => RecordingSession.CreateDefaultRecorder(_dir, DateTime.Now));
        var bus = new DataBus(2, new LiveRecordingRouter(new LiveVehicleRoster(), right, left).Record);
        right.ApplyState(RecordingState.Recording);
        left.Start([("B", null)]);
        Assert.True(bus.TryPublish(S("A", 1)));
        Assert.True(bus.TryPublish(S("A", 4, 2)));
        Assert.True(bus.TryPublish(S("B", 1)));
        Assert.True(SpinWait.SpinUntil(() => left.Reports.Any(r => r.Error != null),
            TimeSpan.FromSeconds(5)));
        fail = false;
        left.EnsureDevice("A");
        Assert.True(bus.TryPublish(S("A", 5)));
        await Assert.ThrowsAsync<IOException>(() => left.StopAsync());
        await right.StopAsync();
        Assert.All(left.Reports, CheckBalance);
        var failed = Assert.Single(left.Reports, r => r.Error is not null);
        Assert.Equal(2, failed.Unconfirmed);
        Assert.Equal(2, failed.NetworkGaps);
        Assert.Equal(2, left.Reports.Sum(r => r.Stored));
        Assert.Equal(3, Assert.Single(right.Reports).Stored);
        var status = RecordingStatus.Format(2, bus, right.Reports, left.Reports);
        Assert.Contains("M!", status.Label);
        Assert.Contains("D2", status.Label);
        Assert.Contains("not opened", status.Detail);
        Assert.False(left.HasPendingRecording);
        left.Start([("B", null)]);
        left.TryWrite(S("B", 11));
        await left.StopAsync();
        Assert.False(Assert.Single(left.Reports).Incomplete);
    }

    [Fact]
    public async Task FocusedOverload_DropsStayVisibleAfterRepeatedStop()
    {
        var slow = new SlowStream();
        var right = new RecordingSession(() =>
            new VboRecorder(Path.Combine(_dir, "focused.vbo"), null, slow, capacity: 2));
        try
        {
            right.ApplyState(RecordingState.Recording);
            await BlockWriter(slow, i => right.TryWriteIfRecording(S("A", i)));
            for (int i = 0; i < 13579; i++) right.TryWriteIfRecording(S("A", i));
            var before = Assert.Single(right.Reports);
            Assert.True(before.QueueRejected >= 13577);
            Assert.Equal(before.Received, before.InFlight + before.QueueRejected);
            Assert.Equal(0, before.Stored);
            var first = right.StopAsync();
            var second = right.StopAsync();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            right.TryWriteIfRecording(S("A", 99999));
            slow.Release.Set();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
            var final = Assert.Single(right.Reports);
            CheckBalance(final);
            Assert.Equal(before.Received, final.Received);
            Assert.Equal(before.QueueRejected, right.DroppedSamples);
            Assert.Equal(final.Stored, CountRows(slow));
            var status = RecordingStatus.Format(0, new DataBus(2), right.Reports, []);
            Assert.Contains("R!" + final.QueueRejected, status.Label);
            Assert.DoesNotContain("M!", status.Label);
        }
        finally { slow.Release.Set(); await right.DisposeAsync(); }
    }

    [Fact]
    public async Task CanceledFlush_ClosesWithNoInFlightAndNoFalseConfirmation()
    {
        var path = Path.Combine(_dir, "interrupted.vbo");
        var right = new RecordingSession(() => new VboRecorder(path, null, new InterruptedStream()));
        right.ApplyState(RecordingState.Recording);
        right.TryWriteIfRecording(S("A", 1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => right.StopAsync());
        var result = Assert.Single(right.Reports);
        Assert.True(result.Incomplete);
        Assert.NotNull(result.Error);
        Assert.Equal(1, result.Unconfirmed);
        CheckBalance(result);
        var saved = JsonSerializer.Deserialize<RecordingReport[]>(await File.ReadAllTextAsync(path + ".integrity.json"));
        Assert.Equal(result, Assert.Single(saved!));
    }

    private sealed class InterruptedStream : MemoryStream
    {
        public override void Flush() => throw new OperationCanceledException("simulated interruption");
    }

    [Fact]
    public async Task ExistingReportIsNotOverwritten_AndLateCollisionIsVisible()
    {
        var original = Path.Combine(_dir, "same.vbo.integrity.json");
        await File.WriteAllTextAsync(original, "preserve");
        var right = new RecordingSession(() => RecordingSession.CreateNamedRecorder(_dir, "same"));
        right.ApplyState(RecordingState.Recording);
        var path = right.CurrentFilePath!;
        Assert.EndsWith("same_2.vbo", path);
        await File.WriteAllTextAsync(path + ".integrity.json", "also preserve");
        right.TryWriteIfRecording(S("A", 1));
        await Assert.ThrowsAsync<IOException>(() => right.StopAsync());
        var report = Assert.Single(right.Reports);
        Assert.True(report.Incomplete);
        Assert.Equal(1, report.Stored);
        Assert.Contains("integrity.json", report.Error);
        Assert.Equal("preserve", await File.ReadAllTextAsync(original));
        Assert.Equal("also preserve", await File.ReadAllTextAsync(path + ".integrity.json"));
    }

    private static async Task<int> BlockWriter(SlowStream stream, Action<int> publish)
    {
        // Wait until the worker reaches a real synchronous stream write;
        // do not depend on the thread-pool scheduler to force overflow.
        for (int i = 0; i < 5000; i++)
        {
            publish(i);
            if (stream.Entered.Task.IsCompleted) return i + 1;
            if (i % 4 == 0) await Task.Delay(1);
        }
        throw new TimeoutException("writer did not reach stream");
    }

    private static void CheckBalance(RecordingReport report)
    {
        Assert.True(report.Closed);
        Assert.Equal(0, report.InFlight);
        Assert.Equal(report.Received, report.Stored + report.QueueRejected + report.Unconfirmed + report.InFlight);
    }

    private static int CountRows(MemoryStream stream) => System.Text.Encoding.UTF8.GetString(stream.ToArray())
        .Split("[data]\r\n")[1].Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length;

    private sealed class SlowStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);
        public override void Write(byte[] buffer, int offset, int count)
        {
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            base.Write(buffer, offset, count);
        }
    }

    private sealed class FailingStream : MemoryStream
    {
        public override void Flush() => throw new IOException("simulated flush failure");
    }
}
