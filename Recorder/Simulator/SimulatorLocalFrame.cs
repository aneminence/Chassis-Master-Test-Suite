namespace Chassis_Master_Test_Suite.Recorder.Simulator;

/// <summary>WGS-84 geodetic / ENU helpers ported from CMTS-Simulator LocalFrame.</summary>
public readonly record struct SimulatorGeodetic(double LatitudeDeg, double LongitudeDeg, double EllipsoidM);
public readonly record struct SimulatorEcef(double X, double Y, double Z);
public readonly record struct SimulatorEnu(double EastM, double NorthM, double UpM);

public sealed class SimulatorLocalFrame
{
    private const double A = 6378137;
    private const double F = 1 / 298.257223563;
    private const double E2 = F * (2 - F);
    private const double Rad = Math.PI / 180;
    private readonly SimulatorEcef _origin;
    private readonly double _sp, _cp, _sl, _cl;

    public SimulatorLocalFrame(SimulatorGeodetic reference)
    {
        _origin = ToEcef(reference);
        (_sp, _cp) = Math.SinCos(reference.LatitudeDeg * Rad);
        (_sl, _cl) = Math.SinCos(reference.LongitudeDeg * Rad);
    }

    public static SimulatorEcef ToEcef(SimulatorGeodetic g)
    {
        if (!double.IsFinite(g.EllipsoidM) ||
            !(Math.Abs(g.LatitudeDeg) <= 90 && Math.Abs(g.LongitudeDeg) <= 180))
            throw new ArgumentOutOfRangeException(nameof(g));

        var (sin, cos) = Math.SinCos(g.LatitudeDeg * Rad);
        var (sinLon, cosLon) = Math.SinCos(g.LongitudeDeg * Rad);
        var n = A / Math.Sqrt(1 - E2 * sin * sin);
        return new(
            (n + g.EllipsoidM) * cos * cosLon,
            (n + g.EllipsoidM) * cos * sinLon,
            (n * (1 - E2) + g.EllipsoidM) * sin);
    }

    public static SimulatorGeodetic ToGeodetic(SimulatorEcef point)
    {
        if (!(double.IsFinite(point.X) && double.IsFinite(point.Y) && double.IsFinite(point.Z)))
            throw new ArgumentException("ECEF coordinates must be finite.", nameof(point));

        var horizontal = double.Hypot(point.X, point.Y);
        if (horizontal < 1e-6)
        {
            if (Math.Abs(point.Z) < 1e-6)
                throw new ArgumentOutOfRangeException(nameof(point), "Undefined Earth centre.");
            return new(Math.CopySign(90, point.Z), 0, Math.Abs(point.Z) - A * (1 - F));
        }

        var lat = Math.Atan2(point.Z, horizontal * (1 - E2));
        for (var i = 0; i < 8; i++)
        {
            var sin = Math.Sin(lat);
            var n = A / Math.Sqrt(1 - E2 * sin * sin);
            lat = Math.Atan2(point.Z + E2 * n * sin, horizontal);
        }

        var (s, c) = Math.SinCos(lat);
        var height = horizontal * c + point.Z * s - A * Math.Sqrt(1 - E2 * s * s);
        return new(lat / Rad, Math.Atan2(point.Y, point.X) / Rad, height);
    }

    public SimulatorGeodetic FromLocal(SimulatorEnu v)
    {
        var d = ToEcefDirection(v);
        return ToGeodetic(new(_origin.X + d.X, _origin.Y + d.Y, _origin.Z + d.Z));
    }

    private SimulatorEcef ToEcefDirection(SimulatorEnu v)
    {
        var r = _cp * v.UpM - _sp * v.NorthM;
        return new(r * _cl - v.EastM * _sl, r * _sl + v.EastM * _cl, _sp * v.UpM + _cp * v.NorthM);
    }
}
