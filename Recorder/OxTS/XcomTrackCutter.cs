using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;
using System.IO;
using System.Text;

namespace Chassis_Master_Test_Suite.Recorder.OxTS;

/// <summary>
/// Builds an offline cut session for one XCOM logical stream and exports a
/// single-stream .xcom containing BOS/aux/footer plus the kept data packets.
/// </summary>
public static class XcomTrackCutter
{
    public static OfflineCutSession Load(string physicalPath, uint streamSerial, XcomStreamKind kind)
    {
        var xcom = XcomContainerReader.ReadFile(physicalPath);
        var stream = xcom.Streams.FirstOrDefault(s => s.Serial == streamSerial && s.Kind == kind)
            ?? xcom.Streams.FirstOrDefault(s => s.Serial == streamSerial)
            ?? throw new InvalidOperationException($"XCOM stream s{streamSerial} was not found.");

        List<NcomTrackCutter.PacketSample> pairs = kind switch
        {
            XcomStreamKind.Ncom => NcomTrackCutter.MapFramedPacketsToSamples(stream.DataPackets.ToList()),
            XcomStreamKind.Rcom => NcomTrackCutter.MapRcomPacketsToSamples(stream),
            _ => throw new InvalidOperationException($"Cutting XCOM kind {kind} is not supported.")
        };
        if (pairs.Count == 0)
            throw new InvalidOperationException("The XCOM stream has no usable samples.");

        var samples = SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(pairs.Select(p => p.Sample).ToList())).ToList();
        if (samples.Count != pairs.Count)
            throw new InvalidOperationException("XCOM enrichment changed the sample count.");

        var columns = samples[0].Channels.Keys.ToList();
        if (!columns.Contains(ChannelIds.SlopePct, StringComparer.OrdinalIgnoreCase))
            columns.Add(ChannelIds.SlopePct);

        var aux = stream.AuxHeaders.Select(p => p.Payload).ToList();
        var footer = stream.Packets.LastOrDefault(p => p.Kind == XcomPacketKind.Footer)?.Payload;
        var virtualPath = $"{physicalPath}#{stream.Serial}-{stream.Kind}";

        return OfflineCutSession.ForXcom(
            physicalPath,
            virtualPath,
            samples,
            columns,
            pairs.Select(p => p.Packet).ToList(),
            pairs.Select(p => p.TimePrefixNs).ToList(),
            stream.BosText,
            aux,
            footer,
            stream.Serial,
            stream.Kind);
    }

    public static bool TryParseVirtualPath(string pathOrVirtual, out string physicalPath, out uint serial, out XcomStreamKind kind)
    {
        physicalPath = pathOrVirtual;
        serial = 0;
        kind = XcomStreamKind.Unknown;
        var hash = pathOrVirtual.LastIndexOf('#');
        if (hash <= 0 || hash >= pathOrVirtual.Length - 1)
            return false;
        physicalPath = pathOrVirtual[..hash];
        var meta = pathOrVirtual[(hash + 1)..];
        var dash = meta.IndexOf('-');
        if (dash <= 0)
            return false;
        if (!uint.TryParse(meta[..dash], out serial))
            return false;
        if (!Enum.TryParse(meta[(dash + 1)..], ignoreCase: true, out kind))
            return false;
        return File.Exists(physicalPath);
    }

    public static void Export(OfflineCutSession session, string path)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Format != OfflineCutFormat.Xcom)
            throw new InvalidOperationException("Not an XCOM cut session.");
        if (session.XcomBosText is null)
            throw new InvalidOperationException("XCOM BOS header is missing.");
        if (session.BinaryPayloads.Count < 2)
            throw new InvalidOperationException("An XCOM track needs at least two points.");

        var data = new List<(byte[] CodecPayload, long? TimePrefixNs, long GranuleNs)>(session.BinaryPayloads.Count);
        for (var i = 0; i < session.BinaryPayloads.Count; i++)
        {
            var timeNs = session.XcomTimePrefixes[i];
            var granule = timeNs ?? -1;
            data.Add((session.BinaryPayloads[i], timeNs, granule));
        }

        var footer = session.XcomFooterPayload;
        if (footer is null)
        {
            var label = session.XcomStreamKind == XcomStreamKind.Rcom ? "[OxTS-RCom]" : "[OxTS-NCom]";
            footer = Encoding.ASCII.GetBytes(label);
        }

        XcomContainerWriter.WriteFile(
            path,
            session.XcomSerial,
            session.XcomBosText,
            session.XcomAuxPayloads,
            data,
            footer);
    }
}
