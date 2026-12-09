using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Recorder;
using Chassis_Master_Test_Suite.Recorder.OxTS;
using System.Text;

namespace ChassisMasterTestSuite.Tests;

public sealed class OfflineTrackCutterTests
{
    private static string Fixture(string relative) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", relative);

    [Fact]
    public void TrackCutRange_BeforeAndAfter_MatchKmlSemantics()
    {
        var before = TrackCutRange.Resolve(6, KmlCutMode.BeforeCursor, 2);
        Assert.Equal(2, before.Start);
        Assert.Equal(4, before.Count);

        var after = TrackCutRange.Resolve(6, KmlCutMode.AfterCursor, 3);
        Assert.Equal(0, after.Start);
        Assert.Equal(4, after.Count);
    }

    [Fact]
    public void Vbo_CutBefore_PreservesHeaderAndSlicesRows()
    {
        var source = Fixture("gspot-g4-mini.vbo");
        var prepared = VboTrackCutter.Load(source);
        Assert.Equal(3, prepared.Session.WorkingSamples.Count);

        prepared.Session.AddMark(1);
        prepared.Session.Cut(KmlCutMode.BeforeCursor);
        Assert.Equal(2, prepared.Session.WorkingSamples.Count);
        Assert.True(prepared.Session.IsDirty);

        var outPath = Path.Combine(Path.GetTempPath(), $"cmts-vbo-cut-{Guid.NewGuid():N}.vbo");
        try
        {
            VboTrackCutter.Export(prepared.Session, outPath);
            var original = File.ReadAllText(source);
            var exported = File.ReadAllText(outPath);
            Assert.Contains("[column names]", exported);
            Assert.Contains("[data]", exported);
            Assert.DoesNotContain("0.05 0 431.900", exported); // first row removed
            Assert.Contains("50.2 180.0 431.905", exported);
            Assert.Contains("100.0 90.0 431.910", exported);

            // Header sections before [data] are preserved as text.
            var originalHeader = original[..original.IndexOf("[data]", StringComparison.Ordinal)];
            var exportedHeader = exported[..exported.IndexOf("[data]", StringComparison.Ordinal)];
            Assert.Equal(Normalize(originalHeader), Normalize(exportedHeader));

            var reloaded = new VboReader(outPath).ReadAll();
            Assert.Equal(2, reloaded.Count);
            Assert.True(File.Exists(source));
        }
        finally
        {
            if (File.Exists(outPath)) File.Delete(outPath);
        }
    }

    [Fact]
    public void Ncom_CutAfter_WritesOriginalPacketBytes()
    {
        var source = Fixture(Path.Combine("oxts", "mobile-015.ncom"));
        var session = NcomTrackCutter.Load(source);
        Assert.True(session.WorkingSamples.Count > 10);

        var mark = Math.Min(5, session.WorkingSamples.Count - 1);
        session.AddMark(mark);
        session.Cut(KmlCutMode.AfterCursor);
        Assert.Equal(mark + 1, session.WorkingSamples.Count);

        var outPath = Path.Combine(Path.GetTempPath(), $"cmts-ncom-cut-{Guid.NewGuid():N}.ncom");
        try
        {
            NcomTrackCutter.Export(session, outPath);
            var bytes = File.ReadAllBytes(outPath);
            Assert.Equal(session.BinaryPayloads.Count * NcomDecoder.PacketLength, bytes.Length);
            Assert.Equal(0xE7, bytes[0]);

            // Exported packets are byte-identical to the kept source packets.
            for (var i = 0; i < session.BinaryPayloads.Count; i++)
            {
                var expected = session.BinaryPayloads[i];
                Assert.Equal(expected, bytes.AsSpan(i * NcomDecoder.PacketLength, NcomDecoder.PacketLength).ToArray());
            }

            var reloaded = NcomTrackCutter.Load(outPath);
            Assert.Equal(session.WorkingSamples.Count, reloaded.WorkingSamples.Count);
        }
        finally
        {
            if (File.Exists(outPath)) File.Delete(outPath);
        }
    }

    [Fact]
    public void Xcom_CutBefore_WritesReadableSingleStream()
    {
        var source = Fixture(Path.Combine("oxts", "mobile-015.xcom"));
        var imported = XcomImporter.ImportFile(source);
        var hunter = imported.Tracks.Single(t => t.Kind == XcomStreamKind.Ncom && t.StreamSerial == 2);
        var session = XcomTrackCutter.Load(source, hunter.StreamSerial, hunter.Kind);
        Assert.True(session.WorkingSamples.Count > 20);

        session.AddMark(10);
        session.Cut(KmlCutMode.BeforeCursor);
        Assert.Equal(session.WorkingSamples.Count, session.BinaryPayloads.Count);
        Assert.True(session.WorkingSamples.Count >= 2);

        var outPath = Path.Combine(Path.GetTempPath(), $"cmts-xcom-cut-{Guid.NewGuid():N}.xcom");
        try
        {
            XcomTrackCutter.Export(session, outPath);
            Assert.True(new FileInfo(outPath).Length > 100);
            var reparsed = XcomContainerReader.ReadFile(outPath);
            Assert.Contains(reparsed.Streams, s => s.Kind == XcomStreamKind.Ncom);
            var stream = reparsed.Streams.Single(s => s.Kind == XcomStreamKind.Ncom);
            Assert.True(stream.DataPackets.Count() >= 2);
            Assert.False(string.IsNullOrWhiteSpace(stream.BosText));

            var reloaded = XcomTrackCutter.Load(outPath, stream.Serial, stream.Kind);
            Assert.Equal(session.WorkingSamples.Count, reloaded.WorkingSamples.Count);
        }
        finally
        {
            if (File.Exists(outPath)) File.Delete(outPath);
        }
    }

    [Fact]
    public void OfflineCutSession_RejectsCutLeavingFewerThanTwoPoints()
    {
        var source = Fixture("gspot-g4-mini.vbo");
        var prepared = VboTrackCutter.Load(source);
        prepared.Session.AddMark(2); // last point
        Assert.Throws<InvalidOperationException>(() => prepared.Session.Cut(KmlCutMode.BeforeCursor));
    }

    private static string Normalize(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
}
