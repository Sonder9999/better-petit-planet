using System.Diagnostics;
using System.Text.Json;
using BetterPetitPlanet.Automation.Modules.MapScanner.Reconstruct;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public sealed record CacheExportReport(IslandDiagnosticsReport Diagnostics, string DirectoryPath,
    string DiagnosticsImagePath, string DiagnosticsJSONPath, string TerrainPreviewPath, string PetitMakerSavePath);

public sealed partial class MapScannerPipeline
{
    // Session preference. The development flag still gates both entry points.
    public bool UseCacheDuringScan { get; set; } = true;

    public Task<CacheExportReport> ExportFromGameCacheAsync(bool includeFootprints, CancellationToken stop = default) =>
        ExportCacheAsync(paths.GameCacheSearchRoots(config.Config.General.GameExecutablePath), includeFootprints, stop);

    internal Task<CacheExportReport> ExportCacheAsync(IEnumerable<string> roots, bool includeFootprints, CancellationToken stop)
    {
        if (!IsDevCacheFusionEnabled)
            throw new InvalidOperationException("MapCacheDisabled");
        return Task.Run(() =>
        {
            var fused = LoadCache(roots, 32, stop);
            var diagnostics = IslandTerrainDiagnostics.Analyze(fused);
            stop.ThrowIfCancellationRequested();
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
                stop.ThrowIfCancellationRequested();
                var payload = PetitMakerCacheExporter.BuildSavePayload(fused, diagnostics, _localization, includeFootprints);
                File.WriteAllText(Path.Combine(staging, save), PetitMakerExporter.SerializeSaveToJSON(payload));
                File.WriteAllText(Path.Combine(staging, report), JsonSerializer.Serialize(diagnostics, OutputJSON));
                stop.ThrowIfCancellationRequested();
                Directory.Move(staging, output);
                return new CacheExportReport(diagnostics, output, Path.Combine(output, map), Path.Combine(output, report),
                    Path.Combine(output, preview), Path.Combine(output, save));
            }
            finally { CleanupStaging(staging); }
        }, stop);
    }

    private GameCacheFusionResult LoadCache(IEnumerable<string> roots, int cellPx, CancellationToken stop)
    {
        var snapshot = GameCacheSnapshotService.SyncReadOnlySnapshot(CacheDirectory, roots, null, stop);
        return GameCacheTerrainFuser.Reconstruct(snapshot, cellPx, stop);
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
