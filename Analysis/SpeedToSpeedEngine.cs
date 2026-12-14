using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

/// <summary>
/// P0 速度起止切段引擎：按阈值穿越切出 Accel / Decel / Custom run。
///
/// 穿越约定（避免站立起步 start=0 漏检）：
/// - 起点 Rising：离开阈值向上（a ≤ thr 且 b &gt; thr）
/// - 终点 Rising：到达阈值向上（a &lt; thr 且 b ≥ thr）
/// - 起点 Falling：离开阈值向下（a ≥ thr 且 b &lt; thr）
/// - 终点 Falling：到达阈值向下（a &gt; thr 且 b ≤ thr）
///
/// 速度通道 Falling（Decel / 下降 Custom）额外对齐 VBOX Test Suite：
/// - 提交型起点：向下穿越 Start 后，若在到达终点前速度再次升回 ≥ Start，则放弃该起点，等待下一次向下穿越。
/// - 零速地板：配置的终点 &lt; 0.8 km/h 时，按 0.8 km/h 切段（VBOX 界面写 80→0，实际停在约 0.8）。
///   结果仍报告配置阈值（如 80 和 0），Duration / Distance 取有效窗口。
///
/// 速度通道 Rising（Accel / 上升 Custom）额外对齐 VBOX Test Suite：
/// - 零速地板：配置的起点 &lt; 0.5 km/h 时，按 0.5 km/h 起算（VBOX 界面写 0→50，实际从约 0.5 离开且不再掉回）。
/// - 提交型起点：向上离开有效起点后，若在到达终点前速度再次落到 ≤ 有效起点，则放弃该起点，等待下一次向上离开。
///   结果仍报告配置阈值（如 0 和 50），Duration / Distance 取有效窗口。跑完后回到有效起点以下再布防。
///
/// 距离估算优先级（写在结果 DistanceMethod）：
/// 1) 插值梯形速度积分（精确起终点时刻 + 中间整样本，km/h → m/s × Δt）
/// 2) 完整可用且单调的 DistanceTraveled 通道，按相同边界插值。
/// 否则距离未知，不用阈值物理量或端点直线距离替代。
/// </summary>
public static class SpeedToSpeedEngine
{
    /// <summary>
    /// VBOX 在界面终点为 0 时实际采用的结束速度（km/h）。
    /// </summary>
    public const double VboxZeroEndFloorKph = 0.8;

    /// <summary>
    /// VBOX 在界面起点为 0 时实际采用的起步速度（km/h）。
    /// </summary>
    public const double VboxZeroStartFloorKph = 0.5;

    private const int MaxContinuousIntervalMs = 5_000;

    public static IReadOnlyList<TestRunResult> Compute(
        IReadOnlyList<VehicleSample> samples,
        TestDefinition definition) => Compute(samples, definition, new LiveRunScan());

    internal static IReadOnlyList<TestRunResult> Compute(
        IReadOnlyList<VehicleSample> samples, TestDefinition definition, LiveRunScan scan)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(definition);

        if (samples.Count < 2)
            return Array.Empty<TestRunResult>();

        var results = new List<TestRunResult>();
        var startCond = definition.Start;
        var endCond = definition.End;
        var hyst = Math.Max(0, definition.Hysteresis);
        var velocityThresholds = IsVelocity(startCond.ChannelId) && IsVelocity(endCond.ChannelId);
        var isFalling = startCond.Direction == CrossingDirection.Falling
                        && endCond.Direction == CrossingDirection.Falling;
        var isRising = startCond.Direction == CrossingDirection.Rising
                       && endCond.Direction == CrossingDirection.Rising;

        var effectiveStartCond = startCond;
        if (velocityThresholds && isRising && startCond.Threshold < VboxZeroStartFloorKph)
        {
            effectiveStartCond = new ThresholdCondition
            {
                ChannelId = startCond.ChannelId,
                Threshold = VboxZeroStartFloorKph,
                Direction = startCond.Direction
            };
        }

