using System.Xml.Linq;
using Xunit;

namespace ChassisMasterTestSuite.RenderingTests;

// Baseline 2f30123. Check the owning control, event and handler together, including
// repeated unnamed controls. New actions are allowed without weakening the baseline.
public sealed class WorkspaceCommandTests
{
    private static void Verify(string resource, string required)
    {
        using var stream = typeof(WorkspaceCommandTests).Assembly.GetManifestResourceStream(resource)!;
        var source = XDocument.Load(stream);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var controls = source.Descendants().ToList();
        var bindings = controls.SelectMany(c => c.Attributes().Select(a =>
            $"{(string?)c.Attribute(x + "Name") ?? "-"} {a.Name.LocalName} {a.Value}")).ToList();
        foreach (var action in required.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            Assert.True(bindings.Remove(action), $"Missing in {resource}: {action}");

        var bar = Assert.Single(controls, e => e.Name.LocalName == "ToolBar" &&
            e.Ancestors().Any(a => (string?)a.Attribute("Tag") == "DockHandle"));
        Assert.Equal("{StaticResource WorkspaceCommands}", (string?)bar.Attribute("Style"));
        if (resource == "TestResultsPanel.Source.xaml")
            Assert.Contains(bar.Descendants(), e => (string?)e.Attribute(x + "Name") == "ComputeButton");
    }

    [Fact]
    public void CaptionAndCommandsShareOneSurfaceWithSeparateHitTargets()
    {
        using var stream = typeof(WorkspaceCommandTests).Assembly.GetManifestResourceStream("MainWindow.Source.xaml")!;
        var source = XDocument.Load(stream);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => Assert.Single(source.Descendants(), e => (string?)e.Attribute(x + "Name") == name);
        var caption = Named("WindowCaption");
        var toolbar = Named("TopBar");
        Assert.Same(caption.Parent, toolbar.Parent);
        Assert.Equal("1", (string?)toolbar.Attribute("Grid.Row"));
        Assert.Equal("Transparent", (string?)caption.Attribute("Background"));
        Assert.Null(toolbar.Attribute("Background"));
        var material = Assert.Single(source.Descendants(), e => (string?)e.Attribute("Background") == "{DynamicResource WorkspaceChrome}");
        Assert.Same(Named("WorkspaceFrame"), material.Parent);
        Assert.Same(material.Parent, caption.Parent!.Parent);
        Assert.Equal("0,0,0,1", (string?)material.Attribute("BorderThickness"));
        Assert.Contains(caption, Named("SystemMenuIcon").Ancestors());
        foreach (string name in new[] { "WindowMinimize", "WindowMaximize", "WindowClose" })
        {
            Assert.Contains(caption, Named(name).Ancestors());
            Assert.Equal(name + "_Click", (string?)Named(name).Attribute("Click"));
        }
    }

    [Fact]
    public void TopBarKeepsRecordingOutsideThePreferencesOverflow()
    {
        using var stream = typeof(WorkspaceCommandTests).Assembly.GetManifestResourceStream("MainWindow.Source.xaml")!;
        var source = XDocument.Load(stream);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => Assert.Single(source.Descendants(), e => (string?)e.Attribute(x + "Name") == name);
        var top = Named("TopBar");
        Assert.DoesNotContain(top.Elements(), item => item.Name.LocalName == "Grid.RowDefinitions");
        var preferences = Named("PreferencesBar");
        Assert.Equal("ToolBar", preferences.Name.LocalName);
        foreach (var name in new[] { "LanguageSplitBorder", "ThemeSplitBorder", "ClockText" })
            Assert.Contains(preferences, Named(name).Ancestors());
        foreach (var name in new[] { "OnlineModeButton", "OfflineModeButton", "LoadVboButton", "AllRecordMenu",
                                     "RecordButton", "FocusRecordOptions", "StopRecordButton", "ElapsedTimeText" })
        {
            var parents = Named(name).Ancestors().ToList();
            Assert.Contains(top, parents);
            Assert.DoesNotContain(preferences, parents);
        }
    }

    [Fact]
    public void MainWindowRetainsOriginalActions() => Verify("MainWindow.Source.xaml", """
        AddGateAtCursorButton Click AddGateAtCursorButton_Click
        AddKmlMarkButton Click AddKmlMarkButton_Click
        ClearOfflineButton Click CloseAllVboButton_Click
        CurvesMaximizeButton Click CurvesMaximizeButton_Click
        CutAfterCursorItem Click CutKmlMenuItem_Click
        CutBeforeCursorItem Click CutKmlMenuItem_Click
        CutKmlButton Click CutKmlButton_Click
        FollowMinuteCheckBox Checked CurveXMode_Changed
        FollowMinuteCheckBox Unchecked CurveXMode_Changed
        GSpotButton Click GSpotButton_Click
        LangEnItem Click LangEn_Click
        LangZhItem Click LangZh_Click
        LanguageMoreButton Click LanguageMore_Click
        LanguageToggleButton Click LanguageToggle_Click
        LayoutCellChart MouseLeftButtonUp LayoutRegion_Click
        LayoutCellDashboard MouseLeftButtonUp LayoutRegion_Click
        LayoutCellMap MouseLeftButtonUp LayoutRegion_Click
        LayoutCellReset MouseLeftButtonUp LayoutReset_Click
        LayoutCellTestResults MouseLeftButtonUp LayoutRegion_Click
        LoadVboButton Click OpenVboButton_Click
        MarkRegionButton Click MarkRegionButton_Click
        OfflineModeButton Click OfflineModeButton_Click
        OnlineModeButton Click OnlineModeButton_Click
        PlaybackPlayButton Click PlaybackPlayButton_Click
        PlaybackSlider ValueChanged PlaybackSlider_ValueChanged
        PlaybackSpeedCombo SelectionChanged PlaybackSpeedCombo_Changed
        PlaybackStopButton Click PlaybackStopButton_Click
        RecordAgainButton Click RecordAgainButton_Click
        RecordButton Click RecordButton_Click
        RemoteDeviceButton Click RemoteDeviceButton_Click
        RemoteRecordStartButton Click RemoteRecordStartButton_Click
        RemoteRecordStopButton Click RemoteRecordStopButton_Click
        RemoveKmlMarkButton Click RemoveKmlMarkButton_Click
        ReplayPageOpenVboButton Click OpenVboButton_Click
        ResetViewButton Click ResetViewButton_Click
        SaveKmlAsButton Click SaveKmlAsButton_Click
        SimulatorButton Click SimulatorButton_Click
        StopOnlineButton Click StopOnlineButton_Click
        StopRecordButton Click StopRecordButton_Click
        ThemeCustomItem Click ThemeCustom_Click
        ThemeGlassItem Click ThemeGlass_Click
        ThemeIconGoldItem Click ThemeIconGold_Click
        ThemeMoreButton Click ThemeMore_Click
        ThemeToggleButton Click ThemeToggle_Click
        UdpSourceButton Click UdpSourceButton_Click
        XAxisAutoScaleCheckBox Checked CurveXMode_Changed
        XAxisAutoScaleCheckBox Unchecked CurveXMode_Changed
        XAxisSelector SelectionChanged AxisSelector_SelectionChanged
        """);

    [Fact]
    public void DashboardPanelRetainsOriginalActions() => Verify("DashboardPanel.Source.xaml", """
        AddGaugeButton Click AddGaugeButton_Click
        MaximizeButton Click MaximizeButton_Click
        ResetLayoutButton Click ResetLayoutButton_Click
        """);

    [Fact]
    public void TestResultsPanelRetainsOriginalActions() => Verify("TestResultsPanel.Source.xaml", """
        - Click MoveSectorDown_Click
        - Click MoveSectorUp_Click
        - Click RemovePassCondition_Click
        - Click RemoveSector_Click
        - PreviewMouseLeftButtonDown RowCheckBox_PreviewMouseLeftButtonDown
        AddPassButton Click AddPassCondition_Click
        AddSectorButton Click AddSectorButton_Click
        ComputeButton Click ComputeButton_Click
        ExportCsvButton Click ExportCsvButton_Click
        GateEndCombo SelectionChanged GateEndCombo_SelectionChanged
        GateStartCombo SelectionChanged GateStartCombo_SelectionChanged
        MathsChannelsButton Click MathsChannelsButton_Click
        MaximizeButton Click MaximizeButton_Click
        ResetResultsButton Click ResetResultsButton_Click
        SelectAllCheckBox PreviewMouseLeftButtonDown SelectAllCheckBox_PreviewMouseLeftButtonDown
        SessionButton Click SessionButton_Click
        TestTypeCombo SelectionChanged TestTypeCombo_SelectionChanged
        ToggleConditionsButton Click ToggleConditionsButton_Click
        """);

    [Fact]
    public void TrackMapPanelRetainsOriginalActions() => Verify("TrackMapPanel.Source.xaml", """
        AddGateButton Click AddGateButton_Click
        AltitudeModeCombo SelectionChanged AltitudeModeCombo_SelectionChanged
        BasemapCheck Checked BasemapCheck_Changed
        BasemapCheck Unchecked BasemapCheck_Changed
        BasemapSourceCombo SelectionChanged BasemapSourceCombo_SelectionChanged
        ChaseVehicleCheck Checked ChaseVehicleChanged
        ChaseVehicleCheck Unchecked ChaseVehicleChanged
        DeleteAllGatesButton Click DeleteAllGatesButton_Click
        DeleteGateButton Click DeleteGateButton_Click
        ExportGatesButton Click ExportGatesButton_Click
        FitButton Click FitButton_Click
        FollowVehicleCheck Checked FollowVehicleChanged
        FollowVehicleCheck Unchecked FollowVehicleChanged
        GateCombo SelectionChanged GateCombo_SelectionChanged
        GateHeadingButton Click GateHeadingButton_Click
        GateWidthBox KeyDown GateWidthBox_KeyDown
        GateWidthBox LostFocus GateWidthBox_LostFocus
        ImportGatesButton Click ImportGatesButton_Click
        Map3DSourceCombo SelectionChanged Map3DSourceCombo_SelectionChanged
        MaximizeButton Click MaximizeButton_Click
        Mode2DButton Click Mode2DButton_Click
        Mode3DButton Click Mode3DButton_Click
        RenameGateButton Click RenameGateButton_Click
        """);
}
