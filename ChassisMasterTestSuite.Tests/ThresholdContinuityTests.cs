using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;

namespace ChassisMasterTestSuite.Tests;

public class ThresholdContinuityTests
{
    [Fact]
    public void ArmedWindowWithTenSecondGap_DoesNotPass_AndExportsReason()
    {
        var definition = TestDefinition.CustomSpeed(10, 20);
        var rows = new[] { S(0, 9), S(1_000, 15), S(11_000, 15), S(12_000, 21) };
        var failed = Assert.Single(SpeedToSpeedEngine.Compute(rows, definition));
        Assert.False(failed.Pass);
        Assert.Contains("gap", failed.FailReason, StringComparison.OrdinalIgnoreCase);
        Assert.True(double.IsNaN(failed.DistanceMeters));
        var csv = TestResultsCsvExporter.BuildCsv(new[] { failed }, definition);
        var fields = csv.Split('\n')[1].TrimEnd('\r').Split(',');
        Assert.Equal("", fields[3]); // no fabricated end crossing or duration
        Assert.Equal("", fields[4]);
        Assert.Equal("", fields[8]);
        Assert.Equal("Fail", fields[10]);
        Assert.Equal(failed.FailReason, fields[11]);
        Assert.DoesNotContain("TriggerUnit", csv); // legacy speed schema
    }

