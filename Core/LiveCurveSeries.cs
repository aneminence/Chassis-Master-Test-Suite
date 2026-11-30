namespace Chassis_Master_Test_Suite.Core;

/// <summary>Min/max envelope for an expanding live time plot. Completed buckets stay in the scatter source.</summary>
internal sealed class LiveCurveSeries(string channelId)
{
    public string ChannelId { get; } = channelId;
    public List<double> X { get; } = new();
    public List<double> Y { get; } = new();
    public List<VehicleSample> Samples { get; } = new();
    private int _count, _bucketSize, _completeSamples, _completePoints;
    private VehicleSample? _first, _last;

    public void Update(IReadOnlyList<VehicleSample> history, int buckets, Func<VehicleSample, double> value,
        int startIndex, int count)
    {
        if (count == 0) return;
        int size = 1;
        while ((long)size * buckets < count) size *= 2;
        if (_bucketSize != size || _count > count || !ReferenceEquals(_first, history[startIndex])
            || _count == 0 || !ReferenceEquals(_last, history[startIndex + _count - 1]))
        {
            _completeSamples = _completePoints = 0;
            _bucketSize = size;
        }
        else if (_count == count) return;

        X.RemoveRange(_completePoints, X.Count - _completePoints);
        Y.RemoveRange(_completePoints, Y.Count - _completePoints);
        Samples.RemoveRange(_completePoints, Samples.Count - _completePoints);
        void Add(int index)
        {
            var sample = history[startIndex + index];
            if (Samples.Count > 0 && ReferenceEquals(Samples[^1], sample)) return;
            Samples.Add(sample);
            X.Add(DateTimeOffset.FromUnixTimeMilliseconds(sample.Timestamp).UtcDateTime.ToOADate());
            Y.Add(value(sample));
        }

        for (int start = _completeSamples; start < count; start += size)
        {
            int end = Math.Min(start + size, count);
            int low = start, high = start;
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            for (int i = start; i < end; i++)
            {
                var y = value(history[startIndex + i]);
                if (y < min) { min = y; low = i; }
                if (y > max) { max = y; high = i; }
            }
            if (start == 0) Add(0);
            Add(Math.Min(low, high));
            Add(Math.Max(low, high));
            if (end - start == size)
            {
                _completeSamples = end;
                _completePoints = Samples.Count;
            }
        }
        Add(count - 1);
        _count = count;
        _first = history[startIndex];
        _last = history[startIndex + count - 1];
    }
}
