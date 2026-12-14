using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

/// <summary>
/// Gate-to-gate runs: cross Start → End. Optional Pass conditions evaluate
/// channel value at the moment the path crosses each At-gate within the run.
/// </summary>
public static class GateRunEngine
{
    public static IReadOnlyList<TestRunResult> Compute(
        IReadOnlyList<VehicleSample> samples,
        GateDefinition startGate,
        GateDefinition endGate,
        double? minSpeedKph = null,
        double? maxSpeedKph = null) =>
        Compute(samples, startGate, endGate, passConditions: null, resolveGate: null, minSpeedKph, maxSpeedKph);

    public static IReadOnlyList<TestRunResult> Compute(
        IReadOnlyList<VehicleSample> samples,
        GateDefinition startGate,
        GateDefinition endGate,
        IReadOnlyList<GatePassCondition>? passConditions,
        Func<Guid, GateDefinition?>? resolveGate,
        double? minSpeedKph = null,
        double? maxSpeedKph = null) =>
        Compute(samples, startGate, endGate, passConditions, resolveGate, minSpeedKph, maxSpeedKph, new LiveRunScan());

    internal static IReadOnlyList<TestRunResult> Compute(
        IReadOnlyList<VehicleSample> samples, GateDefinition startGate, GateDefinition endGate,
        IReadOnlyList<GatePassCondition>? passConditions, Func<Guid, GateDefinition?>? resolveGate,
        double? minSpeedKph, double? maxSpeedKph, LiveRunScan scan)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(startGate);
        ArgumentNullException.ThrowIfNull(endGate);

        if (samples.Count < 2 || !startGate.IsValid || !endGate.IsValid)
            return Array.Empty<TestRunResult>();

        var results = new List<TestRunResult>();
        var firstPair = scan.Begin(samples);
        ref int state = ref scan.Phase;
        ref int startIndex = ref scan.StartIndex;
        ref long startTs = ref scan.StartTs;
        ref double startSpeed = ref scan.StartSpeed;

        for (var i = firstPair; i < samples.Count; i++)
        {
            var prev = samples[i - 1];
            var curr = samples[i];

            // A break invalidates only this pair. The next pair may start a new run.
            if (!Window.IsContinuous(prev, curr))
            {
                state = 0;
                startIndex = -1;
                continue;
            }

            if (state == 2)
                state = 0;

            if (state == 0)
            {
                if (!GateCrossing.TryCrossSamples(startGate, prev, curr, out var tStart) || !double.IsFinite(tStart))
                    continue;
                if ((minSpeedKph.HasValue || maxSpeedKph.HasValue) &&
                    (!ChannelEvidence.TryRead(prev.Channels, ChannelIds.Velocity, out var a) ||
                     !ChannelEvidence.TryRead(curr.Channels, ChannelIds.Velocity, out var b) ||
                     !SpeedOk(Lerp(a, b, tStart), minSpeedKph, maxSpeedKph)))
                    continue;

                startIndex = i;
                scan.StartFraction = tStart;
                startTs = InterpolateTs(prev.Timestamp, curr.Timestamp, tStart);
                startSpeed = Lerp(prev.SpeedKph, curr.SpeedKph, tStart);
                state = 1;
                // The end gate may occur later in this same sample pair.
            }

            if (state == 1)
            {
                if (!GateCrossing.TryCrossSamples(endGate, prev, curr, out var tEnd) || !double.IsFinite(tEnd))
                    continue;

                var endTs = InterpolateTs(prev.Timestamp, curr.Timestamp, tEnd);
                if ((i == startIndex && tEnd <= scan.StartFraction) ||
                    (i == startIndex + 1 && scan.StartFraction == 1 && tEnd == 0))
                    continue; // same point twice, or the finish precedes the start
                if (endTs < startTs)
                {
                    state = 0;
                    continue;
                }

                var endIndex = i;
                var endSpeed = Lerp(prev.SpeedKph, curr.SpeedKph, tEnd);
                var durationS = (endTs - startTs) / 1000.0;
                var window = new Window(startIndex, scan.StartFraction, endIndex, tEnd);
                var interruption = endTs == startTs
                    ? "Run shorter than timestamp resolution" : window.SourceError(samples);
                var (dist, method) = interruption is null
                    ? EstimateDistance(samples, window) : (double.NaN, "Unavailable");
                var (pass, failReason, measurements) = EvaluatePass(
                    samples, window, passConditions, resolveGate, interruption);

                results.Add(new TestRunResult
                {
                    RunNumber = ++scan.RunCount,
                    StartTimestampMs = startTs,
                    EndTimestampMs = endTs,
                    DurationSeconds = durationS,
                    StartSpeedKph = startSpeed,
                    EndSpeedKph = endSpeed,
                    DeltaSpeedKph = endSpeed - startSpeed,
                    DistanceMeters = dist,
                    DistanceMethod = method,
                    Pass = pass,
                    FailReason = failReason,
                    PassMeasurements = measurements,
                    StartSampleIndex = startIndex,
                    EndSampleIndex = endIndex
                });

                state = 2;
                startIndex = -1;
            }
        }

