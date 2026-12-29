using Chassis_Master_Test_Suite.Core;
using ScottPlot;
using ScottPlot.DataSources;
using ScottPlot.Plottables;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>
/// Prepare a lighter drawing once per drag, before ScottPlot projects the samples.
/// The original curves, cursor lookup and recorded samples stay intact.
/// </summary>
internal sealed class CurveGesturePreview
{
    private readonly List<(Plot Plot, Scatter Original, Scatter Preview)> _replacements = new();

    public void Show(Plot plot, double width)
    {
        int budget = Math.Clamp((int)width, 640, 1600);
        var items = plot.PlottableList;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not Scatter { IsVisible: true } line ||
                line.MaxRenderIndex - line.MinRenderIndex + 1 <= budget)
                continue;

            var points = line.Data.GetScatterPoints();
            // Never bridge a missing measurement or skip a gap in sparse channels.
            if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) continue;
            var indices = PlotDownsampler.BuildDownsampleIndices(0, points.Count, j => points[j].Y, budget);
            var xs = new double[indices.Length];
            var ys = new double[indices.Length];
            for (int j = 0; j < indices.Length; j++)
                (xs[j], ys[j]) = (points[indices[j]].X, points[indices[j]].Y);

            var preview = new Scatter(new ScatterSourceDoubleArray(xs, ys))
            {
                Axes = line.Axes,
                Color = line.Color,
                LinePattern = line.LinePattern,
                LineWidth = line.LineWidth,
                LegendText = line.LegendText,
                MarkerSize = 0
            };
            // A single device-pixel stroke avoids tessellating thousands of
            // joins. Keep the heavier focus stroke in multi-file comparisons.
            preview.LineStyle.Hairline = line.LineWidth < 2;
            // Keep annotations above the series and preserve multi-file drawing order.
            items[i] = preview;
            _replacements.Add((plot, line, preview));
        }
    }

    public void Restore()
    {
        foreach (var (plot, original, preview) in _replacements)
        {
            int index = plot.PlottableList.IndexOf(preview);
            if (index >= 0) plot.PlottableList[index] = original;
        }
        _replacements.Clear();
    }
}
