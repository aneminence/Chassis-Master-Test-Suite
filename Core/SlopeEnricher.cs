namespace Chassis_Master_Test_Suite.Core;

/// <summary>
/// After <see cref="SampleEnricher"/> has written <see cref="ChannelIds.DistanceTraveled"/>,
/// compute a distance-windowed grade channel <see cref="ChannelIds.SlopePct"/> (%).
/// grade% = 100 * Δh / Δs over ~<see cref="DefaultWindowMeters"/> of horizontal distance.
/// Imported display placeholders are not grade evidence at either end of the window.
/// </summary>
public static class SlopeEnricher
{
    public const double DefaultWindowMeters = 10.0;

    /// <summary>Minimum Δs (m) to accept a grade sample; below this → hold last good / NaN.</summary>
    public const double MinDeltaMeters = 0.05;

    /// <summary>If distance window cannot be met, look back this many samples.</summary>
    public const int FallbackSampleCount = 5;

    public static List<VehicleSample> EnrichAll(
        IReadOnlyList<VehicleSample> samples,
        double windowMeters = DefaultWindowMeters)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
            return new List<VehicleSample>();

        var distances = new double[samples.Count];
        var heights = new double[samples.Count];
        var monotonicPrefixLength = samples.Count;
        for (var i = 0; i < samples.Count; i++)
        {
            distances[i] = GetDistanceMeters(samples[i]);
            heights[i] = samples[i].Altitude;
            if (monotonicPrefixLength == samples.Count &&
                (double.IsNaN(distances[i]) || (i > 0 && distances[i] < distances[i - 1])))
                monotonicPrefixLength = i;
        }

        var result = new List<VehicleSample>(samples.Count);
        double? lastGood = null;

        for (var i = 0; i < samples.Count; i++)
        {
            var computed = TryComputeGrade(
                distances,
                heights,
                i,
                windowMeters,
                out var grade,
                out var from,
                i < monotonicPrefixLength);

            if (computed)
                lastGood = grade;
            else if (lastGood is double held)
                grade = held;
            else
                grade = double.NaN;

            // Keep held/legacy display values, but only a measured pair may qualify.
            var measured = computed && from >= 0 &&
                ChannelEvidence.TryRead(samples[i].Channels, ChannelIds.Height, out _) &&
                ChannelEvidence.TryRead(samples[from].Channels, ChannelIds.Height, out _) &&
                samples[i].VehicleId == samples[from].VehicleId;
            result.Add(WithSlope(samples[i], grade, measured));
        }

        return result;
    }

    /// <summary>
    /// Compute grade% at <paramref name="index"/>; returns false when Δs is unusable.
    /// </summary>
    internal static bool TryComputeGrade(
        IReadOnlyList<double> distances,
        IReadOnlyList<double> heights,
        int index,
        double windowMeters,
        out double gradePct,
        bool distanceIsMonotonic = false) =>
        TryComputeGrade(distances, heights, index, windowMeters, out gradePct, out _, distanceIsMonotonic);

    private static bool TryComputeGrade(
        IReadOnlyList<double> distances, IReadOnlyList<double> heights,
        int index, double windowMeters, out double gradePct, out int from, bool distanceIsMonotonic)
    {
        from = -1;
        gradePct = double.NaN;
        if (index <= 0 || index >= distances.Count)
            return false;

        var dI = distances[index];
        var hI = heights[index];
        // Every comparison and delta involving this distance was NaN in the
        // original scan, which returned a computed NaN (clearing lastGood).
        if (double.IsNaN(dI))
            return true;

        // Prefer a look-back of ~windowMeters along cumulative distance.
        var j = 0;
        if (double.IsNaN(windowMeters))
        {
            // No candidate can satisfy a comparison against NaN; retain j=0.
        }
        else if (distanceIsMonotonic)
        {
            // Find the nearest earlier point meeting the same subtraction
            // predicate as the original backward scan. In particular, do not
            // rewrite it to d[k] <= dI - window: rounding at a boundary differs.
            var low = 0;
            var high = index - 1;
            while (low <= high)
            {
                var mid = low + (high - low) / 2;
                if (dI - distances[mid] >= windowMeters)
                {
                    j = mid;
                    low = mid + 1;
                }
                else
                    high = mid - 1;
            }
        }
        else
        {
            // Preserve behavior for malformed/nonmonotonic imported distances.
            for (var k = index - 1; k >= 0; k--)
            {
                j = k;
                if (dI - distances[k] >= windowMeters)
                    break;
            }
        }

        var deltaS = dI - distances[j];
        if (deltaS < MinDeltaMeters)
        {
            // Sample-count fallback (e.g. dense GPS with tiny Haversine steps).
            var back = Math.Min(FallbackSampleCount, index);
            j = index - back;
            deltaS = dI - distances[j];
        }

        if (deltaS < MinDeltaMeters)
            return false;

        from = j;
        gradePct = 100.0 * (hI - heights[j]) / deltaS;
        return true;
    }

    private static double GetDistanceMeters(VehicleSample sample)
    {
        if (sample.Channels.TryGetValue(ChannelIds.DistanceTraveled, out var d))
            return d;
        return sample.GetChannel(ChannelIds.DistanceTraveled);
    }

    private static VehicleSample WithSlope(VehicleSample sample, double slopePct, bool measured)
    {
        var channels = new Dictionary<string, double>(
            sample.Channels,
            StringComparer.OrdinalIgnoreCase)
        {
            [ChannelIds.SlopePct] = slopePct
        };

        if (!measured)
            channels[ChannelIds.MissingSourceValuePrefix + ChannelIds.SlopePct] = 1;

        return new VehicleSample
        {
            Timestamp = sample.Timestamp,
            Sequence = sample.Sequence,
            VehicleId = sample.VehicleId,
            VehicleLabel = sample.VehicleLabel,
            SpeedKph = sample.SpeedKph,
            LongitudinalAcceleration = sample.LongitudinalAcceleration,
            LateralAcceleration = sample.LateralAcceleration,
            VerticalAcceleration = sample.VerticalAcceleration,
            YawRate = sample.YawRate,
            Latitude = sample.Latitude,
            Longitude = sample.Longitude,
            Altitude = sample.Altitude,
            Heading = sample.Heading,
            Channels = channels
        };
    }
}
