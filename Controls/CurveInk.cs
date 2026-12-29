using Chassis_Master_Test_Suite.Core;
using ScottPlot;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>Source identity wins over channel identity; never allocate a color per file × channel.</summary>
public static class CurveInk
{
    public static string ColorHex(string channelId, bool light, string? sourceColor = null)
    {
        if (!string.IsNullOrEmpty(sourceColor)) return sourceColor;
        return channelId switch
        {
            ChannelIds.Velocity => light ? "#926100" : "#EBC36A",
            ChannelIds.Longacc => light ? "#0066A1" : "#70C3FF",
            ChannelIds.Latacc => light ? "#007A69" : "#62D1BD",
            ChannelIds.YawRate => light ? "#754998" : "#C6A7E8",
            _ => light ? "#39536D" : "#CCDAEC"
        };
    }

    // First channel of each row is solid, irrespective of the currently selected file.
    public static LinePattern Pattern(int channelIndex) => (channelIndex % 4) switch
    {
        1 => LinePattern.Dashed,
        2 => LinePattern.Dotted,
        3 => LinePattern.DenselyDashed,
        _ => LinePattern.Solid
    };
}
