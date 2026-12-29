using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Themes;
using ScottPlot.Interactivity.UserActionResponses;
using Xunit;

namespace ChassisMasterTestSuite.RenderingTests;

public class WorkspaceSurfaceTests
{
    [Theory]
    [InlineData("Dark")]
    [InlineData("Glass")]
    [InlineData("Light")]
    [InlineData("IconGold")]
    public void PrimaryActionStaysSolidWhileGlassIsConfinedToNeutralSurfaces(string theme) => OnSta(() =>
    {
        var assembly = typeof(AcrylicBorder).Assembly.GetName().Name;
        var uri = new Uri($"/{assembly};component/Themes/Theme.{theme}.xaml", UriKind.Relative);
        var palette = (ResourceDictionary)Application.LoadComponent(uri);
        Color Solid(string key) => Assert.IsType<SolidColorBrush>(palette[key]).Color;

        var gold = Solid("WorkspaceGold");
        if (theme is "Dark" or "Glass")
        {
            Assert.Equal(Color.FromRgb(0xEB, 0xC3, 0x6A), gold);
            void Neutral(Color color, string key) =>
                Assert.True(color.R == color.G && color.G == color.B, $"{theme}.{key} should be neutral: {color}");

            foreach (string key in new[] { "WorkspacePanel", "WorkspaceTile", "WorkspaceInset",
                                           "ComboItemSelectedBackground", "MenuItemSelectedBackground", "LayoutActiveBackground" })
                Neutral(Solid(key), key);

            foreach (string key in new[] { "AppBackdropBrush", "WorkspaceChrome", "WorkspaceHeader", "AcrylicTint" })
            {
                var layer = Assert.IsType<LinearGradientBrush>(palette[key]);
                Assert.True(layer.GradientStops.Select(stop => stop.Color).Distinct().Count() >= 2);
                Assert.True(layer.Opacity < 1 || layer.GradientStops.Any(stop => stop.Color.A < 255));
                foreach (var stop in layer.GradientStops) Neutral(stop.Color, key);
            }
            var chrome = (LinearGradientBrush)palette["WorkspaceChrome"];
            Assert.All(chrome.GradientStops, stop => Assert.InRange((int)stop.Color.A, 1, 200));
            Assert.True(Solid("WorkspacePanel").A < Solid("WorkspaceTile").A);
            Assert.InRange((int)Solid("WorkspaceInset").A, 195, 220);
            var header = (LinearGradientBrush)palette["WorkspaceHeader"];
            Assert.All(header.GradientStops.Where(stop => stop.Offset > .022),
                stop => Assert.True(stop.Color.B <= 20, "Avoid a milky overlay across the header"));
            var grid = Solid("MapGridLine");
            Neutral(grid, "MapGridLine");
            Assert.InRange(grid.B - Solid("WorkspaceInset").B, 8, 35);
        }
    });

    [Fact]
    public void MaterialUsesOnlyPackagedFinishesAndHonorsTransparencySettings() => OnSta(() =>
    {
        foreach (string material in new[] { "GoldVein", "Obsidian", "Ebony" })
        {
            var brush = Assert.IsType<ImageBrush>(ThemeManager.MaterialBrush(AppThemeMode.Dark, material, true));
            var bitmap = Assert.IsType<BitmapImage>(brush.ImageSource);
            Assert.True(brush.IsFrozen);
            Assert.Equal(Stretch.UniformToFill, brush.Stretch);
            Assert.Equal(TileMode.None, brush.TileMode);
            Assert.EndsWith(material + ".jpg", bitmap.UriSource.AbsolutePath);
            Assert.True(bitmap.PixelWidth >= 1920 && bitmap.PixelHeight >= 1080);
        }
        Assert.Equal("GoldVein", ThemeManager.NormalizeMaterial("unknown"));
        Assert.Same(Brushes.Transparent, ThemeManager.MaterialBrush(AppThemeMode.Dark, "None", true));
        Assert.Same(Brushes.Transparent, ThemeManager.MaterialBrush(AppThemeMode.Glass, "GoldVein", false));
        Assert.Same(Brushes.Transparent, ThemeManager.MaterialBrush(AppThemeMode.Light, "Ebony", true));
    });

