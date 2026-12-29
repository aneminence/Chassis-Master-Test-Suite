using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Themes;
using Chassis_Master_Test_Suite.Localization;

namespace Chassis_Master_Test_Suite;

public partial class MainWindow
{
    // Reuse the channel selector and the original editor controls, including their
    // selection guards, per-channel removal and session persistence.
    private FrameworkElement CreatePlotRail(PlotDefinition plot, StackPanel editor, ComboBox? primary)
    {
        var rail = new Grid { Margin = new Thickness(0, 0, 8, 0) };
        rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rail.RowDefinitions.Add(new RowDefinition());
        rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (primary != null)
        {
            primary.Width = double.NaN;
            primary.HorizontalAlignment = HorizontalAlignment.Stretch;
            primary.SetResourceReference(StyleProperty, "DarkComboBoxStyle");
            primary.Background = primary.BorderBrush = Brushes.Transparent;
            primary.FontWeight = FontWeights.SemiBold;
            primary.FontSize = 13;
            primary.Margin = new Thickness(6, 0, 0, 0);
            rail.Children.Add(primary);
        }

        var readout = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0) };
        plot.RailTitle = new TextBlock { FontSize = 12, Width = 114, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 4) };
        plot.RailTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        readout.Children.Add(plot.RailTitle);
        plot.RailValue = new TextBlock { Text = "—", FontFamily = new FontFamily("Consolas"),
            FontWeight = FontWeights.SemiBold, FontSize = 29 };
        plot.RailInk = null;
        UpdateRailInk(plot);
        var key = new Border { Height = 17, Width = 4, CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        key.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Foreground") { Source = plot.RailValue });
        rail.Children.Add(key);
        readout.Children.Add(plot.RailValue);
        plot.RailUnit = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        plot.RailUnit.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        readout.Children.Add(plot.RailUnit);
        var values = new Viewbox { Child = readout, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left };
        Grid.SetRow(values, 1);
        rail.Children.Add(values);

        var options = new Button { Content = "⋯", FontSize = 16, Width = 28, Height = 26, Padding = new Thickness(0) };
        options.SetResourceReference(StyleProperty, "WorkspaceCommand");
        plot.EditButton = options;
        var flyout = new AcrylicBorder { Anchor = options, CornerRadius = new CornerRadius(8), Padding = new Thickness(12),
            BorderThickness = new Thickness(1), Child = new ScrollViewer { Content = editor,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 350, Width = 310 } };
        flyout.SetResourceReference(Border.BackgroundProperty, "WorkspaceFlyout");
        flyout.SetResourceReference(Border.BorderBrushProperty, "WorkspaceEdge");
        var popup = new Popup { Child = flyout, PlacementTarget = options,
            Placement = PlacementMode.Right, AllowsTransparency = true, StaysOpen = false };
        options.Click += (_, _) => popup.IsOpen = !popup.IsOpen;
        popup.Opened += (_, _) => editor.MoveFocus(
            new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
        popup.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            popup.IsOpen = false;
            options.Focus();
            e.Handled = true;
        };
        rail.IsVisibleChanged += (_, _) => { if (!rail.IsVisible) popup.IsOpen = false; };
        rail.Unloaded += (_, _) => popup.IsOpen = false;
        rail.Children.Add(popup);
        var commands = new DockPanel();
        DockPanel.SetDock(options, Dock.Right);
        commands.Children.Add(options);
        var add = plot.AddChannelButton!;
        add.Width = 27;
        add.Margin = new Thickness(0);
        add.Padding = new Thickness(0);
        add.SetResourceReference(StyleProperty, "WorkspaceCommand");
        DockPanel.SetDock(add, Dock.Right);
        commands.Children.Add(add);
        plot.AutoScaleYCheckBox!.Margin = new Thickness(0);
        commands.Children.Add(plot.AutoScaleYCheckBox);
        Grid.SetRow(commands, 2);
        rail.Children.Add(commands);
        UpdateRailLabels(plot);
        var line = new Border { Child = rail, BorderThickness = new Thickness(0, 0, 1, 0) };
        line.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");
        return line;
    }

    private string ChannelInk(string id)
    {
        var file = _offlineFiles.Primary;
        string? chosen = (_isOfflineMode || _historyOfflineMode) && file != null &&
            _singleFileColorOverrides.Contains(file.FilePath) ? file.ColorHex : null;
        return CurveInk.ColorHex(id, ThemeManager.CurrentMode == AppThemeMode.Light, chosen);
    }

    private void UpdateRailInk(PlotDefinition plot)
    {
        if (plot.RailValue == null) return;
        bool bySource = IsCompareModeActive || ((_isOfflineMode || _historyOfflineMode)
            ? _offlineFiles.Count > 1 : UseLiveVehicleLayers());
        var ink = !bySource && plot.Channels.Count > 0
            ? ChannelInk(plot.Channels[0].ChannelId) : "";
        if (plot.RailInk == ink) return;
        plot.RailInk = ink;
        if (ink.Length == 0)
            plot.RailValue.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        else
            plot.RailValue.Foreground = (Brush)new BrushConverter().ConvertFromString(ink)!;
    }

    private static void UpdateRailLabels(PlotDefinition plot)
    {
        if (plot.EditButton == null) return;
        plot.RailTitle!.Text = plot.Name;
        plot.RailTitle.ToolTip = plot.Name;
        var primary = plot.Channels.FirstOrDefault()?.ChannelId;
        var redundant = primary != null && (plot.Name == GetSignalDisplayName(primary) ||
            plot.Name == ChannelCaption.Text(primary, GetSignalDisplayName(primary)) ||
            (primary == ChannelIds.Longacc && plot.Name == "Longitudinal Acc.") ||
            (plot.Name.StartsWith("Plot ", StringComparison.Ordinal) && int.TryParse(plot.Name.AsSpan(5), out _)));
        plot.RailTitle.Visibility = redundant ? Visibility.Collapsed : Visibility.Visible;
        plot.EditButton.ToolTip = $"{plot.Name} · {Loc.T("Curves.PlotName")} / {Loc.T("Curves.RemovePlot")}";
        plot.AddChannelButton!.Content = "+";
        plot.AddChannelButton.ToolTip = Loc.T("Curves.AddChannel");
        var unit = plot.Channels.Count == 0 ? "" : GetSignalUnit(plot.Channels[0].ChannelId);
        plot.RailUnit!.Text = plot.Channels.Count > 1 ? $"{unit}   +{plot.Channels.Count - 1}" : unit;
        plot.RailUnit.ToolTip = plot.Name;
    }

    private static double? UpdateRailValue(PlotDefinition plot, double? cursor)
    {
        if (plot.RailValue == null) return null;
        double? value = null;
        var xs = plot.LastXs;
        var label = "—";
        string? detail = null;
        if (xs is { Length: > 0 } && plot.LastChannelSeries.Count > 0)
        {
            var index = cursor.HasValue ? FindNearestIndex(xs, cursor.Value) : xs.Length - 1;
            var (id, ys) = plot.LastChannelSeries[0];
            if (index >= 0 && index < ys.Length && double.IsFinite(ys[index]) &&
                plot.Channels.Count != 0 && plot.Channels[0].ChannelId == id)
            {
                value = ys[index];
                label = ys[index].ToString("0.00");
                detail = $"{plot.Name}  {ys[index]:0.###} {GetSignalUnit(id)}";
                if (cursor.HasValue)
                {
                    var axis = FormatAxisValue(xs[index], plot);
                    detail += "\n" + axis;
                }
            }
        }
        plot.RailValue.Text = label;
        plot.RailValue.ToolTip = detail ?? plot.Name;
        return value;
    }
}