        return results;
    }

    // A pair is indexed by its right sample. Compare fractions before rounding
    // to milliseconds: two different crossings can have identical display times.
    private readonly record struct Window(int Start, double StartT, int End, double EndT)
    {
        public double From(int pair) => pair == Start ? StartT : 0;
        public double To(int pair) => pair == End ? EndT : 1;

        public static bool IsContinuous(VehicleSample a, VehicleSample b) =>
            string.Equals(a.VehicleId, b.VehicleId, StringComparison.Ordinal) &&
            b.Timestamp > a.Timestamp && b.Timestamp - a.Timestamp <= 5000 &&
            !b.Channels.ContainsKey(ChannelEvidence.TrackBreakBefore) &&
            PositionAvailable(a) && PositionAvailable(b);

        public string? SourceError(IReadOnlyList<VehicleSample> samples)
        {
            for (int i = Start - 1; i <= End; i++)
            {
                if (samples[i].Channels.ContainsKey(ChannelEvidence.AmbiguousRow))
                    return "Missing or ambiguous source columns within timing window";
            }
            return null;
        }

        private static bool PositionAvailable(VehicleSample s) =>
            s.Latitude is >= -90 and <= 90 && s.Longitude is >= -180 and <= 180 &&
            (Math.Abs(s.Latitude) >= 1e-5 || Math.Abs(s.Longitude) >= 1e-5) &&
            !s.Channels.ContainsKey(ChannelIds.MissingSourceValuePrefix + ChannelIds.Latitude) &&
            !s.Channels.ContainsKey(ChannelIds.MissingSourceValuePrefix + ChannelIds.Longitude);
    }

    private static (bool Pass, string FailReason, IReadOnlyList<PassConditionMeasurement> Measurements) EvaluatePass(
        IReadOnlyList<VehicleSample> samples, Window window,
        IReadOnlyList<GatePassCondition>? passConditions, Func<Guid, GateDefinition?>? resolveGate,
        string? interruption)
    {
        if (passConditions is null || passConditions.Count == 0)
            return (interruption is null, interruption ?? "", Array.Empty<PassConditionMeasurement>());

        var fails = new List<string>();
        var measurements = new List<PassConditionMeasurement>(passConditions.Count);
        foreach (var cond in passConditions)
        {
            var gate = resolveGate?.Invoke(cond.AtGateId);
            var gateName = gate?.Name ?? "?";
            double? value = null;
            var reason = cond.ValidationError ?? interruption;
            if (reason is null)
            {
                if (gate is null || !gate.IsValid || gate.Id != cond.AtGateId)
                    reason = "At-gate missing or invalid";
                else if (!TrySample(samples, window, gate, cond.ChannelId, out var v, out var crossed))
                    reason = crossed ? "missing or non-finite channel at crossing" : "no crossing in timing window";
                else
                {
                    value = v;
                    if (v < cond.Min || v > cond.Max)
                        reason = FormattableString.Invariant($"{v:R} not in [{cond.Min:R},{cond.Max:R}]");
                }
            }

            var failure = reason is null ? "" : $"Rule {measurements.Count + 1}: {cond.ChannelId}@{gateName}: {reason}";
            if (failure.Length != 0) fails.Add(failure);
            measurements.Add(new PassConditionMeasurement
            {
                ChannelId = cond.ChannelId,
                GateName = gateName,
                AtGateId = cond.AtGateId,
                Value = value,
                Min = cond.Min,
                Max = cond.Max,
                InRange = reason is null,
                Failure = failure
            });
        }
        return (fails.Count == 0, string.Join("; ", fails), measurements);
    }

    /// <summary>First crossing among the inclusive sample pairs; pair i connects samples i-1 and i.</summary>
    public static bool TrySampleChannelAtGateCrossing(
        IReadOnlyList<VehicleSample> samples, int startIndex, int endIndex, GateDefinition gate,
        string channelId, out double value, out bool crossed) =>
        TrySample(samples, new Window(Math.Max(1, startIndex), 0, Math.Min(samples.Count - 1, endIndex), 1),
            gate, channelId, out value, out crossed);

    private static bool TrySample(IReadOnlyList<VehicleSample> samples, Window window,
        GateDefinition gate, string channelId, out double value, out bool crossed)
    {
        value = double.NaN;
        crossed = false;
        for (int i = window.Start; i <= window.End; i++)
        {
            var a = samples[i - 1];
            var b = samples[i];
            if (!GateCrossing.TryCrossSamples(gate, a, b, out var t) ||
                !double.IsFinite(t) || t < window.From(i) || t > window.To(i))
                continue;

            // Never cherry-pick a later crossing if either endpoint is missing.
            crossed = true;
            if (!ChannelEvidence.TryRead(a.Channels, channelId, out var av) ||
                !ChannelEvidence.TryRead(b.Channels, channelId, out var bv))
                return false;
            value = Lerp(av, bv, t);
            return double.IsFinite(value);
        }
        return false;
    }

    private static bool SpeedOk(double speed, double? min, double? max) =>
        double.IsFinite(speed) &&
        (!min.HasValue || (double.IsFinite(min.Value) && speed >= min.Value)) &&
        (!max.HasValue || (double.IsFinite(max.Value) && speed <= max.Value));

    private static long InterpolateTs(long a, long b, double t) =>
        a + (long)Math.Round((b - a) * Math.Clamp(t, 0, 1));

    private static double Lerp(double a, double b, double t) =>
        a + (b - a) * Math.Clamp(t, 0, 1);

    private static (double Meters, string Method) EstimateDistance(
        IReadOnlyList<VehicleSample> samples, Window window)
    {
        double At(int i, double t, Func<VehicleSample, double> get) =>
            Lerp(get(samples[i - 1]), get(samples[i]), t);
        static double Distance(VehicleSample s) =>
            ChannelEvidence.TryRead(s.Channels, ChannelIds.DistanceTraveled, out var d) ? d : double.NaN;
        var startIndex = window.Start;
        var endIndex = window.End;
        var d0 = At(startIndex, window.StartT, Distance);
        var d1 = At(endIndex, window.EndT, Distance);
        if (d1 > d0 && d1 - d0 < 1_000_000)
            return (d1 - d0, "DistanceTraveled");
        // For mixed-rate remote logs zero accepted distance cannot trigger a
        // coordinate fallback (the gap or held positions were already rejected).
        if (SampleEnricher.RemoteDistanceMode(samples[startIndex]) != 0 ||
            SampleEnricher.RemoteDistanceMode(samples[endIndex]) != 0)
            return (0, "None");

        double integrated = 0;
        for (var i = startIndex; i <= endIndex; i++)
        {
            var a = samples[i - 1];
            var b = samples[i];
            var from = window.From(i);
            var to = window.To(i);
            var dtS = (b.Timestamp - a.Timestamp) * (to - from) / 1000.0;
            integrated += (Lerp(a.SpeedKph, b.SpeedKph, from) + Lerp(a.SpeedKph, b.SpeedKph, to)) * 0.5 / 3.6 * dtS;
        }

        if (double.IsFinite(integrated) && integrated > 0.01)
            return (integrated, "SpeedIntegral");
        var hav = SampleEnricher.HaversineMeters(
            At(window.Start, window.StartT, s => s.Latitude), At(window.Start, window.StartT, s => s.Longitude),
            At(window.End, window.EndT, s => s.Latitude), At(window.End, window.EndT, s => s.Longitude));
        return hav > 0.01 ? (hav, "HaversineEndpoints") : (0, "None");
    }
}
