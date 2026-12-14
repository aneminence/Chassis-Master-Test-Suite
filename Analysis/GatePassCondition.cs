using System.Globalization;
using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

/// <summary>
/// Pass when channel value at the moment the path crosses AtGate is within [Min, Max].
/// </summary>
public sealed class GatePassCondition
{
    public string ChannelId { get; set; } = Core.ChannelIds.Velocity;

    public double Min { get; set; }

    public double Max { get; set; }

    public Guid AtGateId { get; set; }

    // Keep invalid editor rows: dropping one would silently weaken the test.
    public static GatePassCondition FromSettings(PassConditionSettingsDto? row) => new()
    {
        ChannelId = row?.ChannelId?.Trim() ?? "",
        AtGateId = row?.AtGateId ?? Guid.Empty,
        Min = ParseBound(row?.MinText),
        Max = ParseBound(row?.MaxText)
    };

    // Entry filters are optional (including a single bound); At rules require both.
    public static bool TryEntrySpeeds(string? minText, string? maxText,
        out double? min, out double? max, out string error)
    {
        min = string.IsNullOrWhiteSpace(minText) ? null : ParseBound(minText);
        max = string.IsNullOrWhiteSpace(maxText) ? null : ParseBound(maxText);
        error = min.HasValue && !double.IsFinite(min.Value) ? "Min kph must be a finite number" :
            max.HasValue && !double.IsFinite(max.Value) ? "Max kph must be a finite number" :
            min > max ? "Min kph exceeds Max kph" : "";
        return error.Length == 0;
    }

    private static double ParseBound(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out x)
            ? x : double.NaN;

    public string? ValidationError =>
        string.IsNullOrWhiteSpace(ChannelId) || VehicleHeadingResolver.IsInternalChannel(ChannelId) ? "choose a channel" :
        !double.IsFinite(Min) ? "Min must be a finite number" :
        !double.IsFinite(Max) ? "Max must be a finite number" :
        Min > Max ? "Min exceeds Max" :
        AtGateId == Guid.Empty ? "choose an At-gate" : null;
}
