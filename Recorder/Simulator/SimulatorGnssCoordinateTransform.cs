using System.IO;

﻿using System.Text.Json.Serialization;

namespace Chassis_Master_Test_Suite.Recorder.Simulator;

/// <summary>
/// Manifest ground.gnssReference fields needed for model ENU → WGS-84.
/// Matches CMTS-Simulator GnssCoordinateTransform / GnssReference.
/// </summary>
public sealed class SimulatorGnssReference
{
    [JsonPropertyName("datum")]
    public string Datum { get; init; } = "WGS-84";

    [JsonPropertyName("ref_latitude_deg")]
    public double LatitudeDeg { get; init; }

    [JsonPropertyName("ref_longitude_deg")]
    public double LongitudeDeg { get; init; }

    [JsonPropertyName("ref_altitude_m")]
    public double EllipsoidM { get; init; }

    [JsonPropertyName("model_to_true_north_deg")]
    public double RotationDeg { get; init; }

    [JsonPropertyName("scale_factor")]
    public double ScaleFactor { get; init; } = 1;

    public void Validate()
    {
        if (!string.Equals(Datum, "WGS-84", StringComparison.OrdinalIgnoreCase) ||
            !double.IsFinite(ScaleFactor) ||
            ScaleFactor <= 0)
            throw new InvalidDataException("GNSS requires WGS-84 and a positive finite horizontal scale.");
        if (!double.IsFinite(LatitudeDeg) || LatitudeDeg is < -90 or > 90)
            throw new InvalidDataException("Invalid GNSS reference latitude.");
        if (!double.IsFinite(LongitudeDeg) || LongitudeDeg is < -180 or > 180)
            throw new InvalidDataException("Invalid GNSS reference longitude.");
        if (!double.IsFinite(EllipsoidM) || EllipsoidM is < -20000 or > 20000)
            throw new InvalidDataException("Invalid GNSS reference altitude.");
        if (!double.IsFinite(RotationDeg) || RotationDeg is < -180 or > 180)
            throw new InvalidDataException("Invalid GNSS model_to_true_north_deg.");
    }
}

/// <summary>Double-precision WGS-84 transformation between model metres and the site tangent plane.</summary>
public sealed class SimulatorGnssCoordinateTransform
{
    private readonly SimulatorLocalFrame _frame;
    private readonly double _sin;
    private readonly double _cos;
    private readonly double _scale;

    public SimulatorGnssCoordinateTransform(SimulatorGnssReference reference)
    {
        reference.Validate();
        _frame = new SimulatorLocalFrame(
            new SimulatorGeodetic(reference.LatitudeDeg, reference.LongitudeDeg, reference.EllipsoidM));
        (_sin, _cos) = Math.SinCos(reference.RotationDeg * (Math.PI / 180));
        _scale = reference.ScaleFactor;
    }

    public SimulatorGeodetic ModelToGeodetic(double x, double y, double z)
    {
        if (!(double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z)))
            throw new ArgumentException("Model coordinates must be finite.");
        return _frame.FromLocal(ToEnu(new SimulatorEnu(x, y, z)));
    }

    private SimulatorEnu ToEnu(SimulatorEnu v) =>
        new(
            _scale * (_cos * v.EastM - _sin * v.NorthM),
            _scale * (_sin * v.EastM + _cos * v.NorthM),
            v.UpM);
}
