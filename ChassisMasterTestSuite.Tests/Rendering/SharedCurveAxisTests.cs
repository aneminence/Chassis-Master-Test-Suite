using System.Xml.Linq;
using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Core;
using ScottPlot;
using Xunit;

namespace ChassisMasterTestSuite.RenderingTests;

public sealed class SharedCurveAxisTests
{
    [Fact]
    public void OnlyThePlotStackScrolls()
    {
        using var stream = typeof(SharedCurveAxisTests).Assembly.GetManifestResourceStream("MainWindow.Source.xaml")!;
        var source = XDocument.Load(stream);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => Assert.Single(source.Descendants(), node => (string?)node.Attribute(x + "Name") == name);
        var axis = Assert.Single(source.Descendants(), node => node.Name.LocalName == "SharedCurveAxis");
        var viewer = Named("PlotScrollViewer");
        Assert.Same(viewer.Parent, axis.Parent);
        Assert.Contains(viewer, Named("PlotContainer").Ancestors());
        Assert.DoesNotContain(axis.Ancestors(), node => node.Name.LocalName == "ScrollViewer");
        Assert.Equal("1", (string?)axis.Attribute("Grid.Row"));
    }

    [Theory]
    [InlineData(420, false)]
    [InlineData(1340, false)]
    [InlineData(1670, true)]
    public void MatchedGridWithIndependentYAndDifferentHeights(int width, bool time)
    {
        using var top = new Plot();
        using var bottom = new Plot();
        foreach (var plot in new[] { top, bottom })
        {
            if (time) plot.Axes.DateTimeTicksBottom();
            else plot.Axes.Bottom.TickGenerator = new ElapsedTimeTickGenerator();
            SharedCurveAxis.Configure(plot);
            double offset = time ? 46000 : 0;
            plot.Axes.SetLimits(offset, offset + (time ? 60.0 / 86400 : 60),
                plot == top ? -0.01 : -100000, plot == top ? 0.01 : 100000);
            plot.RenderInMemory(width, plot == top ? 146 : 290);
            Assert.False(plot.Axes.Bottom.TickLabelStyle.IsVisible);
            Assert.False(plot.Axes.Bottom.Label.IsVisible);
            Assert.Contains(plot.Axes.Bottom.TickGenerator.Ticks, tick => tick.IsMajor);
        }
        Assert.Equal(top.LastRender.DataRect.Left, bottom.LastRender.DataRect.Left);
        Assert.Equal(top.LastRender.DataRect.Right, bottom.LastRender.DataRect.Right);
        Assert.Equal(top.Axes.Bottom.TickGenerator.Ticks.Select(t => t.Position),
                     bottom.Axes.Bottom.TickGenerator.Ticks.Select(t => t.Position));
        Assert.NotEqual(top.Axes.GetLimits().Top, bottom.Axes.GetLimits().Top);
    }

    [Fact]
    public void SameSourceSameColorEvenWhenChannelsDiffer()
    {
        foreach (bool light in new[] {false, true})
        {
            Assert.NotEqual(CurveInk.ColorHex(ChannelIds.Velocity, light), CurveInk.ColorHex(ChannelIds.Longacc, light));
            foreach (var channel in new[] { ChannelIds.Velocity, ChannelIds.Longacc, "custom" })
                Assert.Equal("#6B4DAA", CurveInk.ColorHex(channel, light, "#6B4DAA"));
        }
        Assert.NotEqual(CurveInk.Pattern(0), CurveInk.Pattern(1));
        Assert.NotEqual(CurveInk.Pattern(1), CurveInk.Pattern(2));
    }
}
