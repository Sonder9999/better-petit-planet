using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BetterPetitPlanet.Automation.Modules.MapScanner;
using BetterPetitPlanet.Automation.Modules.MapScanner.Reconstruct;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Localization;

namespace BetterPetitPlanet.Automation.Modules.BlueprintGuide;

public sealed record LiveCacheLoadResult(
    BlueprintGrid LiveGrid, GameCacheFusionResult Fused, IslandDiagnosticsReport Diagnostics, DateTime SyncedAt);

public sealed class BlueprintGuideService(AppPathResolver paths, IConfigService config, ILocalizationService text)
{
    public string OutputDirectory => paths.DataPath("blueprint_guide");

    public IReadOnlyList<GameCacheSnapshot> DiscoverCacheSets(string? directory, CancellationToken stop = default)
    {
        IEnumerable<string> roots = string.IsNullOrWhiteSpace(directory)
            ? paths.GameCacheSearchRoots(config.Config.General.GameExecutablePath)
            : [paths.ResolveConfiguredPath(directory)];
        return GameCacheSnapshotService.DiscoverCacheSets(roots, null, stop);
    }

    public Task<BlueprintGrid> ImportAsync(string file, CancellationToken stop) =>
        Task.Run(() => PetitMakerBlueprintParser.ParseJSONFile(paths.ResolveConfiguredPath(file)), stop);

    public Task<LiveCacheLoadResult> LoadLiveCacheAsync(GameCacheSnapshot selected, CancellationToken stop) =>
        Task.Run(async () =>
        {
            // Keep a single private working copy per load, even during long watch sessions.
            string scratch = paths.CachePath($"blueprint_guide/{Guid.NewGuid():N}");
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    stop.ThrowIfCancellationRequested();
                    try
                    {
                        var snapshot = GameCacheSnapshotService.SyncSelectedSnapshot(scratch, selected, stop);
                        var fused = GameCacheTerrainFuser.Reconstruct(snapshot, 32, stop, liveGuide: true);
                        var report = IslandTerrainDiagnostics.Analyze(fused);
                        stop.ThrowIfCancellationRequested();
                        return new LiveCacheLoadResult(PetitMakerBlueprintParser.FromLiveCache(fused, report),
                            fused, report, DateTime.Now);
                    }
                    catch (IOException) when (attempt < 3)
                    {
                        await Task.Delay(180, stop).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning("BlueprintSnapshotCleanup {0}", error.GetType().Name);
                }
            }
        }, stop);

    // One pending signal is enough. Re-read the latest files after a quiet period, including
    // changes that arrive while the previous snapshot is still being reconstructed.
    public async IAsyncEnumerable<GameCacheSnapshot> WatchAsync(
        GameCacheSnapshot selected, [EnumeratorCancellation] CancellationToken stop)
    {
        var changes = Channel.CreateBounded<bool>(1);
        string prefix = selected.MapKey.Prefix;
        using var nav = Watch(Path.GetDirectoryName(selected.NavmeshPath)!, $"navmesh_{prefix}_*.nav");
        using var layers = Watch(Path.GetDirectoryName(selected.LayerPaths.Values.First())!, $"{prefix}_*.bin");
        yield return selected;
        while (await changes.Reader.WaitToReadAsync(stop).ConfigureAwait(false))
        {
            do
            {
                changes.Reader.TryRead(out _);
                await Task.Delay(500, stop).ConfigureAwait(false);
            } while (changes.Reader.TryPeek(out _));
            yield return selected;
        }

        FileSystemWatcher Watch(string directory, string filter)
        {
            var watcher = new FileSystemWatcher(directory, filter)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed;
            watcher.Deleted += Changed;
            watcher.Error += (_, e) => changes.Writer.TryComplete(e.GetException());
            try
            {
                watcher.EnableRaisingEvents = true;
                return watcher;
            }
            catch
            {
                watcher.Dispose();
                throw;
            }
        }

        void Changed(object sender, FileSystemEventArgs args) => changes.Writer.TryWrite(true);
    }

    public Task ExportPetitMakerJSONAsync(LiveCacheLoadResult live, string file, bool includeFootprints,
        CancellationToken stop) => Task.Run(async () =>
    {
        string output = paths.ResolveConfiguredPath(file);
        if (!string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("BlueprintJSONRequired");
        var payload = PetitMakerCacheExporter.BuildSavePayload(live.Fused, live.Diagnostics, text, includeFootprints);
        string json = PetitMakerExporter.SerializeSaveToJSON(payload);
        stop.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string staging = output + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(staging, json, stop).ConfigureAwait(false);
            File.Move(staging, output, overwrite: true);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }, stop);
}
