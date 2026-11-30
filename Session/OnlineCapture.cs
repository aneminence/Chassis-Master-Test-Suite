using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Session;

/// <summary>Owned by the live sample consumer until detached at a run boundary.</summary>
public sealed class OnlineCapture
{
    private readonly Dictionary<string, Track> _tracks = new(StringComparer.Ordinal);
    public bool HasSamples => _tracks.Count > 0;

    public void Append(string vehicleKey, VehicleSample sample)
    {
        if (!_tracks.TryGetValue(vehicleKey, out var track))
            _tracks.Add(vehicleKey, track = new Track());
        track.Samples.Add(sample);
        track.Columns.UnionWith(sample.Channels.Keys);
    }

    public void AddTo(OfflineFileSet files, string name, SessionMetadata metadata)
    {
        foreach (var (key, track) in _tracks)
        {
            var label = _tracks.Count == 1 ? name : $"{name} · {key}";
            var entry = files.Add(string.Empty, track.Samples.AsReadOnly(), track.Columns.ToArray(), label);
            entry.CaptureMetadata = metadata;
        }
    }

    private sealed class Track
    {
        public List<VehicleSample> Samples { get; } = new();
        public HashSet<string> Columns { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            ChannelIds.Velocity, ChannelIds.Longacc, ChannelIds.Latacc, ChannelIds.ZAccel,
            ChannelIds.YawRate, ChannelIds.Heading, ChannelIds.Latitude, ChannelIds.Longitude, ChannelIds.Height
        };
    }
}
