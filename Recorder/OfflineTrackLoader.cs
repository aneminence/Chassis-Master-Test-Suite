using System.IO;
using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder.OxTS;
using Chassis_Master_Test_Suite.Session;

namespace Chassis_Master_Test_Suite.Recorder;

public sealed record LoadedOfflineTrack(
    string Path,
    string? Name,
    IReadOnlyList<VehicleSample> Samples,
    IReadOnlyList<string> Columns,
    KmlTrack? Kml = null,
    bool RememberColor = true,
    OfflineCutSession? CutSession = null,
    string? PreferredXAxis = null);

public sealed record OfflineTrackLoadResult(
    IReadOnlyList<LoadedOfflineTrack> Tracks,
    SessionMetadata? Metadata = null,
    string? Warning = null);

/// <summary>File parsing and enrichment only; never changes UI or session globals.</summary>
public static class OfflineTrackLoader
{
    public static OfflineTrackLoadResult Load(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".kml" or ".kmz")
        {
            var kml = KmlTrackImporter.ImportFile(path);
            var raw = KmlTrackImporter.ToVehicleSamples(kml);
            if (raw.Count == 0) return new(Array.Empty<LoadedOfflineTrack>());
            var samples = Enrich(raw);
            cancellationToken.ThrowIfCancellationRequested();
            return new(new[] { new LoadedOfflineTrack(path, kml.Name, samples,
                samples[0].Channels.Keys.ToList(), kml) });
        }
        if (ext is ".xcom" or ".ncom")
        {
            if (ext == ".ncom")
            {
                var session = NcomTrackCutter.Load(path);
                cancellationToken.ThrowIfCancellationRequested();
                return new(new[]
                {
                    new LoadedOfflineTrack(
                        path,
                        Path.GetFileName(path),
                        session.WorkingSamples.ToList(),
                        session.Columns.ToList(),
                        RememberColor: false,
                        CutSession: session)
                });
            }

            var imported = XcomImporter.ImportFile(path, cancellationToken);
            var tracks = new List<LoadedOfflineTrack>();
            foreach (var track in imported.Tracks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (track.Samples.Count == 0) continue;
                OfflineCutSession? cut = null;
                try
                {
                    cut = XcomTrackCutter.Load(path, track.StreamSerial, track.Kind);
                }
                catch
                {
                    // Still show the track even if a cut session cannot be built.
                    cut = null;
                }

                var samples = cut?.WorkingSamples.ToList() ?? Enrich(track.Samples).ToList();
                var columns = cut?.Columns.ToList() ?? Columns(track.ColumnNames, samples);
                var virtualPath = $"{path}#{track.StreamSerial}-{track.Kind}";
                tracks.Add(new(virtualPath, track.DisplayName, samples, columns,
                    RememberColor: false, CutSession: cut));
            }
            return new(tracks, Warning: tracks.Count == 0
                ? $"XCOM has no usable samples:\n{path}\n\n{imported.Summary}" : null);
        }

        if (ext == ".csv")
        {
            if (!SimulatorTelemetryImporter.LooksLikeSimulatorTelemetry(path))
            {
                return new(
                    Array.Empty<LoadedOfflineTrack>(),
                    Warning: $"CSV is not a CMTS simulator telemetry.csv:\n{path}");
            }

            var sim = SimulatorTelemetryImporter.ImportFile(path, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new(
                new[]
                {
                    new LoadedOfflineTrack(
                        path,
                        sim.DisplayName,
                        sim.Samples,
                        sim.Columns.ToList(),
                        PreferredXAxis: ChannelIds.ElapsedTest)
                },
                sim.Metadata,
                sim.Warning);
        }

        try
        {
            var prepared = VboTrackCutter.Load(path);
            cancellationToken.ThrowIfCancellationRequested();
            return new(
                new[]
                {
                    new LoadedOfflineTrack(
                        path,
                        null,
                        prepared.Session.WorkingSamples.ToList(),
                        prepared.Session.Columns.ToList(),
                        CutSession: prepared.Session)
                },
                prepared.Metadata);
        }
        catch (InvalidOperationException)
        {
            return new(Array.Empty<LoadedOfflineTrack>());
        }
    }

    private static IReadOnlyList<VehicleSample> Enrich(IReadOnlyList<VehicleSample> samples) =>
        SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(samples));

    private static List<string> Columns(IReadOnlyList<string> source, IReadOnlyList<VehicleSample> samples)
    {
        var columns = source.Count > 0 ? source.ToList() : samples[0].Channels.Keys.ToList();
        if (!columns.Contains(ChannelIds.SlopePct, StringComparer.OrdinalIgnoreCase))
            columns.Add(ChannelIds.SlopePct);
        return columns;
    }
}
