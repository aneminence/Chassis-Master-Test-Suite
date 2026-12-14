using System.Text.Json;
using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Session;
using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;

namespace ChassisMasterTestSuite.Tests;

public class StableGateTests
{
    private const double Scale = 111320;
    private static readonly double EastScale = Scale * Math.Cos(31 * Math.PI / 180);

    private static VehicleSample Point(int i, double x, double y, string? car = null, string? marker = null) =>
        new()
        {
            Timestamp = i * 1000L, Latitude = 31 + y / Scale, Longitude = 121 + x / EastScale,
            SpeedKph = 36, VehicleId = car,
            Channels = marker is null ? new Dictionary<string, double>() : new Dictionary<string, double> { [marker] = 1 }
        };

    private static GateDefinition Gate(double x, double y, double? heading) => new()
    {
        Latitude = 31 + y / Scale, Longitude = 121 + x / EastScale, HeadingDeg = heading, WidthMeters = 20
    };

    private static GateDefinition Reopen(GateDefinition gate) =>
        SessionMemoryStore.ToGate(JsonSerializer.Deserialize<SessionGateDto>(
            JsonSerializer.Serialize(SessionMemoryStore.FromGate(gate)))!);

    [Fact]
    public void LegacyParallelDrive_CannotScoreOrChangeDirectionOnReopen()
    {
        var start = Reopen(Gate(0, 0, null));
        var end = Reopen(Gate(20, 0, null));
        var track = Enumerable.Range(0, 4).Select(i => Point(i, i * 10 - 5, 5)).ToArray();
        var runs = GateRunEngine.Compute(track, start, end);
        Assert.Empty(runs);
        Assert.False(GateCrossing.TryCrossSamples(start, track[0], track[1], out _));
        Assert.Null(start.HeadingDeg);
        Assert.Null(end.HeadingDeg);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, -1)]
    [InlineData(90, 1)]
    [InlineData(90, -1)]
    public void FixedGate_BothDirectionsUseSameFiniteBarAfterReopen(int heading, int sign)
    {
        var gate = Reopen(Gate(0, 0, heading));
        var (lat0, lon0, lat1, lon1) = GateCrossing.GetGateEndpointsLatLon(gate);
        Assert.Equal(heading, gate.HeadingDeg);
        if (heading == 0) Assert.Equal(lat0, lat1);
        else Assert.Equal(lon0, lon1);
        VehicleSample At(int i, double along, double lateral) => heading == 0
            ? Point(i, lateral, sign * along) : Point(i, sign * along, lateral);
        Assert.True(GateCrossing.TryCrossSamples(gate, At(0, -5, 9), At(1, 15, 9), out var t));
        Assert.Equal(.25, t, 7);
        Assert.False(GateCrossing.TryCrossSamples(gate, At(0, -5, 11), At(1, 15, 11), out _));
        Assert.False(GateCrossing.TryCrossSamples(gate, At(0, 5, -5), At(1, 5, 5), out _));
    }

    [Fact]
    public void UnresolvedRuleGate_ExplainsFailureInsteadOfBorrowingVehicleHeading()
    {
        var ruleGate = Gate(10, 0, null);
        var rule = new GatePassCondition { AtGateId = ruleGate.Id, ChannelId = "speed", Min = -1, Max = 50 };
        var rows = Enumerable.Range(0, 4).Select(i => Point(i, 10 * i - 5, 0, marker:"speed")).ToArray();
        var run = Assert.Single(GateRunEngine.Compute(rows, Gate(0,0,90), Gate(20,0,90), [rule], _ => ruleGate));
        Assert.False(run.Pass);
        Assert.Contains("heading", run.FailReason);
        Assert.Null(Assert.Single(run.PassMeasurements).Value);
        Assert.Contains("heading", TestResultsCsvExporter.BuildCsv([run], TestDefinition.Gate()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("break")]
    [InlineData("dwell")]
    public void Lap_DoesNotBridgeMissingHeadingDiscontinuityOrDwell(string? mode)
    {
        var gate = Gate(0,0, mode is null ? null : 0);
        var rows = Enumerable.Range(0, 10)
            .Select(i => Point(i, 0, i == 0 || i == 9 ? -5 : mode == "dwell" ? 0 : 5,
                marker: mode == "break" && i == 5 ? ChannelEvidence.TrackBreakBefore : null)).ToArray();
        Assert.Empty(LapTimeEngine.Compute(rows, gate, []));
        var scan = new LiveRunScan();
        for (int i = 2; i <= rows.Length; i++)
            Assert.Empty(LapTimeEngine.Compute(rows[..i], gate, [], scan));
    }

    [Fact]
    public void GatePlacement_StaysInOneFileAtFirstLastThreeRowsEvenIfAdjacentTimesAreContinuous()
    {
        foreach (var trim in new[] { 0, 2 })
        {
            var a = Enumerable.Range(0, 12).Select(i => Point(i, i - 11, 0)).ToArray()[trim..(12-trim)];
            var b = Enumerable.Range(12, 8).Select(i => Point(i, -3, 100 + i)).ToArray();
            foreach (var order in new[] { new[] { a }, new[] { a,b }, new[] { b,a } })
            {
                var all = order.SelectMany(t => t).ToArray();
                var ids = order.SelectMany((t,id) => t.Select(_ => id)).ToArray();
                foreach (int i in new[] {0,1,2,a.Length-3,a.Length-2,a.Length-1})
                {
                    int j = Array.IndexOf(all, a[i]);
                    Assert.Equal(90d, GatePlacement.EstimateHeading(a, i));
                    Assert.Equal(90d, GatePlacement.EstimateHeading(all, j, ids));
                }
            }
        }
    }

    [Fact]
    public void Placement_StopsAtMissingOrDiscontinuousNeighbor()
    {
        var mid = Point(3,0,0);
        var rows = new[] { Point(0,1,10), Point(1,1,10), Point(2,-1,0), mid, Point(4,1,0), Point(5,0,30), Point(6,0,40) };
        rows[1] = new VehicleSample { Timestamp = 1000 };
        foreach (var gap in new[] { Point(5,0,30,"other"), Point(12,0,30), Point(4,0,30),
            Point(5,0,30,marker:ChannelEvidence.TrackBreakBefore), Point(5,0,30,marker:ChannelEvidence.AmbiguousRow),
            Point(5,0,30,marker:ChannelIds.MissingSourceValueKey(ChannelIds.Latitude)) })
        {
            rows[5] = gap;
            Assert.Equal(90, GatePlacement.EstimateHeading(rows, 3));
        }
        Assert.Null(GatePlacement.EstimateHeading([mid], 0));
        Assert.Null(GatePlacement.EstimateHeading([mid,Point(4,0,0)], 0));
        Assert.Null(GatePlacement.EstimateHeading([mid,Point(4,3,0)], 0, [0,1]));
        Assert.Null(GatePlacement.EstimateHeading([mid,Point(4,3,0)], 0, [0]));
    }

    [Fact]
    public void PickingOverlaps_UsesVisibleSelectedFileOrRefusesAmbiguousPlacement()
    {
        var a = new[] { Point(0,-2,0), Point(1,0,0) };
        var b = new[] { Point(2,0,0), Point(3,0,2) };
        foreach (var pair in new[] { new[] {a,b},new[] {b,a} })
        {
            var all = pair.SelectMany(t => t).ToArray();
            var ids = pair.SelectMany(t => t.Select(_ => t == a ? 4 : 1)).ToArray();
            var projection = Chassis_Master_Test_Suite.Controls.TrackProjection.FitToTrack(all);
            var (x,y) = projection.ToMeters(31,121);
            int Pick(int? selected) => GatePlacement.Pick(all, ids, selected, projection, x,y, 3);
            Assert.Same(a[1], all[Pick(4)]);
            Assert.Same(b[0], all[Pick(1)]);
            Assert.Equal(GatePlacement.Ambiguous, Pick(null));
            Assert.Equal(GatePlacement.Ambiguous, Pick(9));
            Assert.Equal(0, GatePlacement.Pick(b, [1,1], 4, projection, x,y,3));
        }
    }

    [Fact]
    public void Review_ZeroIsExplicitAndDoesNotMutateOtherGatesOrOldEvidence()
    {
        var store = new GateStore();
        var start = store.Add(Gate(0,0,null));
        var end = store.Add(Gate(20,0,null));
        var before = new[] { GateTimingInfo.Capture("Start", start), GateTimingInfo.Capture("End", end) };
        Assert.False(store.SetHeading(start.Id, double.NaN));
        Assert.False(store.SetHeading(start.Id, double.PositiveInfinity));
        Assert.True(store.SetHeading(start.Id, 0));
        Assert.Equal(0d, Reopen(start).HeadingDeg);
        Assert.Null(Reopen(end).HeadingDeg);
        var csv = TestResultsCsvExporter.BuildCsv([],TestDefinition.Gate(),before,["first","second"]);
        Assert.Contains("ReviewRequired", csv);
        Assert.Contains("HeadingDeg=null", csv);
        Assert.Contains("first",csv);
        Assert.Contains("second",csv);
        Assert.Contains(start.Id.ToString(),csv);
        Assert.Contains(end.Id.ToString(),csv);
        Assert.DoesNotContain(csv.Split('\n').Skip(1), line => line.Contains(",Pass,"));
        Assert.DoesNotContain("HeadingDeg=0",csv);
        Assert.Contains("HeadingDeg=0", TestResultsCsvExporter.BuildCsv([], TestDefinition.LapTime(),
            [GateTimingInfo.Capture("Finish",start)]));
    }

    [Fact]
    public void IdenticalVbtsEndpoints_AreNotEvidenceOfNorth()
    {
        Assert.True(VbtsGateImporter.TryParseGateBlock(
            "<latitudeMinutes1>1860</latitudeMinutes1><longitudeMinutes1>7260</longitudeMinutes1>" +
            "<latitudeMinutes2>1860</latitudeMinutes2><longitudeMinutes2>7260</longitudeMinutes2><gateWidth>20</gateWidth>", out var gate));
        Assert.Null(gate.HeadingDeg);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    public void FixedLap_ResumesAfterBreakAndBoundsASecondSectorOnTheSamePair(int heading)
    {
        VehicleSample At(int i, int along) => heading == 0 ? Point(i,0,along) : Point(i,along,0);
        var finish = Reopen(Gate(0,0,heading));
        GateDefinition Split(int n) => Reopen(heading == 0 ? Gate(0,n,heading) : Gate(n,0,heading));
        var rows = new[]{At(0,-2),At(1,2),At(10,-2),At(11,2),At(12,6),At(13,8),At(14,8),At(15,4),At(16,2),At(17,-2)};
        var lap = Assert.Single(LapTimeEngine.Compute(rows,finish,[Split(3),Split(5)]));
        Assert.Equal(6,lap.DurationSeconds);
        Assert.Equal(3,lap.SectorTimes.Count);
        Assert.Equal(.5,lap.SectorTimes[1].DurationSeconds);
        Assert.Empty(LapTimeEngine.Compute(rows,finish,[Gate(0,0,null)]));
        Assert.Empty(LapTimeEngine.Compute(rows,finish,[Split(-1)]));
    }

    [Fact]
    public void SharedEndpoint_BelongsToIncomingPairOnlyAndNeverCrossesAlongBar()
    {
        var gate = Gate(0,0,90);
        VehicleSample[] rows = [Point(0,-1,0),Point(1,0,0),Point(2,0,0),Point(3,3,0)];
        Assert.True(GateCrossing.TryCrossPair(gate, rows, 1, out var hit));
        Assert.Equal(1d, hit);
        Assert.False(GateCrossing.TryCrossPair(gate, rows, 2, out _));
        Assert.False(GateCrossing.TryCrossPair(gate, rows, 3, out _));
        Assert.False(GateCrossing.TryCrossPair(gate, rows[2..], 1, out _));
        Assert.False(GateCrossing.TryCrossSamples(gate, Point(0,0,-500),Point(1,0,500), out _));
    }

    [Fact]
    public void ReconnectedReceiver_CannotProvideNeighborOrCrossing()
    {
        var old = Point(0,-2,0);
        var fresh = Point(1,2,0);
        ((Dictionary<string,double>)fresh.Channels)[SampleEnricher.RemoteDistanceColumn] = SampleEnricher.RemoteDistanceNewSegment;
        Assert.Null(GatePlacement.EstimateHeading([old,fresh], 0));
        Assert.False(GateCrossing.TryCrossSamples(Gate(0,0,90),old,fresh,out _));
        Assert.Equal(90, GatePlacement.EstimateHeading([old,fresh,Point(2,4,0)], 1));
    }

    [Fact]
    public void RepeatedFixes_AtTrackEndsStillProvideHeadingWithinOneSource()
    {
        VehicleSample[] rows = [Point(0,0,0), Point(1,0,0), Point(2,0,0), Point(3,0,0),
            Point(4,1,0), Point(5,1,0), Point(6,1,0), Point(7,1,0)];
        int[] sources = [0,0,0,0,1,1,1,1];
        foreach (var index in new[] { 0, 7 })
        {
            Assert.Equal(90d, GatePlacement.EstimateHeading(rows, index));
            Assert.Null(GatePlacement.EstimateHeading(rows, index, sources));
        }
    }

    [Fact]
    public void RepeatedFixes_DoNotMakeAnEntireMixedRateTrackUnselectable()
    {
        VehicleSample[] samples = [Point(0,-1,0),Point(1,0,0),Point(2,0,0),Point(3,0,0),Point(4,1,0)];
        var projection = TrackProjection.FitToTrack(samples);
        var (x,y) = projection.ToMeters(31,121);
        var index = GatePlacement.Pick(samples, [0,0,0,0,0],0,projection,x,y,3);
        Assert.InRange(index,1,3);
        Assert.Equal(90,GatePlacement.EstimateHeading(samples, index));
        samples[2] = Point(2,0,1);
        Assert.Equal(GatePlacement.Ambiguous,GatePlacement.Pick(samples, [0,0,0,0,0],0,projection,x,y,3));
    }

    [Fact]
    public void DrawnObliqueGate_IsNotItsOwnCrossingOrRuleEvidence()
    {
        for (int h = 1; h < 90; h++)
        {
            var gate = Gate(0,0,h);
            var (a,b,c,d) = GateCrossing.GetGateEndpointsLatLon(gate);
            Assert.False(GateCrossing.TryCross(gate,a,b,c,d,out _));
            Assert.False(GateCrossing.TryCross(gate,c,d,a,b,out _));
            double x = Math.Sin(h * Math.PI/180);
            double y = Math.Cos(h * Math.PI/180);
            Assert.True(GateCrossing.TryCrossSamples(gate,Point(0,-x,-y),Point(1,x,y),out _));
        }
        var ruleGate = Gate(0,0,45);
        var (lat0,lon0,lat1,lon1) = GateCrossing.GetGateEndpointsLatLon(ruleGate);
        VehicleSample At(int i,double lat,double lon) =>
            Point(i,(lon-121)*EastScale,(lat-31)*Scale, marker:"sensor");
        var rule = new GatePassCondition { AtGateId = ruleGate.Id, ChannelId = "sensor", Min = 0, Max = 1 };
        var run = Assert.Single(GateRunEngine.Compute([At(0,lat0,lon0),At(1,lat1,lon1)],
            Gate(0,4,0),Gate(0,-4,0),[rule],_=>ruleGate));
        Assert.False(run.Pass);
    }

    private static VehicleSample[] North(params int[] n) =>
        n.Select((v,i) => Point(i,0,v,marker:"sensor")).ToArray();

    [Fact]
    public void TouchAndRetreat_NeverScoresFinishLapOrRule()
    {
        var gate = Gate(0,0,0);
        var turn = Gate(0,10,0);
        var loop = North(-5,0,-5,-7,-10,-12,-14,0,-5);
        Assert.Empty(LapTimeEngine.Compute(loop,gate,[]));
        var tail = North(-5,5,10,5,0,-10);
        Assert.Empty(GateRunEngine.Compute(tail,gate,turn));
        var rule = new GatePassCondition { AtGateId = turn.Id, ChannelId = "sensor", Min = 0, Max = 1 };
        var run = Assert.Single(GateRunEngine.Compute(tail,gate,Gate(0,-5,0),[rule],_=>turn));
        Assert.False(run.Pass);
        var lapScan = new LiveRunScan();
        var gateScan = new LiveRunScan();
        for (int n = 2; n <= loop.Length; n++)
        {
            Assert.Empty(LapTimeEngine.Compute(loop[..n],gate,[],lapScan));
            if (n <= tail.Length) Assert.Empty(GateRunEngine.Compute(tail[..n],gate,turn,null,null,null,null,gateScan));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExactHit_WaitsForOppositeSideAndKeepsFirstContactTime(bool lap)
    {
        var start = Gate(0,0,0);
        var end = Gate(0,10,0);
        var rows = lap ? North(-5,0,5,10,12,10,5,0,0,-5) : North(-5,0,5,6,7,8,9,10,10,11);
        IReadOnlyList<TestRunResult> Compute(VehicleSample[] r,LiveRunScan scan) =>
            lap ? LapTimeEngine.Compute(r,start,[],scan) : GateRunEngine.Compute(r,start,end,null,null,null,null,scan);
        var live = new LiveRunScan();
        for (int n = 2; n < rows.Length; n++)
            Assert.Empty(Compute(rows[..n],live));
        var batch = Assert.Single(Compute(rows,new()));
        var incremental = Assert.Single(Compute(rows,live));
        Assert.Equal(6000, batch.EndTimestampMs-batch.StartTimestampMs);
        Assert.Equal(7, batch.EndSampleIndex);
        Assert.Equal(JsonSerializer.Serialize(batch),JsonSerializer.Serialize(incremental));
        Assert.Empty(Compute(rows,live));
        SampleSource Source(VehicleSample[] r) => new() { Label = "live", Samples = r };
        var watch = new TestResultsLiveMerge.WatchStart([Source(rows[..^1])]);
        Assert.Single(watch.NewRuns(Source(rows), [batch]));
        Assert.Empty(new TestResultsLiveMerge.WatchStart([Source(rows)]).NewRuns(Source(rows),[batch]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(7)]
    public void AmbiguousRow_DoesNotCreateLap(int index)
    {
        var rows = North(-3,1,2,3,3,2,1,-3);
        ((Dictionary<string,double>)rows[index].Channels)[ChannelEvidence.AmbiguousRow] = 1;
        var gate = Gate(0,0,0);
        Assert.Empty(LapTimeEngine.Compute(rows,gate,[]));
        var scan = new LiveRunScan();
        for (int n = 2; n <= rows.Length; n++)
            Assert.Empty(LapTimeEngine.Compute(rows[..n],gate,[],scan));
    }

    [Fact]
    public void LapCsv_HasNoPlaceholderSpeedThresholds()
    {
        var csv = TestResultsCsvExporter.BuildCsv([], TestDefinition.LapTime());
        Assert.Contains("# TestType=LapTime",csv);
        Assert.DoesNotContain("velocity@",csv);
    }

    [Fact]
    public void SectorResolution_NeverSubstitutesOrDropsOrphanAfterReopen()
    {
        var store = new GateStore();
        var a = store.Add(Gate(0,2,0));
        var b = store.Add(Gate(0,4,0));
        var dto = new TestResultsSettingsDto { SectorGateIds = [b.Id,a.Id] };
        var ids = JsonSerializer.Deserialize<TestResultsSettingsDto>(JsonSerializer.Serialize(dto))!
            .SectorGateIds.Select(id => (Guid?)id).ToArray();
        Assert.Equal(new[] { b,a },store.ResolveSectors(ids));
        store.Remove(b.Id);
        Assert.Null(store.ResolveSectors(ids));
        Assert.Null(store.ResolveSectors([a.Id,null]));
        Assert.Equal(b.Id,ids[0]);
        store.Add(b);
        Assert.Equal(new[] { b,a },store.ResolveSectors(ids));
    }

    [Fact]
    public void OfflineReplacement_InvalidatesEvenSameIdButNotPresentationChanges()
    {
        var files = new OfflineFileSet();
        var changes = 0;
        files.DataChanged += () => changes++;
        var a = files.Add("one/run.vbo",North(-5,5,15,25),[]);
        var b = files.Add("two/run.vbo",North(0,1,2),[]);
        Assert.Equal(2,changes);
        Assert.NotEqual(SampleSource.ReviewLabel(a.DisplayName,a.Id), SampleSource.ReviewLabel(b.DisplayName,b.Id));
        Assert.DoesNotContain("one/",SampleSource.ReviewLabel(a.DisplayName,a.Id));
        files.Select(a.Id);
        files.ToggleVisibility(b.Id);
        files.SetColor(a.Id,"#ffffff");
        Assert.Equal(2,changes);
        files.UpdateData(a.Id,a.Samples.Take(2).ToList(),[]);
        Assert.Equal(3,changes);
        files.Remove(b.Id);
        Assert.Equal(4,changes);
        files.Clear();
        Assert.Equal(5,changes);
    }
}
