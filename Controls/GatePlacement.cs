using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>Gate placement always uses original samples, never downsampled drawing vertices.</summary>
internal static class GatePlacement
{
    internal const int Ambiguous = -2;

    // Only visible layers are in the flattened 2D list. Equal-distance hits must
    // not change file just because a layer was added, moved or hidden.
    public static int Pick(IReadOnlyList<VehicleSample> samples, IReadOnlyList<int> sources,
        int? selectedSource, TrackProjection projection, double x, double y, double radius)
    {
        if (samples.Count != sources.Count) return Ambiguous;
        int best = -1;
        double limit = radius * radius;
        bool tied = false;
        for (int i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            if (!TrackProjection.IsValidGps(sample)) continue;
            // Adjacent repeated IMU envelopes can hold one GNSS fix. One
            // continuous dwell is not a second pass through the intersection.
            if (i > 0 && sources[i] == sources[i - 1] &&
                sample.Latitude == samples[i - 1].Latitude && sample.Longitude == samples[i - 1].Longitude &&
                GateCrossing.IsContinuous(samples[i - 1], sample)) continue;
            var (sx, sy) = projection.ToMeters(sample.Latitude, sample.Longitude);
            var d2 = (sx - x) * (sx - x) + (sy - y) * (sy - y);
            if (d2 < limit)
            {
                best = i;
                limit = d2;
                tied = false;
            }
            else if (d2 == limit && best >= 0)
            {
                if (sources[i] == selectedSource && sources[best] != selectedSource)
                {
                    best = i;
                    tied = false;
                }
                else if (sources[best] != selectedSource || sources[i] == selectedSource)
                    tied = true;
            }
        }
        return tied ? Ambiguous : best;
    }

    // The 3D bridge and curve cursor each pass one source. The 2D map provides
    // a parallel source index because vehicle id and time need not identify a file.
    public static double? EstimateHeading(IReadOnlyList<VehicleSample> samples, int index,
        IReadOnlyList<int>? sources = null)
    {
        if (index < 0 || index >= samples.Count || (sources != null && sources.Count != samples.Count))
            return null;

        bool CanUse(int i) =>
            (sources == null || sources[i] == sources[i - 1]) &&
            GateCrossing.IsContinuous(samples[i - 1], samples[i]) &&
            !samples[i - 1].Channels.ContainsKey(ChannelEvidence.AmbiguousRow) &&
            !samples[i].Channels.ContainsKey(ChannelEvidence.AmbiguousRow);

        int Neighbor(int step)
        {
            // Extend the three-row window only while it contains a single GNSS fix.
            int current = index;
            bool moved = false;
            while (!moved || Math.Abs(current - index) < 3)
            {
                int next = current + step;
                if (next < 0 || next >= samples.Count || !CanUse(Math.Max(current, next))) break;
                current = next;
                moved |= samples[current].Latitude != samples[index].Latitude ||
                         samples[current].Longitude != samples[index].Longitude;
            }
            return current;
        }

        int left = Neighbor(-1), right = Neighbor(1);
        if (left == right) return null;
        var a = samples[left];
        var b = samples[right];
        var east = (b.Longitude - a.Longitude) * TrackProjection.MetersPerDegreeLatitude *
                   Math.Cos(samples[index].Latitude * Math.PI / 180.0);
        var north = (b.Latitude - a.Latitude) * TrackProjection.MetersPerDegreeLatitude;
        if (Math.Abs(east) < 1e-6 && Math.Abs(north) < 1e-6) return null;
        return Math.Atan2(east, north) * 180.0 / Math.PI;
    }
}
