using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Core;
using Xunit;

namespace ChassisMasterTestSuite.RenderingTests;

public class TestResultsRowTests
{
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