    [Fact]
    public void CursorUsesThePaintedDataAreaAndClampsCapturedMotion()
    {
        var view = new PlotViewport(new Rect(54, 20, 600, 160), new ScottPlot.AxisLimits(60, 90, -4, 4));
        Assert.Equal(60, view.UnprojectX(-100));
        Assert.Equal(90, view.UnprojectX(999));
        Assert.Equal(354, view.ProjectX(75));
        Assert.Equal(75, view.UnprojectX(354));
        Assert.Equal(20, view.ProjectY(4));
        Assert.Equal(180, view.ProjectY(-4));
    }

    [Fact]
    public void MovingCursorUpdatesItsOwnLayerWithoutRenderingThePlot() => OnSta(() =>
    {
        var plot = new ScottPlot.WPF.WpfPlot();
        var overlay = new CurveCursorLayer(plot);
        var grid = new Grid { Children = { plot, overlay } };
        grid.Resources["AccentBrush"] = Brushes.Gold;
        grid.Resources["CardBackground"] = Brushes.Black;
        grid.Resources["BorderBrushSoft"] = Brushes.Gray;
        void Layout()
        {
            grid.Measure(new Size(760, 200));
            grid.Arrange(new Rect(0, 0, 760, 200));
            grid.UpdateLayout();
        }

        Layout();
        plot.Plot.Axes.SetLimits(0, 100, -4, 4);
        plot.Plot.RenderInMemory(1140, 300);
        Assert.True(PlotViewport.TryGet(plot, overlay, out var view));
        Assert.False(overlay.IsHitTestVisible);
        int renders = 0;
        plot.Plot.RenderManager.RenderFinished += (_, _) => renders++;
        foreach (var x in new[] { 5, 50, 95, 12 })
        {
            overlay.Update(x, 2, Brushes.Blue, null);
            Layout();
            var ink = VisualTreeHelper.GetDrawing(overlay).Bounds;
            Assert.Equal(view.ProjectX(x), ink.Left + ink.Width / 2, 3);
            Assert.InRange(ink.Width, 10, 12);
        }
        overlay.Update(null, null, null, null);
        Layout();
        Assert.True(VisualTreeHelper.GetDrawing(overlay)?.Bounds.IsEmpty ?? true);
        Assert.Equal(0, renders);
    });

    [Fact]
    public void CursorBadgeCannotReflowDenseTicksToItsRight() => OnSta(() =>
    {
        const int width = 760;
        var plot = new ScottPlot.WPF.WpfPlot { Height = 160 };
        var axis = new SharedCurveAxis { Height = 24 };
        axis.Resources["TextSecondary"] = Brushes.White;
        axis.Resources["WorkspaceGold"] = Brushes.Gold;
        axis.Resources["BorderBrushSoft"] = Brushes.Gray;
        var stack = new StackPanel { Children = { plot, axis } };
        stack.Measure(new Size(width, 184));
        stack.Arrange(new Rect(0, 0, width, 184));
        stack.UpdateLayout();

        // Two-second grid lines are closer than the minimum label spacing.
        var ticks = new ScottPlot.TickGenerators.NumericManual();
        for (int second = 0; second <= 48; second += 2)
            ticks.AddMajor(second, $"1:{second:D2}");
        plot.Plot.Axes.Bottom.TickGenerator = ticks;
        SharedCurveAxis.Configure(plot.Plot);
        plot.Plot.Axes.SetLimits(0, 48, 0, 1);
        plot.Plot.RenderInMemory(width, 160);

        (double X, string Text)[] RightHalf(double? cursor)
        {
            axis.Publish(plot, cursor, cursor.HasValue ? $"1:{cursor:00}.00" : "");
            stack.Measure(new Size(width, 184));
            stack.Arrange(new Rect(0, 0, width, 184));
            stack.UpdateLayout();
            var drawing = VisualTreeHelper.GetDrawing(axis);
            IEnumerable<GlyphRunDrawing> Labels(DrawingGroup group) => group.Children.OfType<GlyphRunDrawing>()
                .Concat(group.Children.OfType<DrawingGroup>().SelectMany(Labels));
            var labels = Labels(drawing).ToArray();
            if (cursor.HasValue)
                Assert.Contains(labels, g => new string(g.GlyphRun.Characters.ToArray()) == $"1:{cursor:00}.00");
            return labels.Where(g => g.Bounds.Left > width / 2)
                .Select(g => (g.GlyphRun.BaselineOrigin.X, new string(g.GlyphRun.Characters.ToArray())))
                .ToArray();
        }

        var baseline = RightHalf(null);
        Assert.True(baseline.Length >= 4);
        for (int second = 1; second <= 14; second++)
            Assert.Equal(baseline, RightHalf(second));
    });

