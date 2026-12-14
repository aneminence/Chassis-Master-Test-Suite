using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

/// <summary>Detects complete laps and ordered sectors from gate crossings.</summary>
public static class LapTimeEngine
{
    private const double MinimumLapSeconds = 5.0;

    public static IReadOnlyList<TestRunResult> Compute(
        IReadOnlyList<VehicleSample> samples,
        GateDefinition startFinish,
        IReadOnlyList<GateDefinition> sectorGates) => Compute(samples, startFinish, sectorGates, new LiveRunScan());

    internal static IReadOnlyList<TestRunResult> Compute(
        IReadOnlyList<VehicleSample> samples, GateDefinition startFinish, IReadOnlyList<GateDefinition> sectorGates,
        LiveRunScan scan)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(startFinish);
        ArgumentNullException.ThrowIfNull(sectorGates);
        if (samples.Count < 2 || !startFinish.IsValid || !startFinish.HasHeading ||
            sectorGates.Any(g => !g.IsValid || !g.HasHeading))
            return Array.Empty<TestRunResult>();

        var finishCrossings = FindCrossings(samples, startFinish, scan);
        var results = new List<TestRunResult>();
        for (var lapIndex = 1; lapIndex < finishCrossings.Count; lapIndex++)
        {
            var start = finishCrossings[lapIndex - 1];
            var end = finishCrossings[lapIndex];
            if (end.StartsSegment) continue;
            var lapSeconds = (end.TimestampMs - start.TimestampMs) / 1000.0;
            if (lapSeconds < MinimumLapSeconds)
                continue;

            var sectors = new List<SectorTimeResult>(sectorGates.Count + 1);
            var previousTs = start.TimestampMs;
            var searchIndex = Math.Max(1, start.SampleIndex);
            var complete = true;
            foreach (var gate in sectorGates)
            {
                if (!TryFindNextCrossing(samples, gate, searchIndex, end.SampleIndex,
                        previousTs, out var crossing) || crossing.TimestampMs >= end.TimestampMs)
                {
                    complete = false;
                    break;
                }

                sectors.Add(new SectorTimeResult
                {
                    Name = gate.Name,
                    EndGateId = gate.Id,
                    DurationSeconds = (crossing.TimestampMs - previousTs) / 1000.0
                });
                previousTs = crossing.TimestampMs;
                searchIndex = crossing.SampleIndex; // Another sector can be later on this same edge.
            }
            if (!complete)
                continue;

            sectors.Add(new SectorTimeResult
            {
                Name = startFinish.Name,
                EndGateId = startFinish.Id,
                DurationSeconds = (end.TimestampMs - previousTs) / 1000.0
            });

            var i0 = Math.Clamp(start.SampleIndex, 0, samples.Count - 1);
            var i1 = Math.Clamp(end.SampleIndex, i0, samples.Count - 1);
            var startSpeed = Interpolate(samples[i0 - 1], samples[i0], start.Fraction, s => s.SpeedKph);
            var endSpeed = Interpolate(samples[i1 - 1], samples[i1], end.Fraction, s => s.SpeedKph);
            var d0 = samples[i0].GetChannel(ChannelIds.DistanceTraveled);
            var d1 = samples[i1].GetChannel(ChannelIds.DistanceTraveled);

            results.Add(new TestRunResult
            {
                RunNumber = ++scan.RunCount,
                StartTimestampMs = start.TimestampMs,
                EndTimestampMs = end.TimestampMs,
                DurationSeconds = lapSeconds,
                StartSpeedKph = startSpeed,
                EndSpeedKph = endSpeed,
                DeltaSpeedKph = endSpeed - startSpeed,
                DistanceMeters = d1 >= d0 ? d1 - d0 : 0,
                DistanceMethod = "DistanceTraveled",
                Pass = true,
                SectorTimes = sectors,
                StartSampleIndex = i0,
                CompletionSampleIndex = end.ConfirmedAt,
                EndSampleIndex = i1
            });
        }
        return results;
    }

    private static List<Crossing> FindCrossings(IReadOnlyList<VehicleSample> samples, GateDefinition gate, LiveRunScan scan)
    {
        var firstPair = scan.Begin(samples);
        var result = new List<Crossing>();
        if (scan.StartIndex >= 0)
            result.Add(new Crossing(scan.StartIndex, scan.StartTs, scan.StartFraction));
        for (var i = firstPair; i < samples.Count; i++)
        {
            if (!GateCrossing.IsContinuous(samples[i - 1], samples[i]) ||
                samples[i - 1].Channels.ContainsKey(ChannelEvidence.AmbiguousRow) ||
                samples[i].Channels.ContainsKey(ChannelEvidence.AmbiguousRow))
            {
                scan.StartIndex = -1;
                continue;
            }
            if (!GateCrossing.TryCrossPair(gate, samples, i, out var fraction, out var confirmedAt))
            {
                if (confirmedAt >= 0) continue;
                scan.PendingGatePair = i;
                break;
            }
            var timestamp = InterpolateTimestamp(samples[i - 1].Timestamp, samples[i].Timestamp, fraction);
            if (scan.StartIndex < 0 || timestamp - scan.StartTs >= 1000)
            {
                result.Add(new Crossing(i, timestamp, fraction, scan.StartIndex < 0, confirmedAt));
                scan.StartIndex = i;
                scan.StartTs = timestamp;
                scan.StartFraction = fraction;
            }
        }
        return result;
    }

    private static bool TryFindNextCrossing(
        IReadOnlyList<VehicleSample> samples, GateDefinition gate, int fromIndex, int toIndex,
        long afterTimestamp, out Crossing crossing)
    {
        for (var i = Math.Max(1, fromIndex); i <= Math.Min(toIndex, samples.Count - 1); i++)
        {
            if (!GateCrossing.TryCrossPair(gate, samples, i, out var fraction))
                continue;
            var timestamp = InterpolateTimestamp(samples[i - 1].Timestamp, samples[i].Timestamp, fraction);
            if (timestamp <= afterTimestamp)
                continue;
            crossing = new Crossing(i, timestamp, fraction);
            return true;
        }
        crossing = default;
        return false;
    }

    private static long InterpolateTimestamp(long a, long b, double fraction) =>
        a + (long)Math.Round((b - a) * Math.Clamp(fraction, 0, 1));

    private static double Interpolate(
        VehicleSample a, VehicleSample b, double fraction, Func<VehicleSample, double> selector) =>
        selector(a) + (selector(b) - selector(a)) * Math.Clamp(fraction, 0, 1);

    private readonly record struct Crossing(int SampleIndex, long TimestampMs, double Fraction, bool StartsSegment = false, int ConfirmedAt = -1);
}
