using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;

namespace ChassisMasterTestSuite.Tests;

public class TestResultsLiveMergeTests
{
    [Fact]
    public void WatchStart_skips_history_when_the_live_buffer_evicts_old_samples()
    {
        var rows = new[] { Sample(1), Sample(2), Sample(3), Sample(4), Sample(5) };
        var watch = new TestResultsLiveMerge.WatchStart(new[] { Source("A", rows[..3]) });
        var computed = new[] { Result(1, 1, 2, 1), Result(2, 3, 4, 2) };

        var added = watch.NewRuns(Source("A", rows[1..]), computed);

        Assert.Equal(2, Assert.Single(added).RunNumber);
    }

    [Fact]
    public void TakeNewCompletedRuns_does_not_repeat_a_seen_run()
    {
        var first = Annotate(Result(1, 1000, 5000));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var once = TestResultsLiveMerge.TakeNewCompletedRuns(new[] { first }, seen);
        var again = TestResultsLiveMerge.TakeNewCompletedRuns(new[] { first }, seen);

        Assert.Single(once);
        Assert.Empty(again);
    }

    [Fact]
    public void WatchStart_keeps_independent_boundaries_for_each_source()
    {
        var first = new[] { Sample(10), Sample(40), Sample(50) };
        var second = new[] { Sample(70), Sample(80) };
        var watch = new TestResultsLiveMerge.WatchStart(new[]
        {
            Source("A", first[..2]), Source("B", second)
        });

        Assert.Single(watch.NewRuns(Source("A", first), new[] { Result(1, 40, 50, 2) }));
        Assert.Empty(watch.NewRuns(Source("B", second), new[] { Result(1, 70, 80, 1) }));
    }

    [Fact]
    public void SameConditions_detects_threshold_changes()
    {
        var accel = TestDefinition.Accel(0, 50);
        Assert.True(TestResultsLiveMerge.SameConditions(accel, TestDefinition.Accel(0, 50)));
        Assert.False(TestResultsLiveMerge.SameConditions(accel, TestDefinition.Accel(0, 100)));
        Assert.False(TestResultsLiveMerge.SameConditions(accel, TestDefinition.Decel(80, 0)));
    }

    private static VehicleSample Sample(long timestampMs) =>
        new() { Timestamp = timestampMs, SpeedKph = 0 };

    private static SampleSource Source(string label, IReadOnlyList<VehicleSample> rows) =>
        new() { Label = label, Samples = rows };

    private static TestRunResult Result(int run, long startMs, long endMs, int endSampleIndex = 1) =>
        new()
        {
            RunNumber = run,
            SourceFile = "live",
            StartTimestampMs = startMs,
            EndTimestampMs = endMs,
            EndSampleIndex = endSampleIndex,
            DurationSeconds = (endMs - startMs) / 1000.0,
            Pass = true
        };

    private static AnnotatedTestRun Annotate(TestRunResult result) =>
        new()
        {
            Result = result,
            Samples = Array.Empty<VehicleSample>(),
            SourceLabel = result.SourceFile
        };
}
