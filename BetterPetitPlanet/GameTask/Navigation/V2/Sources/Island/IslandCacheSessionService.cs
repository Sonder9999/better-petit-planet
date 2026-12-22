using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OfflineNavigationMap = BetterPetitPlanet.GameTask.MapScanner.Navigation.OfflineNavigationMap;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using BetterPetitPlanet.GameTask.Patrol.Trees;
using OpenCvSharp;
using MapKey = BetterPetitPlanet.GameTask.Navigation.V2.Contracts.MapKey;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

public sealed record IslandSummary(MapKey Key, DateTime UpdatedUtc, ImmutableArray<int> Layers,
    int CoastalSpots, int InlandSpots, int TreeAnchors);

public sealed record IslandCacheState(bool Consented = false, bool Loading = false,
    IslandMap? Map = null, string? Error = null,
    GameCacheSnapshot? Snapshot = null, DiscoveredCacheSet? Source = null)
{
    public IslandSummary? Summary => Map?.Summary;
    public bool CacheLoaded => Consented && !Loading && Map is not null;
    public bool HasAtlas => Map?.Grid.Metadata.Atlas is not null;
    public bool Ready => CacheLoaded && HasAtlas;
    public string Status => Loading ? "读取中" : Ready ? "已就绪" : CacheLoaded ? "缓存已读取" : "未读取";
    public string? Hint => Error ?? (CacheLoaded && !HasAtlas ? "缓存已读取，实机巡逻需先完成地图扫描（完成后自动对齐）" : null);
}

public interface IIslandCacheSessionService
{
    IslandCacheState State { get; }
    event Action? Changed;
    event Action? TrailChanged;
    Task ReadAsync(bool confirm = false, CancellationToken ct = default, DiscoveredCacheSet? target = null);
    Task RefreshAtlasAsync(string? atlasDir = null, CancellationToken ct = default) => Task.CompletedTask;
    Mat? Render(IslandPreview options);
    bool HasTrail(int? layer) => false;
    GridPoint? LatestTrailPoint => null;
}

// The grid, fishing positions and tree evidence always refer to one immutable revision.
public sealed class IslandMap : INavMapSource, IObjectAnchorSource
{
    internal OfflineNavigationMap? Evidence { get; private init; }
    internal string? AtlasPath { get; private init; }
    public AtlasAlignmentStatus AtlasStatus { get; private init; } = AtlasAlignmentStatus.NotChecked;
    public string? AtlasAlignmentMode { get; private init; }
    internal INavGridProvider Grid { get; }
    internal ImmutableArray<CellId> Coast { get; }
    internal ImmutableArray<CellId> Inland { get; }
    internal ImmutableArray<TreeCandidate> Trees { get; }
    public IslandSummary Summary { get; }

    internal IslandMap(INavGridProvider grid, DateTime updated, ImmutableArray<TreeCandidate> trees,
        CancellationToken ct = default)
    {
        Grid = grid;
        Trees = trees;
        var obstacles = new SessionObstacleOverlay(grid).Snapshot(0);
        Coast = new CoastContour(grid, ct).Trace(grid, obstacles, true, ct, hugWaterline: true)
            .Select(p => p.Cell).Distinct().ToImmutableArray();
        Inland = new LakeStandGenerator(grid, obstacles, ct).Lakes()
            .SelectMany(lake => lake.Banks).Distinct().ToImmutableArray();
        Summary = new(grid.Metadata.Key, updated, grid.Cells
            .Select(c => c.Id.Layer).Distinct().Order().ToImmutableArray(), Coast.Length, Inland.Length, trees.Length);
    }

