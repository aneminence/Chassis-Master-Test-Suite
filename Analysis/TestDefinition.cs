namespace Chassis_Master_Test_Suite.Analysis;

using Chassis_Master_Test_Suite.Core;

/// <summary>
/// 一次试验定义（P0：速度起止阈值）。
/// </summary>
public sealed class TestDefinition
{
    private readonly double? _hysteresis;

    public TestType Type { get; init; }

    public ThresholdCondition Start { get; init; } = null!;

    public ThresholdCondition End { get; init; } = null!;

    /// <summary>Unit captured at configuration for a custom threshold channel.</summary>
    public string? CustomTriggerUnit { get; init; }

    /// <summary>
    /// 可选：最长允许时长（秒）。超过则 Pass=false；未设置则完成即 Pass。
    /// </summary>
    public double? MaxDurationSeconds { get; init; }

    /// <summary>
    /// 穿越迟滞（通道单位，速度为 km/h）。用于跑完后重新布防，避免抖动重复切段。
    /// 速度默认使用 0.5 km/h，其他通道默认在起点阈值重新布防。
    /// </summary>
    public double Hysteresis
    {
        get => _hysteresis ?? (string.Equals(Start?.ChannelId ?? ChannelIds.Velocity,
            ChannelIds.Velocity, StringComparison.OrdinalIgnoreCase) ? 0.5 : 0);
        init => _hysteresis = value;
    }

    public static TestDefinition Accel(double startKph = 0, double endKph = 100) =>
        new()
        {
            Type = TestType.Accel,
            Start = new ThresholdCondition
            {
                ChannelId = ChannelIds.Velocity,
                Threshold = startKph,
                Direction = CrossingDirection.Rising
            },
            End = new ThresholdCondition
            {
                ChannelId = ChannelIds.Velocity,
                Threshold = endKph,
                Direction = CrossingDirection.Rising
            }
        };

    public static TestDefinition Decel(double startKph = 100, double endKph = 0) =>
        new()
        {
            Type = TestType.Decel,
            Start = new ThresholdCondition
            {
                ChannelId = ChannelIds.Velocity,
                Threshold = startKph,
                Direction = CrossingDirection.Falling
            },
            End = new ThresholdCondition
            {
                ChannelId = ChannelIds.Velocity,
                Threshold = endKph,
                Direction = CrossingDirection.Falling
            }
        };

    public static TestDefinition CustomSpeed(
        double startKph,
        double endKph,
        string channelId = ChannelIds.Velocity,
        string? channelUnit = null)
    {
        var rising = endKph >= startKph;
        return new TestDefinition
        {
            Type = TestType.Custom,
            CustomTriggerUnit = channelUnit ?? ChannelRegistry.Instance.GetUnit(channelId),
            Start = new ThresholdCondition
            {
                ChannelId = channelId,
                Threshold = startKph,
                Direction = rising ? CrossingDirection.Rising : CrossingDirection.Falling
            },
            End = new ThresholdCondition
            {
                ChannelId = channelId,
                Threshold = endKph,
                Direction = rising ? CrossingDirection.Rising : CrossingDirection.Falling
            }
        };
    }

    // Capture the filters once so scoring and later CSV export use the same values.
    public double? GateEntryMinKph { get; init; }
    public double? GateEntryMaxKph { get; init; }

    /// <summary>Gate-to-gate: Start/End threshold objects are placeholders, not entry filters.</summary>
    public static TestDefinition Gate(double? minSpeedKph = null, double? maxSpeedKph = null) =>
        new()
        {
            Type = TestType.Gate,
            GateEntryMinKph = minSpeedKph,
            GateEntryMaxKph = maxSpeedKph,
            Start = new ThresholdCondition
            {
                ChannelId = ChannelIds.Velocity,
                Threshold = 0,
                Direction = CrossingDirection.Rising
            },
            End = new ThresholdCondition
            {
                ChannelId = ChannelIds.Velocity,
                Threshold = 0,
                Direction = CrossingDirection.Rising
            }
        };

    public static TestDefinition LapTime() =>
        new()
        {
            Type = TestType.LapTime,
            Start = new ThresholdCondition
            {
                ChannelId = ChannelIds.Velocity,
                Threshold = 0,
                Direction = CrossingDirection.Rising
            },
            End = new ThresholdCondition
            {
                ChannelId = ChannelIds.Velocity,
                Threshold = 0,
                Direction = CrossingDirection.Rising
            }
        };
}
