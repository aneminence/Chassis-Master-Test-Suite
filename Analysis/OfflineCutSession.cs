using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder.OxTS;

namespace Chassis_Master_Test_Suite.Analysis;

public enum OfflineCutFormat
{
    Vbo,
    Ncom,
    Xcom
}

public sealed record OfflineCutMark(Guid Id, int SampleIndex);

/// <summary>
/// In-memory cut session for VBO / NCOM / XCOM. Marks and cut modes match KML.
/// Raw payloads stay aligned with WorkingSamples so Save As can rewrite the original format.
/// </summary>
public sealed class OfflineCutSession
{
    private readonly List<OfflineCutMark> _marks = new();
    private List<VehicleSample> _samples;
    private List<string> _vboRawLines;
    private List<byte[]> _binaryPayloads;
    private List<long?> _xcomTimePrefixes;

    private OfflineCutSession(
        OfflineCutFormat format,
        string physicalSourcePath,
        string? virtualPath,
        List<VehicleSample> samples,
        IReadOnlyList<string> columns,
        string? vboPreamble,
        string vboNewLine,
        List<string>? vboRawLines,
        List<byte[]>? binaryPayloads,
        List<long?>? xcomTimePrefixes,
        string? xcomBosText,
        IReadOnlyList<byte[]>? xcomAuxPayloads,
        byte[]? xcomFooterPayload,
        uint xcomSerial,
        XcomStreamKind xcomStreamKind)
    {
        Format = format;
        PhysicalSourcePath = physicalSourcePath;
        VirtualPath = virtualPath;
        _samples = samples;
        Columns = columns.ToList();
        VboPreamble = vboPreamble;
        VboNewLine = vboNewLine;
        _vboRawLines = vboRawLines ?? new List<string>();
        _binaryPayloads = binaryPayloads ?? new List<byte[]>();
        _xcomTimePrefixes = xcomTimePrefixes ?? new List<long?>();
        XcomBosText = xcomBosText;
        XcomAuxPayloads = xcomAuxPayloads?.ToList() ?? new List<byte[]>();
        XcomFooterPayload = xcomFooterPayload;
        XcomSerial = xcomSerial;
        XcomStreamKind = xcomStreamKind;
    }

    public OfflineCutFormat Format { get; }
    public string PhysicalSourcePath { get; }
    public string? VirtualPath { get; }
    public IReadOnlyList<VehicleSample> WorkingSamples => _samples;
    public IReadOnlyList<string> Columns { get; private set; }
    public IReadOnlyList<OfflineCutMark> Marks => _marks;
    public Guid? SelectedMarkId { get; private set; }
    public bool IsDirty { get; private set; }

    public string? VboPreamble { get; }
    public string VboNewLine { get; }
    public IReadOnlyList<string> VboRawLines => _vboRawLines;
    public IReadOnlyList<byte[]> BinaryPayloads => _binaryPayloads;
    public IReadOnlyList<long?> XcomTimePrefixes => _xcomTimePrefixes;
    public string? XcomBosText { get; }
    public IReadOnlyList<byte[]> XcomAuxPayloads { get; }
    public byte[]? XcomFooterPayload { get; }
    public uint XcomSerial { get; }
    public XcomStreamKind XcomStreamKind { get; }

    public static OfflineCutSession ForVbo(
        string path,
        List<VehicleSample> samples,
        IReadOnlyList<string> columns,
        string preamble,
        string newLine,
        List<string> rawLines)
    {
        if (samples.Count != rawLines.Count)
            throw new ArgumentException("VBO sample/raw line counts must match.");
        return new OfflineCutSession(
            OfflineCutFormat.Vbo, path, null, samples, columns,
            preamble, newLine, rawLines, null, null,
            null, null, null, 0, XcomStreamKind.Unknown);
    }

    public static OfflineCutSession ForNcom(
        string path,
        List<VehicleSample> samples,
        IReadOnlyList<string> columns,
        List<byte[]> packets)
    {
        if (samples.Count != packets.Count)
            throw new ArgumentException("NCOM sample/packet counts must match.");
        return new OfflineCutSession(
            OfflineCutFormat.Ncom, path, null, samples, columns,
            null, "\n", null, packets, null,
            null, null, null, 0, XcomStreamKind.Ncom);
    }

    public static OfflineCutSession ForXcom(
        string physicalPath,
        string virtualPath,
        List<VehicleSample> samples,
        IReadOnlyList<string> columns,
        List<byte[]> payloads,
        List<long?> timePrefixes,
        string bosText,
        IReadOnlyList<byte[]> auxPayloads,
        byte[]? footerPayload,
        uint serial,
        XcomStreamKind kind)
    {
        if (samples.Count != payloads.Count || samples.Count != timePrefixes.Count)
            throw new ArgumentException("XCOM sample/payload counts must match.");
        return new OfflineCutSession(
            OfflineCutFormat.Xcom, physicalPath, virtualPath, samples, columns,
            null, "\n", null, payloads, timePrefixes,
            bosText, auxPayloads, footerPayload, serial, kind);
    }

