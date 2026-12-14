using Chassis_Master_Test_Suite.Core;
using System.Globalization;
using System.IO;

namespace Chassis_Master_Test_Suite.Recorder;

/// <summary>
/// VBO 文件读取器。
///
/// 用于离线回放：把 VBOX 文本格式（.vbo）
/// 解析成统一的 VehicleSample 序列。
///
/// 解析规则（实测自真实的 Racelogic 导出文件）：
/// 1. 按 [段名] 切分文件，只在 [data] 段读取数据。
/// 2. 列定义以 [column names] 为准，不能使用 [header] ——
///    [header] 里的通道名可能自带空格（例如
///    "Exported_Lateral acceleration_2"），
///    会导致列数与实际数据行不一致。
/// 3. [channel units] 段在 Racelogic 导出的文件里
///    与通道完全错位，不可信。
///    单位一律由本类内置的换算规则决定。
/// 4. 数据行为空格分隔的定宽文本。
/// </summary>
public sealed record VboMappedSample(string RawDataLine, VehicleSample Sample);

public sealed class VboReader
{
    /// <summary>
    /// 标准重力加速度，用于把 VBO 的 g 换算回 m/s²。
    /// </summary>
    private const double StandardGravity = 9.80665;

    /// <summary>
    /// [column names] 中每个数据量对应的下标。
    /// 找不到的列记为 -1。
    /// </summary>
    private readonly Dictionary<string, int> _columnIndex =
        new(StringComparer.OrdinalIgnoreCase);

    private bool _columnIndexBuilt;
    private DateTimeOffset? _captureOrigin;

    public VboReader(string filePath)
    {
        FilePath = filePath;
    }

    public string FilePath { get; }

    /// <summary>
    /// [comments] 段内容，原样保留。
    /// </summary>
    public List<string> Comments { get; } = new();

    /// <summary>
    /// [SessionData] 段内容，原样保留。
    /// </summary>
    public List<string> SessionData { get; } = new();

    /// <summary>
    /// [column names] 段解析出的列名。
    /// </summary>
    public List<string> Columns { get; } = new();

    /// <summary>
    /// 从 [comments] 的 "Log Rate (Hz) : 100.00" 读出的采样率。
    /// 没有该行时为 0。
    /// </summary>
    public double LogRateHz { get; private set; }

    /// <summary>
    /// 解析过程中跳过的、无法解析的数据行数。
    /// </summary>
    public int SkippedDataLines { get; private set; }

    /// <summary>
    /// Parsed from the leading "File created on dd/MM/yyyy @ HH:mm" line,
    /// if present. Kind is Unspecified (the file's local wall time).
    /// </summary>
    public DateTime? FileCreatedLocal { get; private set; }

    /// <summary>
    /// True when the time column is HHMMSS (Racelogic / CMTS), not GSpot
    /// elapsed milliseconds.
    /// </summary>
    public bool TreatTimestampsAsTimeOfDay { get; private set; } = true;

    /// <summary>
    /// 读入文件并解析出全部样本。
    ///
    /// 按行读取文本，保留完整样本列表；避免同时保留所有原始文本行。
    /// </summary>
    /// <summary>
    /// 读入文件并解析出全部样本。
    /// </summary>
    public List<VehicleSample> ReadAll() =>
        ReadAllMapped().Select(m => m.Sample).ToList();

