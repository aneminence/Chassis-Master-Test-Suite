using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

/// <summary>
/// 轨迹折线段与虚拟门线段的相交检测（局部 ENU 米制，门中心为原点）。
/// </summary>
public static class GateCrossing
{
    private const double MetersPerDegreeLatitude = 111320.0;

    public static bool TryCross(
        GateDefinition gate,
        double lat0,
        double lon0,
        double lat1,
        double lon1,
        out double t)
    {
        t = 0;
        if (!gate.IsValid || !gate.HasHeading)
            return false;

        if (!IsValidGps(lat0, lon0) || !IsValidGps(lat1, lon1) ||
            !IsValidGps(gate.Latitude, gate.Longitude))
            return false;

        var mPerLon = MetersPerDegreeLatitude *
                      Math.Cos(gate.Latitude * Math.PI / 180.0);

        double ToX(double lon) => (lon - gate.Longitude) * mPerLon;
        double ToY(double lat) => (lat - gate.Latitude) * MetersPerDegreeLatitude;

        var x0 = ToX(lon0);
        var y0 = ToY(lat0);
        var x1 = ToX(lon1);
        var y1 = ToY(lat1);

        var (gx0, gy0, gx1, gy1) = GetGateEndpointsLocal(gate);
        return TrySegmentIntersect(x0, y0, x1, y1, gx0, gy0, gx1, gy1, out t);
    }

    public static bool TryCrossSamples(
        GateDefinition gate,
        VehicleSample a,
        VehicleSample b,
        out double t)
    {
        t = 0;
        return IsContinuous(a, b) &&
            TryCross(gate, a.Latitude, a.Longitude, b.Latitude, b.Longitude, out t);
    }

    // A geometric endpoint touch is not proof of crossing. Wait for a continuous
    // departure on the opposite side, keeping the original arrival timestamp.
    // Repeated identical fixes are allowed; movement along the bar is not.
    internal static bool TryCrossPair(GateDefinition gate, IReadOnlyList<VehicleSample> rows, int i, out double t) =>
        TryCrossPair(gate, rows, i, out t, out _);

    internal static bool TryCrossPair(GateDefinition gate, IReadOnlyList<VehicleSample> rows, int i,
        out double t, out int confirmedAt)
    {
        confirmedAt = i;
        if (!TryCrossSamples(gate, rows[i - 1], rows[i], out t) || t == 0)
            return false;
        if (t < 1)
            return true;

        for (int j = i + 1; j < rows.Count; j++)
        {
            var next = rows[j];
            if (!IsContinuous(rows[j - 1], next) || next.Channels.ContainsKey(ChannelEvidence.AmbiguousRow))
                return false;
            if (next.Latitude == rows[i].Latitude && next.Longitude == rows[i].Longitude)
                continue;
            confirmedAt = j;
            // Compare sides of the infinite line, not the intersection of the
            // chord skipping the turn (the chord may miss the finite endpoint).
            return Side(gate, rows[i - 1]) * Side(gate, next) < 0;
        }
        confirmedAt = -1; // No departure yet: resume this pair next live poll.
        return false;
    }

    private static int Side(GateDefinition gate, VehicleSample sample)
    {
        var (x0, y0, x1, y1) = GetGateEndpointsLocal(gate);
        double x = (sample.Longitude - gate.Longitude) * MetersPerDegreeLatitude *
            Math.Cos(gate.Latitude * Math.PI / 180.0);
        double y = (sample.Latitude - gate.Latitude) * MetersPerDegreeLatitude;
        var distance = ((x1 - x0) * y - (y1 - y0) * x) / gate.WidthMeters;
        return distance > RoundoffMeters ? 1 : distance < -RoundoffMeters ? -1 : 0;
    }

