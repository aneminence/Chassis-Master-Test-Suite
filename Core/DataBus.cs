using System.Threading.Channels;

namespace Chassis_Master_Test_Suite.Core;

/// <summary>
/// The bounded queue is for live display. Recording has its own non-blocking
/// admission before display eviction; Complete serializes with both routes.
/// </summary>
public sealed class DataBus
{
    private readonly object _gate = new();
    private readonly Channel<VehicleSample> _channel;
    private readonly Action<VehicleSample>? _record;
    private readonly Dictionary<string, long> _evicted = new(StringComparer.Ordinal);
    private long _evictions;
    private long _rejections;
    private bool _completed;

    public DataBus(int capacity = 2000) : this(capacity, null) { }

    internal DataBus(int capacity, Action<VehicleSample>? record)
    {
        _record = record;
        _channel = Channel.CreateBounded<VehicleSample>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = false,
                SingleReader = false
            }, dropped =>
            {
                // Channel calls this synchronously for the evicted item,
                // not for the publish that caused the eviction.
                var id = LiveVehicleRoster.ResolveKey(dropped);
                _evicted[id] = _evicted.GetValueOrDefault(id) + 1;
                _evictions++;
            });
    }

    public long DroppedPublishCount { get { lock (_gate) return _evictions + _rejections; } }
    public long RejectedPublishCount { get { lock (_gate) return _rejections; } }
    public IReadOnlyDictionary<string, long> EvictedByDevice
    {
        get { lock (_gate) return new Dictionary<string, long>(_evicted, StringComparer.Ordinal); }
    }

    public bool TryPublish(VehicleSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        lock (_gate)
        {
            if (_completed)
            {
                _rejections++;
                return false;
            }

            _record?.Invoke(sample);
            // DropOldest always admits while open. Complete uses the same lock.
            return _channel.Writer.TryWrite(sample);
        }
    }

    public ChannelReader<VehicleSample> Reader => _channel.Reader;

    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            _channel.Writer.TryComplete();
        }
    }
}