    internal static IslandCacheState Read(string? gamePath, string? atlasDir, DiscoveredCacheSet? target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        target ??= GameCacheSnapshotService.DiscoverCacheSets(gameExecutablePath: gamePath).FirstOrDefault()
            ?? throw new FileNotFoundException("未找到岛屿缓存");
        if (!Directory.Exists(target.RootPath))
            throw new DirectoryNotFoundException("缓存目录不存在");

        // The watcher can fire while the game is still replacing files. Only retry copying.
        GameCacheSnapshot snapshot;
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                snapshot = GameCacheSnapshotService.SyncReadOnlySnapshot(
                    Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "cache_snapshot"), gamePath,
                    key: target.MapKey, customRootOverride: target.RootPath, uidFilter: target.Uid);
                break;
            }
            catch (IOException) when (attempt < 3)
            {
                if (ct.WaitHandle.WaitOne(180)) ct.ThrowIfCancellationRequested();
            }
        }

        try
        {
            var map = BuildMap(snapshot, atlasDir, ct);
            return new(true, Map: map, Snapshot: snapshot, Source: target);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Blueprint terrain can still be read when navigation needs additional layers.
            Serilog.Log.Warning(ex, "Island navigation map unavailable for {MapKey}", snapshot.MapKey.Prefix);
            string error = ex is InvalidDataException && ex.Message.Contains("BTID layers", StringComparison.OrdinalIgnoreCase)
                ? "当前缓存缺少核心地形层，请回到主岛后刷新"
                : "导航地图不可用，请刷新缓存";
            return new(true, Error: error, Snapshot: snapshot, Source: target);
        }
    }

    internal static IslandCacheState RealignAtlas(
        GameCacheSnapshot snapshot,
        DiscoveredCacheSet? source,
        IslandMap? previous,
        string? atlasDir,
        CancellationToken ct)
    {
        try
        {
            var map = BuildMap(snapshot, atlasDir, ct);
            if (map.Grid.Metadata.Atlas is not null)
                return new(true, Map: map, Snapshot: snapshot, Source: source);
            Serilog.Log.Warning(
                "Atlas refresh completed without world alignment for {MapKey} (dir={AtlasDir})",
                snapshot.MapKey.Prefix, atlasDir ?? "(auto)");
            return new(true, Map: previous ?? map, Snapshot: snapshot, Source: source);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Serilog.Log.Warning(ex, "Atlas refresh failed for {MapKey}; preserving loaded cache", snapshot.MapKey.Prefix);
            return new(true, Map: previous, Snapshot: snapshot, Source: source);
        }
    }

    private static IslandMap BuildMap(GameCacheSnapshot snapshot, string? atlasDir, CancellationToken ct)
    {
        var source = new IslandCacheNavMapSource(snapshot.SnapshotRoot, snapshot.Uid, atlasOutputDir: atlasDir);
        var (grid, evidence) = source.LoadWithEvidence(snapshot.MapKey.Prefix, ct);
        var trees = evidence.Nav is { } nav && evidence.Perception is { } perception
            ? IslandObjectAnchorSource.Extract(grid, nav, perception, ct) : [];
        var updated = new[] { snapshot.NavmeshLastWriteUtc, snapshot.LatestBtidLastWriteUtc,
            snapshot.UblkLastWriteUtc }.Max() ?? DateTime.UtcNow;
        return new(grid, updated, trees, ct)
        {
            Evidence = evidence,
            AtlasPath = grid.Metadata.Atlas is not null && source.ResolvedAtlasDirectory is { } dir
                ? Path.Combine(dir, IslandAtlasBinding.StitchedSquareFileName) : null,
            AtlasStatus = source.AtlasStatus,
            AtlasAlignmentMode = source.AtlasAlignmentMode
        };
    }

    internal static bool IsAlias(string id) =>
        id.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("island", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("default", StringComparison.OrdinalIgnoreCase);

    internal static bool TryPrepare(NavRunRequest request, IslandCacheState state,
        out NavRunRequest prepared, out string? reason)
    {
        prepared = request;
        reason = null;
        string id = request.MapId;
        if (string.IsNullOrWhiteSpace(id))
        {
            reason = "请填写地图编号";
            return false;
        }
        bool patrol = request.Case is NavCase.FishCoast or NavCase.FishInland or NavCase.HarvestTrees
            or NavCase.DiscoverTrees or NavCase.CoastV1 or NavCase.CoastV2 or NavCase.LakeCover;
        if (!IsAlias(id) && !id.StartsWith("2_", StringComparison.Ordinal) && !id.All(char.IsDigit)
            && request.PreparedSource is null && !(patrol && request.Mode == RunMode.Live))
            return true; // Explicit static map.
        bool requiresAtlas = request.Mode == RunMode.Live &&
            request.Case is not (NavCase.NorthReset or NavCase.EntranceReset or NavCase.ReversibleTurn);
        bool usable = requiresAtlas ? state.Ready : state.CacheLoaded;
        if (!usable || state.Map is not { } map)
        {
            reason = state.Hint ?? "请先读取岛屿缓存";
            return false;
        }
        if (!map.Matches(id) || request.PreparedSource is not null && request.PreparedSource != map)
        {
            reason = "岛屿已变化，请重新选择";
            return false;
        }
        prepared = request with { PreparedSource = map, MapId = map.Summary.Key.Id };
        return true;
    }

    internal bool Matches(string id) => IsAlias(id) || Summary.Key.Id == id ||
        (id.All(char.IsDigit) && Summary.Key.Id == "2_" + id);

    public ValueTask<INavGridProvider> LoadAsync(string mapId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (mapId != Summary.Key.Id) throw new InvalidDataException("岛屿已更换，请刷新缓存");
        return ValueTask.FromResult(Grid);
    }

    public ImmutableArray<TreeCandidate> FindCandidates(MapKey map, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (map != Summary.Key) throw new InvalidDataException("岛屿版本已变化");
        return Trees;
    }

    internal NavRunRequest CreateRun(NavCase task)
    {
        bool fishing = task is NavCase.FishCoast or NavCase.FishInland;
        return new(Guid.NewGuid(), task, RunMode.Live, Summary.Key.Id, new MotionProfile().Id, [],
            fishing ? 0 : task == NavCase.CoastV2 ? 100 : 1,
            fishing ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(70), null, null)
        { PreparedSource = this };
    }
}

