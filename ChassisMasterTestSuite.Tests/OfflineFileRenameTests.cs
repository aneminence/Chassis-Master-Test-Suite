using Chassis_Master_Test_Suite.Session;

namespace ChassisMasterTestSuite.Tests;

public class OfflineFileRenameTests
{
    [Theory]
    [InlineData("lap", ".vbo", "lap.vbo")]
    [InlineData("lap.vbo", ".vbo", "lap.vbo")]
    [InlineData("lap.VBO", ".vbo", "lap.vbo")]
    [InlineData("  0-20连续加速 cmts.vbo  ", ".vbo", "0-20连续加速 cmts.vbo")]
    [InlineData("course.kml", ".kml", "course.kml")]
    [InlineData("course", ".kml", "course.kml")]
    public void Normalize_AddsOrKeepsExpectedExtension(string requested, string extension, string expected)
    {
        Assert.True(OfflineFileRename.TryNormalizeFileName(requested, extension, out var name));
        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".vbo")]
    [InlineData("foo/bar")]
    [InlineData("foo:bar")]
    [InlineData("foo?")]
    [InlineData("CON")]
    [InlineData("nul.vbo")]
    public void Normalize_RejectsInvalidNames(string requested)
    {
        Assert.False(OfflineFileRename.TryNormalizeFileName(requested, ".vbo", out _));
    }

    [Fact]
    public void UnsavedRename_ChangesDisplayNameOnly()
    {
        var files = new OfflineFileSet();
        var entry = files.Add("", Array.Empty<Chassis_Master_Test_Suite.Core.VehicleSample>(), Array.Empty<string>(), "Run 1");
        entry.CaptureMetadata = new SessionMetadata();
        var created = Directory.GetFiles(Path.GetTempPath(), "Run 1.vbo");

        var result = OfflineFileRename.Apply(files, entry.Id, "Warm-up");
        Assert.Equal(OfflineFileRenameStatus.Success, result.Status);
        Assert.Equal("Warm-up.vbo", entry.DisplayName);
        Assert.Equal("", entry.FilePath);
        Assert.True(entry.IsUnsavedCapture);
        Assert.Equal(created, Directory.GetFiles(Path.GetTempPath(), "Run 1.vbo"));
        Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "Warm-up.vbo")));
    }

    [Fact]
    public void UnsavedRename_ConflictKeepsOriginalName()
    {
        var files = new OfflineFileSet();
        var first = files.Add("", Array.Empty<Chassis_Master_Test_Suite.Core.VehicleSample>(), Array.Empty<string>(), "Run 1");
        first.CaptureMetadata = new SessionMetadata();
        var second = files.Add("", Array.Empty<Chassis_Master_Test_Suite.Core.VehicleSample>(), Array.Empty<string>(), "Run 2");
        second.CaptureMetadata = new SessionMetadata();
        files.TrySetDisplayName(first.Id, "Warm-up.vbo");

        var result = OfflineFileRename.Apply(files, second.Id, "Warm-up");
        Assert.Equal(OfflineFileRenameStatus.Conflict, result.Status);
        Assert.Equal("Run 2", second.DisplayName);
        Assert.True(second.IsUnsavedCapture);
    }

    [Fact]
    public void SavedRename_MovesLocalFileAndUpdatesIdentity()
    {
        var dir = Directory.CreateTempSubdirectory("cmts-rename-");
        try
        {
            var source = Path.Combine(dir.FullName, "old.vbo");
            var destination = Path.Combine(dir.FullName, "new lap.vbo");
            File.WriteAllText(source, "vbo");
            var files = new OfflineFileSet();
            var entry = files.Add(source, Array.Empty<Chassis_Master_Test_Suite.Core.VehicleSample>(), Array.Empty<string>());
            Assert.Equal("old.vbo", entry.DisplayName);

            var result = OfflineFileRename.Apply(files, entry.Id, "new lap");
            Assert.Equal(OfflineFileRenameStatus.Success, result.Status);
            Assert.Equal(destination, entry.FilePath);
            Assert.Equal("new lap.vbo", entry.DisplayName);
            Assert.False(entry.IsUnsavedCapture);
            Assert.False(File.Exists(source));
            Assert.Equal("vbo", File.ReadAllText(destination));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void SavedRename_DoesNotOverwriteExistingFile()
    {
        var dir = Directory.CreateTempSubdirectory("cmts-rename-conflict-");
        try
        {
            var source = Path.Combine(dir.FullName, "old.vbo");
            var existing = Path.Combine(dir.FullName, "taken.vbo");
            File.WriteAllText(source, "keep-me");
            File.WriteAllText(existing, "other");
            var files = new OfflineFileSet();
            var entry = files.Add(source, Array.Empty<Chassis_Master_Test_Suite.Core.VehicleSample>(), Array.Empty<string>());

            var result = OfflineFileRename.Apply(files, entry.Id, "taken.vbo");
            Assert.Equal(OfflineFileRenameStatus.Conflict, result.Status);
            Assert.Equal(source, entry.FilePath);
            Assert.Equal("old.vbo", entry.DisplayName);
            Assert.Equal("keep-me", File.ReadAllText(source));
            Assert.Equal("other", File.ReadAllText(existing));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void SavedRename_RejectsIllegalCharacters()
    {
        var dir = Directory.CreateTempSubdirectory("cmts-rename-invalid-");
        try
        {
            var source = Path.Combine(dir.FullName, "old.vbo");
            File.WriteAllText(source, "keep-me");
            var files = new OfflineFileSet();
            var entry = files.Add(source, Array.Empty<Chassis_Master_Test_Suite.Core.VehicleSample>(), Array.Empty<string>());
            var result = OfflineFileRename.Apply(files, entry.Id, "bad:name");
            Assert.Equal(OfflineFileRenameStatus.InvalidName, result.Status);
            Assert.Equal("old.vbo", entry.DisplayName);
            Assert.True(File.Exists(source));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void SuggestedSaveFileName_UsesCurrentDisplayName()
    {
        Assert.Equal("Run 1.vbo", OfflineFileRename.SuggestedSaveFileName("Run 1"));
        Assert.Equal("Warm-up.vbo", OfflineFileRename.SuggestedSaveFileName("Warm-up.vbo"));
        Assert.Null(OfflineFileRename.SuggestedSaveFileName("bad:name"));
    }
}
