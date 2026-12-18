using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

namespace BetterPetitPlanet.GameTask.AutoFishing;

internal sealed class FishingPatrolMap(INavGridProvider grid, DateTime? lastWriteUtc) : INavMapSource
{
    private string MapId => grid.Metadata.Key.Id;
    public string Label => $"{MapId} · {lastWriteUtc?.ToLocalTime():MM-dd HH:mm}";

    public static async Task<FishingPatrolMap> ReadAsync(string? gamePath, CancellationToken ct)
    {
        var snapshot = await Task.Run(() => GameCacheSnapshotService.SyncReadOnlySnapshot(
            Path.Combine(AppContext.BaseDirectory, "data", "navigation", "cache_snapshot"), gamePath), ct)
            .ConfigureAwait(false);
        var source = new IslandCacheNavMapSource(snapshot.SnapshotRoot, snapshot.Uid);
        var loaded = await source.LoadAsync(snapshot.MapKey.Prefix, ct).ConfigureAwait(false);
        if (loaded.Metadata.Atlas is null)
            throw new InvalidDataException("缺少匹配的地图，请先完成地图扫描。");
        return new FishingPatrolMap(loaded, snapshot.NavmeshLastWriteUtc);
    }

    public ValueTask<INavGridProvider> LoadAsync(string mapId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (mapId != MapId) throw new InvalidDataException("岛屿已更换，请重新读取本地缓存。");
        return ValueTask.FromResult(grid);
    }

    public NavRunRequest CreateRun(FishingPatrolMode mode) =>
        new(Guid.NewGuid(), mode.NavigationCase(), RunMode.Live, MapId, "CN-0.2", [],
            MaxLoops: 1, Timeout: TimeSpan.FromMinutes(70), TurnDeg: null, StepCount: null)
        { PreparedSource = this };
}
