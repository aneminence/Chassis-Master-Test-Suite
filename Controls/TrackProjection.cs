using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>
/// Track Map coordinate transforms.
///
/// Plot space is local Web Mercator (EPSG:3857) meters relative to the track
/// origin — the same projection XYZ satellite tiles use. Trajectory points and
/// basemap tile corners therefore share one CRS, so alignment holds at every zoom.
/// Local ENU (equirectangular) was previously used for the track while tiles were
/// still Mercator imagery stretched into ENU boxes; that mismatch grew when zoomed out.
/// </summary>
public sealed class TrackProjection
{
    /// <summary>
    /// 纬度 1 度对应的米数。
    /// 地球子午线方向基本是常数，可以直接用固定值。
    /// </summary>
    public const double MetersPerDegreeLatitude = 111320.0;

    internal const double DefaultOutlierRadiusMeters = 5_000;

    /// <summary>
    /// 地球半径（Web Mercator 用），单位米。
    /// </summary>
    public const double EarthRadius = 6378137.0;

    public TrackProjection(double originLatitude, double originLongitude)
    {
        OriginLatitude = originLatitude;
        OriginLongitude = originLongitude;

        // Kept for callers that still need approximate ground degrees→meters.
        MetersPerDegreeLongitude =
            MetersPerDegreeLatitude
            * Math.Cos(originLatitude * Math.PI / 180.0);

        var (ox, oy) = ToMercator(originLatitude, originLongitude);
        OriginMercatorX = ox;
        OriginMercatorY = oy;
    }

    /// <summary>
    /// 投影原点（轨迹中心）的纬度，度。
    /// </summary>
    public double OriginLatitude { get; }

    /// <summary>
    /// 投影原点（轨迹中心）的经度，度。
    /// </summary>
    public double OriginLongitude { get; }

    /// <summary>
    /// 该纬度下 1 度经度对应的米数。
    /// </summary>
    public double MetersPerDegreeLongitude { get; }

    
    /// <summary>Origin easting in absolute Web Mercator meters.</summary>
    public double OriginMercatorX { get; }

    /// <summary>Origin northing in absolute Web Mercator meters.</summary>
    public double OriginMercatorY { get; }

    /// <summary>
    /// Local scale: ground meters ≈ mercator meters × cos(origin latitude).
    /// Web Mercator is conformal; use this when labelling distances on the plot.
    /// </summary>
    public double GroundMetersPerMercatorMeter =>
        Math.Max(0.05, Math.Cos(OriginLatitude * Math.PI / 180.0));

/// <summary>
    /// 经纬度 -> 米。
    /// </summary>
    public (double X, double Y) ToMeters(double latitude, double longitude)
    {
        var (mx, my) = ToMercator(latitude, longitude);
        return (mx - OriginMercatorX, my - OriginMercatorY);
    }

    /// <summary>
    /// 米 -> 经纬度。
    /// </summary>
    public (double Latitude, double Longitude) ToLatLon(
        double x,
        double y)
    {
        return FromMercator(x + OriginMercatorX, y + OriginMercatorY);
    }

