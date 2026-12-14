using System.IO;

﻿using System.Globalization;
using System.Text.Json;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder.Simulator;
using Chassis_Master_Test_Suite.Session;

namespace Chassis_Master_Test_Suite.Recorder;

public sealed record SimulatorTelemetryImport(
    IReadOnlyList<VehicleSample> Samples,
    IReadOnlyList<string> Columns,
    string? DisplayName,
    SessionMetadata? Metadata,
    bool HasGeographicReference,
    string? Warning);

/// <summary>
/// CMTS-Simulator telemetry.csv (+ optional sibling manifest.json) offline importer.
/// Recognizes simulator headers only; does not invent a generic CSV mapper.
/// </summary>
public static class SimulatorTelemetryImporter
{
    private static readonly string[] RequiredHeaders =
    [
        "physicsTick", "sampleTick", "simTimeS", "eastM", "northM", "upM",
        "speedMps", "groundSpeedMps", "yawRad", "accelMps2", "lateralAccelMps2"
    ];

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static bool LooksLikeSimulatorTelemetry(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!File.Exists(path))
            return false;

        using var reader = new StreamReader(path);
        var header = reader.ReadLine();
        return IsSimulatorHeader(header);
    }

    public static bool IsSimulatorHeader(string? headerLine)
    {
        if (string.IsNullOrWhiteSpace(headerLine))
            return false;

        var names = SplitCsvLine(headerLine)
            .Select(h => h.Trim())
            .Where(h => h.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var required in RequiredHeaders)
        {
            if (!names.Contains(required))
                return false;
        }

        return true;
    }

    public static SimulatorTelemetryImport ImportFile(
        string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path))
            throw new FileNotFoundException("Simulator telemetry file not found.", path);

        using var stream = File.OpenRead(path);
        using var reader = new StreamReader(stream);
        var headerLine = reader.ReadLine()
            ?? throw new InvalidDataException("Simulator telemetry.csv is empty.");
        if (!IsSimulatorHeader(headerLine))
            throw new InvalidDataException(
                "CSV is not a CMTS simulator telemetry.csv (required columns missing).");

        var headers = SplitCsvLine(headerLine).Select(h => h.Trim()).ToArray();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headers.Length; i++)
        {
            if (headers[i].Length == 0)
                continue;
            index[headers[i]] = i;
        }

        var manifestPath = Path.Combine(Path.GetDirectoryName(path) ?? "", "manifest.json");
        var manifest = TryReadManifest(manifestPath, out var manifestWarning);
        var transform = TryCreateTransform(manifest, out var geoWarning);
        var hasGeo = transform is not null;

        var rawSamples = new List<VehicleSample>();
        string? line;
        long sequence = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            sequence++;
            var sample = ParseDataLine(line, headers, index, sequence, transform);
            if (sample is not null)
                rawSamples.Add(sample);
        }

        var enriched = SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(rawSamples));
        var samples = OverwriteElapsedFromSimTime(enriched);

        var columns = BuildColumns(headers, samples);
        var metadata = BuildMetadata(manifest);
        var displayName = BuildDisplayName(path, manifest);

        var warnings = new List<string>();
        if (manifestWarning is not null) warnings.Add(manifestWarning);
        if (geoWarning is not null) warnings.Add(geoWarning);
        if (!hasGeo)
        {
            warnings.Add(
                "No valid ground.gnssReference in manifest.json. " +
                "Curves use ENU/local channels; map will not show a real-world track " +
                "(sensor.originLatDeg/originLonDeg defaults are ignored).");
        }

        if (samples.Count == 0)
            warnings.Add("Simulator telemetry.csv has no data rows.");

        return new SimulatorTelemetryImport(
            samples,
            columns,
            displayName,
            metadata,
            hasGeo,
            warnings.Count == 0 ? null : string.Join("\n", warnings));
    }

    private static VehicleSample? ParseDataLine(
        string line,
        string[] headers,
        IReadOnlyDictionary<string, int> index,
        long sequence,
        SimulatorGnssCoordinateTransform? transform)
    {
        var tokens = SplitCsvLine(line);
        if (tokens.Count == 0)
            return null;

        var channels = new Dictionary<string, double>(headers.Length + 16, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headers.Length; i++)
        {
            var name = headers[i];
            if (name.Length == 0)
                continue;

            if (i >= tokens.Count || string.IsNullOrWhiteSpace(tokens[i]))
            {
                channels[name] = double.NaN;
                continue;
            }

            if (TryParseCell(tokens[i], out var value))
                channels[name] = value;
            // Non-numeric labels (e.g. tcsMode) stay out of the numeric channel map.
        }

        if (!channels.TryGetValue("simTimeS", out var simTimeS) || !double.IsFinite(simTimeS))
            return null;

        var speedMps = channels.GetValueOrDefault("speedMps", double.NaN);
        if (!double.IsFinite(speedMps))
            speedMps = double.NaN;

        var speedKph = double.IsFinite(speedMps) ? speedMps * 3.6 : double.NaN;

        var longAcc = channels.GetValueOrDefault("accelMps2", double.NaN);
        if (!double.IsFinite(longAcc)) longAcc = double.NaN;
        var latAcc = channels.GetValueOrDefault("lateralAccelMps2", double.NaN);
        if (!double.IsFinite(latAcc)) latAcc = double.NaN;
        var vertAcc = channels.GetValueOrDefault("verticalAccelMps2", double.NaN);
        if (!double.IsFinite(vertAcc)) vertAcc = double.NaN;

        var yawRad = channels.GetValueOrDefault("yawRad", double.NaN);
        var headingDeg = double.IsFinite(yawRad)
            ? NormalizeHeadingDeg(yawRad * (180.0 / Math.PI))
            : double.NaN;

        var yawRateRadS = channels.GetValueOrDefault("yawRateRadS", double.NaN);
        var yawRateDegS = double.IsFinite(yawRateRadS)
            ? yawRateRadS * (180.0 / Math.PI)
            : double.NaN;

        double latitude = double.NaN;
        double longitude = double.NaN;
        double altitude = double.NaN;
        if (transform is not null &&
            channels.TryGetValue("eastM", out var eastM) && double.IsFinite(eastM) &&
            channels.TryGetValue("northM", out var northM) && double.IsFinite(northM) &&
            channels.TryGetValue("upM", out var upM) && double.IsFinite(upM))
        {
            var geo = transform.ModelToGeodetic(eastM, northM, upM);
            latitude = geo.LatitudeDeg;
            longitude = geo.LongitudeDeg;
            altitude = geo.EllipsoidM;
        }

        // Relative simulation clock only — do not invent wall-clock acquisition time.
        var timestampMs = (long)Math.Round(simTimeS * 1000.0, MidpointRounding.AwayFromZero);

        channels[ChannelIds.Velocity] = speedKph;
        channels[ChannelIds.Longacc] = longAcc;
        channels[ChannelIds.Latacc] = latAcc;
        channels[ChannelIds.ZAccel] = vertAcc;
        channels[ChannelIds.YawRate] = yawRateDegS;
        channels[ChannelIds.Heading] = headingDeg;
        channels[ChannelIds.Latitude] = latitude;
        channels[ChannelIds.Longitude] = longitude;
        channels[ChannelIds.Height] = altitude;
        channels[ChannelIds.ElapsedTest] = simTimeS;

        // Keep signed wheel-speed and ground-speed originals in m/s; never fold into velocity.
        if (channels.ContainsKey("speedMps"))
            channels["speedMps"] = speedMps;
        // groundSpeedMps already parsed above when present.

        return new VehicleSample
        {
            Timestamp = timestampMs,
            Sequence = sequence,
            SpeedKph = speedKph,
            LongitudinalAcceleration = longAcc,
            LateralAcceleration = latAcc,
            VerticalAcceleration = vertAcc,
            YawRate = yawRateDegS,
            Heading = headingDeg,
            Latitude = latitude,
            Longitude = longitude,
            Altitude = altitude,
            Channels = channels
        };
    }

    private static List<VehicleSample> OverwriteElapsedFromSimTime(IReadOnlyList<VehicleSample> samples)
    {
        var result = new List<VehicleSample>(samples.Count);
        foreach (var sample in samples)
        {
            if (!sample.Channels.TryGetValue("simTimeS", out var simTimeS) || !double.IsFinite(simTimeS))
            {
                result.Add(sample);
                continue;
            }

            var channels = new Dictionary<string, double>(sample.Channels, StringComparer.OrdinalIgnoreCase)
            {
                [ChannelIds.ElapsedTest] = simTimeS
            };

            result.Add(new VehicleSample
            {
                Timestamp = sample.Timestamp,
                Sequence = sample.Sequence,
                SpeedKph = sample.SpeedKph,
                LongitudinalAcceleration = sample.LongitudinalAcceleration,
                LateralAcceleration = sample.LateralAcceleration,
                VerticalAcceleration = sample.VerticalAcceleration,
                YawRate = sample.YawRate,
                Heading = sample.Heading,
                Latitude = sample.Latitude,
                Longitude = sample.Longitude,
                Altitude = sample.Altitude,
                VehicleId = sample.VehicleId,
                VehicleLabel = sample.VehicleLabel,
                Channels = channels
            });
        }

        return result;
    }

    private static List<string> BuildColumns(string[] headers, IReadOnlyList<VehicleSample> samples)
    {
        var columns = new List<string>();
        void Add(string id)
        {
            if (columns.Any(c => string.Equals(c, id, StringComparison.OrdinalIgnoreCase)))
                return;
            columns.Add(id);
        }

        Add(ChannelIds.ElapsedTest);
        Add(ChannelIds.Velocity);
        Add(ChannelIds.Longacc);
        Add(ChannelIds.Latacc);
        Add(ChannelIds.ZAccel);
        Add(ChannelIds.YawRate);
        Add(ChannelIds.Heading);
        Add(ChannelIds.Latitude);
        Add(ChannelIds.Longitude);
        Add(ChannelIds.Height);

        foreach (var header in headers)
        {
            if (header.Length == 0)
                continue;
            // Skip pure text columns that never enter Channels.
            if (samples.Count > 0 &&
                !samples[0].Channels.ContainsKey(header) &&
                string.Equals(header, "tcsMode", StringComparison.OrdinalIgnoreCase))
                continue;
            Add(header);
        }

        if (samples.Count > 0 &&
            samples[0].Channels.ContainsKey(ChannelIds.SlopePct))
            Add(ChannelIds.SlopePct);
        if (samples.Count > 0 &&
            samples[0].Channels.ContainsKey(ChannelIds.DistanceTraveled))
            Add(ChannelIds.DistanceTraveled);

        return columns;
    }

    private static SessionMetadata? BuildMetadata(JsonElement? manifest)
    {
        if (manifest is null)
            return null;

        var root = manifest.Value;
        var metadata = new SessionMetadata
        {
            Comments = "CMTS simulator run (telemetry.csv); timestamps are simulation elapsed, not field acquisition time."
        };

        if (root.TryGetProperty("identity", out var identity))
        {
            if (identity.TryGetProperty("groundLabel", out var ground) && ground.ValueKind == JsonValueKind.String)
                metadata.TestTrack = ground.GetString() ?? "";
            if (identity.TryGetProperty("vehicleLabel", out var vehicle) && vehicle.ValueKind == JsonValueKind.String)
                metadata.VehicleModel = vehicle.GetString() ?? "";
        }

        return metadata;
    }

    private static string? BuildDisplayName(string path, JsonElement? manifest)
    {
        if (manifest is { } root &&
            root.TryGetProperty("identity", out var identity))
        {
            var ground = identity.TryGetProperty("groundLabel", out var g) && g.ValueKind == JsonValueKind.String
                ? g.GetString()
                : null;
            var vehicle = identity.TryGetProperty("vehicleLabel", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(ground) || !string.IsNullOrWhiteSpace(vehicle))
                return string.Join(" · ", new[] { ground, vehicle }.Where(s => !string.IsNullOrWhiteSpace(s)));
        }

        var dir = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
        return string.IsNullOrWhiteSpace(dir) ? Path.GetFileName(path) : dir;
    }

    private static JsonElement? TryReadManifest(string manifestPath, out string? warning)
    {
        warning = null;
        if (!File.Exists(manifestPath))
        {
            warning = "No sibling manifest.json; geographic reference unavailable.";
            return null;
        }

        try
        {
            using var stream = File.OpenRead(manifestPath);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            return doc.RootElement.Clone();
        }
        catch (Exception ex)
        {
            warning = $"Failed to read manifest.json: {ex.Message}";
            return null;
        }
    }

    private static SimulatorGnssCoordinateTransform? TryCreateTransform(
        JsonElement? manifest,
        out string? warning)
    {
        warning = null;
        if (manifest is null)
            return null;

        if (!manifest.Value.TryGetProperty("ground", out var ground) ||
            ground.ValueKind != JsonValueKind.Object ||
            !ground.TryGetProperty("gnssReference", out var gnssNode) ||
            gnssNode.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        try
        {
            var reference = gnssNode.Deserialize<SimulatorGnssReference>(ManifestJson);
            if (reference is null)
                return null;
            return new SimulatorGnssCoordinateTransform(reference);
        }
        catch (Exception ex)
        {
            warning = $"Invalid ground.gnssReference: {ex.Message}";
            return null;
        }
    }

    private static bool TryParseCell(string raw, out double value)
    {
        var text = raw.Trim();
        if (text.Length == 0)
        {
            value = double.NaN;
            return false;
        }

        if (bool.TryParse(text, out var flag))
        {
            value = flag ? 1.0 : 0.0;
            return true;
        }

        return double.TryParse(
            text,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out value);
    }

    private static double NormalizeHeadingDeg(double deg)
    {
        var wrapped = deg % 360.0;
        if (wrapped < 0)
            wrapped += 360.0;
        return wrapped;
    }

    private static List<string> SplitCsvLine(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
                continue;
            }

            if (ch == ',' && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        result.Add(current.ToString());
        return result;
    }
}
