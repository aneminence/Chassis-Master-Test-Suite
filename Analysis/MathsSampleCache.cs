using System.Collections;
using System.Runtime.CompilerServices;
using Chassis_Master_Test_Suite.Core;

namespace Chassis_Master_Test_Suite.Analysis;

// A completed run keeps its snapshot and the formula set in effect at the time.
internal sealed class MathsSampleCache
{
    private readonly MathsChannelDefinition[] _formulas;
    private readonly ConditionalWeakTable<VehicleSample, VehicleSample> _values = new();

    public IReadOnlyList<VehicleSample> View(IReadOnlyList<VehicleSample> samples) =>
        _formulas.Length == 0 ? samples : new ViewList(samples, this);

    public bool Defines(string id) => _formulas.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));

    private readonly ConditionalWeakTable<VehicleSample, VehicleSample>.CreateValueCallback _compute;

    public MathsSampleCache(IReadOnlyList<MathsChannelDefinition> definitions)
    {
        _formulas = definitions.ToArray();
        _compute = sample => MathsEnricher.ApplyOne(sample, _formulas);
    }

    private sealed class ViewList(IReadOnlyList<VehicleSample> samples, MathsSampleCache cache)
        : IReadOnlyList<VehicleSample>
    {
        public int Count => samples.Count;
        public VehicleSample this[int index] => cache._values.GetValue(samples[index], cache._compute);
        public IEnumerator<VehicleSample> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
