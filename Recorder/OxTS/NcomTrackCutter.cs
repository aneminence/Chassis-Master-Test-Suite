using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;
using System.IO;

namespace Chassis_Master_Test_Suite.Recorder.OxTS;

/// <summary>
/// Cuts standalone .ncom files by keeping the original 72-byte packets that
/// produced the samples shown on the curves.
/// </summary>
public static class NcomTrackCutter
{
    public static OfflineCutSession Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var pairs = MapPacketsToSamples(bytes, packetTimesNs: null);
        if (pairs.Count == 0)
            throw new InvalidOperationException("The NCOM file has no usable samples.");

        var samples = SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(pairs.Select(p => p.Sample).ToList())).ToList();
        if (samples.Count != pairs.Count)
            throw new InvalidOperationException("NCOM enrichment changed the sample count.");

        var columns = samples[0].Channels.Keys.ToList();
        if (!columns.Contains(ChannelIds.SlopePct, StringComparer.OrdinalIgnoreCase))
            columns.Add(ChannelIds.SlopePct);

        return OfflineCutSession.ForNcom(
            path,
            samples,
            columns,
            pairs.Select(p => p.Packet).ToList());
    }

    public static void Export(OfflineCutSession session, string path)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Format != OfflineCutFormat.Ncom)
            throw new InvalidOperationException("Not an NCOM cut session.");
        if (session.BinaryPayloads.Count < 2)
            throw new InvalidOperationException("An NCOM track needs at least two points.");

        using var fs = File.Create(path);
        foreach (var packet in session.BinaryPayloads)
            fs.Write(packet, 0, packet.Length);
    }

    public readonly record struct PacketSample(byte[] Packet, VehicleSample Sample, long? TimePrefixNs);

    public static List<PacketSample> MapPacketsToSamples(
        ReadOnlySpan<byte> buffer,
        IReadOnlyList<long?>? packetTimesNs)
    {
        var measurements = new List<NcomMeasurement>();
        var packets = new List<(byte[] Packet, long? TimeNs)>();
        var seq = 0;
        var i = 0;
        var timeIndex = 0;

        while (i + NcomDecoder.PacketLength <= buffer.Length)
        {
            if (buffer[i] != NcomDecoder.SyncByte)
            {
                i++;
                continue;
            }

            long? t = null;
            if (packetTimesNs is not null && timeIndex < packetTimesNs.Count)
                t = packetTimesNs[timeIndex];

            var packet = buffer.Slice(i, NcomDecoder.PacketLength).ToArray();
            if (NcomDecoder.TryDecode(packet, seq, t, out var m) && m is not null)
            {
                measurements.Add(m);
                packets.Add((packet, t));
            }

            seq++;
            timeIndex++;
            i += NcomDecoder.PacketLength;
        }

        return ToSamplePairs(measurements, packets);
    }

    public static List<PacketSample> MapFramedPacketsToSamples(
        IReadOnlyList<XcomPacket> dataPackets)
    {
        var measurements = new List<NcomMeasurement>();
        var packets = new List<(byte[] Packet, long? TimeNs)>();
        long seq = 0;
        foreach (var dataPacket in dataPackets)
        {
            var payload = dataPacket.Payload;
            if (payload.Length < NcomDecoder.PacketLength)
                continue;
            for (var off = 0; off + NcomDecoder.PacketLength <= payload.Length; off += NcomDecoder.PacketLength)
            {
                if (payload[off] != NcomDecoder.SyncByte)
                    break;
                var slice = payload.AsSpan(off, NcomDecoder.PacketLength).ToArray();
                if (NcomDecoder.TryDecode(slice, seq, dataPacket.TimePrefixNs, out var m) && m is not null)
                {
                    measurements.Add(m);
                    // Keep the whole XCOM codec payload for this data packet when 1:1;
                    // for multi-NCOM payloads keep the individual 72-byte frame as export unit
                    // and clear time prefix duplication by only attaching prefix on first frame.
                    packets.Add((slice, off == 0 ? dataPacket.TimePrefixNs : null));
                }
                seq++;
            }
        }

        return ToSamplePairs(measurements, packets);
    }

    public static List<PacketSample> MapRcomPacketsToSamples(XcomStream stream)
    {
        var pairs = new List<PacketSample>();
        long seq = 0;
        foreach (var pkt in stream.DataPackets)
        {
            if (pkt.Payload.Length < 2 || pkt.Payload[0] != RcomDecoder.SyncByte)
                continue;
            if (pkt.Payload[1] != RcomDecoder.TypeExtendedRange)
                continue;
            var decoded = RcomDecoder.DecodeFramedPackets(new[] { pkt.Payload });
            if (decoded.ExtendedRanges.Count == 0)
                continue;
            var er = decoded.ExtendedRanges[0];
            var sample = XcomImporter.ToRcomSample(er, seq++, pkt.TimePrefixNs);
            pairs.Add(new PacketSample(pkt.Payload, sample, pkt.TimePrefixNs));
        }
        return pairs;
    }

    private static List<PacketSample> ToSamplePairs(
        List<NcomMeasurement> measurements,
        List<(byte[] Packet, long? TimeNs)> packets)
    {
        if (measurements.Count != packets.Count)
            throw new InvalidOperationException("NCOM measurement/packet mismatch.");

        var timestamps = NcomTime.AssignUnixTimestamps(measurements);
        var list = new List<PacketSample>();
        long sampleSeq = 0;
        for (var mi = 0; mi < measurements.Count; mi++)
        {
            var m = measurements[mi];
            if (!m.IsKinematicsValid && !m.IsImuValid)
                continue;
            var sample = XcomImporter.ToNcomSample(m, timestamps[mi], sampleSeq++);
            list.Add(new PacketSample(packets[mi].Packet, sample, packets[mi].TimeNs));
        }
        return list;
    }
}