    /// <summary>
    /// Like <see cref="ReadAll"/>, but keeps the original <c>[data]</c> row text
    /// for each sample that survives parsing and timestamp sanitizing.
    /// </summary>
    public List<VboMappedSample> ReadAllMapped()
    {
        var mapped = new List<VboMappedSample>();
        var lines = File.ReadLines(FilePath);
        var section = string.Empty;
        long sequence = 0;
        var preamble = new System.Text.StringBuilder();
        var inData = false;
        string? detectedNewLine = null;

        foreach (var rawLine in lines)
        {
            if (detectedNewLine is null)
            {
                // File.ReadLines strips endings; detect from raw file once.
                var probe = File.ReadAllText(FilePath);
                detectedNewLine = probe.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                DetectedNewLine = detectedNewLine;
            }

            var line = rawLine;
            if (line.Length > 0 && line[0] == '\uFEFF')
                line = line[1..];

            if (!inData)
            {
                preamble.Append(rawLine);
                preamble.Append(detectedNewLine);
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                section = trimmed[1..^1];
                if (section == "data")
                {
                    inData = true;
                    if (_captureOrigin.HasValue)
                    {
                        for (int i = 0; i < Columns.Count; i++)
                            Columns[i] = Uri.UnescapeDataString(Columns[i]);
                        TreatTimestampsAsTimeOfDay = false;
                    }
                    BuildColumnIndex();
                }
                continue;
            }

            if (section.Length == 0 &&
                trimmed.StartsWith("File created on", StringComparison.OrdinalIgnoreCase) &&
                TryParseFileCreatedOn(trimmed, out var created))
            {
                FileCreatedLocal = created;
                continue;
            }

            switch (section)
            {
                case "comments":
                    Comments.Add(trimmed);
                    if (trimmed.StartsWith(VboRecorder.CaptureOriginPrefix, StringComparison.Ordinal) &&
                        DateTimeOffset.TryParseExact(trimmed[VboRecorder.CaptureOriginPrefix.Length..], "O",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var origin))
                        _captureOrigin = origin;

                    if (trimmed.StartsWith("Log Rate", StringComparison.OrdinalIgnoreCase))
                        LogRateHz = ParseTrailingNumber(trimmed);
                    break;

                case "SessionData":
                    SessionData.Add(trimmed);
                    break;

                case "column names":
                    Columns.AddRange(line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    break;

                case "data":
                    var sample = ParseDataLine(line, sequence);
                    if (sample != null)
                    {
                        mapped.Add(new VboMappedSample(line, sample));
                        sequence++;
                    }
                    else
                    {
                        SkippedDataLines++;
                    }
                    break;
            }
        }

        HeaderTextThroughDataMarker = preamble.ToString();

        if (_captureOrigin.HasValue)
            return mapped;

        var samples = mapped.Select(m => m.Sample).ToList();
        var sanitized = VboTimestampSanitizer.DropIsolatedOutliers(samples);
        if (ReferenceEquals(sanitized, samples) || sanitized.Count == samples.Count)
            return mapped;

        SkippedDataLines += samples.Count - sanitized.Count;
        var keep = new HashSet<VehicleSample>(sanitized);
        return mapped.Where(m => keep.Contains(m.Sample)).ToList();
    }

    /// <summary>Exact text from file start through the <c>[data]</c> line (inclusive), using the file's newline.</summary>
    public string HeaderTextThroughDataMarker { get; private set; } = string.Empty;

    /// <summary>Newline sequence detected in the source file (<c>\r\n</c> or <c>\n</c>).</summary>
    public string DetectedNewLine { get; private set; } = "\n";


    /// <summary>
    /// 建立列名 -> 下标映射。
    /// 只在首次调用时生效。
    /// </summary>
    private void BuildColumnIndex()
    {
        if (_columnIndexBuilt)
        {
            return;
        }

        _columnIndexBuilt = true;

        for (var i = 0; i < Columns.Count; i++)
        {
            var name = Columns[i];

            if (!_columnIndex.ContainsKey(name))
            {
                _columnIndex[name] = i;
            }
        }
    }

    /// <summary>
    /// 解析一行数据。
    ///
    /// 单位换算（VBO -> CMTS 内部单位）：
    ///     g      -> m/s²  （乘以 9.80665）
    ///     arcmin -> deg   （除以 60）
    /// </summary>
    private VehicleSample? ParseDataLine(
        string line,
        long sequence)
    {
        var tokens = line.Split(
            ' ',
            StringSplitOptions.RemoveEmptyEntries);

        if (tokens.Length < 2)
        {
            return null;
        }

        double Raw(string name)
        {
            if (!_columnIndex.TryGetValue(name, out var index))
            {
                return 0.0;
            }

            if (index < 0 || index >= tokens.Length)
            {
                return 0.0;
            }

            return double.TryParse(
                tokens[index],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var value)
                ? value
                : 0.0;
        }

        // 先把所有列读入字典（原始 VBO 数值）。
        var channels = new Dictionary<string, double>(
            Columns.Count,
            StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < Columns.Count; i++)
        {
            if (i >= tokens.Length)
            {
                break;
            }

            if (double.TryParse(
                    tokens[i],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var value))
            {
                channels[Columns[i]] = value;
            }
        }

        // Space-delimited rows cannot identify which cell was omitted. Keep the
        // legacy row for viewing, but a shifted neighbour cannot certify a gate.
        if (tokens.Length != Columns.Count)
            channels[ChannelEvidence.AmbiguousRow] = 1;

        var rawLat = Raw("lat");
        var rawLong = Raw("long");
        // iCell/GSpot exports exist in at least two layouts. Newer files can use
        // the ordinary Racelogic columns/units even though their comments still
        // contain "GSpot_G4". Only select the shifted layout when the row itself
        // has its distinctive deg*1e7 longitude + elapsed-ms velocity values.
        // A non-finite dropout row is not evidence of shifted GSpot columns.
        var usesShiftedGSpotLayout = !_captureOrigin.HasValue && LooksLikeGSpotLayout(Raw("velocity"), rawLong);
        DecodeLatLong(rawLat, rawLong, usesShiftedGSpotLayout, out var latitude, out var longitude);

        double speed;
        double heading;
        double altitude;
        long timestampMs;

        if (usesShiftedGSpotLayout)
        {
            // GSpot_G4 / iCell Studio: [column names] use Racelogic labels but
            // the data columns are shifted / differently typed:
            //   sats     -> speed km/h
            //   time     -> heading deg
            //   lat/long -> deg*10 / deg*1e7 (see DecodeLatLong)
            //   velocity -> elapsed time milliseconds
            //   heading  -> unused / unknown (0..70)
            //   height   -> centimetres -> metres
            TreatTimestampsAsTimeOfDay = false;
            if (!TryColumn("velocity", tokens, out var elapsedMs) || elapsedMs < 0)
                return null;
            speed = Raw("sats");
            heading = Raw("time");
            timestampMs = (long)Math.Round(elapsedMs);
            altitude = DecodeGSpotHeight(Raw("height"));
        }
        else
        {
            if (!TryColumn("time", tokens, out var timeValue))
                return null;
            speed = Raw("velocity");
            heading = Raw("heading");
            timestampMs = ParseTimeColumn(timeValue);
            if (_captureOrigin is { } origin)
            {
                if (!TryColumn("Elapsed_time", tokens, out var elapsed)) return null;
                var ms = origin.ToUnixTimeMilliseconds() + Math.Round(elapsed * 1000);
                if (!double.IsFinite(ms) || ms < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() ||
                    ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return null;
                timestampMs = (long)ms;
            }
            altitude = Raw("height");
        }

        var longAcc = Raw("Longacc") * StandardGravity;
        var latAcc = Raw("Latacc") * StandardGravity;
        var vertAcc = Raw("Z_Accel") * StandardGravity;
        var yawRate = Raw("Yaw_Rate");

        // Preserve missing/invalid source values before the legacy Raw() zero defaults
        // replace them. These flags are not offered as plot channels.
        MarkMissingNormalizedValue(channels, tokens, ChannelIds.Longacc);
        MarkMissingNormalizedValue(channels, tokens, ChannelIds.Latacc);
        MarkMissingNormalizedValue(channels, tokens, ChannelIds.ZAccel);
        MarkMissingNormalizedValue(channels, tokens, ChannelIds.YawRate);
        MarkMissingNormalizedValue(channels, tokens, ChannelIds.Latitude);
        MarkMissingNormalizedValue(channels, tokens, ChannelIds.Longitude);
        MarkMissingNormalizedValue(channels, tokens, ChannelIds.Height);
        if (!TryColumn(usesShiftedGSpotLayout ? "time" : "heading", tokens, out var rawHeading)
            || !double.IsFinite(rawHeading))
            channels[VehicleHeadingResolver.MissingHeadingKey] = 1;
        if (!TryColumn(usesShiftedGSpotLayout ? "sats" : "velocity", tokens, out var rawSpeed)
            || !double.IsFinite(rawSpeed))
            channels[VehicleHeadingResolver.MissingSpeedKey] = 1;

        // Canonical CMTS channels in internal units (not raw VBO arcmin / g).
        channels[ChannelIds.Velocity] = speed;
        channels[ChannelIds.Longacc] = longAcc;
        channels[ChannelIds.Latacc] = latAcc;
        channels[ChannelIds.ZAccel] = vertAcc;
        channels[ChannelIds.YawRate] = yawRate;
        channels[ChannelIds.Heading] = heading;
        channels[ChannelIds.Latitude] = latitude;
        channels[ChannelIds.Longitude] = longitude;
        channels[ChannelIds.Height] = altitude;

        // IMU accel: same g -> m/s2 conversion as Longacc/Latacc/Z_Accel.
        ConvertGIfPresent(channels, "X_Accel");
        ConvertGIfPresent(channels, "Y_Accel");

        return new VehicleSample
        {
            Timestamp = timestampMs,
            Sequence = sequence,
            SpeedKph = speed,
            LongitudinalAcceleration = longAcc,
            LateralAcceleration = latAcc,
            VerticalAcceleration = vertAcc,
            YawRate = yawRate,
            Heading = heading,
            Latitude = latitude,
            Longitude = longitude,
            Altitude = altitude,
            Channels = channels
        };
    }

    private void MarkMissingNormalizedValue(Dictionary<string, double> channels, string[] tokens, string id)
    {
        if (!TryColumn(id, tokens, out var value) || !double.IsFinite(value))
            channels[ChannelIds.MissingSourceValueKey(id)] = 1;
    }

    private static void ConvertGIfPresent(
        Dictionary<string, double> channels,
        string name)
    {
        if (channels.TryGetValue(name, out var raw))
        {
            channels[name] = raw * StandardGravity;
        }
    }

    /// <summary>
    /// 把 time 列的 HHMMSS.mmm 解析成
    /// "当天 UTC 起的毫秒数"。
    ///
    /// VBO 的 time 列只有时间没有日期，
    /// 所以只能还原出当天的毫秒数。
    /// 回放时用它计算经过时间，
    /// 不能当作绝对时间使用。
    /// </summary>
    /// <summary>
    /// Decode VBO lat/long into east-positive decimal degrees.
    /// Racelogic: arc-minutes, file long is +West (negate).
    /// GSpot/iCell: lat typically deg*10, long typically deg*1e7 (east positive).
    /// When the Racelogic decode is out of range, fall back to GSpot scaling
    /// even if comments did not identify the file.
    /// </summary>
    /// <summary>
    /// Heuristic when comments omit GSpot/iCell: velocity column holds elapsed ms
    /// (often > 1000) and longitude is deg*1e7 magnitude, not arc-minutes.
    /// </summary>
    private static bool LooksLikeGSpotLayout(double rawVelocityOrElapsedMs, double rawLong) =>
        double.IsFinite(rawVelocityOrElapsedMs) && double.IsFinite(rawLong) &&
        rawVelocityOrElapsedMs > 500 && Math.Abs(rawLong) > 180.0 * 60.0;

    /// <summary>
    /// GSpot height column is typically centimetres; values already in metres
    /// (small AGL) are left unchanged.
    /// </summary>
        private static double DecodeGSpotHeight(double rawHeight)
    {
        // GSpot_G4 stores height in centimetres (0..7000+ observed).
        return rawHeight / 100.0;
    }

    private static void DecodeLatLong(
        double rawLat,
        double rawLong,
        bool preferGSpot,
        out double latitude,
        out double longitude)
    {
        var racelogicLat = rawLat / 60.0;
        var racelogicLon = -rawLong / 60.0;
        var gspotLat = rawLat / 10.0;
        var gspotLon = rawLong / 1.0e7;

        if (preferGSpot)
        {
            if (IsPlausibleWgs84(gspotLat, gspotLon))
            {
                latitude = gspotLat;
                longitude = gspotLon;
                return;
            }

            // Some exports may already store latitude in degrees.
            if (IsPlausibleWgs84(rawLat, gspotLon))
            {
                latitude = rawLat;
                longitude = gspotLon;
                return;
            }
        }

        if (IsPlausibleWgs84(racelogicLat, racelogicLon))
        {
            latitude = racelogicLat;
            longitude = racelogicLon;
            return;
        }

        if (IsPlausibleWgs84(gspotLat, gspotLon))
        {
            latitude = gspotLat;
            longitude = gspotLon;
            return;
        }

        if (IsPlausibleWgs84(rawLat, gspotLon))
        {
            latitude = rawLat;
            longitude = gspotLon;
            return;
        }

        // Preserve prior Racelogic mapping when nothing is plausible
        // (TrackMap will drop via IsValidGps).
        latitude = racelogicLat;
        longitude = racelogicLon;
    }

    private static bool IsPlausibleWgs84(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) ||
            double.IsInfinity(latitude) || double.IsInfinity(longitude))
        {
            return false;
        }

        if (Math.Abs(latitude) < 1e-5 && Math.Abs(longitude) < 1e-5)
        {
            return false;
        }

        return latitude >= -90.0 && latitude <= 90.0 &&
               longitude >= -180.0 && longitude <= 180.0;
    }
    private bool TryColumn(string name, string[] tokens, out double value)
    {
        value = 0;
        if (!_columnIndex.TryGetValue(name, out var index) ||
            index < 0 ||
            index >= tokens.Length)
        {
            return false;
        }

        if (!double.TryParse(
                tokens[index],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value))
        {
            return false;
        }

        return double.IsFinite(value);
    }

