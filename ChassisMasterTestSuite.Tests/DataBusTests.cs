using Chassis_Master_Test_Suite.Core;

namespace ChassisMasterTestSuite.Tests;

public class DataBusTests
{
    [Fact]
    public void DropOldest_FillBeyondCapacity_ReaderSeesNewest()
    {
        var bus = new DataBus(capacity: 3);

        Assert.True(bus.TryPublish(Sample(1)));
        Assert.True(bus.TryPublish(Sample(2)));
        Assert.True(bus.TryPublish(Sample(3)));
        Assert.True(bus.TryPublish(Sample(4)));
        Assert.True(bus.TryPublish(Sample(5)));

        Assert.Equal(2, bus.DroppedPublishCount);

        var received = new List<long>();
        while (bus.Reader.TryRead(out var sample))
            received.Add(sample.Sequence);

        Assert.Equal(3, received.Count);
        Assert.Equal(new long[] { 3, 4, 5 }, received.ToArray());

        bus.Complete();
    }

    [Fact]
    public void TryPublish_ThenComplete_DrainsRemaining()
    {
        var bus = new DataBus(capacity: 10);
        Assert.True(bus.TryPublish(Sample(7)));
        bus.Complete();

        Assert.True(bus.Reader.TryRead(out var sample));
        Assert.Equal(7, sample.Sequence);
        Assert.False(bus.Reader.TryRead(out _));
    }

    [Fact]
    public void CapacityTwo_ThreeSuccessfulPublishes_OneEviction()
    {
        var bus = new DataBus(2);
        foreach (var n in new[] { 1, 2, 3 }) Assert.True(bus.TryPublish(Sample(n)));
        Assert.Equal(1, bus.DroppedPublishCount);
        Assert.True(bus.Reader.TryRead(out var second));
        Assert.True(bus.Reader.TryRead(out var third));
        Assert.Equal((2L, 3L), (second.Sequence, third.Sequence));
        Assert.False(bus.Reader.TryRead(out _));
    }

    [Fact]
    public void CapacityTwo_A1B1B2_EvictionIsLocalEvenWhenAdmissionSucceeded()
    {
        var bus = new DataBus(2);
        Assert.True(bus.TryPublish(new() { VehicleId = "A", Sequence = 1 }));
        Assert.True(bus.TryPublish(new() { VehicleId = "B", Sequence = 1 }));
        Assert.True(bus.TryPublish(new() { VehicleId = "B", Sequence = 2 }));
        Assert.True(bus.Reader.TryRead(out var first));
        Assert.True(bus.Reader.TryRead(out var last));
        Assert.Equal(("B", 1L), (first.VehicleId, first.Sequence));
        Assert.Equal(("B", 2L), (last.VehicleId, last.Sequence));
        Assert.Equal(1, bus.DroppedPublishCount);
        Assert.Equal("A", Assert.Single(bus.EvictedByDevice).Key);
    }

    private static VehicleSample Sample(long sequence) =>
        new() { Sequence = sequence, Timestamp = sequence };
}
