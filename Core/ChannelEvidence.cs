namespace Chassis_Master_Test_Suite.Core;

/// <summary>Unlike GetChannel (for display), a measurement must be present, finite and not a placeholder.</summary>
internal static class ChannelEvidence
{
    public const string TrackBreakBefore = ChannelIds.MissingSourceValuePrefix + "previous_position";
    public const string AmbiguousRow = ChannelIds.MissingSourceValuePrefix + "column_alignment";
    public const string EstimatedCourse = ChannelIds.MissingSourceValuePrefix + "measured_heading";

    public static bool IsMissing(IReadOnlyDictionary<string, double> channels, string id) =>
        channels.ContainsKey(AmbiguousRow) ||
        channels.ContainsKey(ChannelIds.MissingSourceValueKey(id)) ||
        (id.Equals(ChannelIds.Heading, StringComparison.OrdinalIgnoreCase) && channels.ContainsKey(EstimatedCourse)) ||
        (id.Equals(ChannelIds.Velocity, StringComparison.OrdinalIgnoreCase) &&
            channels.ContainsKey(VehicleHeadingResolver.MissingSpeedKey));

    public static bool TryRead(IReadOnlyDictionary<string, double> channels, string id, out double value)
    {
        value = double.NaN;
        return !string.IsNullOrWhiteSpace(id) && !VehicleHeadingResolver.IsInternalChannel(id) &&
            channels.TryGetValue(id, out value) && double.IsFinite(value) && !IsMissing(channels, id);
    }
}