    internal static bool IsContinuous(VehicleSample a, VehicleSample b) =>
        string.Equals(a.VehicleId, b.VehicleId, StringComparison.Ordinal) &&
        b.Timestamp > a.Timestamp && unchecked((ulong)(b.Timestamp - a.Timestamp)) <= 5000 &&
        a.RemoteDistanceSegment == b.RemoteDistanceSegment &&
        SampleEnricher.RemoteDistanceMode(b) != SampleEnricher.RemoteDistanceNewSegment &&
        !b.Channels.ContainsKey(ChannelEvidence.TrackBreakBefore) &&
        PositionAvailable(a) && PositionAvailable(b);

    private static bool PositionAvailable(VehicleSample s) =>
        IsValidGps(s.Latitude, s.Longitude) &&
        !s.Channels.ContainsKey(ChannelIds.MissingSourceValuePrefix + ChannelIds.Latitude) &&
        !s.Channels.ContainsKey(ChannelIds.MissingSourceValuePrefix + ChannelIds.Longitude);

    // Preserve the original API; the observed path must never orient a gate.
    public static (double X0, double Y0, double X1, double Y1) GetGateEndpointsLocal(
        GateDefinition gate, double segX0, double segY0, double segX1, double segY1) =>
        GetGateEndpointsLocal(gate);

    /// <summary>Local ENU endpoints. Unresolved gates have a north-facing preview only.</summary>
    public static (double X0, double Y0, double X1, double Y1) GetGateEndpointsLocal(GateDefinition gate)
    {
        var halfTurns = gate.HasHeading ? gate.HeadingDeg!.Value % 360 / 180.0 : 0;

        // 航向 (东=sin, 北=cos)；门线垂直：(cos, -sin)
        var px = double.CosPi(halfTurns);
        var py = -double.SinPi(halfTurns);
        var half = gate.WidthMeters * 0.5;
        return (-px * half, -py * half, px * half, py * half);
    }

    /// <summary>返回门两端的 lat/lon（用于地图绘制）。</summary>
    public static (double Lat0, double Lon0, double Lat1, double Lon1) GetGateEndpointsLatLon(
        GateDefinition gate)
    {
        var (x0, y0, x1, y1) = GetGateEndpointsLocal(gate);
        var mPerLon = MetersPerDegreeLatitude *
                      Math.Cos(gate.Latitude * Math.PI / 180.0);
        double Lat(double y) => gate.Latitude + y / MetersPerDegreeLatitude;
        double Lon(double x) => gate.Longitude + x / mPerLon;
        return (Lat(y0), Lon(x0), Lat(y1), Lon(x1));
    }

    // Roundoff when displayed gate endpoints are converted to lat/lon and back.
    private const double RoundoffMeters = 1e-8;

    public static bool TrySegmentIntersect(
        double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy,
        out double t)
    {
        t = 0;
        double sx = dx - cx, sy = dy - cy;
        var length = Math.Sqrt(sx * sx + sy * sy);
        if (!double.IsFinite(length) || length <= 0) return false;
        double Normal(double x, double y)
        {
            var d = ((y - cy) * sx - (x - cx) * sy) / length;
            return Math.Abs(d) <= RoundoffMeters ? 0 : d;
        }
        var a = Normal(ax, ay);
        var b = Normal(bx, by);
        if (!double.IsFinite(a) || !double.IsFinite(b) || a == b || a * b > 0)
            return false; // Includes collinear motion along an oblique rendered bar.

        var fraction = a / (a - b);
        var along = ((ax - cx + fraction * (bx - ax)) * sx + (ay - cy + fraction * (by - ay)) * sy) / length;
        if (!double.IsFinite(along) || along < -RoundoffMeters || along > length + RoundoffMeters)
            return false;
        t = fraction;
        return true;
    }

    private static bool IsValidGps(double lat, double lon)
    {
        if (double.IsNaN(lat) || double.IsNaN(lon) ||
            double.IsInfinity(lat) || double.IsInfinity(lon))
            return false;
        if (Math.Abs(lat) < 1e-5 && Math.Abs(lon) < 1e-5)
            return false;
        return lat is >= -90 and <= 90 && lon is >= -180 and <= 180;
    }
}
