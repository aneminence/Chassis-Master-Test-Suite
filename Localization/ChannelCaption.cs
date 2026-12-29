using System.Globalization;
using System.Windows.Data;
using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Localization;

public sealed class ChannelCaption : IMultiValueConverter
{
    // Only the display text is localized. IDs, custom names, files and exports stay intact.
    public static string Text(string id, string original) => Loc.Language != Loc.ZhCn ? original : id switch
    {
        ChannelIds.AxisTime => "时间",
        ChannelIds.ElapsedTest => "经过时间",
        ChannelIds.DistanceTraveled => "行驶距离",
        ChannelIds.Velocity => "车速",
        ChannelIds.Longacc => "纵向加速度",
        ChannelIds.Latacc => "侧向加速度",
        ChannelIds.YawRate => "横摆角速度",
        ChannelIds.Heading => "航向角",
        ChannelIds.Height => "海拔",
        ChannelIds.Latitude => "纬度",
        ChannelIds.Longitude => "经度",
        ChannelIds.ZAccel => "垂向加速度",
        ChannelIds.SlopePct => "坡度",
        _ => original
    };

    public object Convert(object[] values, Type type, object parameter, CultureInfo culture)
    {
        if (values[0] is not ChannelInfo channel) return "";
        if (parameter is not "Unit") return Text(channel.Id, channel.DisplayName);
        return channel.Unit switch
        {
            "Beijing" when Loc.Language == Loc.ZhCn => "北京时间",
            "deg" => "°",
            "deg/s" => "°/s",
            _ => channel.Unit ?? ""
        };
    }

    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
