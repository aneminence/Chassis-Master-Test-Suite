namespace Chassis_Master_Test_Suite.Core;

/// <summary>
/// 为样本补齐合成通道：测试经过时间（秒）、行驶距离（米）。
/// </summary>
public static class SampleEnricher
{
    // Receiver-origin tag and additive VBO column, not a wire-protocol field.
    internal const string RemoteDistanceColumn = "CMTS_remote_distance";
    internal const double RemoteDistanceContinuous = 1;
    internal const double RemoteDistanceNewSegment = 2;
    internal const double RemoteDistanceInvalidObservation = 3;

    internal static double RemoteDistanceMode(VehicleSample sample) =>
        sample.Channels.TryGetValue(RemoteDistanceColumn, out var mode)
            && mode is RemoteDistanceContinuous or RemoteDistanceNewSegment or RemoteDistanceInvalidObservation
            ? mode : 0;

    private const double EarthRadiusMeters = 6_371_000.0;

    /// <summary>
    /// 就地按时间戳顺序写入 elapsed / distance 到 Channels（返回新样本列表）。
    /// </summary>
    public static List<VehicleSample> EnrichAll(
        IReadOnlyList<VehicleSample> samples)
    {
        var result = new List<VehicleSample>(samples.Count);
        if (samples.Count == 0)
            return result;

        var originTs = samples[0].Timestamp;
        double distanceM = 0;
        VehicleSample? prev = null;

        foreach (var sample in samples)
        {
            prev = EnrichLive(sample, originTs, ref distanceM, prev);
            result.Add(prev);
        }

        return result;
    }

    /// <summary>
    /// 实时流：基于会话起点与累计距离补齐一帧。
    /// </summary>
    public static VehicleSample EnrichLive(
        VehicleSample sample,
        long sessionOriginTimestampMs,
        ref double cumulativeDistanceM,
        VehicleSample? previous)
    {
        if (previous is not null)
        {
            cumulativeDistanceM += StepDistanceMeters(previous, sample);
        }

        var elapsedS = Math.Max(
            0,
            (sample.Timestamp - sessionOriginTimestampMs) / 1000.0);

        long? highWater = null;
        var mode = RemoteDistanceMode(sample);
        if (mode != 0)
        {
            highWater = sample.Timestamp;
            if (mode != RemoteDistanceNewSegment && previous is not null &&
                RemoteDistanceMode(previous) != 0 &&
                SameRemoteDistanceSegment(previous, sample))
                highWater = Math.Max(sample.Timestamp, previous.RemoteDistanceHighWaterTimestamp ?? previous.Timestamp);
        }

        return WithSynthetic(sample, elapsedS, cumulativeDistanceM, highWater);
    }

    public static VehicleSample WithSynthetic(
        VehicleSample sample,
        double elapsedSeconds,
        double distanceMeters) => WithSynthetic(sample, elapsedSeconds, distanceMeters, null);

    private static VehicleSample WithSynthetic(
        VehicleSample sample, double elapsedSeconds, double distanceMeters, long? remoteHighWater)
    {
        var channels = new Dictionary<string, double>(
            sample.Channels.Count + 2,
            StringComparer.OrdinalIgnoreCase);
        foreach (var pair in sample.Channels)
            channels.Add(pair.Key, pair.Value);
        // A recording may start here, without the earlier timestamp that
        // prevents this row from contributing to the next interval.
        if (sample.Timestamp < remoteHighWater)
            channels[RemoteDistanceColumn] = RemoteDistanceInvalidObservation;

        channels[ChannelIds.ElapsedTest] = elapsedSeconds;
        channels[ChannelIds.DistanceTraveled] = distanceMeters;

        return new VehicleSample
        {
            Timestamp = sample.Timestamp,
            RemoteDistanceHighWaterTimestamp = remoteHighWater,
            RemoteDistanceSegment = sample.RemoteDistanceSegment,
            Sequence = sample.Sequence,
            SpeedKph = sample.SpeedKph,
            LongitudinalAcceleration = sample.LongitudinalAcceleration,
            LateralAcceleration = sample.LateralAcceleration,
            VerticalAcceleration = sample.VerticalAcceleration,
            YawRate = sample.YawRate,
            Latitude = sample.Latitude,
            Longitude = sample.Longitude,
            Altitude = sample.Altitude,
            Heading = sample.Heading,
            VehicleId = sample.VehicleId,
            VehicleLabel = sample.VehicleLabel,
            Channels = channels
        };
    }