    [Fact]
    public void LiveGapWithLastGoodPointAtWatchCutoffIsReportedOnce()
    {
        var rows = new[] { S(0, 9), S(1000, 15), S(11_000, 15) };
        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows, TestDefinition.CustomSpeed(10, 20)));
        var watch = new TestResultsLiveMerge.WatchStart(new[] { Source(rows[..2]) });
        var fresh = Assert.Single(watch.NewRuns(Source(rows), new[] { result }));
        var annotated = new[] { new AnnotatedTestRun { Samples = rows, Result = fresh.WithRunNumber(5) } };
        var seen = new HashSet<string>();
        Assert.Single(TestResultsLiveMerge.TakeNewCompletedRuns(annotated, seen));
        Assert.Empty(TestResultsLiveMerge.TakeNewCompletedRuns(annotated, seen));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(1_000)]
    public void LiveNonIncreasingSampleAfterCutoffDoesNotSuppressInterruption(long interruptionMs)
    {
        var rows = new[] { S(0, 9), S(1_000, 15), S(interruptionMs, 16) };
        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows, TestDefinition.CustomSpeed(10, 20)));
        Assert.Equal(interruptionMs, result.InterruptedAtTimestampMs);
        var watch = new TestResultsLiveMerge.WatchStart(new[] { Source(rows[..2]) });
        Assert.Same(result, Assert.Single(watch.NewRuns(Source(rows), new[] { result })));
        var reset = new TestResultsLiveMerge.WatchStart(new[] { Source(rows) });
        Assert.Empty(reset.NewRuns(Source(rows), new[] { result }));
    }

    [Fact]
    public void LongitudinalAccelerationThresholdUsesNativeUnitAndRealGroundSpeed()
    {
        var definition = TestDefinition.CustomSpeed(0, 2, ChannelIds.Longacc);
        var rows = new[] { S(0, 36, 0), S(1_000, 36, 1), S(2_000, 36, 2), S(3_000, 36, 3) };
        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows, definition));
        Assert.True(result.Pass);
        Assert.Equal(2, result.DurationSeconds, 6);
        Assert.Equal(20, result.DistanceMeters, 6);
        Assert.Equal(36, result.StartSpeedKph, 6);
        Assert.Equal(36, result.EndSpeedKph, 6);
        var csv = TestResultsCsvExporter.BuildCsv(new[] { result }, definition);
        var lines = csv.Split('\n');
        Assert.Contains("StartTriggerChannel,StartTriggerUnit,StartThreshold", lines[0]);
        Assert.Contains(",36.00,36.00,0.00,20.00,SpeedIntegral,Pass,", lines[1]);
        Assert.Contains($",{ChannelIds.Longacc},m/s²,0,{ChannelIds.Longacc},m/s²,2", lines[1]);
    }

    [Theory]
    [InlineData(9, 21, 10, 20)]
    [InlineData(21, 9, 20, 10)]
    public void OnePairMayContainOrderedStartAndEnd_WithoutDuplicate(
        double before, double after, double start, double end)
    {
        var definition = TestDefinition.CustomSpeed(start, end);
        var rows = new[] { S(0, before), S(1_000, after), S(2_000, after) };
        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows, definition));
        Assert.True(result.Pass);
        Assert.Equal(83, result.StartTimestampMs);
        Assert.Equal(917, result.EndTimestampMs);
        Assert.Equal(10 / 12.0, result.DurationSeconds, 6);
        Assert.Equal(15 / 3.6 * (10 / 12.0), result.DistanceMeters, 6);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(1000)]
    public void NonIncreasingTimestampInterruptsArmedWindow(int time)
    {
        var rows = new[] { S(0, 9), S(1_000, 15), S(time, 15), S(2_000, 21) };
        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows, TestDefinition.CustomSpeed(10, 20)));
        Assert.False(result.Pass);
        Assert.Contains("timestamp", result.FailReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IncrementalAppendMatchesBatch_WithFailureAndRecoveryAtExactThresholds()
    {
        var definition = TestDefinition.CustomSpeed(10, 20);
        var rows = new[] { S(0, 9), S(1000, 15), S(11_000, 15), S(12_000, 20),
            S(13_000, 10), S(14_000, 15), S(15_000, 20), S(16_000, 21) };
        var scan = new LiveRunScan();
        var appended = new List<TestRunResult>();
        for (var n = 1; n <= rows.Length; n++)
            appended.AddRange(SpeedToSpeedEngine.Compute(rows[..n], definition, scan));
        Assert.Equal(2, appended.Count);
        Assert.False(appended[0].Pass);
        Assert.True(appended[1].Pass);
        Assert.Equal(13_000, appended[1].StartTimestampMs);
        Assert.Equal(15_000, appended[1].EndTimestampMs);
        Assert.Equal(TestResultsCsvExporter.BuildCsv(SpeedToSpeedEngine.Compute(rows, definition), definition),
            TestResultsCsvExporter.BuildCsv(appended, definition));
    }

    [Fact]
    public void LowFrequencyContinuousControl_DoesNotUseNominalPacketRate()
    {
        var rows = new[] { S(0, 9), S(4_000, 15), S(8_000, 21) };
        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows, TestDefinition.CustomSpeed(10, 20)));
        Assert.True(result.Pass);
        Assert.Equal(20 / 3.0, result.DurationSeconds, 6);
    }

    [Fact]
    public void FallingPhysicalChannelKeepsZeroEndpointWithoutSpeedFloor()
    {
        var rows = new[] { S(0, 36, 3), S(1_000, 36, 2), S(2_000, 36, 1), S(3_000, 36, 0) };
        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows,
            TestDefinition.CustomSpeed(2, 0, ChannelIds.Longacc)));
        Assert.Equal(2, result.DurationSeconds, 6);
        Assert.Equal(20, result.DistanceMeters, 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NegativeGroundSpeedCannotStartOrCompleteBraking(bool velocityInChannels)
    {
        var definition = TestDefinition.Decel(80, 0);
        var bad = velocityInChannels
            ? new VehicleSample
            {
                Timestamp = 2_000,
                Channels = new Dictionary<string, double> { [ChannelIds.Velocity] = -1 }
            }
            : S(2_000, -1);

        Assert.Empty(SpeedToSpeedEngine.Compute(new[] { S(0, 90), bad }, definition));
        var interrupted = Assert.Single(SpeedToSpeedEngine.Compute(
            new[] { S(0, 90), S(1_000, 60), bad }, definition));
        Assert.False(interrupted.Pass);
        Assert.Equal(2_000, interrupted.InterruptedAtTimestampMs);
        Assert.Contains("trigger", interrupted.FailReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData(0.5, 1)]
    public void NonnegativeCustomChannelUsesReachableDefaultAndHonorsExplicitHysteresis(
        double? hysteresis, int expectedRuns)
    {
        VehicleSample Pressure(int time, double value) => new()
        {
            Timestamp = time,
            SpeedKph = 36,
            Channels = new Dictionary<string, double> { ["pressure"] = value }
        };
        var rows = new[] { Pressure(0, 0), Pressure(1_000, 3), Pressure(2_000, 0), Pressure(3_000, 3) };
        var definition = TestDefinition.CustomSpeed(0, 2, "pressure", "bar");
        if (hysteresis is double explicitHysteresis)
        {
            definition = new TestDefinition
            {
                Type = definition.Type,
                Start = definition.Start,
                End = definition.End,
                Hysteresis = explicitHysteresis
            };
        }

        var results = SpeedToSpeedEngine.Compute(rows, definition);

        Assert.Equal(expectedRuns, results.Count);
        Assert.All(results, result => Assert.True(result.Pass));
        Assert.Equal(expectedRuns == 1 ? 0 : 2_000, results[^1].StartTimestampMs);
    }

    [Fact]
    public void MissingOptionalTriggerIsNotTreatedAsMeasuredZero()
    {
        VehicleSample Opt(int t, double? value) => new()
        {
            Timestamp = t, SpeedKph = 36,
            Channels = value is double v ? new Dictionary<string, double> { ["optional"] = v }
                : new Dictionary<string, double>()
        };
        var definition = TestDefinition.CustomSpeed(0, 2, "optional", "V");
        Assert.Empty(SpeedToSpeedEngine.Compute(new[] { Opt(0, null), Opt(1000, 3) }, definition));
        var valid = Assert.Single(SpeedToSpeedEngine.Compute(new[] { Opt(0, 0), Opt(1000, 3) }, definition));
        Assert.True(valid.Pass);
        Assert.Contains("TriggerUnit=V", TestResultsCsvExporter.BuildCsv(new[] { valid }, definition));
    }

    [Fact]
    public void VboMalformedAccelerationInterruptsArmedWindow()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.vbo");
        try
        {
            File.WriteAllText(path, "[column names]\ntime velocity Longacc\n[data]\n" +
                "000000.000 36 0\n000001.000 36 0.1\n000002.000 36 bad\n000003.000 36 0.3\n");
            var prepared = VboTrackCutter.Load(path);
            var rows = prepared.Session.WorkingSamples;
            var result = Assert.Single(SpeedToSpeedEngine.Compute(rows,
                TestDefinition.CustomSpeed(0, 2, ChannelIds.Longacc)));
            Assert.False(result.Pass);
            Assert.Contains("trigger", result.FailReason, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(prepared.Session.Columns, VehicleHeadingResolver.IsInternalChannel);
            var exportedPath = path + ".cut.vbo";
            try
            {
                VboTrackCutter.Export(prepared.Session, exportedPath);
                Assert.DoesNotContain(ChannelIds.MissingSourceValuePrefix, File.ReadAllText(exportedPath));
                var reopened = VboTrackCutter.Load(exportedPath);
                var reopenedResult = Assert.Single(SpeedToSpeedEngine.Compute(reopened.Session.WorkingSamples,
                    TestDefinition.CustomSpeed(0, 2, ChannelIds.Longacc)));
                Assert.Equal(result.FailReason, reopenedResult.FailReason);
            }
            finally
            {
                File.Delete(exportedPath);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void VboMissingSpeedDoesNotBecomeAZeroDistanceEstimate()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.vbo");
        try
        {
            File.WriteAllText(path, "[column names]\ntime Longacc\n[data]\n" +
                "000000.000 0\n000001.000 0.1\n000002.000 0.3\n");
            var rows = VboTrackCutter.Load(path).Session.WorkingSamples;
            var definition = TestDefinition.CustomSpeed(0, 2, ChannelIds.Longacc);
            var result = Assert.Single(SpeedToSpeedEngine.Compute(rows, definition));
            Assert.True(result.Pass); // Trigger and time are valid; speed and distance are not measured.
            Assert.True(double.IsNaN(result.DistanceMeters));
            Assert.True(double.IsNaN(result.StartSpeedKph));
            Assert.Equal("Unavailable", result.DistanceMethod);
            var csv = TestResultsCsvExporter.BuildCsv(new[] { result }, definition);
            Assert.Empty(csv.Split('\n')[1].Split(',')[8]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void OdometerFallbackIsClippedToCrossingFractions()
    {
        VehicleSample Row(int t, double acc, double distance) => new()
        {
            Timestamp = t, LongitudinalAcceleration = acc, SpeedKph = double.NaN,
            Channels = new Dictionary<string, double> { [ChannelIds.DistanceTraveled] = distance }
        };
        var rows = new[] { Row(0, 0, 50), Row(1000, 4, 70) };
        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows,
            TestDefinition.CustomSpeed(1, 3, ChannelIds.Longacc)));
        Assert.True(result.Pass);
        Assert.Equal(10, result.DistanceMeters, 6);
        Assert.Equal("DistanceTraveled", result.DistanceMethod);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnrichedDistanceRequiresEveryGpsInterval(bool missingLastPosition)
    {
        VehicleSample Row(int time, double acceleration, double latitude, double longitude) => new()
        {
            Timestamp = time,
            SpeedKph = double.NaN,
            LongitudinalAcceleration = acceleration,
            Latitude = latitude,
            Longitude = longitude
        };
        var rows = SampleEnricher.EnrichAll(new[]
        {
            Row(0, -1, 45, 120),
            Row(1_000, 0, 45.0001, 120),
            missingLastPosition ? Row(2_000, 2, 0, 0) : Row(2_000, 2, 45.0001, 120)
        });

        var result = Assert.Single(SpeedToSpeedEngine.Compute(rows,
            TestDefinition.CustomSpeed(-1, 1, ChannelIds.Longacc)));

        Assert.True(result.Pass);
        if (missingLastPosition)
        {
            Assert.True(double.IsNaN(result.DistanceMeters));
            Assert.Equal("Unavailable", result.DistanceMethod);
        }
        else
        {
            Assert.InRange(result.DistanceMeters, 11, 12);
            Assert.Equal("DistanceTraveled", result.DistanceMethod);
        }
    }

    private static VehicleSample S(long t, double velocity, double acceleration = 0) =>
        new() { Timestamp = t, SpeedKph = velocity, LongitudinalAcceleration = acceleration };

    private static SampleSource Source(IReadOnlyList<VehicleSample> rows) =>
        new() { Label = "Live", Samples = rows };
}
