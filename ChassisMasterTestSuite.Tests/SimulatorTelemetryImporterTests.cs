using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;
using Chassis_Master_Test_Suite.Recorder.Simulator;

namespace ChassisMasterTestSuite.Tests;

public class SimulatorTelemetryImporterTests
{
    private static string Fixture(params string[] parts) =>
        Path.Combine(new[] { AppContext.BaseDirectory, "Fixtures", "simulator" }.Concat(parts).ToArray());

    [Fact]
    public void LooksLikeSimulatorTelemetry_RequiresKnownHeader()
    {
        var path = Fixture("mini-telemetry.csv");
        Assert.True(SimulatorTelemetryImporter.LooksLikeSimulatorTelemetry(path));
        Assert.False(SimulatorTelemetryImporter.IsSimulatorHeader("time,lat,long,velocity"));
    }

    [Fact]
    public void Import_MapsSignedSpeedToVelocityKph_KeepsMpsOriginals_AndUsesSimTimeElapsed()
    {
        var imported = SimulatorTelemetryImporter.ImportFile(Fixture("mini-telemetry.csv"));
        Assert.Equal(3, imported.Samples.Count);
        Assert.True(imported.HasGeographicReference);

        var first = imported.Samples[0];
        Assert.Equal(0.01, first.GetChannel("simTimeS"), 6);
        Assert.Equal(0.01, first.GetChannel(ChannelIds.ElapsedTest), 6);
        Assert.Equal(1.5 * 3.6, first.SpeedKph, 6);
        Assert.Equal(1.5 * 3.6, first.GetChannel(ChannelIds.Velocity), 6);
        Assert.Equal(1.5, first.GetChannel("speedMps"), 6);
        Assert.Equal(1.6, first.GetChannel("groundSpeedMps"), 6);
        Assert.Equal(0.2, first.LongitudinalAcceleration, 6);
        Assert.Equal(2, first.GetChannel("gear"), 6);
        Assert.Equal(10, first.GetChannel("driveTorqueRLNm"), 6);
        Assert.True(double.IsNaN(first.GetChannel("longitudinalSlipFL")));
        Assert.True(double.IsNaN(first.GetChannel("brakeSlipFL")));

        var last = imported.Samples[^1];
        Assert.Equal(1.00, last.GetChannel(ChannelIds.ElapsedTest), 6);
        Assert.Equal(-3.0 * 3.6, last.SpeedKph, 6);

        ChannelRegistry.Instance.SetFromVboColumns(imported.Columns);
        Assert.Equal("m/s", ChannelRegistry.Instance.GetUnit("speedMps"));
        Assert.Equal("m/s", ChannelRegistry.Instance.GetUnit("groundSpeedMps"));
        Assert.Equal("km/h", ChannelRegistry.Instance.GetUnit(ChannelIds.Velocity));
    }