    [Fact]
    public void CurveWheelOnlyScrollsTheListAndRetainsDragZoom() => OnSta(() =>
    {
        var list = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var plot = new ScottPlot.WPF.WpfPlot { Height = 200 };
        var rows = new StackPanel();
        rows.Children.Add(plot);
        rows.Children.Add(new Border { Height = 200 });
        list.Content = rows;
        Chassis_Master_Test_Suite.MainWindow.ConfigurePlotMouseBindings(plot, list);
        var actions = plot.UserInputProcessor.UserActionResponses;
        Assert.Empty(actions.OfType<MouseWheelZoom>());
        Assert.Single(actions.OfType<MouseDragZoom>());
        list.Measure(new Size(640, 240));
        list.Arrange(new Rect(0, 0, 640, 240));
        list.UpdateLayout();
        plot.Plot.Add.Scatter(new double[] { 10, 20, 30 }, new double[] { 1, 5, 2 });
        plot.Plot.Axes.SetLimits(10, 30, -3, 8);
        plot.Plot.RenderInMemory(620, 200);
        var limits = plot.Plot.Axes.GetLimits();
        void Wheel(int delta, double offset)
        {
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            plot.RaiseEvent(wheel);
            list.UpdateLayout();
            Assert.True(wheel.Handled);
            Assert.Equal(offset, list.VerticalOffset, 3);
            Assert.Equal(limits, plot.Plot.Axes.GetLimits());
        }

        Wheel(120, 0);
        Wheel(-120, 120);
        Wheel(-120, 160);
        Wheel(-120, 160);
        Wheel(30, 130);
        Wheel(240, 0);
        rows.Children.RemoveAt(1);
        list.UpdateLayout();
        Assert.Equal(0, list.ScrollableHeight);
        Wheel(-120, 0);
        Wheel(120, 0);
    });

    [Fact]
    public void LastRowFillsOnlyUnusedSpaceAndKeepsUserMinimum() => OnSta(() =>
    {
        var grid = new Grid();
        var first = new RowDefinition();
        var last = new RowDefinition();
        grid.RowDefinitions.Add(first);
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        grid.RowDefinitions.Add(last);
        SharedCurveAxis.SizeRow(first, 184, 120, false, false);
        SharedCurveAxis.SizeRow(last, 184, 120, true, false);
        var viewer = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        void Layout(double height)
        {
            viewer.Measure(new Size(1000, height));
            viewer.Arrange(new Rect(0, 0, 1000, height));
            viewer.UpdateLayout();
        }

        Layout(540);
        Assert.Equal(184, first.ActualHeight);
        Assert.Equal(350, last.ActualHeight);
        Assert.Equal(0, viewer.ScrollableHeight);
        Layout(300);
        Assert.Equal(184, last.ActualHeight);
        Assert.Equal(74, viewer.ScrollableHeight);
        SharedCurveAxis.SizeRow(last, 420, 120, true, true);
        Assert.Equal(120, last.MinHeight);
    });

    [Fact]
    public void PopupSamplesTheOwnerOnceWithBlurAndNoLiveReference() => OnSta(() =>
    {
        var owner = new Grid { Background = Brushes.Black };
        owner.Children.Add(new Border { Background = Brushes.White, Width = 120,
                                        HorizontalAlignment = HorizontalAlignment.Right });
        owner.Measure(new Size(240, 120));
        owner.Arrange(new Rect(0, 0, 240, 120));
        owner.UpdateLayout();

        var brush = AcrylicBorder.MakeSurface(owner, new Rect(30, 30, 180, 60), false);
        Assert.True(brush.IsFrozen);
        var bmp = Assert.IsAssignableFrom<BitmapSource>(brush.ImageSource);
        int w = bmp.PixelWidth;
        var bytes = new byte[w * 4];
        bmp.CopyPixels(new Int32Rect(0, bmp.PixelHeight / 2, w, 1), bytes, bytes.Length, 0);
        Assert.InRange((int)bytes[w], 0, 10);
        Assert.InRange((int)bytes[(w / 2) * 4], 30, 225);
        Assert.InRange((int)bytes[w * 3], 245, 255);
    });

    private static void OnSta(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
