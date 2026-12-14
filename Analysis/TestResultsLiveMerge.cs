using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

/// <summary>
/// Helpers for live Test Results: append a completed run once, without
/// dumping history that already existed when watching started or after Reset.
/// </summary>
public static class TestResultsLiveMerge
{
    public static string RunKey(TestRunResult result) =>
        $"{result.SourceFileId?.ToString() ?? ""}|{result.SourceFile}|{result.StartTimestampMs}|{result.EndTimestampMs}|{result.InterruptedAtTimestampMs}";

    internal sealed class WatchStart
    {
        private readonly Dictionary<(Guid? FileId, string Source), (VehicleSample Sample, int Index)> _cutoffs = new();

        public WatchStart(IEnumerable<SampleSource> sources)
        {
            foreach (var source in sources)
            {
                if (source.Samples.Count > 0)
                    _cutoffs[SourceKey(source)] = (source.Samples[^1], source.Samples.Count - 1);
            }
        }

        public IEnumerable<TestRunResult> NewRuns(SampleSource source, IReadOnlyList<TestRunResult> runs)
        {
            if (runs.Count == 0)
                return runs;

            var firstNew = FirstNewSampleIndex(source);
            if (firstNew == 0)
                return runs;

            // An interruption is detected by the sample after the last good sample.
            return runs.Where(run =>
                (run.CompletionSampleIndex ?? run.EndSampleIndex + (run.InterruptedAtTimestampMs.HasValue ? 1 : 0)) >= firstNew);
        }

        private int FirstNewSampleIndex(SampleSource source)
        {
            var key = SourceKey(source);
            if (!_cutoffs.TryGetValue(key, out var cutoff))
                return 0;

            // The live ring buffer can evict samples from the front, shifting the cutoff.
            for (var i = Math.Min(cutoff.Index, source.Samples.Count - 1); i >= 0; i--)
            {
                if (!ReferenceEquals(source.Samples[i], cutoff.Sample))
                    continue;
                _cutoffs[key] = (cutoff.Sample, i);
                return i + 1;
            }

            _cutoffs.Remove(key);
            return 0;
        }

        private static (Guid? FileId, string Source) SourceKey(SampleSource source) =>
            (source.Id, source.Id.HasValue ? "" : source.Samples[0].VehicleId ?? source.Label);
    }

    public static bool SameConditions(TestDefinition? left, TestDefinition? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;
        if (left.Type != right.Type)
            return false;
        if (left.Type is TestType.Gate or TestType.LapTime)
            return true;

        return left.Start.ChannelId == right.Start.ChannelId
            && left.End.ChannelId == right.End.ChannelId
            && left.Start.Threshold == right.Start.Threshold
            && left.End.Threshold == right.End.Threshold
            && left.Start.Direction == right.Start.Direction
            && left.End.Direction == right.End.Direction
            && left.Hysteresis == right.Hysteresis;
    }

    /// <summary>
    /// Returns unseen live runs and records their keys in
    /// <paramref name="seenKeys"/> so they are not reported twice.
    /// </summary>
    public static IReadOnlyList<AnnotatedTestRun> TakeNewCompletedRuns(
        IReadOnlyList<AnnotatedTestRun> computed,
        ISet<string> seenKeys)
    {
        var added = new List<AnnotatedTestRun>();
        foreach (var run in computed)
        {
            if (!seenKeys.Add(RunKey(run.Result)))
                continue;
            added.Add(run);
        }

        return added;
    }
}
