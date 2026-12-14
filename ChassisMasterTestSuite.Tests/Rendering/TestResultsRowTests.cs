using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Core;
using Xunit;

namespace ChassisMasterTestSuite.RenderingTests;

[CollectionDefinition("WPF application", DisableParallelization = true)]
public sealed class WpfApplicationCollection { }

[Collection("WPF application")]
public class TestResultsRowTests
{
    [Fact]
    public void RemovingMissingSectorClearsLapWarningBeforeFirstCompute()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Chassis_Master_Test_Suite.App();
                app.InitializeComponent();
                var panel = new TestResultsPanel();
                panel.TypeLapTimeItem.IsSelected = true;
                panel.AddSectorButton.RaiseEvent(new System.Windows.RoutedEventArgs(
                    System.Windows.Controls.Button.ClickEvent));
                Assert.Contains("Missing or invalid sector", panel.StatusText.Text);
                ((System.Collections.IList)panel.SectorGatesHost.ItemsSource).Clear();
                Assert.Equal(Chassis_Master_Test_Suite.Localization.Loc.T("Results.StatusHint"), panel.StatusText.Text);
            }
            catch (Exception ex) { failure = ex; }
            finally { System.Windows.Application.Current?.Shutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    [Theory]
    [InlineData(false, "00:00:02.000")]
    [InlineData(true, "—")]
    public void EndTimeShowsOnlyACompletedCrossing(bool interrupted, string expected)
    {
        var run = new AnnotatedTestRun
        {
            Result = new TestRunResult
            {
                StartTimestampMs = 1_000,
                EndTimestampMs = 2_000,
                InterruptedAtTimestampMs = interrupted ? 3_000L : null
            },
            Samples = Array.Empty<VehicleSample>()
        };

        var row = TestResultsPanel.ResultRowVm.From(run, TimeZoneInfo.Utc);

        Assert.Equal("00:00:01.000", row.StartTimeText);
        Assert.Equal(expected, row.EndTimeText);
    }
}
