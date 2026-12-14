using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

// Continuation for one source and test definition. Indices refer to its full snapshot.
internal sealed class LiveRunScan
{
    private int _count;
    private VehicleSample? _first, _last;
    public int PendingGatePair = -1;
    public int Phase;
    public int RunCount;
    public int StartIndex = -1;
    public long StartTs;
    public double StartSpeed;
    public double StartFraction;

    public int Begin(IReadOnlyList<VehicleSample> samples)
    {
        int start = 1;
        if (_count > 0 && samples.Count >= _count && ReferenceEquals(_first, samples[0])
            && ReferenceEquals(_last, samples[_count - 1]))
            start = PendingGatePair > 0 ? PendingGatePair : _count;
        else
        {
            Phase = 0;
            RunCount = 0;
            StartIndex = -1;
            StartTs = 0;
        }
        PendingGatePair = -1;
        _count = samples.Count;
        _first = samples[0];
        _last = samples[^1];
        return start;
    }
}
