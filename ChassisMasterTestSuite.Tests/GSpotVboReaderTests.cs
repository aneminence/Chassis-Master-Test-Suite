using Chassis_Master_Test_Suite.Controls;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;

namespace ChassisMasterTestSuite.Tests;

public class GSpotVboReaderTests
{
    private static string FixturePath =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "gspot-g4-mini.vbo");

    [Fact]
    public void GSpot_Vbo_DecodesLatLon_NotRacelogicArcmin()
    {
        Assert.True(File.Exists(FixturePath), $"missing fixture: {FixturePath}");

        var reader = new VboReader(FixturePath);
        var samples = reader.ReadAll();

        Assert.Equal(3, samples.Count);

        // Raw lat 431.9 / 10 = 43.19°N; long 1094232194 / 1e7 = 109.4232194°E
        Assert.Equal(43.19, samples[0].Latitude, precision: 5);
        Assert.Equal(109.4232194, samples[0].Longitude, precision: 5);
        Assert.True(samples[0].Longitude > 0, "GSpot east longitude must stay positive");

        Assert.Equal(43.1905, samples[1].Latitude, precision: 5);
        Assert.Equal(43.191, samples[2].Latitude, precision: 5);
        Assert.Equal(109.42328, samples[2].Longitude, precision: 5);
    }

    [Fact]
    public void GSpot_Vbo_MapsSpeedHeadingTimeHeight_FromShiftedColumns()
    {
        var samples = new VboReader(FixturePath).ReadAll();

        // sats column -> speed km/h (NOT the mislabeled "velocity" elapsed-ms column)
        Assert.Equal(0.05, samples[0].SpeedKph, precision: 3);
        Assert.Equal(50.2, samples[1].SpeedKph, precision: 2);
        Assert.Equal(100.0, samples[2].SpeedKph, precision: 2);
        Assert.True(samples[1].SpeedKph < 400, "speed must not be elapsed-ms garbage");

        // time column -> heading deg
        Assert.Equal(180.0, samples[1].Heading, precision: 2);
        Assert.Equal(90.0, samples[2].Heading, precision: 2);

        // velocity column -> elapsed timestamp ms
        Assert.Equal(13964, samples[0].Timestamp);
        Assert.Equal(728490, samples[1].Timestamp);
        Assert.Equal(1028890, samples[2].Timestamp);

        // height centimetres -> metres
        Assert.Equal(0.0, samples[0].Altitude, precision: 3);
        Assert.Equal(60.76, samples[1].Altitude, precision: 2);
        Assert.Equal(59.56, samples[2].Altitude, precision: 2);

        Assert.Equal(50.2, samples[1].Channels[ChannelIds.Velocity], precision: 2);
        Assert.Equal(180.0, samples[1].Channels[ChannelIds.Heading], precision: 2);
    }

    [Fact]
    public void GSpot_Vbo_AllPointsSurviveIsValidGps_AndOutlierFilter()
    {
        var samples = new VboReader(FixturePath).ReadAll();

        var valid = samples.Where(TrackProjection.IsValidGps).ToList();
        Assert.Equal(samples.Count, valid.Count);

        var filtered = TrackProjection.FilterGpsOutliers(samples);
        Assert.Equal(samples.Count, filtered.Count);
    }

    [Fact]
    public void GSpot_Vbo_EnrichedDistance_UsesHaversineForFineSteps()
    {
        var raw = new VboReader(FixturePath).ReadAll();
        var enriched = SampleEnricher.EnrichAll(raw);

        // Fixture lat steps are 0.0005° (~55 m) — under the 500 m jump cap.
        var dist = enriched[^1].Channels[ChannelIds.DistanceTraveled];
        Assert.InRange(dist, 50, 250);
        Assert.True(enriched[^1].SpeedKph < 400);
    }

    [Fact]
    public void StepDistance_FallsBackToSpeedWhenGpsJumpDiscarded()
    {
        var a = new VehicleSample
        {
            Timestamp = 0,
            SpeedKph = 72, // 20 m/s
            Latitude = 43.0,
            Longitude = 109.4
        };
        var b = new VehicleSample
        {
            Timestamp = 1000, // 1 s later
            SpeedKph = 72,
            Latitude = 43.02, // ~2.2 km jump — HaversineMeters returns 0
            Longitude = 109.4
        };

        var step = SampleEnricher.StepDistanceMeters(a, b);
        Assert.Equal(20.0, step, precision: 2);
    }

    [Fact]
    public void Racelogic_RoundTrip_StillUsesArcmin()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "cmts-vbo-racelogic-" + Guid.NewGuid().ToString("N") + ".vbo");

        try
        {
            const double latDeg = 31.2304;
            const double lonDeg = 121.4737;

            var sample = new VehicleSample
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Sequence = 0,
                SpeedKph = 60,
                Latitude = latDeg,
                Longitude = lonDeg,
                Altitude = 5
            };

            using (var recorder = new VboRecorder(path))
            {
                Assert.True(recorder.TryWrite(sample));
            }

            var restored = new VboReader(path).ReadAll().Single();
            Assert.Equal(latDeg, restored.Latitude, precision: 5);
            Assert.Equal(lonDeg, restored.Longitude, precision: 5);
            Assert.Equal(60, restored.SpeedKph, precision: 2);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void Racelogic_WithDropoutNaNRow_StaysTimeOfDay_AndKeepsFileDate()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "cmts-vbo-nan-dropout-" + Guid.NewGuid().ToString("N") + ".vbo");

        try
        {
            // Real CMTS export shape: HHMMSS time column, arc-minute lat/long,
            // and an all-"NaN" dropout row in the middle. The dropout row must
            // not flip the whole file to the GSpot layout (that dropped the
            // "File created on" date and left 1970 timestamps beside real ones,
            // which made the multi-file Time overlay fall back to elapsed mode).
            File.WriteAllText(path, """
                File created on 02/01/2025 @ 12:00

                [comments]
                Channel set : 11 (2 time + 9 data)

                [column names]
                time Elapsed_time velocity Longacc Latacc Yaw_Rate heading lat long height Z_Accel

                [data]
                040000.000 0.0000 0.010 -0.2 0.1 0.0 90.0 1800.0000 -7200.0000 2.0 1.0
                040000.064 0.0640 NaN NaN NaN NaN NaN NaN NaN NaN NaN
                040000.074 0.0740 0.020 -0.1 0.1 0.0 90.0 1800.0001 -7200.0001 2.0 1.0
                """);

            var reader = new VboReader(path);
            var rows = reader.ReadAll();

            Assert.True(reader.TreatTimestampsAsTimeOfDay,
                "a NaN dropout row must not switch the file to GSpot elapsed-ms timestamps");
            Assert.Equal(new DateTime(2025, 1, 2, 12, 0, 0), reader.FileCreatedLocal);
            Assert.Equal(3, rows.Count);
            Assert.Equal(new long[] { 14_400_000, 14_400_064, 14_400_074 },
                rows.Select(row => row.Timestamp));
            Assert.Equal(120.0, rows[0].Longitude, precision: 6);

            var loaded = OfflineTrackLoader.Load(path).Tracks.Single();
            Assert.All(loaded.Samples, sample =>
                Assert.True(sample.Timestamp > new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)
                    .ToUnixTimeMilliseconds(), "imported samples must carry the file's calendar date"));
            var loadedSpan = loaded.Samples[^1].Timestamp - loaded.Samples[0].Timestamp;
            Assert.Equal(74, loadedSpan);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void GSpot_WithEarlyElapsedRow_StillDecodesLaterShiftedRows()
    {
        var path = Path.Combine(Path.GetTempPath(), "cmts-gspot-early-" + Guid.NewGuid().ToString("N") + ".vbo");
        try
        {
            File.WriteAllText(path, """
                [column names]
                sats time lat long velocity heading height

                [data]
                0.5 270.0 320.0 1200000000 100 0 0
                25.0 180.0 320.1 1200001000 650 0 100
                """);

            var reader = new VboReader(path);
            var samples = reader.ReadAll();

            Assert.Equal(2, samples.Count);
            Assert.False(reader.TreatTimestampsAsTimeOfDay);
            Assert.Equal(650, samples[1].Timestamp);
            Assert.Equal(25.0, samples[1].SpeedKph, precision: 3);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GSpot_WithStandardRacelogicColumns_DoesNotUseShiftedMapping()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "cmts-vbo-gspot-standard-" + Guid.NewGuid().ToString("N") + ".vbo");

        try
        {
            File.WriteAllText(path, """
                [comments]
                version: 20250521-GSpot_G4_2.0
                (c) iCell Studio

                [column names]
                sats time lat long velocity heading height

                [data]
                009 162349.00 +1829.516840 -6266.009450 47.544544 108.7 421.8
                """);

            var sample = new VboReader(path).ReadAll().Single();

            Assert.Equal(30.4919473, sample.Latitude, precision: 5);
            Assert.Equal(104.4334908, sample.Longitude, precision: 5);
            Assert.Equal(47.544544, sample.SpeedKph, precision: 5);
            Assert.Equal(108.7, sample.Heading, precision: 2);
            Assert.Equal(421.8, sample.Altitude, precision: 2);
            Assert.Equal(59_029_000, sample.Timestamp);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
