using System.Diagnostics;
using System.Text.Json;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.IslandCache;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public sealed record CacheExportReport(IslandDiagnosticsReport Diagnostics, string DirectoryPath,
    string DiagnosticsImagePath, string DiagnosticsJSONPath, string TerrainPreviewPath, string PetitMakerSavePath, Guid RevisionId);

public sealed partial class MapScannerPipeline
{
    public bool UseCacheDuringScan { get; set; } = true;

    private RevisionBinding? BindForScan(MapScannerConfig settings, CancellationToken stop)
    {
        if (!UseCacheDuringScan || !settings.EnableChunkGridRectification || !cache.HasConsent)
            return null;
        try { return new RevisionBinding(cache, stop); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or OverflowException or OpenCVException)
        {
            Trace.TraceWarning("MapCacheFusionUnavailable ErrorType={0}", error.GetType().Name);
            return null;
        }
    }

    public Task<CacheExportReport> ExportFromGameCacheAsync(bool includeFootprints, CancellationToken stop = default) =>
        Task.Run(() =>
        {
            using var binding = new RevisionBinding(cache, stop);
            var revision = binding.Revision;
            var fused = revision.FusedTerrain;
            var diagnostics = revision.Diagnostics;
            binding.Token.ThrowIfCancellationRequested();
            string id = NewId();
            string output = Path.Combine(ExportDirectory, id);
            string staging = Path.Combine(ExportDirectory, ".pending-" + id);
            const string map = "cache_diagnostics_map.png", preview = "cache_terrain_preview.png";
            const string report = "cache_diagnostics_report.json", save = "cache_petitmaker_save.json";
            Directory.CreateDirectory(staging);
            try
            {
                using var image = IslandDiagnosticsRenderer.RenderDiagnosticsMap(fused, diagnostics);
                using var terrain = MapTerrainModeler.RenderModelPreview(fused.Model, scale: 6);
                WritePNG(Path.Combine(staging, map), image);
                WritePNG(Path.Combine(staging, preview), terrain);
                binding.Token.ThrowIfCancellationRequested();
                var payload = PetitMakerCacheExporter.BuildSavePayload(fused, diagnostics, _localization, includeFootprints);
                File.WriteAllText(Path.Combine(staging, save), PetitMakerExporter.SerializeSaveToJSON(payload));
                File.WriteAllText(Path.Combine(staging, report), JsonSerializer.Serialize(diagnostics, OutputJSON));
                binding.Token.ThrowIfCancellationRequested();
                cache.Publish(revision.RevisionId, () => Directory.Move(staging, output));
                return new CacheExportReport(diagnostics, output, Path.Combine(output, map), Path.Combine(output, report),
                    Path.Combine(output, preview), Path.Combine(output, save), revision.RevisionId);
            }
            finally { CleanupStaging(staging); }
        }, stop);

    // A scan may spend minutes capturing tiles. Never align those tiles to a later island revision.
    private sealed class RevisionBinding : IDisposable
    {
        private readonly IIslandCacheSession _session;
        private readonly CancellationTokenSource _lifetime;
        private bool _disposed;
        public MapRevision Revision { get; }
        public CancellationToken Token => _lifetime.Token;

        public RevisionBinding(IIslandCacheSession session, CancellationToken stop)
        {
            _session = session;
            Revision = session.Load(null, stop);
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
            session.Changed += CheckRevision;
            CheckRevision(session.State);
        }

        private void CheckRevision(IslandCacheState state)
        {
            if (_session.IsCurrent(Revision.RevisionId)) return;
            lock (_lifetime)
            {
                if (!_disposed) _lifetime.Cancel();
            }
        }

        public void Dispose()
        {
            _session.Changed -= CheckRevision;
            lock (_lifetime)
            {
                _disposed = true;
                _lifetime.Dispose();
            }
        }
    }

    private static void CleanupStaging(string staging)
    {
        if (Directory.Exists(staging))
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(staging))
                    File.Delete(file);
                Directory.Delete(staging);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("MapExportCleanupFailed ErrorType={0}", error.GetType().Name);
            }
        }
    }
}
