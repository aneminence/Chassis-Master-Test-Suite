namespace Chassis_Master_Test_Suite.Analysis;

/// <summary>
/// Virtual gate: GPS center + segment perpendicular to fixed travel heading, width in meters.
/// </summary>
public sealed class GateDefinition
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public string Name { get; set; } = "Gate";

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    /// <summary>Gate width (meters). Default 20.</summary>
    public double WidthMeters { get; set; } = 20;

    /// <summary>
    /// Travel heading deg (0=N, clockwise). Gate line is perpendicular.
    /// Null = preview only, never a measured zero or a segment-dependent direction.
    /// </summary>
    public double? HeadingDeg { get; set; }

    /// <summary>Unique display color for map / legend (e.g. #3FBF6F).</summary>
    public string ColorHex { get; set; } = "#3FBF6F";

    public bool IsValid =>
        Latitude is > -90 and < 90 && Longitude is >= -180 and <= 180 &&
        (Math.Abs(Latitude) >= 1e-5 || Math.Abs(Longitude) >= 1e-5) &&
        double.IsFinite(WidthMeters) && WidthMeters > 0.1;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasHeading => HeadingDeg is double h && double.IsFinite(h);
}

/// <summary>Immutable snapshot for results and CSV, independent of later gate edits.</summary>
public sealed record GateTimingInfo(string Role, Guid Id, string Name, double Latitude, double Longitude,
    double WidthMeters, double? HeadingDeg)
{
    public static GateTimingInfo Capture(string role, GateDefinition gate) =>
        new(role, gate.Id, gate.Name, gate.Latitude, gate.Longitude, gate.WidthMeters,
            gate.HasHeading ? gate.HeadingDeg : null);
}