    /// <summary>
    /// 用一批样本自动定出投影原点（轨迹的外接矩形中心）。
    /// </summary>
    /// <summary>
    /// 有效 GPS：非 NaN/Inf，且不能落在 (0,0) 附近（未定位占位）。
    /// </summary>
    public static bool IsValidGps(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) ||
            double.IsInfinity(latitude) || double.IsInfinity(longitude))
        {
            return false;
        }

        // 未定位常见占位
        if (Math.Abs(latitude) < 1e-5 && Math.Abs(longitude) < 1e-5)
        {
            return false;
        }

        if (latitude < -90.0 || latitude > 90.0 ||
            longitude < -180.0 || longitude > 180.0)
        {
            return false;
        }

        return true;
    }

    public static bool IsValidGps(VehicleSample sample) =>
        IsValidGps(sample.Latitude, sample.Longitude);

    /// <summary>
    /// 用一批样本自动定出投影原点（轨迹的外接矩形中心）。
    /// 自动跳过无效 GPS；若有效点不足则回退 (0,0)。
    /// </summary>
    public static TrackProjection FitToTrack(
        IReadOnlyList<VehicleSample> samples)
    {
        var minLat = double.MaxValue;
        var maxLat = double.MinValue;
        var minLon = double.MaxValue;
        var maxLon = double.MinValue;
        var any = false;

        foreach (var sample in samples)
        {
            if (!IsValidGps(sample))
                continue;

            any = true;
            minLat = Math.Min(minLat, sample.Latitude);
            maxLat = Math.Max(maxLat, sample.Latitude);
            minLon = Math.Min(minLon, sample.Longitude);
            maxLon = Math.Max(maxLon, sample.Longitude);
        }

        if (!any)
        {
            return new TrackProjection(0.0, 0.0);
        }

        return new TrackProjection(
            (minLat + maxLat) / 2.0,
            (minLon + maxLon) / 2.0);
    }

    /// <summary>
    /// 去掉离每条轨迹中位数过远的毛刺点（默认 5 km），
    /// 避免单个坏点把 Track Map 拉成跨城对角斜线。
    /// </summary>
    public static List<VehicleSample> FilterGpsOutliers(
        IReadOnlyList<VehicleSample> samples,
        double maxDistanceMeters = DefaultOutlierRadiusMeters)
    {
        var valid = new List<VehicleSample>(Math.Min(samples.Count, 1024));
        foreach (var sample in samples)
        {
            if (IsValidGps(sample))
                valid.Add(sample);
        }

        if (valid.Count < 3)
            return valid;

        var (medLat, medLon) = ApproximateCoordinateMedian(valid);
        var mPerLon = MetersPerDegreeLatitude *
                      Math.Cos(medLat * Math.PI / 180.0);

        static double DistSq(
            VehicleSample s,
            double medLat,
            double medLon,
            double mPerLon)
        {
            var dx = (s.Longitude - medLon) * mPerLon;
            var dy = (s.Latitude - medLat) * MetersPerDegreeLatitude;
            return dx * dx + dy * dy;
        }

        // Radius is max(default 5 km, p99 distance-from-median). A fixed 5 km
        // alone clips the start/end of long continuous drives whose span is
        // already >10 km (median sits mid-route). The old "widen only if <50%
        // survive" gate missed that case: ~20% prefix drop still left enough
        // points. p99 still excludes true teleport spikes beyond the route.
        var p99 = ApproximateDistancePercentile(
            valid,
            medLat,
            medLon,
            mPerLon,
            percentile: 0.99);
        var limit = Math.Max(maxDistanceMeters, p99);
        var limitSq = limit * limit;

        var keep = new bool[valid.Count];
        var keptCount = 0;
        for (var i = 0; i < valid.Count; i++)
        {
            if (DistSq(valid[i], medLat, medLon, mPerLon) <= limitSq)
            {
                keep[i] = true;
                keptCount++;
            }
        }

        // Contiguous prefix/suffix beyond the radius is still real motion on a
        // long drive (phone KML / commute). Expand from the kept core sample-by-
        // sample while successive steps stay <=500 m; a teleport jump stops
        // expansion so the spike itself stays dropped.
        const double jumpMeters = 500.0;
        var jumpSq = jumpMeters * jumpMeters;
        static double StepSq(VehicleSample a, VehicleSample b, double mPerLon)
        {
            var dx = (a.Longitude - b.Longitude) * mPerLon;
            var dy = (a.Latitude - b.Latitude) * MetersPerDegreeLatitude;
            return dx * dx + dy * dy;
        }

        var firstKept = -1;
        for (var i = 0; i < keep.Length; i++)
        {
            if (keep[i]) { firstKept = i; break; }
        }

        if (firstKept > 0)
        {
            for (var i = firstKept - 1; i >= 0; i--)
            {
                if (StepSq(valid[i], valid[i + 1], mPerLon) > jumpSq)
                    break;
                if (!keep[i]) { keep[i] = true; keptCount++; }
            }
        }

        var lastKept = -1;
        for (var i = keep.Length - 1; i >= 0; i--)
        {
            if (keep[i]) { lastKept = i; break; }
        }

        if (lastKept >= 0 && lastKept < keep.Length - 1)
        {
            for (var i = lastKept + 1; i < keep.Length; i++)
            {
                if (StepSq(valid[i - 1], valid[i], mPerLon) > jumpSq)
                    break;
                if (!keep[i]) { keep[i] = true; keptCount++; }
            }
        }

        var filtered = new List<VehicleSample>(keptCount);
        for (var i = 0; i < keep.Length; i++)
        {
            if (keep[i])
                filtered.Add(valid[i]);
        }

        // Absolute fallback: never return an empty GPS set when valid points exist.
        return filtered.Count >= 2 ? filtered : valid;
    }

    /// <summary>
    /// Median lat/lon. Full sort is O(n log n) and allocates hard on multi-million
    /// NCOM tracks — for large n, sort an evenly spaced subsample instead.
    /// </summary>
    private static (double Latitude, double Longitude) ApproximateCoordinateMedian(
        IReadOnlyList<VehicleSample> valid)
    {
        const int sampleCap = 8192;
        if (valid.Count <= sampleCap)
        {
            var lats = valid.Select(s => s.Latitude).OrderBy(v => v).ToList();
            var lons = valid.Select(s => s.Longitude).OrderBy(v => v).ToList();
            return (lats[lats.Count / 2], lons[lons.Count / 2]);
        }

        var step = Math.Max(1, valid.Count / sampleCap);
        var subset = new List<VehicleSample>((valid.Count / step) + 1);
        for (var i = 0; i < valid.Count; i += step)
            subset.Add(valid[i]);
        if (!ReferenceEquals(subset[^1], valid[^1]))
            subset.Add(valid[^1]);

        var subLats = subset.Select(s => s.Latitude).OrderBy(v => v).ToList();
        var subLons = subset.Select(s => s.Longitude).OrderBy(v => v).ToList();
        return (subLats[subLats.Count / 2], subLons[subLons.Count / 2]);
    }

    private static double ApproximateDistancePercentile(
        IReadOnlyList<VehicleSample> valid,
        double medLat,
        double medLon,
        double mPerLon,
        double percentile)
    {
        const int sampleCap = 8192;
        var count = valid.Count;
        var step = count <= sampleCap ? 1 : Math.Max(1, count / sampleCap);
        var dists = new List<double>((count / step) + 1);
        for (var i = 0; i < count; i += step)
        {
            var s = valid[i];
            var dx = (s.Longitude - medLon) * mPerLon;
            var dy = (s.Latitude - medLat) * MetersPerDegreeLatitude;
            dists.Add(Math.Sqrt(dx * dx + dy * dy));
        }

        dists.Sort();
        var idx = (int)((dists.Count - 1) * percentile);
        if (idx < 0)
            idx = 0;
        if (idx >= dists.Count)
            idx = dists.Count - 1;
        return dists[idx];
    }

    public static (double X, double Y) ToMercator(
        double latitude,
        double longitude)
    {
        // Clamp latitude — Mercator diverges at the poles.
        var clamped = Math.Clamp(latitude, -85.05112878, 85.05112878);

        var x =
            longitude
            * Math.PI
            / 180.0
            * EarthRadius;

        var y =
            Math.Log(
                Math.Tan(
                    (90.0 + clamped)
                    * Math.PI
                    / 360.0))
            * EarthRadius;

        return (x, y);
    }

    /// <summary>
    /// Absolute Web Mercator meters → WGS84 lat/lon.
    /// </summary>
    public static (double Latitude, double Longitude) FromMercator(
        double x,
        double y)
    {
        var longitude = x / EarthRadius * 180.0 / Math.PI;
        var latitude =
            90.0
            - 2.0 * Math.Atan(Math.Exp(-y / EarthRadius)) * 180.0 / Math.PI;
        return (latitude, longitude);
    }

    /// <summary>
    /// 把一个"原始间隔"收敛成好看的刻度值：
    /// 1 / 2 / 5 / 10 / 20 / 50 / 100 / 200 / 500 / 1000 ...
    ///
    /// 只负责取整，不负责决定取多少格 —— 那是调用方按像素密度算的。
    /// </summary>
    public static double NiceDistanceStep(double rawStep)
    {
        if (rawStep <= 0.0 || double.IsNaN(rawStep))
        {
            return 1.0;
        }

        var magnitude =
            Math.Pow(10.0, Math.Floor(Math.Log10(rawStep)));

        var normalized = rawStep / magnitude;

        var nice = normalized switch
        {
            <= 1.0 => 1.0,
            <= 2.0 => 2.0,
            <= 5.0 => 5.0,
            _ => 10.0
        };

        return nice * magnitude;
    }

    /// <summary>
    /// 把距离格式化成刻度标签。
    /// 小于 1000 m 用米，超过用千米。
    /// </summary>
    public static string FormatDistance(double meters)
    {
        return Math.Abs(meters) >= 1000.0
            ? $"{meters / 1000.0:0.##}km"
            : $"{meters:0.##}m";
    }
}