    /// <summary>
    /// Prefer Haversine; when a GPS jump is discarded (> 500 m, e.g. coarse
    /// GSpot lat quantization), fall back to speed * dt so Distance Traveled
    /// still accumulates for road logs.
    /// </summary>
    public static double StepDistanceMeters(
        VehicleSample previous,
        VehicleSample sample)
    {
        var previousRemote = RemoteDistanceMode(previous);
        var currentRemote = RemoteDistanceMode(sample);
        if (previousRemote != 0 || currentRemote != 0)
        {
            // A remote envelope is paced by the IMU, not by new positions.
            // Use one integrator for the whole run, never a position-delta fallback.
            if (previousRemote == 0 || currentRemote != RemoteDistanceContinuous ||
                previousRemote == RemoteDistanceInvalidObservation ||
                (previous.RemoteDistanceHighWaterTimestamp is long highWater && previous.Timestamp < highWater) ||
                !SameRemoteDistanceSegment(previous, sample))
                return 0;

            var interval = (sample.Timestamp - previous.Timestamp) / 1000.0;
            if (interval <= 0 || interval > 5 ||
                !TryRemoteSpeed(previous, out var v0) || !TryRemoteSpeed(sample, out var v1))
                return 0;

            return (v0 + v1) * 0.5 / 3.6 * interval;
        }

        var hav = HaversineMeters(
            previous.Latitude,
            previous.Longitude,
            sample.Latitude,
            sample.Longitude);

        if (hav > 0)
            return hav;

        var dtS = (sample.Timestamp - previous.Timestamp) / 1000.0;
        if (dtS <= 0 || dtS > 5.0)
            return 0;

        var speedKph = previous.SpeedKph;
        if (double.IsNaN(speedKph) || speedKph < 0 || speedKph > 400)
            return 0;

        return speedKph / 3.6 * dtS;
    }
    private static bool SameRemoteDistanceSegment(VehicleSample previous, VehicleSample sample) =>
        previous.RemoteDistanceSegment == sample.RemoteDistanceSegment &&
        string.Equals(previous.VehicleId, sample.VehicleId, StringComparison.Ordinal);

    private static bool TryRemoteSpeed(VehicleSample sample, out double kph)
    {
        kph = sample.SpeedKph;
        return kph >= 0 && kph <= 400 &&
            !sample.Channels.ContainsKey(VehicleHeadingResolver.MissingSpeedKey);
    }

    public static double HaversineMeters(
        double lat1Deg,
        double lon1Deg,
        double lat2Deg,
        double lon2Deg)
    {
        if (lat1Deg == 0 && lon1Deg == 0 && lat2Deg == 0 && lon2Deg == 0)
            return 0;

        var lat1 = lat1Deg * Math.PI / 180.0;
        var lat2 = lat2Deg * Math.PI / 180.0;
        var dLat = (lat2Deg - lat1Deg) * Math.PI / 180.0;
        var dLon = (lon2Deg - lon1Deg) * Math.PI / 180.0;

        var a =
            Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
            Math.Cos(lat1) * Math.Cos(lat2) *
            Math.Sin(dLon / 2) * Math.Sin(dLon / 2);

        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        var meters = EarthRadiusMeters * c;

        // 异常跳点（GPS 毛刺）忽略，避免距离暴涨
        return meters > 500 ? 0 : meters;
    }
}
