using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Chassis_Master_Test_Suite.Themes;

namespace Chassis_Master_Test_Suite.Controls;

/// <summary>
/// A popup has its own HWND. Sample only the owner's WPF visual once on open.
/// Never copy desktop pixels or keep a live VisualBrush over a replaying plot.
/// </summary>
public sealed class AcrylicBorder : Border
{
    private static readonly Brush Grain = CreateGrain();
    private Brush? _surface;
    public FrameworkElement? Anchor { get; init; }

    public AcrylicBorder()
    {
        Loaded += (_, _) =>
        {
            // Keep the first time and distance choices in view when the selected
            // item already fits on the first page of the channel list.
            if (TemplatedParent is ComboBox combo && Child is ScrollViewer scroll)
                Dispatcher.InvokeAsync(() =>
                {
                    if (IsLoaded && scroll.CanContentScroll && combo.SelectedIndex < scroll.ViewportHeight)
                        scroll.ScrollToTop();
                }, DispatcherPriority.ContextIdle);
            Dispatcher.InvokeAsync(Capture, DispatcherPriority.Loaded);
        };
        Unloaded += (_, _) => _surface = null;
    }

    private void Capture()
    {
        if (!IsLoaded || !IsVisible || ActualWidth < 3 || ActualHeight < 3 ||
            ThemeManager.CurrentMode == AppThemeMode.Custom || !ThemeManager.AllowsTransparency)
            return;

        var anchor = Anchor ?? (TemplatedParent is ContextMenu menu
            ? menu.PlacementTarget : TemplatedParent as UIElement);
        if (anchor == null || PresentationSource.FromVisual(anchor)?.RootVisual is not FrameworkElement root ||
            PresentationSource.FromVisual(this) == PresentationSource.FromVisual(root))
            return;

        if (root is Window { Content: FrameworkElement content }) root = content;
        try
        {
            var origin = root.PointFromScreen(PointToScreen(new Point()));
            var bounds = new Rect(origin, RenderSize);
            if (!bounds.IntersectsWith(new Rect(root.RenderSize))) return;
            _surface = MakeSurface(root, bounds, ThemeManager.CurrentMode == AppThemeMode.Light);
            InvalidateVisual();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException
                                   or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            // A disappearing presentation source still has the opaque theme brush.
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    internal static ImageBrush MakeSurface(FrameworkElement owner, Rect bounds, bool light)
    {
        const int pad = 8;
        int w = Math.Clamp((int)Math.Ceiling(bounds.Width / 3), 1, 512);
        int h = Math.Clamp((int)Math.Ceiling(bounds.Height / 3), 1, 512);
        bounds.Inflate(pad * bounds.Width / w, pad * bounds.Height / h);
        var region = new Rect(0, 0, w + 2 * pad, h + 2 * pad);
        var visual = new DrawingVisual { Effect = new BlurEffect { Radius = 5, KernelType = KernelType.Gaussian } };
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(light ? Brushes.White : Brushes.Black, null, region);
            dc.DrawRectangle(new VisualBrush(owner)
            {
                AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = bounds, Stretch = Stretch.Fill
            }, null, region);
        }
        var image = new RenderTargetBitmap((int)region.Width, (int)region.Height, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        var surface = new ImageBrush(image)
        {
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(pad, pad, w, h), Stretch = Stretch.Fill
        };
        surface.Freeze();
        return surface;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_surface == null || ActualWidth < 3 || ActualHeight < 3) return;
        var rect = new Rect(1, 1, ActualWidth - 2, ActualHeight - 2);
        var radius = Math.Max(0, CornerRadius.TopLeft - 1);
        dc.DrawRoundedRectangle(_surface, null, rect, radius, radius);
        dc.DrawRoundedRectangle((Brush)FindResource("AcrylicTint"), null, rect, radius, radius);
        dc.DrawRoundedRectangle(Grain, null, rect, radius, radius);
    }

    private static Brush CreateGrain()
    {
        const int size = 64;
        var random = new Random(151);
        var pixels = new byte[size * size * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var c = (byte)random.Next(0, 7);
            pixels[i] = pixels[i + 1] = pixels[i + 2] = c;
            pixels[i + 3] = 7;
        }
        var noise = BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, pixels, 4 * size);
        var tile = new ImageBrush(noise)
        {
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, size, size)
        };
        tile.Freeze();
        return tile;
    }
}
