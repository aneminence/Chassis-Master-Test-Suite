using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ScottPlot.WPF;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>Map ScottPlot's last painted data area to a sibling WPF visual in DIPs.</summary>
internal readonly record struct PlotViewport(Rect Bounds, ScottPlot.AxisLimits Limits)
{
    public double ProjectX(double x) =>
        Bounds.Left + (x - Limits.Left) / (Limits.Right - Limits.Left) * Bounds.Width;

    public double ProjectY(double y) =>
        Bounds.Top + (Limits.Top - y) / (Limits.Top - Limits.Bottom) * Bounds.Height;

    public double UnprojectX(double x) =>
        Limits.Left + Math.Clamp((x - Bounds.Left) / Bounds.Width, 0, 1) * (Limits.Right - Limits.Left);

    public static bool TryGet(WpfPlot source, FrameworkElement target, out PlotViewport viewport)
    {
        viewport = default;
        var render = source.Plot.LastRender;
        var data = render.DataRect;
        var frame = render.FigureRect;
        var limits = render.AxisLimits;
        double span = limits.Right - limits.Left;
        double height = limits.Top - limits.Bottom;
        if (frame.Width <= 0 || frame.Height <= 0 || data.Width <= 0 || data.Height <= 0 ||
            !double.IsFinite(span) || span <= 0 || !double.IsFinite(height) || height <= 0) return false;
        var surface = source.Template?.FindName("PART_SKElement", source) as FrameworkElement ?? source;
        if (surface.ActualWidth <= 0 || surface.ActualHeight <= 0 ||
            surface.FindCommonVisualAncestor(target) == null) return false;
        var origin = surface.TranslatePoint(new Point(), target);
        double sx = surface.ActualWidth / frame.Width, sy = surface.ActualHeight / frame.Height;
        viewport = new PlotViewport(new Rect(origin.X + (data.Left - frame.Left) * sx,
            origin.Y + (data.Top - frame.Top) * sy, data.Width * sx, data.Height * sy), limits);
        return true;
    }
}

/// <summary>Move the scrubber without rerasterizing the traces, gates or selected runs.</summary>
internal sealed class CurveCursorLayer : FrameworkElement
{
    private readonly WpfPlot _plot;
    private double? _x, _y;
    private Brush? _ink;
    private string? _readout;
    private static readonly Typeface ReadoutFont = new("Segoe UI, Microsoft YaHei UI");

    public CurveCursorLayer(WpfPlot plot)
    {
        _plot = plot;
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public void Update(double? x, double? y, Brush? ink, string? readout)
    {
        _x = x;
        _y = y;
        _ink = ink;
        _readout = readout;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_x is not double x || !double.IsFinite(x) || !PlotViewport.TryGet(_plot, this, out var view))
            return;

        var area = view.Bounds;
        var accent = (Brush)FindResource("AccentBrush");
        var card = (Brush)FindResource("CardBackground");
        dc.PushClip(new RectangleGeometry(area));
        if (x >= view.Limits.Left && x <= view.Limits.Right)
        {
            var px = view.ProjectX(x);
            dc.DrawLine(new Pen(accent, 1.5), new Point(px, area.Top), new Point(px, area.Bottom));
            if (_y is double y && y >= view.Limits.Bottom && y <= view.Limits.Top)
                dc.DrawEllipse(_ink ?? accent, new Pen(card, 1.5), new Point(px, view.ProjectY(y)), 5, 5);
        }

        if (!string.IsNullOrEmpty(_readout))
        {
            var text = new FormattedText(_readout, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                ReadoutFont, 14, accent, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            var box = new Rect(area.Left + 10, area.Top + 10, text.Width + 16, text.Height + 8);
            dc.DrawRoundedRectangle(card, new Pen((Brush)FindResource("BorderBrushSoft"), 1), box, 4, 4);
            dc.DrawText(text, new Point(box.Left + 8, box.Top + 4));
        }
        dc.Pop();
    }
}