    public static bool TryParseFileCreatedOn(string line, out DateTime created)
    {
        created = default;
        // "File created on 19/11/2026 @ 16:47" or "... at 16:47:00"
        var text = line.Trim();
        const string prefix = "File created on";
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        text = text[prefix.Length..].Trim();
        var parts = text.Split('@', 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 1)
            parts = text.Split(" at ", 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
            return false;

        var dateParts = parts[0].Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (dateParts.Length != 3 ||
            !int.TryParse(dateParts[0], out var day) ||
            !int.TryParse(dateParts[1], out var month) ||
            !int.TryParse(dateParts[2], out var year))
        {
            return false;
        }

        var hour = 0;
        var minute = 0;
        var second = 0;
        if (parts.Length > 1)
        {
            var timeParts = parts[1].Split(':', StringSplitOptions.TrimEntries);
            if (timeParts.Length >= 2)
            {
                _ = int.TryParse(timeParts[0], out hour);
                _ = int.TryParse(timeParts[1], out minute);
                if (timeParts.Length >= 3)
                    _ = int.TryParse(timeParts[2], out second);
            }
        }

        try
        {
            created = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static long ParseTimeColumn(double timeValue)
    {
        if (double.IsNaN(timeValue) ||
            double.IsInfinity(timeValue))
        {
            return 0;
        }

        if (timeValue < 0)
        {
            timeValue = 0;
        }

        // HHMMSS.mmm
        var hours = (int)(timeValue / 10000.0);

        var minutes = (int)(
            (timeValue - (hours * 10000.0)) / 100.0);

        var seconds =
            timeValue -
            (hours * 10000.0) -
            (minutes * 100.0);

        // Decimal milliseconds are not always exactly representable as double
        // (e.g. 221320.020). Quantize to the format's millisecond precision,
        // rather than truncating 20 ms represented as 19.999... down to 19.
        return (long)Math.Round(
            (TimeSpan.FromHours(hours) +
             TimeSpan.FromMinutes(minutes) +
             TimeSpan.FromSeconds(seconds)).TotalMilliseconds,
            MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// 从 "Log Rate (Hz) : 100.00" 这类文本中取出最后的数字。
    /// </summary>
    private static double ParseTrailingNumber(string text)
    {
        var parts = text.Split(
            ':',
            StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            return 0.0;
        }

        return double.TryParse(
            parts[^1].Trim(),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var value)
            ? value
            : 0.0;
    }
}
