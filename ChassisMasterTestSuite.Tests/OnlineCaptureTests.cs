using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;
using Chassis_Master_Test_Suite.Session;

namespace ChassisMasterTestSuite.Tests;

public class OnlineCaptureTests
{
    private static readonly long Start = new DateTimeOffset(2026, 2, 8, 23, 59, 58, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static VehicleSample Sample(int index, string vehicle = "A") => new()
    {
        Timestamp = Start + index * 10L + (index == 12049 ? 2L * 86400000 : 0),
        Sequence = index, VehicleId = vehicle, SpeedKph = 42.5,
        Latitude = 31, Longitude = 120,
        Channels = index % 2 == 0 ? new Dictionary<string, double> { ["wheel speed %"] = index + .25 }
            : new Dictionary<string, double> { ["X_Accel"] = 12.75 }
    };

    [Fact]
    public void SealedSegmentsKeepSeparateVehicleHistoriesAndLateChannels()
    {
        var files = new OfflineFileSet();
        var capture = new OnlineCapture();
        capture.AddTo(files, "empty", new());
        Assert.Empty(files.Files);
        capture.Append("A", Sample(0));
        capture.Append("B", Sample(1, "B"));
        capture.Append("A", Sample(3));
        capture.AddTo(files, "Run 1", new());
        var second = new OnlineCapture();
        second.Append("A", Sample(4));
        second.AddTo(files, "Run 2", new());
        Assert.Equal(new[] {"Run 1 · A", "Run 1 · B", "Run 2"}, files.Files.Select(f => f.DisplayName));
        Assert.Equal(new long[] {0, 3}, files.Files[0].Samples.Select(s => s.Sequence));
        Assert.Contains("X_Accel", files.Files[0].ColumnNames);
        Assert.All(files.Files, f => Assert.True(f.IsUnsavedCapture));

        files.UpdateIdentity(files.Files[1].Id, "run1-B.vbo");
        files.Remove(files.Files[0].Id);
        Assert.False(files.Files[0].IsUnsavedCapture);
        Assert.True(files.Files[1].IsUnsavedCapture);
    }

    [Fact]
    public async Task SaveCaptureRoundTripsMoreThanAWriterQueueAcrossMidnight()
    {
        var dir = Directory.CreateTempSubdirectory("cmts-capture-");
        try
        {
            var files = new OfflineFileSet();
            var capture = new OnlineCapture();
            for (int i = 0; i < 12050; i++) capture.Append("A", Sample(i));
            capture.AddTo(files, "run", new SessionMetadata { TestTrack = "test" });
            var path = Path.Combine(dir.FullName, "B.vbo");
            var entry = Assert.Single(files.Files);
            await VboRecorder.SaveCaptureAsync(path, entry);
            var loaded = OfflineTrackLoader.Load(path);
            var samples = Assert.Single(loaded.Tracks).Samples;
            Assert.Equal(12050, samples.Count);
            Assert.Equal(Start, samples[0].Timestamp);
            Assert.Equal(Sample(12049).Timestamp, samples[^1].Timestamp);
            Assert.Equal(12048.25, samples[^2].GetChannel("wheel speed %"));
            Assert.Equal(12.75, samples[^1].GetChannel("X_Accel"), 8);
            Assert.True(double.IsNaN(samples[^1].GetChannel("wheel speed %")));
            Assert.Equal(120, samples[^1].Longitude, 6);
            Assert.Equal("test", loaded.Metadata?.TestTrack);
            Assert.True(entry.IsUnsavedCapture); // UI commits the identity only after export succeeds.

            var original = File.ReadAllBytes(path);
            var bad = new OnlineCapture();
            bad.Append("A", Sample(0));
            bad.Append("A", new VehicleSample { Timestamp = long.MaxValue });
            var invalidFiles = new OfflineFileSet();
            bad.AddTo(invalidFiles, "invalid", new());
            var invalid = Assert.Single(invalidFiles.Files);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => VboRecorder.SaveCaptureAsync(path, invalid));
            Assert.True(invalid.IsUnsavedCapture);
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.True(entry.IsUnsavedCapture);
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(recursive: true); }
    }
}
