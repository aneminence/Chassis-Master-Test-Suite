using System.Text.Json;
using Chassis_Master_Test_Suite.Core;
using P = Chassis_Master_Test_Suite.Core.WorkspacePanelKind;

namespace ChassisMasterTestSuite.Tests;

public sealed class DockLayoutTests
{
    [Fact]
    public void EveryDockTargetPreservesAllFourViewsAndRoundTrips()
    {
        foreach (var tree in new[] { DockLayout.Default, DockLayout.Columns })
        foreach (var moving in Enum.GetValues<P>())
        foreach (var target in Enum.GetValues<P>().Cast<P?>().Append(null))
        foreach (var side in Enum.GetValues<DockSide>())
        {
            var moved = tree.Move(moving, target, side);
            Assert.True(moved.IsValid());
            Assert.Equal(moved, JsonSerializer.Deserialize<DockLayout>(JsonSerializer.Serialize(moved)));
            if (side == DockSide.Center)
                Assert.Equal(tree, moved.Move(moving, target, side));
            if (moving == target) Assert.Same(tree, moved);
        }
    }

    [Fact]
    public void InnerAndOuterEdgesSplitOnlyTheRequestedRegion()
    {
        var left = DockLayout.Default.Move(P.Chart, P.Map, DockSide.Left);
        Assert.Equal(P.Dashboard, left.First!.Panel);
        Assert.Equal(P.TestResults, left.Second!.First!.Panel);
        var pair = left.Second.Second!;
        Assert.True(pair.Across);
        Assert.Equal(P.Chart, pair.First!.Panel);
        Assert.Equal(P.Map, pair.Second!.Panel);
        var bottom = left.Move(P.Dashboard, null, DockSide.Bottom);
        Assert.Equal(P.Dashboard, bottom.Second!.Panel);
        Assert.False(bottom.Across);
        Assert.True(bottom.IsValid());
    }

    [Fact]
    public void NestedResizeTouchesOnlyOneBranch()
    {
        var original = DockLayout.Default;
        var resized = original.Resize(6, .37);
        Assert.Equal(.37, resized.First!.Second!.Ratio);
        Assert.Equal(original.Second, resized.Second);
        Assert.Equal(original.First!.Ratio, resized.First.Ratio);
        Assert.Equal(.47, original.First.Second!.Ratio);
        Assert.True(resized.Resize(1, -10).IsValid());
    }

    [Fact]
    public void InvalidStoredTreesAreRejected()
    {
        var tree = DockLayout.Columns;
        Assert.False((tree with { First = tree.Second }).IsValid());
        Assert.False((tree with { Second = null }).IsValid());
        Assert.False((tree with { Ratio = double.NaN }).IsValid());
        Assert.False((tree with { Ratio = 1 }).IsValid());
        Assert.False((tree with { Panel = P.Map }).IsValid());
        Assert.False((tree with { Second = new((P)123) }).IsValid());
    }
}
