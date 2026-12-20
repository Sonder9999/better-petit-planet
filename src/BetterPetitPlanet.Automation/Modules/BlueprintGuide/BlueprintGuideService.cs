using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BetterPetitPlanet.Automation.Modules.MapScanner;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Localization;

namespace BetterPetitPlanet.Automation.Modules.BlueprintGuide;

public sealed record LiveCacheLoadResult(
    BlueprintGrid LiveGrid, GameCacheFusionResult Fused, IslandDiagnosticsReport Diagnostics, DateTime SyncedAt, Guid RevisionId);

public sealed class BlueprintGuideService(AppPathResolver paths, IIslandCacheSession cache, ILocalizationService text)
{
    public string OutputDirectory => paths.DataPath("blueprint_guide");

    public IReadOnlyList<GameCacheSnapshot> DiscoverCacheSets(string? directory, CancellationToken stop = default) =>
        cache.Discover(directory, stop);

    public Task<BlueprintGrid> ImportAsync(string file, CancellationToken stop) =>
        Task.Run(() => PetitMakerBlueprintParser.ParseJSONFile(paths.ResolveConfiguredPath(file)), stop);

    public LiveCacheLoadResult FromRevision(MapRevision revision)
    {
        var grid = PetitMakerBlueprintParser.FromLiveCache(revision.FusedTerrain, revision.Diagnostics);
        return new LiveCacheLoadResult(grid, revision.FusedTerrain, revision.Diagnostics, DateTime.Now, revision.RevisionId);
    }

    public Task<LiveCacheLoadResult> LoadLiveCacheAsync(GameCacheSnapshot selected, CancellationToken stop) =>
        Task.Run(() =>
        {
            var revision = cache.Load(selected, stop);
            var grid = PetitMakerBlueprintParser.FromLiveCache(revision.FusedTerrain, revision.Diagnostics);
            stop.ThrowIfCancellationRequested();
            if (!cache.IsCurrent(revision.RevisionId))
                throw new InvalidOperationException("MapRevisionStale");
            return new LiveCacheLoadResult(grid, revision.FusedTerrain, revision.Diagnostics, DateTime.Now, revision.RevisionId);
        }, stop);

    public async IAsyncEnumerable<GameCacheSnapshot> WatchAsync(
        GameCacheSnapshot selected, [EnumeratorCancellation] CancellationToken stop)
    {
        var changes = Channel.CreateBounded<bool>(1);
        cache.Changed += OnChanged;
        try
        {
            yield return selected;
            await foreach (var _ in changes.Reader.ReadAllAsync(stop).ConfigureAwait(false))
                yield return selected;
        }
        finally { cache.Changed -= OnChanged; }

        void OnChanged(IslandCacheState state)
        {
            if (state == IslandCacheState.Stale)
                changes.Writer.TryWrite(true);
            else if (state is IslandCacheState.Failed or IslandCacheState.ConsentRequired)
                changes.Writer.TryComplete(new InvalidOperationException("IslandCacheWatchUnavailable"));
        }
    }

    public Task ExportPetitMakerJSONAsync(LiveCacheLoadResult live, string file, bool includeFootprints,
        CancellationToken stop) => Task.Run(async () =>
    {
        var revision = cache.Current;
        if (revision is null || revision.RevisionId != live.RevisionId)
            throw new InvalidOperationException("MapRevisionStale");
        string output = paths.ResolveConfiguredPath(file);
        if (!string.Equals(Path.GetExtension(output), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("BlueprintJSONRequired");
        var payload = PetitMakerCacheExporter.BuildSavePayload(revision.FusedTerrain, revision.Diagnostics, text, includeFootprints);
        string json = PetitMakerExporter.SerializeSaveToJSON(payload);
        stop.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string staging = output + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(staging, json, stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            cache.Publish(live.RevisionId, () => File.Move(staging, output, overwrite: true));
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }, stop);
}
