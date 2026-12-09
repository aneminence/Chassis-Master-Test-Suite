using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Chassis_Master_Test_Suite.Recorder.OxTS;

/// <summary>
/// Writes a minimal valid single-stream OxTS XCOM (Ogg-like) container.
/// Page CRC uses the standard Ogg CRC32 polynomial.
/// </summary>
public static class XcomContainerWriter
{
    public static void WriteFile(
        string path,
        uint serial,
        string bosText,
        IReadOnlyList<byte[]> auxPayloads,
        IReadOnlyList<(byte[] CodecPayload, long? TimePrefixNs, long GranuleNs)> dataPackets,
        byte[]? footerPayload)
    {
        using var fs = File.Create(path);
        Write(fs, serial, bosText, auxPayloads, dataPackets, footerPayload);
    }

    public static void Write(
        Stream stream,
        uint serial,
        string bosText,
        IReadOnlyList<byte[]> auxPayloads,
        IReadOnlyList<(byte[] CodecPayload, long? TimePrefixNs, long GranuleNs)> dataPackets,
        byte[]? footerPayload)
    {
        uint pageSeq = 0;
        // BOS page
        WritePage(stream, serial, pageSeq++, headerType: 0x02, granule: -1, Encoding.ASCII.GetBytes(bosText));

        foreach (var aux in auxPayloads)
            WritePage(stream, serial, pageSeq++, headerType: 0x00, granule: -1, aux);

        for (var i = 0; i < dataPackets.Count; i++)
        {
            var (codec, timeNs, granule) = dataPackets[i];
            byte[] body;
            if (timeNs is long ns)
            {
                body = new byte[8 + codec.Length];
                BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(0, 8), ns);
                codec.CopyTo(body, 8);
            }
            else
            {
                body = codec;
            }

            var isLastData = i == dataPackets.Count - 1 && footerPayload is null;
            var headerType = (byte)(isLastData ? 0x04 : 0x00);
            WritePage(stream, serial, pageSeq++, headerType, granule, body);
        }

        if (footerPayload is not null)
            WritePage(stream, serial, pageSeq, headerType: 0x04, granule: -1, footerPayload);
    }

    private static void WritePage(
        Stream stream,
        uint serial,
        uint pageSequence,
        byte headerType,
        long granule,
        byte[] packetBody)
    {
        // Split body into <=255 byte segments.
        var lacing = new List<byte>();
        var offset = 0;
        while (offset < packetBody.Length)
        {
            var remaining = packetBody.Length - offset;
            var seg = Math.Min(255, remaining);
            lacing.Add((byte)seg);
            offset += seg;
            if (seg < 255)
                break;
        }
        if (packetBody.Length == 0)
            lacing.Add(0);
        // If body length is multiple of 255, Ogg needs a trailing 0 lacing to end the packet.
        else if (packetBody.Length % 255 == 0)
            lacing.Add(0);

        if (lacing.Count > 255)
            throw new InvalidOperationException("Packet too large for a single XCOM page.");

        var headerLen = 27 + lacing.Count;
        var page = new byte[headerLen + packetBody.Length];
        page[0] = (byte)'O';
        page[1] = (byte)'g';
        page[2] = (byte)'g';
        page[3] = (byte)'S';
        page[4] = 0; // version
        page[5] = headerType;
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6, 8), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14, 4), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18, 4), pageSequence);
        // CRC left zero for computation
        page[26] = (byte)lacing.Count;
        for (var i = 0; i < lacing.Count; i++)
            page[27 + i] = lacing[i];
        Buffer.BlockCopy(packetBody, 0, page, headerLen, packetBody.Length);

        var crc = ComputeOggCrc(page);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22, 4), crc);
        stream.Write(page);
    }

    /// <summary>Ogg CRC32 with polynomial 0x04C11DB7, reflected init/xor as used by Ogg.</summary>
    public static uint ComputeOggCrc(ReadOnlySpan<byte> page)
    {
        // Standard Ogg implementation uses a lookup table over the page with CRC field zeroed.
        EnsureTable();
        uint crc = 0;
        for (var i = 0; i < page.Length; i++)
        {
            // Bytes 22..25 are the CRC field and must be zero during calculation.
            var b = (i >= 22 && i <= 25) ? (byte)0 : page[i];
            crc = (crc << 8) ^ _oggCrcTable![((crc >> 24) & 0xFF) ^ b];
        }
        return crc;
    }

    private static uint[]? _oggCrcTable;
    private static void EnsureTable()
    {
        if (_oggCrcTable is not null)
            return;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint r = i << 24;
            for (var j = 0; j < 8; j++)
                r = (r & 0x80000000u) != 0 ? (r << 1) ^ 0x04C11DB7u : (r << 1);
            table[i] = r;
        }
        _oggCrcTable = table;
    }
}
