using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Communication.Remote;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;
using Chassis_Master_Test_Suite.Session;
using System.IO;
using System.Text.Json;

namespace ChassisMasterTestSuite.Tests;

public class RemoteDistanceTests
{
    private const long Origin = 1_800_000_000_000;
    private const double MetersPerDegree = 6_371_000.0 * Math.PI / 180;

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(100)]
    public async Task MixedRate_ParserToLiveAndVbo_CountsTenMetersExactlyOnce(int gpsRate)
    {
        var temp = Directory.CreateTempSubdirectory("cmts-remote-distance-");
        try
        {
            var rows = Enumerable.Range(0, 101).Select(i =>
                Frame(i, 36, i / (100 / gpsRate) * 10.0 / gpsRate)).ToList();
            var live = Live(rows);
            await using var multi = new MultiDeviceRecordingSession(temp.FullName);
            multi.Start([("a", "A")]);
            await using var single = new RecordingSession(() => new VboRecorder(Path.Combine(temp.FullName, "single.vbo")));
            single.ApplyState(RecordingState.Recording);
            var singlePath = single.CurrentFilePath!;
            foreach (var row in live)
            {
                multi.TryWrite(row);
                single.TryWriteIfRecording(row);
            }
            await single.StopAsync();
            var multiPath = Assert.Single(await multi.StopAsync());
            var diskSingle = SampleEnricher.EnrichAll(new VboReader(singlePath).ReadAll());
            var diskMulti = SampleEnricher.EnrichAll(new VboReader(multiPath).ReadAll());
            Assert.Equal(101, diskSingle.Count);
            Assert.Equal(101, diskMulti.Count);
            Assert.InRange(Distance(live[^1]), 9.99, 10.01);
            for (int i = 0; i < rows.Count; i++)
            {
                Assert.Equal(Distance(live[i]), Distance(diskSingle[i]), 8);
                Assert.Equal(Distance(live[i]), Distance(diskMulti[i]), 8);
            }
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task RevokedValidity_GivesNoMileageOrJump_AndSurvivesReopen()
    {
        var rows = Enumerable.Range(0, 101).Select(i =>
            Frame(i, 36, i < 61 ? i * .1 : 500 + i * .1, speedValid: i <= 20 || i >= 61,
                gnssValid: i <= 20 || i >= 61)).ToList();
        var live = Live(rows);
        Assert.Equal(2, Distance(live[20]), 8);
        Assert.Equal(2, Distance(live[60]), 8);
        Assert.Equal(2, Distance(live[61]), 8);
        Assert.Equal(5.9, Distance(live[^1]), 8);
        var temp = Directory.CreateTempSubdirectory("cmts-dropout-");
        try
        {
            var path = Path.Combine(temp.FullName, "dropout.vbo");
            await using (var writer = new VboRecorder(path))
                foreach (var row in live) Assert.True(writer.TryWrite(row));
            var replay = SampleEnricher.EnrichAll(new VboReader(path).ReadAll());
            Assert.All(Enumerable.Range(0, live.Count), i => Assert.Equal(Distance(live[i]), Distance(replay[i]), 8));
            Assert.False(double.IsFinite(replay[30].SpeedKph));
            // Cut/export keeps the source row and column marker verbatim.
            var cut = Path.Combine(temp.FullName, "export.vbo");
            VboTrackCutter.Export(VboTrackCutter.Load(path).Session, cut);
            var reopened = SampleEnricher.EnrichAll(new VboReader(cut).ReadAll());
            Assert.Equal(5.9, Distance(reopened[^1]), 8);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void DriftTurnAndVehicleChanges_DoNotChangeDistanceMethodOrCrossVehicles()
    {
        var drift = Live([Frame(0, 0, 0), Frame(1, 0, 1)]);
        Assert.Equal(0, Distance(drift[^1]));
        var turn = Live([Frame(0, 36, 0), Frame(1, 36, 2), Frame(2, 36, 0)]);
        Assert.Equal(.2, Distance(turn[^1]), 8);
        var crossed = Live([Frame(0, 36, 0, id:"a"), Frame(1, 36, 20, id:"b"), Frame(2, 36, 20, id:"b")]);
        Assert.Equal(0, Distance(crossed[1]));
        Assert.Equal(.1, Distance(crossed[^1]), 8);
    }

    [Fact]
    public void ExplicitGnssInvalidBreaksMileageEvenIfLegacySpeedFlagIsStillTrue()
    {
        var rows = Live([Frame(0, 36, 0), Frame(1, 36, 1, gnssValid: false),
            Frame(2, 36, 50), Frame(3, 36, 51)]);
        Assert.Equal(0, Distance(rows[1]));
        Assert.Equal(0, Distance(rows[2]));
        Assert.Equal(.1, Distance(rows[3]), 8);
        Assert.Equal(36, rows[1].SpeedKph); // Do not rewrite wire speed.
    }

    [Fact]
    public void GateDistanceAndGradeWindowUseCorrectedDistance()
    {
        var live = Live(Enumerable.Range(0, 101).Select(i =>
            Frame(i, 36, i / 10)).ToList());
        var enriched = SlopeEnricher.EnrichAll(live, 9.9);
        Assert.Equal(10, enriched[^1].GetChannel(ChannelIds.SlopePct), 8);
        var start = NorthGate(.9);
        var end = NorthGate(8.9);
        var run = Assert.Single(GateRunEngine.Compute(enriched, start, end));
        Assert.Equal(8, run.DistanceMeters, 8);
        Assert.Equal("DistanceTraveled", run.DistanceMethod);

        // Coordinate movement alone cannot manufacture mileage when the
        // same remote window has no valid speed observations.
        var invalid = Live(Enumerable.Range(0, 101).Select(i =>
            Frame(i, 36, i / 10, speedValid: false)).ToList());
        var missing = Assert.Single(GateRunEngine.Compute(invalid, start, end));
        Assert.Equal(0, missing.DistanceMeters);
        Assert.Equal("None", missing.DistanceMethod);
    }

    [Fact]
    public async Task IndependentDeviceFiles_DoNotShareDistances_OrBridgeSingleFileFocusSwitch()
    {
        var temp = Directory.CreateTempSubdirectory("cmts-device-distance-");
        try
        {
            await using var multi = new MultiDeviceRecordingSession(temp.FullName);
            multi.Start([("a", "A"), ("b", "B")]);
            await using var single = new VboRecorder(Path.Combine(temp.FullName, "switch.vbo"));
            var idA = Live(Enumerable.Range(0, 101).Select(i => Frame(i, 36, i / 5 * .5, id: "a")).ToList());
            var idB = Live(Enumerable.Range(0, 101).Select(i => Frame(i, 72, 40 + i / 5, id: "b")).ToList());
            for (int i = 0; i <= 100; i++)
            {
                multi.TryWrite(idA[i]);
                multi.TryWrite(idB[i]);
                Assert.True(single.TryWrite(i < 51 ? idA[i] : idB[i]));
            }
            await single.StopAsync();
            var files = await multi.StopAsync();
            Assert.Equal(2, files.Count);
            var totals = files.Select(path => Distance(SampleEnricher.EnrichAll(new VboReader(path).ReadAll())[^1]))
                .OrderBy(x => x).ToArray();
            Assert.Equal(10, totals[0], 8);
            Assert.Equal(20, totals[1], 8);
            var switched = SampleEnricher.EnrichAll(new VboReader(single.FilePath).ReadAll());
            Assert.Equal(14.8, Distance(switched[^1]), 8); // omit switch interval
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task ReorderedTimestampIsNotRecountedOnRecoveryOrReopen()
    {
        var live = Live(new[] { 0, 100, 50, 200, 300 }.Select(i => Frame(i, 36, i * .1)).ToList());
        var temp = Directory.CreateTempSubdirectory("cmts-reordered-");
        try
        {
            var file = Path.Combine(temp.FullName, "reordered.vbo");
            await using (var recorder = new VboRecorder(file))
                foreach (var row in live) Assert.True(recorder.TryWrite(row));
            var disk = SampleEnricher.EnrichAll(new VboReader(file).ReadAll());
            Assert.Equal(new[] { 0d, 10, 10, 10, 20 }, live.Select(Distance));
            Assert.Equal(live.Select(Distance), disk.Select(Distance));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReorderedStart_DoesNotCountRecoveryAfterRecordingOrCut(bool cutPrefix)
    {
        var rows = new[] { 0, 100, 50, 200, 300 }.Select(i => Frame(i, 36, i * .1)).ToList();
        var live = Live(rows);
        var temp = Directory.CreateTempSubdirectory("cmts-reordered-start-");
        try
        {
            var file = Path.Combine(temp.FullName, "source.vbo");
            // Raw rows reproduce an older file with no persisted high-water information.
            await using (var recorder = new VboRecorder(file))
                foreach (var row in cutPrefix ? rows : live.Skip(2))
                    Assert.True(recorder.TryWrite(row));

            if (cutPrefix)
            {
                var session = VboTrackCutter.Load(file).Session;
                session.AddMark(2);
                session.Cut(KmlCutMode.BeforeCursor);
                file = Path.Combine(temp.FullName, "cut.vbo");
                VboTrackCutter.Export(session, file);
            }

            var disk = SampleEnricher.EnrichAll(new VboReader(file).ReadAll());
            Assert.Equal(new[] { 0d, 0, 10 }, disk.Select(Distance));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task Ingress_RecordingStartsDuringRollbackBeforeDisplayConsumesSamples()
    {
        var temp = Directory.CreateTempSubdirectory("cmts-ingress-distance-");
        try
        {
            await using var multi = new MultiDeviceRecordingSession(temp.FullName);
            var file = Path.Combine(temp.FullName, "focused.vbo");
            await using var single = new RecordingSession(() => new VboRecorder(file));
            var bus = new DataBus(1, new LiveRecordingRouter(new LiveVehicleRoster(), single, multi).Record);
            using var source = new CMTSRemoteDataSource(bus, new CMTSRemoteOptions { Host = "localhost" });
            int seq = 0;
            void Send(int ms) => source.HandleIncoming(CMTSRemoteParser.BuildEnvelopeJson("stream.sample", "test",
                new { seq = ++seq, measureTimeMs = Origin + ms, speedKph = 36 }, "a"));

            Send(0);
            Send(1000);
            multi.Start([("a", "A")]);
            single.ApplyState(RecordingState.Recording);
            Send(500);
            Send(750);
            Send(2000);
            Send(3000);
            source.HandleIncoming(CMTSRemoteParser.BuildEnvelopeJson("stream.reset", "test",
                new { reason = "mount_zero" }, "a"));
            Send(0);
            Send(1000);
            await single.StopAsync();
            var deviceFile = Assert.Single(await multi.StopAsync());
            foreach (var path in new[] { file, deviceFile })
            {
                var rows = SampleEnricher.EnrichAll(new VboReader(path).ReadAll());
                Assert.Equal(new[] { 0d, 0, 0, 10, 10, 20 }, rows.Select(Distance));
                Assert.True(rows[2].Channels.ContainsKey(ChannelIds.MissingDistanceStepKey));
                Assert.False(rows[3].Channels.ContainsKey(ChannelIds.MissingDistanceStepKey));
            }
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void ExplicitNewSegmentAfterShortNetworkResetDoesNotBridge()
    {
        var live = Live([Frame(0, 36, 0), Frame(100, 36, 10),
            Frame(300, 36, 300, startsNewSegment: true), Frame(400, 36, 310)]);
        Assert.Equal(new[] { 0d, 10, 10, 20 }, live.Select(Distance));
        Assert.False(CMTSRemoteParser.IsCurvesAvailableKey(SampleEnricher.RemoteDistanceColumn));
    }

    [Fact]
    public async Task EvictedFirstReconnectFrameStillBreaksLiveAndSavedSegments()
    {
        var live = Live([Frame(0, 36, 0, generation: 10), Frame(100, 36, 10, generation: 10),
            // The first marked frame of generation 11 was not delivered.
            Frame(300, 36, 300, generation: 11), Frame(400, 36, 310, generation: 11)]);
        Assert.Equal(new[] { 0d, 10, 10, 20 }, live.Select(Distance));
        var temp = Directory.CreateTempSubdirectory("cmts-evicted-reset-");
        try
        {
            var file = Path.Combine(temp.FullName, "reset.vbo");
            await using (var recorder = new VboRecorder(file))
                foreach (var row in live) Assert.True(recorder.TryWrite(row));
            var disk = SampleEnricher.EnrichAll(new VboReader(file).ReadAll());
            Assert.Equal(live.Select(Distance), disk.Select(Distance));
        }
        finally { temp.Delete(true); }
    }

    private static GateDefinition NorthGate(double metersNorth) => new()
    {
        Latitude = 33 + metersNorth / MetersPerDegree, Longitude = 118,
        WidthMeters = 10, HeadingDeg = 0
    };

    private static List<VehicleSample> Live(List<VehicleSample> rows)
    {
        double distance = 0;
        VehicleSample? previous = null;
        var result = new List<VehicleSample>();
        foreach (var row in rows)
        {
            previous = SampleEnricher.EnrichLive(row, rows[0].Timestamp, ref distance, previous);
            result.Add(previous);
        }
        return result;
    }

    private static double Distance(VehicleSample sample) => sample.GetChannel(ChannelIds.DistanceTraveled);

    private static VehicleSample Frame(int i, double speedKph, double metersNorth, bool speedValid = true, bool gnssValid = true, string id = "a", bool startsNewSegment = false, long? generation = null)
    {
        var json = CMTSRemoteParser.BuildEnvelopeJson("stream.sample", "test",
            new { seq = i, measureTimeMs = Origin + i * 10, speedKph,
                lat = 33 + metersNorth / MetersPerDegree, lon = 118,
                altM = 10 + .1 * metersNorth, valid = new { speed = speedValid, gnss = gnssValid } }, id);
        Assert.True(CMTSRemoteParser.TryParseEnvelope(json, out var envelope));
        return Assert.IsType<VehicleSample>(CMTSRemoteParser.TryMapSample(envelope!, startsNewDistanceSegment: startsNewSegment, distanceSegment: generation).Sample);
    }
}
