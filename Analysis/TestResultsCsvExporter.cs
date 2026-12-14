using System.IO;
using System.Globalization;
using System.Text;
using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

/// <summary>
/// Export test runs to CSV (UTF-8 BOM for Excel).
/// </summary>
public static class TestResultsCsvExporter
{
    public static string BuildCsv(IReadOnlyList<TestRunResult> runs, TestDefinition? definition = null)
    {
        var triggerColumns = definition?.Type == TestType.Custom &&
            (!IsVelocity(definition.Start.ChannelId) || !IsVelocity(definition.End.ChannelId));
        var passHeaders = CollectPassHeaders(runs);
        var sectorHeaders = runs.Select(r => r.SectorTimes.Count).DefaultIfEmpty(0).Max();
        var sb = new StringBuilder();
        sb.Append(
            "Run,Source,StartTimestampMs,EndTimestampMs,Duration_s,StartSpeed_kph,EndSpeed_kph,DeltaV_kph,Distance_m,DistanceMethod,Pass,FailReason");
        foreach (var h in passHeaders)
        {
            sb.Append(',').Append(CsvEscape(h));
            sb.Append(',').Append(CsvEscape(h + "_InRange"));
        }
        for (var i = 0; i < sectorHeaders; i++)
            sb.Append(',').Append(CsvEscape($"Sector{i + 1}_s"));
        if (triggerColumns)
            sb.Append(",StartTriggerChannel,StartTriggerUnit,StartThreshold,EndTriggerChannel,EndTriggerUnit,EndThreshold");
        sb.AppendLine();

        foreach (var r in runs)
        {
            sb.Append(r.RunNumber).Append(',');
            sb.Append(CsvEscape(r.SourceFile)).Append(',');
            sb.Append(r.StartTimestampMs).Append(',');
            if (!r.InterruptedAtTimestampMs.HasValue)
                sb.Append(r.EndTimestampMs);
            sb.Append(',');
            sb.Append(F(r.DurationSeconds)).Append(',');
            sb.Append(F(r.StartSpeedKph)).Append(',');
            sb.Append(F(r.EndSpeedKph)).Append(',');
            sb.Append(F(r.DeltaSpeedKph)).Append(',');
            sb.Append(F(r.DistanceMeters)).Append(',');
            sb.Append(CsvEscape(r.DistanceMethod)).Append(',');
            sb.Append(r.Pass ? "Pass" : "Fail").Append(',');
            sb.Append(CsvEscape(r.FailReason));

            var byHeader = r.PassMeasurements
                .GroupBy(m => m.Header, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var h in passHeaders)
            {
                sb.Append(',');
                if (byHeader.TryGetValue(h, out var m))
                {
                    sb.Append(m.Value is double v ? F(v) : "");
                    sb.Append(',').Append(m.InRange ? "1" : "0");
                }
                else
                {
                    sb.Append(',').Append('0');
                }
            }

            for (var i = 0; i < sectorHeaders; i++)
            {
                sb.Append(',');
                if (i < r.SectorTimes.Count)
                    sb.Append(F(r.SectorTimes[i].DurationSeconds));
            }

            if (triggerColumns && definition is not null)
            {
                var sharedChannel = string.Equals(definition.Start.ChannelId, definition.End.ChannelId, StringComparison.OrdinalIgnoreCase);
                AppendThreshold(sb, definition.Start, definition.CustomTriggerUnit);
                AppendThreshold(sb, definition.End, sharedChannel ? definition.CustomTriggerUnit : null);
            }
            sb.AppendLine();
        }

        if (definition is not null)
        {
            sb.AppendLine();
            sb.Append("# TestType=").Append(definition.Type)
                .Append(" Start=").Append(definition.Start.ChannelId)
                .Append('@').Append(F(definition.Start.Threshold))
                .Append(' ').Append(definition.Start.Direction)
                .Append(" End=").Append(definition.End.ChannelId)
                .Append('@').Append(F(definition.End.Threshold))
                .Append(' ').Append(definition.End.Direction);
            if (triggerColumns && definition.CustomTriggerUnit is { Length: > 0 } unit)
                sb.Append(" TriggerUnit=").Append(CsvEscape(unit));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static void WriteFile(string path, IReadOnlyList<TestRunResult> runs, TestDefinition? definition = null)
    {
        var csv = BuildCsv(runs, definition);
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>Stable union of Pass measurement headers across all runs (first-seen order).</summary>
    public static IReadOnlyList<string> CollectPassHeaders(IReadOnlyList<TestRunResult> runs)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in runs)
        {
            foreach (var m in r.PassMeasurements)
            {
                if (seen.Add(m.Header))
                    list.Add(m.Header);
            }
        }
        return list;
    }

    private static bool IsVelocity(string id) => string.Equals(id, ChannelIds.Velocity, StringComparison.OrdinalIgnoreCase);

    private static void AppendThreshold(StringBuilder sb, ThresholdCondition condition, string? capturedUnit)
    {
        var unit = capturedUnit ?? ChannelRegistry.Instance.GetUnit(condition.ChannelId);
        sb.Append(',').Append(CsvEscape(condition.ChannelId))
            .Append(',').Append(CsvEscape(unit))
            .Append(',').Append(condition.Threshold.ToString("R", CultureInfo.InvariantCulture));
    }

    private static string F(double v) =>
        double.IsFinite(v) ? v.ToString("0.00", CultureInfo.InvariantCulture) : "";

    private static string CsvEscape(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";

        return value;
    }
}
