using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using ScottPlot.WPF;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>
/// The scrollable plots own tick generation and the viewport. This sibling paints
/// their actual major ticks in WPF coordinates, including the gutter and DPI scale.
/// </summary>
public sealed class SharedCurveAxis : FrameworkElement
{
    private static readonly Typeface Numbers = new("Consolas");
    private static readonly Typeface Caption = new("Segoe UI, Microsoft YaHei UI");
    private WpfPlot? _source;
    private double? _cursor;
    private string _cursorLabel = "";

    internal static void SizeRow(RowDefinition row, double requested, double min, bool last, bool fill)
    {
        var height = Math.Max(min, requested);
        row.MinHeight = last && !fill ? height : min;
        row.Height = last ? new GridLength(1, GridUnitType.Star) : new GridLength(height);
    }

    public static void Configure(ScottPlot.Plot plot)
    {
        // DateTimeTicksBottom/NumericTicksBottom can replace the axis object.
        // Keep the generator and grid active even though the repeated labels are hidden.
        var bottom = plot.Axes.Bottom;
        bottom.Label.IsVisible = false;
        bottom.TickLabelStyle.IsVisible = false;
        bottom.MajorTickStyle.Length = bottom.MinorTickStyle.Length = 0;
        bottom.MinimumSize = bottom.MaximumSize = 6;
        plot.Axes.Left.MinimumSize = plot.Axes.Left.MaximumSize = 54;
        plot.Axes.Right.MinimumSize = plot.Axes.Right.MaximumSize = 16;
    }

    internal void Clear()
    {
        _source = null;
        _cursor = null;
        InvalidateVisual();
    }

    internal void Publish(WpfPlot plot, double? cursor, string cursorLabel)
    {
        _source = plot;
        _cursor = cursor;
        _cursorLabel = cursorLabel;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_source is not { } source || ActualWidth < 10 || ActualHeight < 8) return;
        var chart = source.Plot;
        if (!PlotViewport.TryGet(source, this, out var view)) return;
        var limits = view.Limits;
        var left = view.Bounds.Left;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var text = (Brush)FindResource("TextSecondary");
        var accent = (Brush)FindResource("WorkspaceGold");
        var rule = new Pen((Brush)FindResource("BorderBrushSoft"), 1);
        FormattedText Label(string value, Brush brush, Typeface font) => new(
            value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, font, 12, brush, dpi);

        var title = Label(chart.Axes.Bottom.Label.Text ?? "", text, Caption);
        title.MaxTextWidth = Math.Max(1, Math.Min(154, left - 28));
        title.Trimming = TextTrimming.CharacterEllipsis;
        title.MaxLineCount = 1;
        dc.DrawText(title, new Point(14, (ActualHeight - title.Height) / 2));

        Rect badge = Rect.Empty;
        FormattedText? badgeText = null;
        if (_cursor is { } cursor && cursor >= limits.Left && cursor <= limits.Right &&
            _cursorLabel.Length != 0)
        {
            badgeText = Label(_cursorLabel, Brushes.Black, Numbers);
            var w = Math.Min(badgeText.Width + 10, ActualWidth - 4);
            var x = Math.Clamp(view.ProjectX(cursor) - w / 2, 2, ActualWidth - w - 2);
            badge = new Rect(x, 3, w, ActualHeight - 6);
        }

        double end = 14 + title.Width + 5;
        foreach (var tick in chart.Axes.Bottom.TickGenerator.Ticks)
        {
            if (!tick.IsMajor || string.IsNullOrEmpty(tick.Label) || !double.IsFinite(tick.Position) ||
                tick.Position < limits.Left || tick.Position > limits.Right) continue;
            double x = view.ProjectX(tick.Position);
            dc.DrawLine(rule, new Point(x, 0), new Point(x, 4));
            var label = Label(tick.Label, text, Numbers);
            var start = Math.Clamp(x - label.Width / 2, 0, Math.Max(0, ActualWidth - label.Width - 3));
            if (start < end) continue;

            // Reserve even a covered label's slot so the cursor cannot reflow later ticks.
            end = start + label.Width + 9;
            if (!badge.IsEmpty && start < badge.Right + 5 && start + label.Width > badge.Left - 5)
                continue;
            dc.DrawText(label, new Point(start, (ActualHeight - label.Height) / 2));
        }

        if (badgeText is not null)
        {
            dc.DrawRoundedRectangle(accent, null, badge, 4, 4);
            dc.DrawText(badgeText, new Point(badge.X + (badge.Width - badgeText.Width) / 2,
                (ActualHeight - badgeText.Height) / 2));
        }
    }
}
