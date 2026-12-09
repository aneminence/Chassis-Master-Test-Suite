using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Session;
using System.IO;
using System.Text;

namespace Chassis_Master_Test_Suite.Recorder;

/// <summary>
/// Prepares a VBO cut session that retains original data-row text, and exports
/// a new file with the original header sections plus the kept rows only.
/// </summary>
public static class VboTrackCutter
{
    public sealed class Prepared
    {
        public required OfflineCutSession Session { get; init; }
        public SessionMetadata? Metadata { get; init; }
    }

    public static Prepared Load(string path)
    {
        var reader = new VboReader(path);
        var mapped = reader.ReadAllMapped();
        if (mapped.Count == 0)
            throw new InvalidOperationException("The VBO has no usable samples.");

        var samples = mapped.Select(m => m.Sample).ToList();
        var rawLines = mapped.Select(m => m.RawDataLine).ToList();

        if (reader.TreatTimestampsAsTimeOfDay && reader.FileCreatedLocal is DateTime created)
        {
            var local = DateTime.SpecifyKind(created, DateTimeKind.Unspecified);
            var offset = TimeZoneInfo.Local.GetUtcOffset(local);
            samples = VboTimestampSanitizer.ApplyFileCreatedDate(
                samples, new DateTimeOffset(local, offset)).ToList();
        }

        var enriched = SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(samples)).ToList();
        if (enriched.Count != rawLines.Count)
            throw new InvalidOperationException("VBO enrichment changed the sample count.");

        var columns = reader.Columns.Count > 0
            ? reader.Columns.ToList()
            : enriched[0].Channels.Keys.ToList();
        if (!columns.Contains(ChannelIds.SlopePct, StringComparer.OrdinalIgnoreCase))
            columns.Add(ChannelIds.SlopePct);

        var preamble = reader.HeaderTextThroughDataMarker;
        if (string.IsNullOrEmpty(preamble))
            throw new InvalidOperationException("VBO header through [data] could not be captured.");

        var session = OfflineCutSession.ForVbo(
            path, enriched, columns, preamble, reader.DetectedNewLine, rawLines);
        return new Prepared
        {
            Session = session,
            Metadata = reader.SessionData.Count > 0
                ? SessionMetadata.FromVboLines(reader.SessionData)
                : null
        };
    }

    public static void Export(OfflineCutSession session, string path)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Format != OfflineCutFormat.Vbo)
            throw new InvalidOperationException("Not a VBO cut session.");
        if (session.VboPreamble is null)
            throw new InvalidOperationException("VBO preamble is missing.");
        if (session.VboRawLines.Count < 2)
            throw new InvalidOperationException("A VBO track needs at least two points.");

        var nl = session.VboNewLine;
        var sb = new StringBuilder();
        sb.Append(session.VboPreamble);
        if (!session.VboPreamble.EndsWith(nl, StringComparison.Ordinal))
            sb.Append(nl);
        foreach (var line in session.VboRawLines)
        {
            sb.Append(line);
            sb.Append(nl);
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