    public OfflineCutMark AddMark(int sampleIndex)
    {
        if (_samples.Count == 0)
            throw new InvalidOperationException("The track is empty.");
        var mark = new OfflineCutMark(
            Guid.NewGuid(),
            Math.Clamp(sampleIndex, 0, _samples.Count - 1));
        _marks.Add(mark);
        SelectedMarkId = mark.Id;
        return mark;
    }

    public bool SelectMark(Guid id)
    {
        if (_marks.All(m => m.Id != id))
            return false;
        SelectedMarkId = id;
        return true;
    }

    public bool RemoveSelectedMark()
    {
        if (SelectedMarkId is not Guid id)
            return false;
        var removed = _marks.RemoveAll(m => m.Id == id) > 0;
        SelectedMarkId = _marks.LastOrDefault()?.Id;
        return removed;
    }

    public void Cut(KmlCutMode mode)
    {
        var selected = SelectedMarkId is Guid id
            ? _marks.FirstOrDefault(m => m.Id == id)
            : null;
        if (selected is null)
            throw new InvalidOperationException("Select a cut mark first.");

        var range = TrackCutRange.Resolve(_samples.Count, mode, selected.SampleIndex);
        ApplyRange(range.Start, range.Count);

        var cutIndex = selected.SampleIndex;
        if (mode == KmlCutMode.BeforeCursor)
        {
            _marks.RemoveAll(m => m.SampleIndex < cutIndex);
            for (var i = 0; i < _marks.Count; i++)
                _marks[i] = _marks[i] with { SampleIndex = _marks[i].SampleIndex - cutIndex };
        }
        else
        {
            _marks.RemoveAll(m => m.SampleIndex > cutIndex);
        }

        if (SelectedMarkId is Guid selectedId && _marks.All(m => m.Id != selectedId))
            SelectedMarkId = _marks.LastOrDefault()?.Id;
        IsDirty = true;
    }

    public void MarkSaved() => IsDirty = false;

    public void ReplaceWorkingData(
        List<VehicleSample> samples,
        IReadOnlyList<string> columns,
        List<string>? vboRawLines = null,
        List<byte[]>? binaryPayloads = null,
        List<long?>? xcomTimePrefixes = null)
    {
        _samples = samples ?? throw new ArgumentNullException(nameof(samples));
        Columns = columns.ToList();
        if (Format == OfflineCutFormat.Vbo)
        {
            _vboRawLines = vboRawLines ?? throw new ArgumentNullException(nameof(vboRawLines));
            if (_vboRawLines.Count != _samples.Count)
                throw new ArgumentException("VBO raw lines must match samples.");
        }
        else
        {
            _binaryPayloads = binaryPayloads ?? throw new ArgumentNullException(nameof(binaryPayloads));
            if (_binaryPayloads.Count != _samples.Count)
                throw new ArgumentException("Binary payloads must match samples.");
            if (Format == OfflineCutFormat.Xcom)
            {
                _xcomTimePrefixes = xcomTimePrefixes ?? throw new ArgumentNullException(nameof(xcomTimePrefixes));
                if (_xcomTimePrefixes.Count != _samples.Count)
                    throw new ArgumentException("XCOM time prefixes must match samples.");
            }
        }

        _marks.Clear();
        SelectedMarkId = null;
        IsDirty = false;
    }

    private void ApplyRange(int start, int count)
    {
        _samples = _samples.GetRange(start, count);
        if (Format == OfflineCutFormat.Vbo)
            _vboRawLines = _vboRawLines.GetRange(start, count);
        else
        {
            _binaryPayloads = _binaryPayloads.GetRange(start, count);
            if (Format == OfflineCutFormat.Xcom)
                _xcomTimePrefixes = _xcomTimePrefixes.GetRange(start, count);
        }
    }
}

/// <summary>Shared before/after mark index math used by KML and offline cutters.</summary>
public static class TrackCutRange
{
    public readonly record struct Range(int Start, int Count);

    public static Range Resolve(int sampleCount, KmlCutMode mode, int markIndex)
    {
        if (sampleCount < 2)
            throw new InvalidOperationException("The track has fewer than two points.");
        markIndex = Math.Clamp(markIndex, 0, sampleCount - 1);
        Range range = mode switch
        {
            KmlCutMode.BeforeCursor => new(markIndex, sampleCount - markIndex),
            KmlCutMode.AfterCursor => new(0, markIndex + 1),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        if (range.Count < 2)
            throw new InvalidOperationException("Cut would leave fewer than two track points.");
        return range;
    }
}