        var effectiveEndCond = endCond;
        if (velocityThresholds && isFalling && endCond.Threshold < VboxZeroEndFloorKph)
        {
            effectiveEndCond = new ThresholdCondition
            {
                ChannelId = endCond.ChannelId,
                Threshold = VboxZeroEndFloorKph,
                Direction = endCond.Direction
            };
        }

        // 0 = idle (找起点), 1 = armed (找终点), 2 = cooldown
        var firstPair = scan.Begin(samples);
        var startMissingKey = MissingKey(startCond.ChannelId);
        var endMissingKey = MissingKey(endCond.ChannelId);
        var sharedTrigger = string.Equals(startCond.ChannelId, endCond.ChannelId, StringComparison.OrdinalIgnoreCase);
        ref int state = ref scan.Phase;
        ref int startIndex = ref scan.StartIndex;
        ref long startTs = ref scan.StartTs;
        ref double startFraction = ref scan.StartFraction;

        for (var i = firstPair; i < samples.Count; i++)
        {
            var prev = samples[i - 1];
            var curr = samples[i];
            var dt = curr.Timestamp - prev.Timestamp;
            var startBefore = ReadTrigger(prev, startCond.ChannelId, startMissingKey);
            var startAfter = ReadTrigger(curr, startCond.ChannelId, startMissingKey);
            var endBefore = sharedTrigger ? startBefore : ReadTrigger(prev, endCond.ChannelId, endMissingKey);
            var endAfter = sharedTrigger ? startAfter : ReadTrigger(curr, endCond.ChannelId, endMissingKey);

            var interruption = dt switch
            {
                <= 0 => "Non-increasing sample timestamp",
                > MaxContinuousIntervalMs => FormattableString.Invariant($"Sample gap {dt} ms exceeds {MaxContinuousIntervalMs} ms"),
                _ when !double.IsFinite(startBefore) || !double.IsFinite(startAfter)
                    || !double.IsFinite(endBefore) || !double.IsFinite(endAfter) => "Missing or invalid trigger sample",
                _ => null
            };
            if (interruption is not null)
            {
                if (state == 1)
                {
                    var startSpeed = IsVelocity(startCond.ChannelId)
                        ? startCond.Threshold
                        : GroundSpeedAt(samples[startIndex - 1], samples[startIndex], startFraction);
                    results.Add(new TestRunResult
                    {
                        RunNumber = ++scan.RunCount,
                        StartTimestampMs = startTs,
                        EndTimestampMs = prev.Timestamp,
                        InterruptedAtTimestampMs = curr.Timestamp,
                        DurationSeconds = double.NaN,
                        StartSpeedKph = startSpeed,
                        EndSpeedKph = double.NaN,
                        DeltaSpeedKph = double.NaN,
                        DistanceMeters = double.NaN,
                        DistanceMethod = "Unavailable",
                        Pass = false,
                        FailReason = interruption,
                        StartSampleIndex = startIndex,
                        EndSampleIndex = i - 1
                    });
                }
                state = 0;
                startIndex = -1;
                continue;
            }

            if (state == 2)
            {
                // For standing starts keep the speed-specific rearm rules. For a physical
                // channel the hysteresis remains in that channel's own units.
                var quiet = startCond.Direction == CrossingDirection.Rising
                    ? effectiveStartCond.Threshold - (velocityThresholds
                        ? Math.Min(hyst, Math.Max(0, startCond.Threshold))
                        : hyst)
                    : startCond.Threshold + hyst;
                if (startCond.Direction == CrossingDirection.Rising ? startAfter <= quiet : startAfter >= quiet)
                    state = 0;
                continue;
            }

            if (state == 0)
            {
                if (!TryCross(startBefore, startAfter, effectiveStartCond, isStart: true, out startFraction))
                    continue;

                startIndex = i;
                startTs = CrossingTimestamp(prev, curr, startFraction);
                state = 1;
                // The same continuous pair may contain the ordered end crossing.
            }
            else if (isFalling || isRising)
            {
                var startThr = effectiveStartCond.Threshold;
                var recrossed = isFalling
                    ? startBefore < startThr && startAfter >= startThr
                    : startBefore > startThr && startAfter <= startThr;
                if (recrossed)
                {
                    state = 0;
                    startIndex = -1;
                    continue;
                }
            }

            if (!TryCross(endBefore, endAfter, effectiveEndCond, isStart: false, out var endFraction)
                || (i == startIndex && endFraction <= startFraction))
                continue;

            var endTs = CrossingTimestamp(prev, curr, endFraction);
            var startLeft = samples[startIndex - 1];
            var startRight = samples[startIndex];
            var durationS = ((prev.Timestamp - startLeft.Timestamp)
                + dt * endFraction
                - (startRight.Timestamp - startLeft.Timestamp) * startFraction) / 1000.0;
            if (durationS <= 0)
                continue;

            var (distanceM, method) = EstimateDistance(samples, startIndex, i, startFraction, endFraction);
            var startKph = IsVelocity(startCond.ChannelId)
                ? startCond.Threshold : GroundSpeedAt(startLeft, startRight, startFraction);
            var endKph = IsVelocity(endCond.ChannelId)
                ? endCond.Threshold : GroundSpeedAt(prev, curr, endFraction);

            var tooLong = definition.MaxDurationSeconds is double max && durationS > max;
            var failReason = tooLong
                ? FormattableString.Invariant($"Duration {durationS:0.###}s > max {definition.MaxDurationSeconds:0.###}s")
                : "";

            results.Add(new TestRunResult
            {
                RunNumber = ++scan.RunCount,
                StartTimestampMs = startTs,
                EndTimestampMs = endTs,
                DurationSeconds = durationS,
                StartSpeedKph = startKph,
                EndSpeedKph = endKph,
                DeltaSpeedKph = endKph - startKph,
                DistanceMeters = distanceM,
                DistanceMethod = method,
                Pass = !tooLong,
                FailReason = failReason,
                StartSampleIndex = startIndex,
                EndSampleIndex = i
            });

            state = 2;
            startIndex = -1;
        }

