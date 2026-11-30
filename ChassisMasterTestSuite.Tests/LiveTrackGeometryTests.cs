using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Core;

namespace ChassisMasterTestSuite.Tests;

public class LiveTrackGeometryTests
{
    private static VehicleSample Fix(int i, double altitude = 0) =>
        new() { Longitude = 100, Latitude = 31 + i * 0.000001, Altitude = altitude };

    [Fact]
    public void AppendsReconstructBoundedLineWithRawIndicesAcrossDecimations()
    {
        const int cap = 32;
        var geometry = new LiveTrackGeometry(cap);
        var samples = new List<VehicleSample>();
        var displayed = new List<double[]>();
        for (int i = 0; i < 1000; i++)
        {
            samples.Add(i % 7 == 0 ? new VehicleSample() : Fix(i));
            int keep = geometry.Update(samples);
            displayed.RemoveRange(keep, displayed.Count - keep);
            displayed.AddRange(geometry.PointsFrom(keep));
            Assert.Equal(geometry.PointsFrom(0), displayed);
            Assert.InRange(displayed.Count, 0, cap);
            if (displayed.Count == 0) continue;
            Assert.Equal(1, displayed[0][3]);
            Assert.Equal(i % 7 == 0 ? i - 1 : i, displayed[^1][3]);
            Assert.True(displayed.Zip(displayed.Skip(1)).All(pair => pair.First[3] < pair.Second[3]));
        }
    }

    [Fact]
    public void NewAltitudeAndRollingOrReplacedSnapshotsResetThePrefix()
    {
        var geometry = new LiveTrackGeometry(20_000);
        var samples = Enumerable.Range(0, 8000).Select(i => Fix(i)).ToList();
        Assert.Equal(0, geometry.Update(samples));
        samples.Add(Fix(8000));
        Assert.Equal(8000, geometry.Update(samples));
        Assert.Single(geometry.PointsFrom(8000));
        samples.Add(Fix(8001, 15));
        Assert.Equal(0, geometry.Update(samples));
        Assert.True(geometry.HasAltitude);
        var rolling = samples.Skip(1).Append(Fix(8002)).ToArray();
        Assert.Equal(0, geometry.Update(rolling));
        Assert.Equal(0, geometry.PointsFrom(0)[0][3]);
        Assert.Equal(rolling[0].Latitude, geometry.PointsFrom(0)[0][1]);
        Assert.Equal(0, geometry.Update([Fix(50), new VehicleSample()]));
        Assert.False(geometry.HasAltitude);
        Assert.Single(geometry.PointsFrom(0));
        Assert.Equal(0, geometry.Update([]));
        Assert.Empty(geometry.PointsFrom(0));
    }

    [Fact]
    public void StoppedLiveCarHoldsItsHeadingUntilBodyYawIsAvailable()
    {
        var stopped = new VehicleSample { SpeedKph = 0.1, Heading = 11 };
        Assert.Equal(95, VehicleHeadingResolver.ResolveLive(stopped, null, 95));
        var body = new VehicleSample { Channels = new Dictionary<string, double> { ["True_Head"] = 350 } };
        Assert.Equal(350, VehicleHeadingResolver.ResolveLive(body, stopped, 95));
    }
}