internal sealed class IslandCacheSessionService(
    Func<DiscoveredCacheSet?, CancellationToken, IslandCacheState> load,
    MinimapRenderer renderer,
    Func<GameCacheSnapshot, DiscoveredCacheSet?, IslandMap?, string?, CancellationToken, IslandCacheState>? realignAtlas = null) : IIslandCacheSessionService, IObjectAnchorSource, IDisposable
{
    internal IslandCacheSessionService(Func<CancellationToken, IslandMap> loadMap, MinimapRenderer renderer)
        : this((_, ct) => new(true, Map: loadMap(ct)), renderer) { }

    private const int PreviewAtlasMaxDimension = 1024;
    private readonly object _gate = new();
    private readonly object _atlasCacheLock = new();
    private volatile IslandCacheState _state = new();
    private readonly Queue<TrailPoint> _trail = new();
    private GridPoint? _latestTrailPoint;
    private Guid _run;
    private string? _pendingAtlasRefreshDir;
    private Mat? _previewAtlasBgr;
    private Atlas? _previewAtlasMeta;
    private string? _previewAtlasPath;
    private DateTime _previewAtlasWriteUtc;
    private string? _previewAtlasAssetId;
    public IslandCacheState State => _state;
    public event Action? Changed;
    public event Action? TrailChanged;
    public GridPoint? LatestTrailPoint { get { lock (_gate) return _latestTrailPoint; } }

    public async Task ReadAsync(bool confirm = false, CancellationToken ct = default, DiscoveredCacheSet? target = null)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_state.Loading || !confirm && !_state.Consented) return;
            _state = new(Consented: true, Loading: true);
            _trail.Clear();
            _latestTrailPoint = null;
            _pendingAtlasRefreshDir = null;
        }
        Changed?.Invoke();
        IslandCacheState next;
        try
        {
            next = await Task.Run(() => load(target, ct), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                _state = new(true);
                _pendingAtlasRefreshDir = null;
            }
            Changed?.Invoke();
            throw;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Island cache read failed");
            next = new(true, Error: "读取失败，请进入岛屿后重试");
        }

        bool hasPendingRefresh = false;
        string? followUpAtlasDir = null;
        lock (_gate)
        {
            _state = next;
            if (_pendingAtlasRefreshDir is not null)
            {
                hasPendingRefresh = true;
                followUpAtlasDir = _pendingAtlasRefreshDir.Length == 0 ? null : _pendingAtlasRefreshDir;
                _pendingAtlasRefreshDir = null;
            }
        }
        Changed?.Invoke();

        if (hasPendingRefresh && next.Snapshot is not null && !next.HasAtlas)
            await RefreshAtlasAsync(followUpAtlasDir, ct).ConfigureAwait(false);
    }

    public async Task RefreshAtlasAsync(string? atlasDir = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IslandCacheState snapshotState;
        lock (_gate)
        {
            if (!_state.Consented)
                return;
            if (_state.Loading)
            {
                _pendingAtlasRefreshDir = atlasDir ?? string.Empty;
                return;
            }
            if (_state.Snapshot is null && _state.Map is null)
                return;
            snapshotState = _state;
        }

        IslandCacheState next;
        try
        {
            next = await Task.Run(() =>
            {
                if (snapshotState.Snapshot is { } snap && realignAtlas is not null)
                    return realignAtlas(snap, snapshotState.Source, snapshotState.Map, atlasDir, ct);
                if (snapshotState.Snapshot is { } defaultSnap)
                    return IslandMap.RealignAtlas(defaultSnap, snapshotState.Source, snapshotState.Map, atlasDir, ct);
                return load(snapshotState.Source, ct);
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Island atlas refresh failed");
            return;
        }

        bool changed = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_state, snapshotState))
                return;
            if (!ReferenceEquals(next.Map, snapshotState.Map) || next.Error != snapshotState.Error || next.HasAtlas != snapshotState.HasAtlas)
            {
                if (!ReferenceEquals(next.Map, snapshotState.Map))
                {
                    _trail.Clear();
                    _latestTrailPoint = null;
                }
                _state = next;
                changed = true;
            }
        }
        if (changed)
            Changed?.Invoke();
    }

    public ImmutableArray<TreeCandidate> FindCandidates(MapKey map, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return State is { CacheLoaded: true, Map: { } current } && current.Summary.Key == map
            ? current.Trees : [];
    }

    internal void Observe(NavRunRequest request, TwinFrame pose)
    {
        lock (_gate)
        {
            if (_state.Map is null || request.PreparedSource != _state.Map) return;
            var s = pose.State;
            if (!double.IsFinite(s.Col) || !double.IsFinite(s.Row)) return;
            if (_run != request.RunId)
            {
                _trail.Clear();
                _latestTrailPoint = null;
            }
            _run = request.RunId;
            if (_trail.Count >= 1024) _trail.Dequeue();
            var pt = new GridPoint(s.Col, s.Row);
            _trail.Enqueue(new(pt, s.Layer));
            _latestTrailPoint = pt;
        }
        TrailChanged?.Invoke();
    }

    public bool HasTrail(int? layer)
    {
        lock (_gate) return layer is null ? _trail.Count > 0 : _trail.Any(p => p.Layer == layer);
    }

    public Mat? Render(IslandPreview options)
    {
        IslandMap? map;
        TrailPoint[] trail;
        lock (_gate)
        {
            map = _state.Map;
            trail = options.Trail ? _trail.ToArray() : [];
        }
        if (map is null) return null;

        Mat? previewAtlas = null;
        Atlas? scaledMeta = null;
        if (options.BaseLayer == MinimapBaseLayer.ScanAtlas)
            TryClonePreviewAtlas(map, out previewAtlas, out scaledMeta);

        using (previewAtlas)
        {
            return renderer.RenderIsland(map, options, trail, previewAtlas, scaledMeta);
        }
    }

    internal Mat? RenderRadarBaseMap(MinimapBaseLayer baseLayer, int size, out bool usedScanAtlas)
    {
        usedScanAtlas = false;
        IslandMap? map;
        lock (_gate) map = _state.Map;
        if (map is null) return null;

        Mat? previewAtlas = null;
        Atlas? scaledMeta = null;
        if (baseLayer == MinimapBaseLayer.ScanAtlas &&
            TryClonePreviewAtlas(map, out previewAtlas, out scaledMeta))
        {
            usedScanAtlas = true;
        }

        using (previewAtlas)
        {
            return MinimapRenderer.RenderRadarBaseMap(map, baseLayer, previewAtlas, scaledMeta, size);
        }
    }

    internal bool TryClonePreviewAtlas(IslandMap map, out Mat? previewBgr, out Atlas? scaledMeta)
    {
        previewBgr = null;
        scaledMeta = null;
        if (map.AtlasPath is not { Length: > 0 } path || map.Grid.Metadata.Atlas is not { PixelsPerCell: > 0 } meta)
            return false;
        if (!File.Exists(path))
            return false;

        DateTime writeUtc;
        try { writeUtc = File.GetLastWriteTimeUtc(path); }
        catch { return false; }

        lock (_atlasCacheLock)
        {
            if (_previewAtlasBgr is not null && !_previewAtlasBgr.IsDisposed &&
                string.Equals(_previewAtlasPath, path, StringComparison.OrdinalIgnoreCase) &&
                _previewAtlasWriteUtc == writeUtc &&
                string.Equals(_previewAtlasAssetId, meta.AssetId, StringComparison.Ordinal) &&
                _previewAtlasMeta is not null)
            {
                previewBgr = _previewAtlasBgr.Clone();
                scaledMeta = _previewAtlasMeta;
                return true;
            }
        }

        try
        {
            using var full = Cv2.ImRead(path, ImreadModes.Color);
            if (full.Empty())
                return false;

            Mat prepared;
            Atlas preparedMeta;
            int maxDim = Math.Max(full.Width, full.Height);
            if (maxDim > PreviewAtlasMaxDimension)
            {
                double factor = PreviewAtlasMaxDimension / (double)maxDim;
                int pw = Math.Max(1, (int)Math.Round(full.Width * factor));
                int ph = Math.Max(1, (int)Math.Round(full.Height * factor));
                prepared = new Mat();
                Cv2.Resize(full, prepared, new Size(pw, ph), 0, 0, InterpolationFlags.Area);
                double actualFactor = prepared.Width / (double)full.Width;
                preparedMeta = meta with { PixelsPerCell = meta.PixelsPerCell * actualFactor };
            }
            else
            {
                prepared = full.Clone();
                preparedMeta = meta;
            }

            lock (_atlasCacheLock)
            {
                _previewAtlasBgr?.Dispose();
                _previewAtlasBgr = prepared;
                _previewAtlasMeta = preparedMeta;
                _previewAtlasPath = path;
                _previewAtlasWriteUtc = writeUtc;
                _previewAtlasAssetId = meta.AssetId;
                previewBgr = _previewAtlasBgr.Clone();
                scaledMeta = _previewAtlasMeta;
            }
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Preview scan atlas decode failed for {Path}; falling back to cache layer", path);
            return false;
        }
    }

    public void Dispose()
    {
        lock (_atlasCacheLock)
        {
            _previewAtlasBgr?.Dispose();
            _previewAtlasBgr = null;
            _previewAtlasMeta = null;
            _previewAtlasPath = null;
        }
    }
}