        return results;
    }

    private static bool IsVelocity(string channelId) =>
        string.Equals(channelId, ChannelIds.Velocity, StringComparison.OrdinalIgnoreCase);

    private static string MissingKey(string channelId) =>
        IsVelocity(channelId) ? VehicleHeadingResolver.MissingSpeedKey
        : string.Equals(channelId, ChannelIds.Heading, StringComparison.OrdinalIgnoreCase)
            ? VehicleHeadingResolver.MissingHeadingKey
            : ChannelIds.MissingSourceValueKey(channelId);

    private static double ReadTrigger(VehicleSample sample, string channelId, string missingKey)
    {
        if (sample.Channels.ContainsKey(missingKey))
            return double.NaN;

        if (IsVelocity(channelId))
        {
            var speed = sample.Channels.TryGetValue(channelId, out var measured) ? measured : sample.SpeedKph;
            return ValidSpeed(speed) ? speed : double.NaN;
        }

        if (sample.Channels.TryGetValue(channelId, out var value))
            return value;

        // The typed core fields are legitimate even when a producer omits the
        // Channels dictionary. Optional/custom IDs do not have a numeric-zero fallback.
        if (string.Equals(channelId, ChannelIds.Longacc, StringComparison.OrdinalIgnoreCase))
            return sample.LongitudinalAcceleration;
        if (string.Equals(channelId, ChannelIds.Latacc, StringComparison.OrdinalIgnoreCase))
            return sample.LateralAcceleration;
        if (string.Equals(channelId, ChannelIds.ZAccel, StringComparison.OrdinalIgnoreCase))
            return sample.VerticalAcceleration;
        if (string.Equals(channelId, ChannelIds.YawRate, StringComparison.OrdinalIgnoreCase))
            return sample.YawRate;
        if (string.Equals(channelId, ChannelIds.Heading, StringComparison.OrdinalIgnoreCase))
            return sample.Heading;
        if (string.Equals(channelId, ChannelIds.Latitude, StringComparison.OrdinalIgnoreCase))
            return sample.Latitude;
        if (string.Equals(channelId, ChannelIds.Longitude, StringComparison.OrdinalIgnoreCase))
            return sample.Longitude;
        if (string.Equals(channelId, ChannelIds.Height, StringComparison.OrdinalIgnoreCase))
            return sample.Altitude;
        return double.NaN;
    }

    private static bool TryCross(
        double a, double b, ThresholdCondition condition, bool isStart, out double fraction)
    {
        var thr = condition.Threshold;
        bool crossed = condition.Direction switch
        {
            CrossingDirection.Rising when isStart => a <= thr && b > thr,
            CrossingDirection.Rising => a < thr && b >= thr,
            CrossingDirection.Falling when isStart => a >= thr && b < thr,
            CrossingDirection.Falling => a > thr && b <= thr,
            _ => false
        };

        fraction = crossed ? Math.Clamp((thr - a) / (b - a), 0, 1) : 0;
        return crossed && double.IsFinite(fraction);
    }

    private static long CrossingTimestamp(VehicleSample a, VehicleSample b, double fraction) =>
        a.Timestamp + (long)Math.Round((b.Timestamp - a.Timestamp) * fraction);

    private static bool ValidSpeed(double value) => double.IsFinite(value) && value >= 0;

    private static double Lerp(double a, double b, double fraction) => a + (b - a) * fraction;

    private static double GroundSpeedAt(VehicleSample a, VehicleSample b, double fraction)
    {
        var v0 = ReadTrigger(a, ChannelIds.Velocity, VehicleHeadingResolver.MissingSpeedKey);
        var v1 = ReadTrigger(b, ChannelIds.Velocity, VehicleHeadingResolver.MissingSpeedKey);
        if (fraction == 0 && ValidSpeed(v0))
            return v0;
        if (fraction == 1 && ValidSpeed(v1))
            return v1;
        return ValidSpeed(v0) && ValidSpeed(v1) ? Lerp(v0, v1, fraction) : double.NaN;
    }

    private static (double Meters, string Method) EstimateDistance(
        IReadOnlyList<VehicleSample> samples, int startIndex, int endIndex,
        double startFraction, double endFraction)
    {
        double speedDistance = 0, odometerDistance = 0;
        var speedValid = true;
        var odometerValid = true;

        for (var i = startIndex; i <= endIndex; i++)
        {
            var from = i == startIndex ? startFraction : 0;
            var to = i == endIndex ? endFraction : 1;
            if (to <= from)
                continue;

            var a = samples[i - 1];
            var b = samples[i];
            if (speedValid)
            {
                var v0 = GroundSpeedAt(a, b, from);
                var v1 = GroundSpeedAt(a, b, to);
                speedValid = ValidSpeed(v0) && ValidSpeed(v1);
                if (speedValid)
                    speedDistance += (v0 + v1) * 0.5 / 3.6 * ((b.Timestamp - a.Timestamp) / 1000.0) * (to - from);
            }

            if (odometerValid)
            {
                if (!b.Channels.ContainsKey(ChannelIds.MissingDistanceStepKey)
                    && a.Channels.TryGetValue(ChannelIds.DistanceTraveled, out var d0)
                    && b.Channels.TryGetValue(ChannelIds.DistanceTraveled, out var d1)
                    && double.IsFinite(d0) && double.IsFinite(d1) && d0 >= 0 && d1 >= d0)
                    odometerDistance += (d1 - d0) * (to - from);
                else
                    odometerValid = false;
            }
        }

        if (speedValid && double.IsFinite(speedDistance))
            return (speedDistance, "SpeedIntegral");
        if (odometerValid && odometerDistance < 1_000_000)
            return (odometerDistance, "DistanceTraveled");
        return (double.NaN, "Unavailable");
    }
}
