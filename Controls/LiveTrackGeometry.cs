using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>Bounded display vertices for one live source. Indices always refer to the raw snapshot.</summary>
internal sealed class LiveTrackGeometry(int maxPoints)
{
    private readonly List<double[]> _anchors = new();
    private double[]? _tip;
    private VehicleSample? _first, _last;
    private int _consumed, _validCount, _stride = 1;
    public bool HasAltitude { get; private set; }

    // Return the number of previously transmitted vertices the renderer can keep.
    public int Update(IReadOnlyList<VehicleSample> samples)
    {
        if (_consumed > 0 && (samples.Count < _consumed || !ReferenceEquals(samples[0], _first)
            || !ReferenceEquals(samples[_consumed - 1], _last)))
        {
            _anchors.Clear();
            _consumed = _validCount = 0;
            _stride = 1;
            _tip = null;
            HasAltitude = false;
        }

        int keep = _anchors.Count;
        bool hadAltitude = HasAltitude;
        int lastValid = -1;
        for (int i = _consumed; i < samples.Count; i++)
        {
            var sample = samples[i];
            if (!TrackProjection.IsValidGps(sample)) continue;
            double altitude = double.IsFinite(sample.Altitude) ? sample.Altitude : 0;
            HasAltitude |= Math.Abs(altitude) > 0.01;
            lastValid = i;
            if (_validCount++ % _stride != 0) continue;
            _anchors.Add([sample.Longitude, sample.Latitude, altitude, i]);
            // Reserve one slot for the moving endpoint. Doubling the stride keeps
            // old vertices stable between decimations, including at self-crossings.
            if (_anchors.Count < maxPoints) continue;
            int retained = 0;
            for (int j = 0; j < _anchors.Count; j += 2)
                _anchors[retained++] = _anchors[j];
            _anchors.RemoveRange(retained, _anchors.Count - retained);
            _stride *= 2;
            keep = 0;
        }
        if (lastValid >= 0)
        {
            var sample = samples[lastValid];
            _tip = _anchors[^1][3] == lastValid ? _anchors[^1] : [sample.Longitude, sample.Latitude,
                double.IsFinite(sample.Altitude) ? sample.Altitude : 0, lastValid];
        }
        _consumed = samples.Count;
        _first = samples.Count > 0 ? samples[0] : null;
        _last = samples.Count > 0 ? samples[^1] : null;
        return hadAltitude == HasAltitude ? keep : 0;
    }

    public List<double[]> PointsFrom(int keep)
    {
        var tail = _anchors.GetRange(keep, _anchors.Count - keep);
        if (_tip is not null && !ReferenceEquals(_tip, _anchors[^1])) tail.Add(_tip);
        return tail;
    }
}
