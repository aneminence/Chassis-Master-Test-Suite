namespace Chassis_Master_Test_Suite.Core;

/// <summary>
/// Sequence holes at the source, before either local queue. Report observed
/// gaps, not a claim about transport loss. Delayed frames do not rewind
/// the high-water mark or cause the same gap to be counted again.
/// </summary>
internal static class RecordingGap
{
    internal static long Observe(ref ulong? highWater, ulong sequence, out bool late)
    {
        late = highWater is ulong high && sequence < high;
        if (late || sequence == highWater) return 0;
        var gap = highWater.HasValue ? sequence - highWater.Value - 1 : 0;
        highWater = sequence;
        return (long)Math.Min(gap, (ulong)long.MaxValue);
    }

    internal static long Add(long total, long gap) =>
        gap > long.MaxValue - total ? long.MaxValue : total + gap;
}