    [Fact]
    public void Import_WithoutGnssReference_LeavesLatLonNaN_IgnoresSensorOriginDefaults()
    {
        var imported = SimulatorTelemetryImporter.ImportFile(Fixture("nogeo", "telemetry.csv"));
        Assert.False(imported.HasGeographicReference);
        Assert.Contains("gnssReference", imported.Warning ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.All(imported.Samples, s =>
        {
            Assert.True(double.IsNaN(s.Latitude));
            Assert.True(double.IsNaN(s.Longitude));
            Assert.True(double.IsNaN(s.GetChannel(ChannelIds.Latitude)));
            Assert.True(double.IsNaN(s.GetChannel(ChannelIds.Longitude)));
            Assert.NotEqual(31, s.Latitude);
            Assert.NotEqual(121, s.Longitude);
        });
        Assert.Equal(1.5 * 3.6, imported.Samples[0].SpeedKph, 6);
    }

    [Fact]
    public void OfflineTrackLoader_Csv_PrefersElapsedXAxis_AndDoesNotBreakVbo()
    {
        var sim = OfflineTrackLoader.Load(Fixture("mini-telemetry.csv"));
        var track = Assert.Single(sim.Tracks);
        Assert.Equal(ChannelIds.ElapsedTest, track.PreferredXAxis);
        Assert.Equal(3, track.Samples.Count);

        var vbo = Path.Combine(AppContext.BaseDirectory, "Fixtures", "gspot-g4-mini.vbo");
        var loaded = OfflineTrackLoader.Load(vbo);
        var vboTrack = Assert.Single(loaded.Tracks);
        Assert.Null(vboTrack.PreferredXAxis);
        Assert.True(vboTrack.Samples.Count > 0);
    }

    [Fact]
    public void GnssTransform_AppliesRotationAndScale()
    {
        var reference = new SimulatorGnssReference
        {
            Datum = "WGS-84",
            LatitudeDeg = 33.229585585,
            LongitudeDeg = 120.620946323,
            EllipsoidM = 14.5,
            RotationDeg = 0.13862,
            ScaleFactor = 1
        };
        var transform = new SimulatorGnssCoordinateTransform(reference);
        var geo = transform.ModelToGeodetic(1122.7297354351508, 1411.584804362564, 0.2818218320155797);
        Assert.InRange(geo.LatitudeDeg, 33.2, 33.3);
        Assert.InRange(geo.LongitudeDeg, 120.6, 120.7);
    }

    [Fact]
    public void Import_RealT7Session_WhenPresent_MatchesSampleCountAndSpan()
    {
        var t7 = Path.Combine(
            @"D:\CMTS\CMTS-Simulator\runs",
            "2026-12-09_23-23-36_盐城一期-盐城-T7-一期高环-·-GNSS_Ferrari-SF-26",
            "telemetry.csv");
        if (!File.Exists(t7))
            return;

        var imported = SimulatorTelemetryImporter.ImportFile(t7);
        Assert.Equal(20523, imported.Samples.Count);
        Assert.True(imported.HasGeographicReference);
        Assert.Equal(0.01, imported.Samples[0].GetChannel(ChannelIds.ElapsedTest), 6);
        Assert.Equal(205.23, imported.Samples[^1].GetChannel(ChannelIds.ElapsedTest), 6);
        Assert.True(double.IsFinite(imported.Samples[100].SpeedKph));
        Assert.True(double.IsFinite(imported.Samples[100].LongitudinalAcceleration));
        Assert.True(imported.Samples[100].Channels.ContainsKey("gear"));
        Assert.True(
            imported.Samples[100].Channels.ContainsKey("driveTorqueRLNm") ||
            imported.Samples[100].Channels.ContainsKey("tcsActive"));
        Assert.False(double.IsNaN(imported.Samples[100].Latitude));
        Assert.False(double.IsNaN(imported.Samples[100].Longitude));
        Assert.True(double.IsNaN(imported.Samples[0].GetChannel("longitudinalSlipFL")));
    }

    [Fact]
    public void Import_EmptyPadRun_NoGeo_AndCsvWithoutManifest()
    {
        var directory = Directory.CreateTempSubdirectory();
        var csv = Path.Combine(directory.FullName, "telemetry.csv");
        var manifest = Path.Combine(directory.FullName, "manifest.json");
        try
        {
            var fixture = Fixture("mini-telemetry.csv");
            File.WriteAllText(csv, File.ReadLines(fixture).First() + Environment.NewLine);
            File.Copy(Fixture("nogeo", "manifest.json"), manifest);
            var pad = OfflineTrackLoader.Load(csv);
            var empty = Assert.Single(pad.Tracks);
            Assert.Equal(ChannelIds.ElapsedTest, empty.PreferredXAxis);
            Assert.Empty(empty.Samples);
            Assert.Contains("gnssReference", pad.Warning ?? "", StringComparison.OrdinalIgnoreCase);

            File.Delete(manifest);
            File.Copy(fixture, csv, overwrite: true);
            var loaded = OfflineTrackLoader.Load(csv);
            var track = Assert.Single(loaded.Tracks);
            Assert.Equal(3, track.Samples.Count);
            Assert.All(track.Samples, s =>
            {
                Assert.True(double.IsNaN(s.Latitude));
                Assert.True(double.IsNaN(s.Longitude));
            });
            Assert.Contains("manifest.json", loaded.Warning ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(csv);
            File.Delete(manifest);
            directory.Delete();
        }
    }
}
