using System.Text.Json;
using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;

namespace ChassisMasterTestSuite.Tests;

public class LiveDisplayTests
{
    private static VehicleSample Sample(int i, double speed, double lat = 31) => new()
    {
        Timestamp = 1_700_000_000_000 + i * 1000L, Sequence = i,
        Latitude = lat, Longitude = 121, SpeedKph = speed,
        VehicleId = "car-a", VehicleLabel = "A"
    };

    [Fact]
    public void SpeedScanMatchesBatchAcrossPartialRunsRearmsAndHistoryReplacement()
    {
        var samples = new double[] { 0, 2, 0, 10, 30, 55, 0, 0, 30, 60 }
            .Select((v, i) => Sample(i, v)).ToArray();
        var test = TestDefinition.Accel(0, 50);
        var scan = new LiveRunScan();
        var runs = new List<TestRunResult>();
        for (int count = 2; count <= samples.Length; count++)
            runs.AddRange(SpeedToSpeedEngine.Compute(samples[..count], test, scan));
        var expected = SpeedToSpeedEngine.Compute(samples, test);
        Assert.Equal(2, expected.Count);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(runs));
        Assert.Empty(SpeedToSpeedEngine.Compute(samples, test, scan));
        var shifted = samples.Skip(2).Append(Sample(10, 0)).ToArray();
        Assert.Equal(JsonSerializer.Serialize(SpeedToSpeedEngine.Compute(shifted, test)),
            JsonSerializer.Serialize(SpeedToSpeedEngine.Compute(shifted, test, scan)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GateAndLapScansPreserveCrossingsAndPassMeasurements(bool lap)
    {
        var start = new GateDefinition { Latitude = 31, Longitude = 121, HeadingDeg = 0, WidthMeters = 100 };
        var split = new GateDefinition { Latitude = 31.001, Longitude = 121, HeadingDeg = 0, WidthMeters = 100 };
        var samples = new double[] { 30.9998, 31.0002, 31.0008, 31.0012, 31.0008, 30.9998,
            31.0002, 31.0008, 31.0012, 31.0008, 30.9998 }.Select((v, i) => Sample(i, 55, v)).ToArray();
        var pass = new GatePassCondition { AtGateId = split.Id, ChannelId = ChannelIds.Velocity, Min = 50, Max = 60 };
        IReadOnlyList<TestRunResult> Compute(VehicleSample[] s, LiveRunScan scan) => lap
            ? LapTimeEngine.Compute(s, start, [split], scan)
            : GateRunEngine.Compute(s, start, split, [pass], _ => split, null, null, scan);
        var expected = Compute(samples, new());
        Assert.NotEmpty(expected);
        var runs = new List<TestRunResult>();
        var scan = new LiveRunScan();
        for (int count = 2; count <= samples.Length; count++)
            runs.AddRange(Compute(samples[..count], scan));
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(runs));
    }

    [Fact]
    public void FormulaViewsKeepOriginalSnapshotAndScopeCachedValuesToTheFormulaSet()
    {
        var source = new[] { Sample(0, 25), Sample(1, 30) };
        MathsSampleCache Cache(int factor) => new([new MathsChannelDefinition { Id = "doubleV",
            Expression = $"{ChannelIds.Velocity} * {factor}" }]);
        var cache = Cache(2);
        var snapshot = cache.View(source[..1]);
        Assert.Same(snapshot[0], cache.View(source)[0]);
        Assert.Equal(50, snapshot[0].GetChannel("doubleV"));
        Assert.Equal("car-a", snapshot[0].VehicleId);
        Assert.Equal(75, Cache(3).View(source)[0].GetChannel("doubleV"));
        Assert.Single(snapshot);
        Assert.False(source[0].Channels.ContainsKey("doubleV"));
    }

    [Fact]
    public void CurveEnvelopePreservesExtremaAndCursorAlignmentAcrossAppendResizeAndPan()
    {
        var history = Enumerable.Range(0, 1000).Select(i => Sample(i, i == 131 ? 999 : i == 132 ? -999 : i % 7)).ToArray();
        var series = new LiveCurveSeries("test");
        double Read(VehicleSample s) => s.SpeedKph;
        void Compare(int start, int count, int buckets)
        {
            series.Update(history, buckets, Read, start, count);
            var rebuilt = new LiveCurveSeries("test");
            rebuilt.Update(history, buckets, Read, start, count);
            Assert.Equal(rebuilt.Samples.ToArray(), series.Samples.ToArray());
            Assert.Equal(series.Samples.Select(Read).ToArray(), series.Y.ToArray());
            Assert.Equal(series.Samples.Select(s => DateTimeOffset.FromUnixTimeMilliseconds(s.Timestamp).UtcDateTime.ToOADate()).ToArray(), series.X.ToArray());
            Assert.Same(history[start], series.Samples[0]);
            Assert.Same(history[start + count - 1], series.Samples[^1]);
        }
        foreach (int count in new[] { 120, 131, 132, 133, 160, 257, 900 }) Compare(0, count, 40);
        Assert.Contains(999, series.Y);
        Assert.Contains(-999, series.Y);
        Compare(0, 901, 75);
        Compare(130, 18, 75);
        history[130] = Sample(130, 1300);
        Compare(130, 18, 75);
    }
}
