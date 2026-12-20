using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

public sealed record CacheGridFix(
    double Col,
    double Row,
    GridCell NearestCell,
    double ElevationM,
    int Layer,
    double Correlation,
    double PxPerCellX,
    double PxPerCellY);

public sealed record StepAheadInspection(
    bool HasCacheEvidence,
    bool HasValidJumpEdge,
    bool IsUnjumpableCliff,
    bool IsBlockedByObstacleOrWater,
    int DistanceCells,
    double FromHeightM,
    double ToHeightM,
    GridCell? JumpFrom,
    GridCell? JumpTo,
    string Summary);

/// <summary>
/// Runtime bridge binding the read-only island cache (OfflineNavigationMap: Topology, RichCachePerception,
/// CoastGeometry, DynamicObstacleStore) and the rectified 1:1 island atlas (live_stitched_square.png)
/// directly into L0/L1/L2 navigation so all paths, house exclusions, and 0.6m vs 1.2m cliff checks
/// operate on real island geometry with zero hardcoded coordinates.
/// </summary>
public sealed class IslandNavigationContext : IDisposable
{
    private const double CoarsePxPerCell = 4.0;
    private const double FinePxPerCell = 8.0;
    private const double MinMatchCorrelation = 0.24;

    private readonly ILogger _logger;
    private readonly object _gate = new();

    private sealed record AtlasFeatures(Mat Gx, Mat Gy, Mat LabB, Mat LabA) : IDisposable
    {
        public int Width => Gx.Width;
        public int Height => Gx.Height;
        public void Dispose()
        {
            Gx.Dispose();
            Gy.Dispose();
            LabB.Dispose();
            LabA.Dispose();
        }
    }

    private bool _loadAttempted;
    private bool _usePreparedMap;

    // Called only between lab operations. Never rediscover an island during a running operation.
    internal bool BindPreparedMap(V2.Sources.Island.IslandMap? prepared)
    {
        lock (_gate)
        {
            _usePreparedMap = true;
            if (ReferenceEquals(_map, prepared?.Evidence)) return false;
            Dispose();
            _map = prepared?.Evidence;
            _dynamicObstacles = null;
            _atlasPath = null;
            _cachedPxPerCellX = _cachedPxPerCellY = _cachedZoomFrac = null;
            _zoomScales.Clear();
            if (_map is { } map)
            {
                var root = Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "dynamic_obstacles");
                _dynamicObstacles = new DynamicObstacleStore(root, map.Topology.Scope);
                if (prepared?.AtlasPath is { } path)
                    LoadMatchingSquareAtlas(map.Topology.Cols, map.Topology.Rows, path);
            }
            return true;
        }
    }
    private OfflineNavigationMap? _map;
    private DynamicObstacleStore? _dynamicObstacles;
    private AtlasFeatures? _coarseAtlas;
    private AtlasFeatures? _fineAtlas;
    private AtlasFeatures? _localAtlas;
    private string? _atlasPath;
    private double? _cachedPxPerCellX;
    private double? _cachedPxPerCellY;
    private double? _cachedZoomFrac;
    private int _cachedFrameW;
    private int _cachedFrameH;
    private readonly List<(int Width, int Height, double Zoom, double Sx, double Sy)> _zoomScales = [];

    public OfflineNavigationMap? Map { get { lock (_gate) return _map; } }
    public DynamicObstacleStore? DynamicObstacles { get { lock (_gate) return _dynamicObstacles; } }
    public bool IsLoaded { get { lock (_gate) return _map is not null; } }
    public bool HasAtlas { get { lock (_gate) return _coarseAtlas is not null && _fineAtlas is not null; } }

    public int DynamicObstacleCount
    {
        get
        {
            lock (_gate)
                return _map is not null && _dynamicObstacles is not null
                    ? _dynamicObstacles.GetBlockedCells(_map.Topology).Count
                    : 0;
        }
    }

    public IslandNavigationContext(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal IslandNavigationContext(OfflineNavigationMap map, Mat atlasBgr) : this(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
    {
        _map = map;
        _loadAttempted = true;
        InitializeAtlasFeatures(atlasBgr, map.Topology.Cols, map.Topology.Rows);
    }

    /// <summary>
    /// Lazily loads the latest read-only local island cache and matching 1:1 stitched square atlas.
    /// Never modifies or locks game files; safe to call repeatedly.
    /// </summary>
    public bool EnsureLoaded(bool forceReload = false)
    {
        lock (_gate)
        {
            if (_usePreparedMap || _loadAttempted && !forceReload)
                return _map is not null;

            _loadAttempted = true;
            try
            {
                var sets = GameCacheSnapshotService.DiscoverCacheSets();
                var chosen = sets.FirstOrDefault(s => s.MapKey.Scene == 2) ?? sets.FirstOrDefault();
                if (chosen is null)
                {
                    _logger.LogWarning("[IslandNavContext] 未发现本地只读游戏缓存，将降级为纯相对局部导航模式。");
                    return false;
                }

                var key = chosen.MapKey;
                string navPath = chosen.LatestNavmeshPath;
                var layerPaths = GameCacheSnapshotService.RequiredLayers
                    .Select(layer => (Layer: layer, Path: Path.Combine(chosen.BtidDir, $"{key.Prefix}_{layer}.bin")))
                    .Where(p => File.Exists(p.Path))
                    .ToDictionary(p => p.Layer, p => p.Path, StringComparer.Ordinal);
                var tempSnap = new GameCacheSnapshot(chosen.RootPath, chosen.Uid, navPath, layerPaths, key, chosen.UblkCachePath);
                var btidCells = BtidNvdbParser.ReadLayers(tempSnap, key).Values.SelectMany(c => c);
                var s0Polys = BtidNvdbParser.ParseNvdb(GameCacheSnapshotService.ReadAllBytesShared(navPath), surface: 0, key: key);
                var grid = BtidNvdbParser.InferGrid(btidCells, s0Polys);
                var scope = new NavigationScope(chosen.Uid, key.Scene, key.MapId, grid);

                var loaded = OfflineNavigationMap.Load(
                    chosen.RootPath,
                    scope,
                    enableStepJumps: true,
                    preferFreshUblkOnly: true,
                    includeCoastGeometry: true);

                _map = loaded;
                string dynRoot = Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "dynamic_obstacles");
                _dynamicObstacles = new DynamicObstacleStore(dynRoot, loaded.Topology.Scope);
                LoadMatchingSquareAtlas(loaded.Topology.Cols, loaded.Topology.Rows);

                _logger.LogInformation(
                    "[IslandNavContext] 已加载只读岛屿缓存: Map={Map} UID={Uid} Grid={W}x{H} Walkable={Walk} DockMask={Dock} Atlas={Atlas}",
                    key.Prefix, chosen.Uid, loaded.Topology.Cols, loaded.Topology.Rows,
                    loaded.Topology.WalkableCellCount, loaded.Coast?.DockMask.Count ?? 0,
                    _atlasPath ?? "(none)");
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[IslandNavContext] 加载本地岛屿缓存失败，将降级为纯局部网格模式。");
                return false;
            }
        }
    }

    public void ClearDynamicObstacles()
    {
        lock (_gate)
        {
            if (_dynamicObstacles is null) return;
            foreach (var obs in _dynamicObstacles.ReadAll())
                _dynamicObstacles.Remove(obs.Cell);
        }
    }

    public int PatchDynamic3x3(GridCell center, IEnumerable<GridCell>? protectedCells = null, string reason = "runtime_stall")
    {
        lock (_gate)
        {
            if (_map is null || _dynamicObstacles is null) return 0;
            var protect = protectedCells is null ? new HashSet<GridCell>() : new HashSet<GridCell>(protectedCells);
            int added = 0;
            for (int dr = -1; dr <= 1; dr++)
            {
                for (int dc = -1; dc <= 1; dc++)
                {
                    var cell = new GridCell(center.Col + dc, center.Row + dr);
                    if (!_map.Topology.Contains(cell) || protect.Contains(cell) || _map.Topology.IsStairProtected(cell))
                        continue;
                    var upd = _dynamicObstacles.RecordObstacle(_map.Topology, cell, inflationRadius: 0, reason: reason);
                    added += upd.AddedCells;
                }
            }
            return added;
        }
    }

    /// <summary>
    /// Registers a live M-map screenshot to exact island cache coordinates (Col, Row) via multi-channel
    /// signed-Sobel (Gx, Gy) + CIE-Lab chroma (a*, b*) pyramid matching against live_stitched_square.png.
    /// Day/night invariant AND distinguishes North/South/East/West coastlines + ocean/sand/grass/dock reliably.
    /// </summary>
    public CacheGridFix? TryLocalizeOnGrid(
        Mat mapFrameBgr,
        Point2d playerPixel,
        IReadOnlyList<Rect>? exclusions = null,
        GridCell? predictedCell = null)
    {
        if (mapFrameBgr is null || mapFrameBgr.Empty()) return null;
        if (!EnsureLoaded()) return null;

        AtlasFeatures? coarseAtlas;
        AtlasFeatures? fineAtlas;
        OfflineNavigationMap? map;
        double? prevSx, prevSy, prevZoom;
        bool sameFrameSize;

        lock (_gate)
        {
            coarseAtlas = _coarseAtlas;
            fineAtlas = _fineAtlas;
            map = _map;
            sameFrameSize = _cachedFrameW == mapFrameBgr.Width && _cachedFrameH == mapFrameBgr.Height;
            prevSx = sameFrameSize ? _cachedPxPerCellX : null;
            prevSy = sameFrameSize ? _cachedPxPerCellY : null;
            prevZoom = sameFrameSize ? _cachedZoomFrac : null;
        }

        if (map is null || coarseAtlas is null || fineAtlas is null)
            return null;

        // Crop the full clean M-map interior: right of left zoom slider (0.075..0.925),
        // below top title/toggle (0.095), and strictly above the bottom-left 友邻/设施/房屋 bar (0.665).
        // Including 0.095..0.160 preserves coastal grass-sand borders & roads that disambiguate beaches!
        int cx = (int)Math.Round(mapFrameBgr.Width * 0.075);
        int cy = (int)Math.Round(mapFrameBgr.Height * 0.095);
        int cw = Math.Max(64, (int)Math.Round(mapFrameBgr.Width * 0.850));
        int ch = Math.Max(64, (int)Math.Round(mapFrameBgr.Height * 0.570));
        var cropRect = new Rect(cx, cy, Math.Min(cw, mapFrameBgr.Width - cx), Math.Min(ch, mapFrameBgr.Height - cy));

        using var cropBgr = new Mat(mapFrameBgr, cropRect).Clone();
        Mat? localPlayerCrop = null;
        Mat activeCrop = cropBgr;
        Rect activeCropRect = cropRect;
        try
        {
        Scalar meanBgr = Cv2.Mean(cropBgr);

        if (exclusions is not null)
        {
            foreach (var ex in exclusions)
            {
                var local = new Rect(ex.X - cropRect.X, ex.Y - cropRect.Y, ex.Width, ex.Height);
                var clipped = local.Intersect(new Rect(0, 0, cropBgr.Width, cropBgr.Height));
                if (clipped.Width > 0 && clipped.Height > 0)
                    cropBgr[clipped].SetTo(meanBgr);
            }
        }

        double bestCoarseCorr = -1.0;
        double bestSx = prevSx ?? (mapFrameBgr.Height / 72.0);
        double bestSy = prevSy ?? (mapFrameBgr.Height / 72.0 * 0.92);
        Point bestCoarseLoc = default;
        bool coarseUsedFineAtlas = false;

        // Read the yellow zoom knob top edge on the left slider (0.0=min zoom .. 1.0=max zoom)
        // to tightly bound the valid scale search band (prevents tiny-template spurious high-zoom matches).
        double? zoomFrac = EstimateMapZoomFraction(mapFrameBgr);
        if (zoomFrac.HasValue)
        {
            lock (_gate)
            {
                var saved = _zoomScales.LastOrDefault(s => s.Width == mapFrameBgr.Width && s.Height == mapFrameBgr.Height &&
                    Math.Abs(s.Zoom - zoomFrac.Value) <= 0.04);
                if (saved.Sx > 0)
                {
                    prevSx = saved.Sx;
                    prevSy = saved.Sy;
                    prevZoom = saved.Zoom;
                }
            }
        }

        bool hasPyramidMatch = false;
        LocalMatch localMatch = new(-1, 0, 0, default);
        bool zoomMatchesCache = zoomFrac.HasValue && prevZoom.HasValue &&
            Math.Abs(zoomFrac.Value - prevZoom.Value) <= 0.04;
        // Template matching cannot place a full viewport across an atlas edge. Keep the
        // inland landmarks and trim only the overflow plus a few cells of prediction error.
        if (_localAtlas is { } edgeAtlas && zoomMatchesCache && predictedCell is { } near && prevSx is > 0 && prevSy is > 0)
        {
            var inner = AtlasEdgeCrop(cropRect, playerPixel, near, prevSx.Value, prevSy.Value,
                map.Topology.Cols, map.Topology.Rows);
            if (inner != cropRect)
            {
                using var clipped = new Mat(cropBgr, new Rect(inner.X - cx, inner.Y - cy, inner.Width, inner.Height));
                if (TryMatchLocalPyramid(edgeAtlas, coarseAtlas, clipped, inner, playerPixel, near,
                    mapFrameBgr.Height / 72.0, zoomFrac, prevSx, prevSy, out var edge) && edge.Correlation >= .40)
                {
                    localPlayerCrop = clipped.Clone();
                    activeCrop = localPlayerCrop;
                    activeCropRect = inner;
                    localMatch = edge;
                    hasPyramidMatch = true;
                    _logger.LogInformation("[IslandNavContext] Atlas edge crop correlation={Correlation:F3}", edge.Correlation);
                }
            }
        }
        if (!hasPyramidMatch && _localAtlas is { } localAtlas)
        {
            hasPyramidMatch = TryMatchLocalPyramid(localAtlas, coarseAtlas, cropBgr, cropRect, playerPixel, predictedCell,
                mapFrameBgr.Height / 72.0, zoomFrac,
                zoomMatchesCache ? prevSx : null, zoomMatchesCache ? prevSy : null, out localMatch);
            // A weak local peak on a repetitive beach must compete with the full
            // atlas at the SAME scale before it can move the absolute anchor.
            if (predictedCell.HasValue && zoomMatchesCache && localMatch.Correlation < 0.45 &&
                TryMatchLocalPyramid(localAtlas, coarseAtlas, cropBgr, cropRect, playerPixel, null,
                    mapFrameBgr.Height / 72.0, zoomFrac, prevSx, prevSy, out var globalMatch) &&
                globalMatch.Correlation > localMatch.Correlation + 0.04)
            {
                localMatch = globalMatch;
                hasPyramidMatch = true;
            }
            if (!hasPyramidMatch && predictedCell.HasValue)
                hasPyramidMatch = TryMatchLocalPyramid(localAtlas, coarseAtlas, cropBgr, cropRect, playerPixel, null,
                    mapFrameBgr.Height / 72.0, zoomFrac, zoomMatchesCache ? prevSx : null, zoomMatchesCache ? prevSy : null, out localMatch);
            // Cold opens have no predicted cell to clip against. Confirm weak matches on
            // the middle of the map, keeping the marker relative to the new origin.
            bool weakMaximum = MapPlayerNavigationController.IsMaximumZoom(zoomFrac) && localMatch.Correlation < .60;
            if ((!predictedCell.HasValue && !zoomMatchesCache && (!hasPyramidMatch || localMatch.Correlation < .40)) ||
                (weakMaximum && (!predictedCell.HasValue || localMatch.Correlation < .45)))
            {
                var inset = new Rect(cw / 5, ch / 10, cw * 3 / 5, ch * 4 / 5);
                var inner = new Rect(cx + inset.X, cy + inset.Y, inset.Width, inset.Height);
                using var clipped = new Mat(cropBgr, inset);
                if (TryMatchLocalPyramid(localAtlas, coarseAtlas, clipped, inner, playerPixel, null,
                    mapFrameBgr.Height / 72.0, zoomFrac, null, null, out var center) &&
                    center.Correlation >= .45 && center.Correlation > localMatch.Correlation + .04)
                {
                    localPlayerCrop = clipped.Clone();
                    activeCrop = localPlayerCrop;
                    activeCropRect = inner;
                    localMatch = center;
                    hasPyramidMatch = true;
                    _logger.LogInformation("[IslandNavContext] Cold inset correlation={Correlation:F3}", center.Correlation);
                }
            }
        }
        if (hasPyramidMatch)
        {
            bestCoarseCorr = localMatch.Correlation;
            bestSx = localMatch.Sx;
            bestSy = localMatch.Sy;
            bestCoarseLoc = localMatch.Location;
            _logger.LogInformation("[IslandNavContext] RegistrationSearch={Search} Correlation={Correlation:F3}",
                predictedCell.HasValue ? "LocalPyramid" : "GlobalPyramid", bestCoarseCorr);
        }

        // 1A. At wide zoom (e.g. Zoom < 0.35), planetary curvature across the full 85%x57% viewport
        // can degrade full-frame correlation even at the exact cached scale. Retry with a player-centered
        // local crop (~40%x38% inside cropRect) at the SAME fixed scale to eliminate outer-edge distortion.
        if (localPlayerCrop is null && (!hasPyramidMatch || (zoomFrac.HasValue && zoomFrac.Value < 0.35 && bestCoarseCorr < 0.42)) &&
            prevSx.HasValue && prevSy.HasValue && zoomMatchesCache)
        {
            int lw = Math.Clamp((int)Math.Round(mapFrameBgr.Width * 0.40), 120, cropBgr.Width);
            int lh = Math.Clamp((int)Math.Round(mapFrameBgr.Height * 0.38), 100, cropBgr.Height);
            int relPx = (int)Math.Round(playerPixel.X - cropRect.X);
            int relPy = (int)Math.Round(playerPixel.Y - cropRect.Y);
            int lx = Math.Clamp(relPx - lw / 2, 0, Math.Max(0, cropBgr.Width - lw));
            int ly = Math.Clamp(relPy - lh / 2, 0, Math.Max(0, cropBgr.Height - lh));
            var subRect = new Rect(lx, ly, lw, lh);
            var absRect = new Rect(cropRect.X + lx, cropRect.Y + ly, lw, lh);
            using var candidateCrop = new Mat(cropBgr, subRect);

            bool cachedIsHigh = prevSx.Value >= 42.0;
            var atlas = cachedIsHigh ? fineAtlas : coarseAtlas;
            double ppc = cachedIsHigh ? FinePxPerCell : CoarsePxPerCell;
            Rect? searchRoi = null;
            if (predictedCell is { } predicted)
            {
                int tw = (int)Math.Round(lw * ppc / prevSx.Value);
                int th = (int)Math.Round(lh * ppc / prevSy.Value);
                int px = (int)Math.Round(predicted.Col * ppc - (playerPixel.X - absRect.X) * ppc / prevSx.Value);
                int py = (int)Math.Round(predicted.Row * ppc - (playerPixel.Y - absRect.Y) * ppc / prevSy.Value);
                int margin = (int)Math.Ceiling(14 * ppc);
                var bounded = new Rect(px - margin, py - margin, tw + 2 * margin, th + 2 * margin)
                    .Intersect(new Rect(0, 0, atlas.Width, atlas.Height));
                if (bounded.Width >= tw && bounded.Height >= th) searchRoi = bounded;
            }

            // When predictedCell is available, keep LocalPlayerCrop strictly bounded to searchRoi (+-14 cells)
            // so a mostly-ocean coastal crop never jumps across the island to an inland pond.
            bool matched = TryMatchFeaturesAtScale(atlas, candidateCrop, prevSx.Value, prevSy.Value, ppc, searchRoi, out double localC, out Point localLoc);
            if (!searchRoi.HasValue && (!matched || localC < 0.36))
            {
                if (TryMatchFeaturesAtScale(atlas, candidateCrop, prevSx.Value, prevSy.Value, ppc, null, out double fullC, out Point fullLoc) &&
                    (!matched || fullC > localC))
                {
                    matched = true;
                    localC = fullC;
                    localLoc = fullLoc;
                }
            }

            if (matched && localC >= 0.36 && localC > bestCoarseCorr + 0.04)
            {
                localPlayerCrop?.Dispose();
                localPlayerCrop = candidateCrop.Clone();
                activeCrop = localPlayerCrop;
                activeCropRect = absRect;
                hasPyramidMatch = true;
                bestCoarseCorr = localC;
                bestSx = prevSx.Value;
                bestSy = prevSy.Value;
                bestCoarseLoc = localLoc;
                coarseUsedFineAtlas = cachedIsHigh;
                _logger.LogInformation("[IslandNavContext] RegistrationSearch=\"LocalPlayerCrop\" Correlation={Correlation:F3}", bestCoarseCorr);
            }
        }

        // 1. Fast cached-scale match first ONLY if the slider zoom fraction matches the cached zoom level.
        if (!hasPyramidMatch && bestCoarseCorr < 0.45 && prevSx.HasValue && prevSy.HasValue && zoomMatchesCache)
        {
            bool cachedIsHigh = prevSx.Value >= 42.0;
            var cachedAtlas = cachedIsHigh ? fineAtlas : coarseAtlas;
            double cachedPpc = cachedIsHigh ? FinePxPerCell : CoarsePxPerCell;
            Rect? cachedSearch = null;
            if (predictedCell is { } predicted)
            {
                int tw = (int)Math.Round(cropBgr.Width * cachedPpc / prevSx.Value);
                int th = (int)Math.Round(cropBgr.Height * cachedPpc / prevSy.Value);
                int px = (int)Math.Round(predicted.Col * cachedPpc - (playerPixel.X - cropRect.X) * cachedPpc / prevSx.Value);
                int py = (int)Math.Round(predicted.Row * cachedPpc - (playerPixel.Y - cropRect.Y) * cachedPpc / prevSy.Value);
                int margin = (int)(12 * cachedPpc);
                var bounded = new Rect(px - margin, py - margin, tw + 2 * margin, th + 2 * margin)
                    .Intersect(new Rect(0, 0, cachedAtlas.Width, cachedAtlas.Height));
                if (bounded.Width >= tw && bounded.Height >= th) cachedSearch = bounded;
            }
            if (TryMatchFeaturesAtScale(cachedAtlas, cropBgr, prevSx.Value, prevSy.Value, cachedPpc, cachedSearch, out double c, out Point loc) &&
                c >= 0.45)
            {
                bestCoarseCorr = c;
                bestSx = prevSx.Value;
                bestSy = prevSy.Value;
                bestCoarseLoc = loc;
                coarseUsedFineAtlas = cachedIsHigh;
            }
        }

        // 2. Multi-scale signed-Sobel + CIE-Lab search bounded to the active M-map zoom band.
        if (!hasPyramidMatch && zoomMatchesCache && bestCoarseCorr < 0.45)
            return null; // A failed fixed-scale confirmation must not silently change the scale.
        if (!hasPyramidMatch && bestCoarseCorr < 0.45)
        {
            double baseScale = mapFrameBgr.Height / 72.0; // ~20 px/cell at 1440p, ~15 at 1080p
            double[] scaleMults = zoomFrac switch
            {
                < 0.18 => [0.64, 0.72, 0.80, 0.90, 1.00, 1.12],
                < 0.68 => [1.14, 1.24, 1.36, 1.52, 1.72],
                // At the verified track endpoint, a wider search can alias a repetitive beach
                // at nearly twice the observed scale. Keep the search resolution-relative.
                >= .95 => [1.62, 1.66, 1.70],
                >= 0.68 => [1.48, 1.70, 1.96, 2.28, 2.68],
                _ => [0.94, 1.10, 1.26, 1.48, 1.76, 2.12]
            };
            double[] yAspects = [0.89, 0.94];

            foreach (double sm in scaleMults)
            {
                double sx = baseScale * sm;
                bool useFine = sx >= 42.0;
                var atlas = useFine ? fineAtlas : coarseAtlas;
                double ppc = useFine ? FinePxPerCell : CoarsePxPerCell;
                foreach (double ay in yAspects)
                {
                    double sy = sx * ay;
                    if (TryMatchFeaturesAtScale(atlas, cropBgr, sx, sy, ppc, null, out double c, out Point loc) &&
                        c > bestCoarseCorr)
                    {
                        bestCoarseCorr = c;
                        bestSx = sx;
                        bestSy = sy;
                        bestCoarseLoc = loc;
                        coarseUsedFineAtlas = useFine;
                    }
                }
            }
        }

        if (bestCoarseCorr < MinMatchCorrelation)
            return null;

        // 2A. Cold-open wide-zoom curvature rescue: if global multi-scale search found a coarse scale
        // at wide zoom (< 0.35) with low full-frame correlation (< 0.42), re-match a player-centered
        // local crop at that SAME scale so spherical edge distortion never degrades cold-start accuracy.
        if (localPlayerCrop is null && zoomFrac.HasValue && zoomFrac.Value < 0.35 && bestCoarseCorr < 0.42)
        {
            int lw = Math.Clamp((int)Math.Round(mapFrameBgr.Width * 0.40), 120, cropBgr.Width);
            int lh = Math.Clamp((int)Math.Round(mapFrameBgr.Height * 0.38), 100, cropBgr.Height);
            int relPx = (int)Math.Round(playerPixel.X - cropRect.X);
            int relPy = (int)Math.Round(playerPixel.Y - cropRect.Y);
            int lx = Math.Clamp(relPx - lw / 2, 0, Math.Max(0, cropBgr.Width - lw));
            int ly = Math.Clamp(relPy - lh / 2, 0, Math.Max(0, cropBgr.Height - lh));
            var subRect = new Rect(lx, ly, lw, lh);
            var absRect = new Rect(cropRect.X + lx, cropRect.Y + ly, lw, lh);
            using var candidateCrop = new Mat(cropBgr, subRect);
            var atlas = coarseUsedFineAtlas ? fineAtlas : coarseAtlas;
            double ppc = coarseUsedFineAtlas ? FinePxPerCell : CoarsePxPerCell;
            if (TryMatchFeaturesAtScale(atlas, candidateCrop, bestSx, bestSy, ppc, null, out double localC, out Point localLoc) &&
                localC >= 0.36 && localC > bestCoarseCorr + 0.04)
            {
                localPlayerCrop = candidateCrop.Clone();
                activeCrop = localPlayerCrop;
                activeCropRect = absRect;
                bestCoarseCorr = localC;
                bestCoarseLoc = localLoc;
                _logger.LogInformation("[IslandNavContext] RegistrationSearch=\"ColdLocalPlayerCrop\" Correlation={Correlation:F3}", bestCoarseCorr);
            }
        }

        // 2B. Continuity guard: if we already have a trusted nearby predictedCell and global match jumped > 28 cells,
        // verify whether a strong local match exists near predictedCell so featureless sand never teleports across the island.
        if (predictedCell.HasValue)
        {
            double coarsePpc = coarseUsedFineAtlas ? FinePxPerCell : CoarsePxPerCell;
            // The selected match may use a curvature-rescue crop. Keep its origin
            // and dimensions together during continuity checking and rematching.
            double globalCol = (bestCoarseLoc.X + (playerPixel.X - activeCropRect.X) * (coarsePpc / bestSx)) / coarsePpc;
            double globalRow = (bestCoarseLoc.Y + (playerPixel.Y - activeCropRect.Y) * (coarsePpc / bestSy)) / coarsePpc;
            if (double.Hypot(globalCol - predictedCell.Value.Col, globalRow - predictedCell.Value.Row) > 28.0)
            {
                int tw = (int)Math.Round(activeCrop.Width * (coarsePpc / bestSx));
                int th = (int)Math.Round(activeCrop.Height * (coarsePpc / bestSy));
                int expTopLeftX = (int)Math.Round(predictedCell.Value.Col * coarsePpc - (playerPixel.X - activeCropRect.X) * (coarsePpc / bestSx));
                int expTopLeftY = (int)Math.Round(predictedCell.Value.Row * coarsePpc - (playerPixel.Y - activeCropRect.Y) * (coarsePpc / bestSy));
                int localPad = (int)Math.Round(28.0 * coarsePpc);
                var atlas = coarseUsedFineAtlas ? fineAtlas : coarseAtlas;
                int rx0 = Math.Clamp(expTopLeftX - localPad, 0, Math.Max(0, atlas.Width - tw));
                int ry0 = Math.Clamp(expTopLeftY - localPad, 0, Math.Max(0, atlas.Height - th));
                int rx1 = Math.Clamp(expTopLeftX + tw + localPad, Math.Min(atlas.Width, rx0 + tw), atlas.Width);
                int ry1 = Math.Clamp(expTopLeftY + th + localPad, Math.Min(atlas.Height, ry0 + th), atlas.Height);
                var localRect = new Rect(rx0, ry0, rx1 - rx0, ry1 - ry0);
                if (localRect.Width >= tw && localRect.Height >= th &&
                    TryMatchFeaturesAtScale(atlas, activeCrop, bestSx, bestSy, coarsePpc, localRect, out double localC, out Point localLoc) &&
                    localC >= Math.Max(0.32, bestCoarseCorr - 0.12))
                {
                    bestCoarseCorr = localC;
                    bestCoarseLoc = localLoc;
                }
            }
        }

        // 3. Fine refinement on 8 px/cell feature atlas in a tight local neighborhood around coarse peak.
        double ratio = coarseUsedFineAtlas ? 1.0 : (FinePxPerCell / CoarsePxPerCell);
        int fineGuessX = (int)Math.Round(bestCoarseLoc.X * ratio);
        int fineGuessY = (int)Math.Round(bestCoarseLoc.Y * ratio);
        int pad = 28; // +/- 3.5 cells

        // A strong signed-Sobel/Lab peak has 0.25-cell sampling resolution.
        // Avoid nine redundant refinement passes; this is not an accuracy bound.
        double bestFineCorr = hasPyramidMatch || bestCoarseCorr >= 0.45 ? bestCoarseCorr : -1.0;
        double refinedSx = bestSx;
        double refinedSy = bestSy;
        double bestFineTopLeftX = fineGuessX;
        double bestFineTopLeftY = fineGuessY;

        double[] deltas = hasPyramidMatch || bestCoarseCorr >= 0.45 ? [] : [-0.03, 0.0, 0.03];
        foreach (double dx in deltas)
        {
            foreach (double dy in deltas)
            {
                double sx = bestSx * (1.0 + dx);
                double sy = bestSy * (1.0 + dy);
                int tw = (int)Math.Round(activeCrop.Width * (FinePxPerCell / sx));
                int th = (int)Math.Round(activeCrop.Height * (FinePxPerCell / sy));
                if (tw < 24 || th < 24 || tw >= fineAtlas.Width || th >= fineAtlas.Height)
                    continue;

                int rx0 = Math.Clamp(fineGuessX - pad, 0, fineAtlas.Width - tw);
                int ry0 = Math.Clamp(fineGuessY - pad, 0, fineAtlas.Height - th);
                int rx1 = Math.Clamp(fineGuessX + tw + pad, rx0 + tw, fineAtlas.Width);
                int ry1 = Math.Clamp(fineGuessY + th + pad, ry0 + th, fineAtlas.Height);
                var searchRect = new Rect(rx0, ry0, rx1 - rx0, ry1 - ry0);
                if (searchRect.Width < tw || searchRect.Height < th)
                    continue;

                if (TryMatchFeaturesAtScale(fineAtlas, activeCrop, sx, sy, FinePxPerCell, searchRect, out double maxVal, out Point maxLoc) &&
                    maxVal > bestFineCorr)
                {
                    bestFineCorr = maxVal;
                    refinedSx = sx;
                    refinedSy = sy;
                    bestFineTopLeftX = maxLoc.X;
                    bestFineTopLeftY = maxLoc.Y;
                }
            }
        }

        if (bestFineCorr < MinMatchCorrelation)
            return null;

        lock (_gate)
        {
            _cachedPxPerCellX = refinedSx;
            _cachedPxPerCellY = refinedSy;
            _cachedZoomFrac = zoomFrac;
            _cachedFrameW = mapFrameBgr.Width;
            _cachedFrameH = mapFrameBgr.Height;
            if (zoomFrac.HasValue && bestFineCorr >= 0.40)
            {
                _zoomScales.RemoveAll(s => s.Width == mapFrameBgr.Width && s.Height == mapFrameBgr.Height &&
                    Math.Abs(s.Zoom - zoomFrac.Value) <= 0.04);
                _zoomScales.Add((mapFrameBgr.Width, mapFrameBgr.Height, zoomFrac.Value, refinedSx, refinedSy));
                if (_zoomScales.Count > 8) _zoomScales.RemoveAt(0);
            }
        }

        double col = (bestFineTopLeftX + (playerPixel.X - activeCropRect.X) * (FinePxPerCell / refinedSx)) / FinePxPerCell;
        double row = (bestFineTopLeftY + (playerPixel.Y - activeCropRect.Y) * (FinePxPerCell / refinedSy)) / FinePxPerCell;
        if (!double.IsFinite(col) || !double.IsFinite(row) ||
            col < -2 || col > map.Topology.Cols + 2 || row < -2 || row > map.Topology.Rows + 2)
            return null;

        var clamped = new GridCell(
            Math.Clamp((int)Math.Round(col), 0, map.Topology.Cols - 1),
            Math.Clamp((int)Math.Round(row), 0, map.Topology.Rows - 1));
        var navCell = map.Topology.GetCell(clamped);
        double elevM = navCell is not null
            ? navCell.HeightMeters
            : (map.Nav is not null && float.IsFinite(map.Nav.Height[clamped.Row, clamped.Col])
                ? map.Nav.Height[clamped.Row, clamped.Col]
                : 0.0);
        int layer = navCell?.Layer ?? (elevM < 0.30 ? 0 : (int)Math.Floor((elevM + 0.30) / 0.60));

        return new CacheGridFix(col, row, clamped, Math.Round(elevM, 2), layer, bestFineCorr, refinedSx, refinedSy);
        }
        finally
        {
            localPlayerCrop?.Dispose();
        }
    }

    /// <summary>
    /// Inspects real island cache elevation &amp; jump edges ahead along normalYawDeg from startCell.
    /// Strictly evaluates the FIRST elevation transition encountered:
    /// - 0.25..0.72m -> valid single-tier 0.6m step (allows 0 -> 0.6 -> 1.2 multi-step climbs cleanly!);
    /// - >= 0.95m direct drop/rise with NO intermediate 0.6m tier -> unjumpable multi-tier cliff (aborts safely);
    /// - Water only blocks when ALL 3 forward lanes (center +/- 1 lateral) are water (tolerates sub-cell map jitter beside ponds).
    /// </summary>
    public StepAheadInspection InspectStepAhead(GridCell startCell, double normalYawDeg, int maxScanCells = 12)
    {
        var map = Map;
        if (map is null || !map.Topology.Contains(startCell))
        {
            return new StepAheadInspection(false, false, false, false, 0, 0, 0, null, null, "未加载缓存地形");
        }

        var topo = map.Topology;
        var (uCol, uRow) = NavigationMath.WorldYawToUnitVector(normalYawDeg);
        double startH = GetCellHeight(map, startCell);
        int scan = Math.Clamp(maxScanCells, 1, 20);
        double lastDryH = startH;

        for (int step = 1; step <= scan; step++)
        {
            var probe = new GridCell(
                (int)Math.Round(startCell.Col + uCol * step),
                (int)Math.Round(startCell.Row + uRow * step));
            if (!topo.Contains(probe)) break;

            var lanes = EnumerateLateralNeighbors(probe, uCol, uRow, topo).ToArray();

            // 1. Direct Topology Jump edge aligned with normalYawDeg (strongest evidence).
            foreach (var candidate in lanes)
            {
                foreach (var edge in topo.GetEdges(candidate))
                {
                    if (edge.Kind != NavigationEdgeKind.Jump) continue;
                    double edgeYaw = NavigationMath.DeltaCellToWorldYawDeg(edge.To.Col - edge.From.Col, edge.To.Row - edge.From.Row);
                    if (Math.Abs(NavigationMath.WrapDeg180(edgeYaw - normalYawDeg)) <= 35.0)
                    {
                        double fromH = GetCellHeight(map, edge.From);
                        double toH = GetCellHeight(map, edge.To);
                        return new StepAheadInspection(
                            HasCacheEvidence: true,
                            HasValidJumpEdge: true,
                            IsUnjumpableCliff: false,
                            IsBlockedByObstacleOrWater: false,
                            DistanceCells: step,
                            FromHeightM: fromH,
                            ToHeightM: toH,
                            JumpFrom: edge.From,
                            JumpTo: edge.To,
                            Summary: $"前方约 {step} 格存在 0.6m 可跳台阶 ({fromH:F2}m -> {toH:F2}m)");
                    }
                }
            }

            // 2. Check if ALL 3 forward lanes are water (only then block; tolerates standing on grass 1 cell next to a pond).
            bool allWater = lanes.Length > 0 && lanes.All(c =>
                (map.Perception is not null && map.Perception.InlandWater[c.Row, c.Col]) ||
                (map.Coast is not null && map.Coast.Ocean[c.Row, c.Col]));
            if (allWater)
            {
                return new StepAheadInspection(
                    HasCacheEvidence: true,
                    HasValidJumpEdge: false,
                    IsUnjumpableCliff: false,
                    IsBlockedByObstacleOrWater: true,
                    DistanceCells: step,
                    FromHeightM: lastDryH,
                    ToHeightM: lastDryH,
                    JumpFrom: null,
                    JumpTo: null,
                    Summary: $"缓存地形显示前方 {step} 格整排均为水域，已禁止盲跳");
            }

            // 3. Evaluate raw NVDB height on dry lanes to detect the VERY FIRST elevation transition!
            // Crucially: if an intermediate 0.6m terrace exists (e.g., 0.0 -> 0.6 -> 1.2 waterfall terrace),
            // stop IMMEDIATELY at 0.6m and approve the jump instead of scanning past it to the 1.2m tier behind!
            double? bestSingleStepH = null;
            double? directCliffH = null;
            foreach (var c in lanes)
            {
                if ((map.Perception is not null && map.Perception.InlandWater[c.Row, c.Col]) ||
                    (map.Coast is not null && map.Coast.Ocean[c.Row, c.Col]))
                    continue;
                double h = GetCellHeight(map, c);
                if (!double.IsFinite(h) || !double.IsFinite(lastDryH)) continue;
                double diff = Math.Abs(h - lastDryH);
                if (diff is >= 0.25 and <= 0.72)
                {
                    bestSingleStepH = h;
                    break;
                }
                if (diff >= 0.95 && !directCliffH.HasValue)
                {
                    directCliffH = h;
                }
            }

            if (bestSingleStepH.HasValue)
            {
                return new StepAheadInspection(
                    HasCacheEvidence: true,
                    HasValidJumpEdge: true,
                    IsUnjumpableCliff: false,
                    IsBlockedByObstacleOrWater: false,
                    DistanceCells: step,
                    FromHeightM: lastDryH,
                    ToHeightM: bestSingleStepH.Value,
                    JumpFrom: null,
                    JumpTo: probe,
                    Summary: $"前方 {step} 格存在单层 0.6m 台阶 ({lastDryH:F2}m -> {bestSingleStepH.Value:F2}m)");
            }

            if (directCliffH.HasValue)
            {
                // Verify the center cell itself actually jumped directly >= 0.95m with no 0.6m step beside it.
                double centerH = GetCellHeight(map, probe);
                if (double.IsFinite(centerH) && Math.Abs(centerH - lastDryH) >= 0.95)
                {
                    double diff = Math.Abs(centerH - lastDryH);
                    return new StepAheadInspection(
                        HasCacheEvidence: true,
                        HasValidJumpEdge: false,
                        IsUnjumpableCliff: true,
                        IsBlockedByObstacleOrWater: false,
                        DistanceCells: step,
                        FromHeightM: lastDryH,
                        ToHeightM: centerH,
                        JumpFrom: null,
                        JumpTo: null,
                        Summary: $"缓存地形显示前方 {step} 格直接跨层 {lastDryH:F1}m -> {centerH:F1}m（落差 {diff:F1}m，无中间 0.6m 台阶，不可单步跳）");
                }
            }
        }

        return new StepAheadInspection(
            HasCacheEvidence: true,
            HasValidJumpEdge: false,
            IsUnjumpableCliff: false,
            IsBlockedByObstacleOrWater: false,
            DistanceCells: scan,
            FromHeightM: startH,
            ToHeightM: startH,
            JumpFrom: null,
            JumpTo: null,
            Summary: $"缓存地形显示前方 {scan} 格内为平地/未发现高差台阶");
    }

    /// <summary>
    /// Collapses choppy 1-cell A* stairsteps around building buffer corners into crisp, clean orthogonal L-bends
    /// (e.g. Right -> Straight North -> Left) whenever the simplified corner corridor stays 100% clear of
    /// hard colliders, BuildingPerimeter, water, cliffs, and dynamic obstacles.
    /// </summary>
    public IReadOnlyList<GridCell> SimplifyCacheWaypoints(IReadOnlyList<GridCell> cells)
    {
        if (cells.Count <= 2) return cells;
        var map = Map;
        if (map is null) return cells;
        var topo = map.Topology;
        var perception = map.Perception;
        var blocked = DynamicObstacles?.GetBlockedCells(topo);

        bool IsCleanCell(GridCell c) =>
            topo.Contains(c) &&
            topo.IsWalkable(c) &&
            (blocked is null || !blocked.Contains(c)) &&
            (perception?.BuildingPerimeter is null || !perception.BuildingPerimeter[c.Row, c.Col]);

        bool IsClearAxisSegment(GridCell a, GridCell b)
        {
            if (a.Col != b.Col && a.Row != b.Row) return false;
            int dc = Math.Sign(b.Col - a.Col);
            int dr = Math.Sign(b.Row - a.Row);
            var cur = a;
            while (cur != b)
            {
                var next = new GridCell(cur.Col + dc, cur.Row + dr);
                if (!IsCleanCell(next)) return false;
                if (!topo.GetEdges(cur).Any(e => e.To == next && e.Kind == NavigationEdgeKind.Ground))
                    return false;
                cur = next;
            }
            return true;
        }

        // Start from collinear corners of cells.
        var wps = new List<GridCell> { cells[0] };
        int prevDc = cells[1].Col - cells[0].Col;
        int prevDr = cells[1].Row - cells[0].Row;
        for (int i = 2; i < cells.Count; i++)
        {
            int dc = cells[i].Col - cells[i - 1].Col;
            int dr = cells[i].Row - cells[i - 1].Row;
            if (dc != prevDc || dr != prevDr)
            {
                wps.Add(cells[i - 1]);
                prevDc = dc;
                prevDr = dr;
            }
        }
        wps.Add(cells[^1]);

        // Greedily merge consecutive stairstep bends A -> ... -> B into one clean 2-leg L-bend A -> C -> B
        // (preferring turning sideways first, then going straight — "先左/右转，再直走").
        bool changed = true;
        int pass = 0;
        while (changed && wps.Count > 3 && pass++ < 12)
        {
            changed = false;
            for (int i = 0; i + 3 < wps.Count; i++)
            {
                var a = wps[i];
                var b = wps[i + 3];
                if (a.Col == b.Col || a.Row == b.Row)
                {
                    if (IsClearAxisSegment(a, b))
                    {
                        wps.RemoveRange(i + 1, 2);
                        changed = true;
                        break;
                    }
                    continue;
                }

                // Candidate L-corners between a and b: (b.Col, a.Row) [horizontal first] or (a.Col, b.Row) [vertical first].
                var cHorizFirst = new GridCell(b.Col, a.Row);
                var cVertFirst = new GridCell(a.Col, b.Row);
                GridCell? chosen = null;
                if (IsCleanCell(cHorizFirst) && IsClearAxisSegment(a, cHorizFirst) && IsClearAxisSegment(cHorizFirst, b))
                    chosen = cHorizFirst;
                else if (IsCleanCell(cVertFirst) && IsClearAxisSegment(a, cVertFirst) && IsClearAxisSegment(cVertFirst, b))
                    chosen = cVertFirst;

                if (chosen.HasValue)
                {
                    wps.RemoveRange(i + 1, 2);
                    wps.Insert(i + 1, chosen.Value);
                    changed = true;
                    break;
                }
            }
        }

        // Final collinear merge after corner replacements.
        if (wps.Count > 2)
        {
            var merged = new List<GridCell> { wps[0] };
            for (int i = 1; i + 1 < wps.Count; i++)
            {
                int dc1 = Math.Sign(wps[i].Col - merged[^1].Col);
                int dr1 = Math.Sign(wps[i].Row - merged[^1].Row);
                int dc2 = Math.Sign(wps[i + 1].Col - wps[i].Col);
                int dr2 = Math.Sign(wps[i + 1].Row - wps[i].Row);
                if (dc1 == dc2 && dr1 == dr2) continue;
                merged.Add(wps[i]);
            }
            merged.Add(wps[^1]);
            return merged;
        }

        return wps;
    }

    /// <summary>
    /// Reads the vertical position of the bright yellow knob on the M-map left zoom slider (nx=[0.020,0.055], ny=[0.33,0.59]).
    /// Returns 0.0 at minimum zoom (knob at bottom) to 1.0 at maximum zoom (knob at top), or null if not detected.
    /// </summary>
    public static double? EstimateMapZoomFraction(Mat mapFrameBgr)
    {
        if (mapFrameBgr is null || mapFrameBgr.Empty()) return null;
        int x0 = Math.Clamp((int)Math.Round(mapFrameBgr.Width * 0.020), 0, mapFrameBgr.Width - 2);
        int x1 = Math.Clamp((int)Math.Round(mapFrameBgr.Width * 0.055), x0 + 1, mapFrameBgr.Width);
        int y0 = Math.Clamp((int)Math.Round(mapFrameBgr.Height * 0.335), 0, mapFrameBgr.Height - 2);
        int y1 = Math.Clamp((int)Math.Round(mapFrameBgr.Height * 0.585), y0 + 1, mapFrameBgr.Height);
        var roi = new Rect(x0, y0, x1 - x0, y1 - y0);

        using var sub = new Mat(mapFrameBgr, roi);
        using var hsv = new Mat();
        Cv2.CvtColor(sub, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        // Nighttime map chrome is dimmed too; retain hue/saturation identity
        // instead of requiring daytime brightness from the slider knob.
        Cv2.InRange(hsv, new Scalar(15, 90, 75), new Scalar(34, 255, 255), mask);

        // Flat map chrome stays a uniform color even when dimmed. Terrain behind
        // the translucent track has texture and may join the knob's yellow mask.
        int topRow = -1;
        int minimumRun = Math.Max(4, (int)Math.Round(mapFrameBgr.Width * 0.012));
        for (int r = 0; r < sub.Rows && topRow < 0; r++)
        {
            int runStart = 0;
            for (int c = 1; c <= sub.Cols; c++)
            {
                if (c < sub.Cols && sub.At<Vec3b>(r, c) == sub.At<Vec3b>(r, runStart)) continue;
                if (runStart > 0 && c < sub.Cols && c - runStart >= minimumRun && mask.At<byte>(r, runStart) != 0)
                {
                    topRow = r;
                    break;
                }
                runStart = c;
            }
        }
        if (topRow < 0) return null;
        double knobTopY = y0 + topRow;
        double ny = knobTopY / mapFrameBgr.Height;
        // Top of slider track ~0.350 (max zoom = 1.0), bottom of track ~0.535 (min zoom = 0.0).
        return Math.Clamp((0.535 - ny) / (0.535 - 0.350), 0.0, 1.0);
    }

    public GridCell? FindNearestWalkable(GridCell target, int maxRadius = 6, bool avoidBuildingPerimeter = true)
    {
        var map = Map;
        if (map is null) return null;
        var topo = map.Topology;
        var blocked = DynamicObstacles?.GetBlockedCells(topo);
        var bldgRing = avoidBuildingPerimeter ? map.Perception?.BuildingPerimeter : null;

        bool IsFree(GridCell c) =>
            topo.Contains(c) &&
            topo.IsWalkable(c) &&
            (blocked is null || !blocked.Contains(c)) &&
            (bldgRing is null || !bldgRing[c.Row, c.Col]);

        if (IsFree(target)) return target;

        GridCell? best = null;
        double bestScore = double.PositiveInfinity;
        for (int r = 1; r <= maxRadius; r++)
        {
            for (int dy = -r; dy <= r; dy++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    var c = new GridCell(target.Col + dx, target.Row + dy);
                    if (!IsFree(c)) continue;
                    double score = double.Hypot(dx, dy) + topo.GetSoftCost(c) * 0.25;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = c;
                    }
                }
            }
            if (best.HasValue) return best;
        }
        return null;
    }

    public NavigationPathResult? PlanPathOnCache(GridCell startCell, GridCell goalCell, System.Threading.CancellationToken ct = default,
        IReadOnlySet<GridCell>? avoid = null)
    {
        lock (_gate)
        {
            if (_map is null || _dynamicObstacles is null) return null;
            var s = FindNearestWalkable(startCell, maxRadius: 6, avoidBuildingPerimeter: false);
            var g = FindNearestWalkable(goalCell, maxRadius: 8, avoidBuildingPerimeter: true)
                    ?? FindNearestWalkable(goalCell, maxRadius: 8, avoidBuildingPerimeter: false);
            if (!s.HasValue || !g.HasValue) return null;
            var planner = new NavigationPlanner(_map.Topology, _dynamicObstacles);
            return planner.FindPath(s.Value, g.Value, ct, avoid);
        }
    }

    /// <summary>
    /// Plans a coast-only closed-loop patrol on the loaded read-only island cache.
    /// If origin is null (offline preview without live game), automatically selects a dry beach cell
    /// near the dock exit (or southernmost reachable sand) with zero hardcoded island coordinates.
    /// </summary>
    public CoastalPatrolPlan? PlanCoastalPatrol(
        GridCell? origin = null,
        int totalStops = 28,
        bool clockwise = false,
        System.Threading.CancellationToken ct = default)
    {
        if (!EnsureLoaded()) return null;
        lock (_gate)
        {
            if (_map is null || _map.Coast is null) return null;
            var start = origin ?? PickDefaultBeachOriginLocked(_map, _dynamicObstacles);
            if (!start.HasValue) return null;
            int clamped = Math.Clamp(totalStops, 4, 48);
            return WaterlinePatrolPlanner.PlanCoastOnly(_map, start.Value, clamped, clockwise, _dynamicObstacles, ct);
        }
    }

    /// <summary>
    /// Collapses choppy Manhattan A* ground paths along open curving beaches into smooth line-of-sight chords
    /// (up to maxChordCells) whenever every interior sample keeps a full 3x3 dry clearance buffer from
    /// buildings, BuildingPerimeter, DockMask, water, cliffs, dynamic obstacles, and layer changes.
    /// Falls back to orthogonal L-bends through tight 1-cell corridors.
    /// </summary>
    public IReadOnlyList<GridCell> SimplifyCacheLineOfSight(IReadOnlyList<GridCell> groundCells, double maxChordCells = 13.0,
        IReadOnlySet<GridCell>? avoid = null)
    {
        if (!double.IsFinite(maxChordCells) || maxChordCells < 2)
            throw new ArgumentOutOfRangeException(nameof(maxChordCells));
        if (groundCells.Count <= 2) return groundCells;
        var map = Map;
        if (map is null) return groundCells;

        var corners = SimplifyCacheWaypoints(groundCells);
        var ortho = new List<GridCell> { corners[0] };
        // The orthogonal fallback must obey the same observation-distance bound
        // as a clear chord, including long cross-island connectors.
        int maxAxisStep = (int)Math.Floor(maxChordCells);
        for (int i = 1; i < corners.Count; i++)
        {
            var from = ortho[^1];
            var to = corners[i];
            while (double.Hypot(to.Col - from.Col, to.Row - from.Row) > maxChordCells)
            {
                from = new GridCell(from.Col + Math.Sign(to.Col - from.Col) * maxAxisStep,
                    from.Row + Math.Sign(to.Row - from.Row) * maxAxisStep);
                ortho.Add(from);
            }
            ortho.Add(to);
        }
        var topo = map.Topology;
        var perception = map.Perception;
        var coast = map.Coast;
        var blocked = DynamicObstacles?.GetBlockedCells(topo);

        bool IsStrictlyClean(GridCell c, int expectedLayer)
        {
            if (!topo.Contains(c) || !topo.IsWalkable(c)) return false;
            if (topo.GetCell(c)?.Layer != expectedLayer) return false;
            if (blocked?.Contains(c) == true || avoid?.Contains(c) == true) return false;
            if (coast is not null && (coast.Ocean[c.Row, c.Col] || coast.DockMask.Contains(c))) return false;
            if (perception is not null)
            {
                if (perception.HardColliders[c.Row, c.Col] || perception.InlandWater[c.Row, c.Col]) return false;
                if (perception.BuildingPerimeter is not null && perception.BuildingPerimeter[c.Row, c.Col]) return false;
            }
            return true;
        }

        bool Has3x3Clearance(GridCell center, int expectedLayer)
        {
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (!IsStrictlyClean(new GridCell(center.Col + dx, center.Row + dy), expectedLayer))
                        return false;
            return true;
        }

        bool IsClearChord(GridCell a, GridCell b)
        {
            double dist = double.Hypot(b.Col - a.Col, b.Row - a.Row);
            if (dist < 1.2 || dist > maxChordCells) return false;
            int? layerA = topo.GetCell(a)?.Layer;
            int? layerB = topo.GetCell(b)?.Layer;
            if (!layerA.HasValue || layerA != layerB) return false;

            int samples = Math.Max(4, (int)Math.Ceiling(dist * 4.0));
            for (int i = 1; i < samples; i++)
            {
                double t = i / (double)samples;
                var p = new GridCell(
                    (int)Math.Round(a.Col + (b.Col - a.Col) * t),
                    (int)Math.Round(a.Row + (b.Row - a.Row) * t));
                if (!Has3x3Clearance(p, layerA.Value)) return false;
            }
            return true;
        }

        var result = new List<GridCell> { ortho[0] };
        int idx = 0;
        while (idx < ortho.Count - 1)
        {
            int farthest = idx + 1;
            for (int cand = ortho.Count - 1; cand > idx + 1; cand--)
            {
                if (IsClearChord(ortho[idx], ortho[cand]))
                {
                    farthest = cand;
                    break;
                }
            }
            result.Add(ortho[farthest]);
            idx = farthest;
        }
        return result;
    }

    private static GridCell? PickDefaultBeachOriginLocked(OfflineNavigationMap map, DynamicObstacleStore? dyn)
    {
        var topo = map.Topology;
        var coast = map.Coast;
        var terrain = map.Terrain;
        if (coast is null || terrain is null) return null;
        var blocked = dyn?.GetBlockedCells(topo);

        bool IsGoodBeach(GridCell c)
        {
            if (!topo.Contains(c) || !topo.IsWalkable(c) || terrain.TerrainGrid[c.Row, c.Col] != 2 ||
                coast.DockMask.Contains(c) || topo.GetSoftCost(c) >= 1.5f ||
                (blocked is not null && blocked.Contains(c)))
                return false;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    var nb = new GridCell(c.Col + dx, c.Row + dy);
                    if (!topo.Contains(nb) || !topo.IsWalkable(nb) || coast.DockMask.Contains(nb) || coast.Ocean[nb.Row, nb.Col])
                        return false;
                }
            return true;
        }

        // Prefer a clear beach cell right near the wooden dock (typical island landing/start zone).
        if (coast.DockMask.Count > 0)
        {
            double dockCol = coast.DockMask.Average(d => d.Col);
            double dockRow = coast.DockMask.Average(d => d.Row);
            GridCell? best = null;
            double bestDist = double.PositiveInfinity;
            for (int r = 0; r < topo.Rows; r++)
            {
                for (int c = 0; c < topo.Cols; c++)
                {
                    var cell = new GridCell(c, r);
                    if (!IsGoodBeach(cell)) continue;
                    double d = double.Hypot(c - dockCol, r - dockRow);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = cell;
                    }
                }
            }
            if (best.HasValue) return best;
        }

        // Fallback: any reachable walkable beach cell (or any walkable cell).
        for (int r = topo.Rows - 1; r >= 0; r--)
            for (int c = 0; c < topo.Cols; c++)
                if (IsGoodBeach(new GridCell(c, r)))
                    return new GridCell(c, r);

        for (int r = 0; r < topo.Rows; r++)
            for (int c = 0; c < topo.Cols; c++)
                if (topo.IsWalkable(new GridCell(c, r)))
                    return new GridCell(c, r);

        return null;
    }

    /// <summary>
    /// Renders a zoomed-in real cache terrain map around start..goal with buildings (red),
    /// building exclusion rings (pink), water (blue), cliffs (dark), 0.6m jump edges (yellow),
    /// dynamic patches (crimson), planned A* route (cyan), and walked trail (white).
    /// </summary>
    public Mat? RenderCacheLocalPreview(
        GridCell start,
        GridCell current,
        GridCell goal,
        IReadOnlyList<GridCell> plannedPath,
        IReadOnlyList<GridCell> walkedTrail,
        string caption)
    {
        var map = Map;
        var dyn = DynamicObstacles;
        if (map is null) return null;
        var topo = map.Topology;
        var perception = map.Perception;
        var terrain = map.Terrain;
        var blocked = dyn?.GetBlockedCells(topo);

        var allPts = new List<GridCell> { start, current, goal };
        allPts.AddRange(plannedPath);
        allPts.AddRange(walkedTrail);

        int minCol = Math.Max(0, allPts.Min(p => p.Col) - 8);
        int maxCol = Math.Min(topo.Cols - 1, allPts.Max(p => p.Col) + 8);
        int minRow = Math.Max(0, allPts.Min(p => p.Row) - 8);
        int maxRow = Math.Min(topo.Rows - 1, allPts.Max(p => p.Row) + 8);

        int cols = Math.Max(20, maxCol - minCol + 1);
        int rows = Math.Max(16, maxRow - minRow + 1);
        int cellPx = Math.Clamp(Math.Min(720 / cols, 460 / rows), 12, 28);
        int headerH = 54;
        int imgW = Math.Max(700, cols * cellPx);
        int imgH = headerH + rows * cellPx;

        var img = new Mat(imgH, imgW, MatType.CV_8UC3, new Scalar(24, 28, 26));
        int xPad = (imgW - cols * cellPx) / 2;

        Point Center(GridCell c) => new(
            xPad + (c.Col - minCol) * cellPx + cellPx / 2,
            headerH + (c.Row - minRow) * cellPx + cellPx / 2);

        for (int r = minRow; r <= maxRow; r++)
        {
            for (int c = minCol; c <= maxCol; c++)
            {
                var cell = new GridCell(c, r);
                Scalar fill = new(56, 128, 68); // grass
                if (map.Coast is not null && map.Coast.Ocean[r, c])
                    fill = new(110, 72, 32);
                else if (perception is not null && perception.InlandWater[r, c])
                    fill = new(215, 145, 42);
                else if (perception is not null && perception.HardColliders[r, c])
                    fill = new(44, 48, 228); // red hard collider (house/tree)
                else if (blocked is not null && blocked.Contains(cell))
                    fill = new(28, 28, 190); // runtime dynamic patch
                else if (terrain is not null && terrain.CliffMaskGrid[r, c] != 0)
                    fill = new(42, 46, 54);
                else if (!topo.IsWalkable(cell))
                    fill = new(46, 52, 56);
                else if (perception?.BuildingPerimeter is not null && perception.BuildingPerimeter[r, c])
                    fill = new(165, 105, 225); // pink building no-graze ring
                else if (terrain is not null && terrain.TerrainGrid[r, c] == 2)
                    fill = new(115, 178, 212); // sand
                else
                {
                    int layer = topo.GetCell(cell)?.Layer ?? 0;
                    fill = layer switch
                    {
                        0 => new Scalar(58, 132, 72),
                        1 => new Scalar(72, 162, 88),
                        _ => new Scalar(88, 186, 102)
                    };
                }

                int x = xPad + (c - minCol) * cellPx;
                int y = headerH + (r - minRow) * cellPx;
                Cv2.Rectangle(img, new Rect(x, y, cellPx, cellPx), fill, -1);
                Cv2.Rectangle(img, new Rect(x, y, cellPx, cellPx), new Scalar(34, 42, 38), 1);

                // Yellow 0.6m jump edge markers
                foreach (var e in topo.GetEdges(cell))
                {
                    if (e.Kind == NavigationEdgeKind.Jump &&
                        e.To.Col >= minCol && e.To.Col <= maxCol && e.To.Row >= minRow && e.To.Row <= maxRow)
                    {
                        Cv2.Line(img, Center(cell), Center(e.To), new Scalar(40, 230, 250), 2, LineTypes.AntiAlias);
                    }
                }
            }
        }

        // Walked trail (white)
        for (int i = 1; i < walkedTrail.Count; i++)
            Cv2.Line(img, Center(walkedTrail[i - 1]), Center(walkedTrail[i]), new Scalar(230, 235, 240), 2, LineTypes.AntiAlias);

        // Planned A* path (bright cyan)
        for (int i = 1; i < plannedPath.Count; i++)
            Cv2.Line(img, Center(plannedPath[i - 1]), Center(plannedPath[i]), new Scalar(245, 225, 45), 3, LineTypes.AntiAlias);

        Cv2.Circle(img, Center(start), Math.Max(5, cellPx / 3), new Scalar(80, 235, 110), -1, LineTypes.AntiAlias);
        Cv2.Circle(img, Center(goal), Math.Max(6, cellPx / 3 + 1), new Scalar(40, 210, 255), 2, LineTypes.AntiAlias);
        Cv2.Circle(img, Center(current), Math.Max(4, cellPx / 4), new Scalar(255, 255, 255), -1, LineTypes.AntiAlias);

        Cv2.Rectangle(img, new Rect(0, 0, imgW, headerH), new Scalar(20, 23, 22), -1);
        Cv2.PutText(img,
            $"Cache Topology A* | Start({start.Col},{start.Row}) -> Goal({goal.Col},{goal.Row}) | DynObs: {blocked?.Count ?? 0}",
            new Point(12, 22), HersheyFonts.HersheySimplex, 0.48, new Scalar(238, 242, 245), 1, LineTypes.AntiAlias);
        Cv2.PutText(img,
            "Red=House/Hard  Pink=HouseBuffer  Blue=Water  Yellow=0.6mJump  Cyan=A*Path  White=Walked",
            new Point(12, 43), HersheyFonts.HersheySimplex, 0.39, new Scalar(182, 198, 206), 1, LineTypes.AntiAlias);

        return img;
    }

    private void LoadMatchingSquareAtlas(int cols, int rows, string? candidate = null)
    {
        candidate ??= FindSquareAtlasPath();
        if (candidate is null) return;

        try
        {
            using var full = Cv2.ImRead(candidate, ImreadModes.Color);
            if (full.Empty()) return;

            // Verify 1:1 grid aspect match with OfflineNavigationMap (e.g., 6656x6144 for 208x192 at 32 px/cell).
            double ratioW = (double)full.Width / cols;
            double ratioH = (double)full.Height / rows;
            if (Math.Abs(ratioW - ratioH) > 0.25 || ratioW < 4.0)
            {
                _logger.LogWarning(
                    "[IslandNavContext] live_stitched_square.png 尺寸 ({W}x{H}) 与缓存网格 ({C}x{R}) 不匹配，跳过底图配准。",
                    full.Width, full.Height, cols, rows);
                return;
            }

            InitializeAtlasFeatures(full, cols, rows);
            _atlasPath = candidate;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[IslandNavContext] 读取 live_stitched_square.png 失败。");
        }
    }

    private static string? FindSquareAtlasPath()
    {
        var roots = AppPathResolver.GetSearchRoots();
        var candidates = new List<string>();
        foreach (string root in roots)
        {
            candidates.Add(Path.Combine(root, "data", "map_scanner", "output", "live_stitched_square.png"));
            candidates.Add(Path.Combine(root, "release", "data", "map_scanner", "output", "live_stitched_square.png"));
        }

        // Dev workspaces often place release/ beside the git repository folder (e.g. <workspace>/release/...).
        // Check one parent above the repository root without wandering across unrelated directories.
        if (roots.Count > 0 && Directory.GetParent(roots[^1]) is { Exists: true } workspaceParent)
        {
            candidates.Add(Path.Combine(workspaceParent.FullName, "release", "data", "map_scanner", "output", "live_stitched_square.png"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static AtlasFeatures ComputeFeatures(Mat bgr)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var smooth = new Mat();
        Cv2.GaussianBlur(gray, smooth, new Size(3, 3), 0);
        var gx = new Mat();
        var gy = new Mat();
        Cv2.Sobel(smooth, gx, MatType.CV_32FC1, 1, 0, 3);
        Cv2.Sobel(smooth, gy, MatType.CV_32FC1, 0, 1, 3);

        using var lab = new Mat();
        Cv2.CvtColor(bgr, lab, ColorConversionCodes.BGR2Lab);
        Mat[] ch = Cv2.Split(lab);
        var labA = new Mat();
        var labB = new Mat();
        try
        {
            ch[1].ConvertTo(labA, MatType.CV_32FC1);
            ch[2].ConvertTo(labB, MatType.CV_32FC1);
        }
        finally
        {
            foreach (var m in ch) m.Dispose();
        }
        return new AtlasFeatures(gx, gy, labB, labA);
    }

    private void InitializeAtlasFeatures(Mat full, int cols, int rows)
    {
        _localAtlas?.Dispose();
        _coarseAtlas?.Dispose();
        _fineAtlas?.Dispose();
        using var resized = new Mat();
        Cv2.Resize(full, resized, new Size(cols * 2, rows * 2), 0, 0, InterpolationFlags.Area);
        _localAtlas = ComputeFeatures(resized);
        Cv2.Resize(full, resized, new Size(cols * CoarsePxPerCell, rows * CoarsePxPerCell), 0, 0, InterpolationFlags.Area);
        _coarseAtlas = ComputeFeatures(resized);
        Cv2.Resize(full, resized, new Size(cols * FinePxPerCell, rows * FinePxPerCell), 0, 0, InterpolationFlags.Area);
        _fineAtlas = ComputeFeatures(resized);
    }

    internal static Rect AtlasEdgeCrop(Rect view, Point2d marker, GridCell predicted, double sx, double sy, int cols, int rows)
    {
        const int pad = 5;
        int left = Math.Max(view.Left, (int)Math.Ceiling(marker.X - (predicted.Col - pad) * sx));
        int top = Math.Max(view.Top, (int)Math.Ceiling(marker.Y - (predicted.Row - pad) * sy));
        int right = Math.Min(view.Right, (int)Math.Floor(marker.X + (cols - predicted.Col - pad) * sx));
        int bottom = Math.Min(view.Bottom, (int)Math.Floor(marker.Y + (rows - predicted.Row - pad) * sy));
        return right - left >= view.Width / 2 && bottom - top >= view.Height / 2
            ? new Rect(left, top, right - left, bottom - top) : view;
    }

    private sealed record LocalMatch(double Correlation, double Sx, double Sy, Point Location);

    private static bool TryMatchLocalPyramid(AtlasFeatures low, AtlasFeatures coarse, Mat crop, Rect cropRect,
        Point2d player, GridCell? predicted, double baseScale, double? zoom, double? cachedSx, double? cachedSy,
        out LocalMatch match)
    {
        // Register the clean viewport at pyramid resolution. A small marker-centered
        // patch can contain only ocean, or reward scale changes along a straight beach.
        int width = crop.Width;
        int height = crop.Height;
        int x = Math.Clamp((int)Math.Round(player.X - cropRect.X - width / 2.0), 0, crop.Width - width);
        int y = Math.Clamp((int)Math.Round(player.Y - cropRect.Y - height), 0, crop.Height - height);
        using var patch = new Mat(crop, new Rect(x, y, width, height));
        var marker = new Point2d(player.X - cropRect.X - x, player.Y - cropRect.Y - y);
        double best = -1, sxBest = 0, syBest = 0;
        Point location = default;
        GridCell? searchCenter = predicted;

        void Search(AtlasFeatures atlas, double ppc, double sx, double sy, double radius)
        {
            if (sy / sx is < 0.82 or > 1.01) return;
            int tw = (int)Math.Round(width * ppc / sx), th = (int)Math.Round(height * ppc / sy);
            int px = (int)Math.Round((searchCenter?.Col ?? 0) * ppc - marker.X * ppc / sx);
            int py = (int)Math.Round((searchCenter?.Row ?? 0) * ppc - marker.Y * ppc / sy);
            int pad = (int)Math.Ceiling(radius * ppc);
            Rect? roi = searchCenter.HasValue
                ? new Rect(px - pad, py - pad, tw + 2 * pad, th + 2 * pad)
                    .Intersect(new Rect(0, 0, atlas.Width, atlas.Height))
                : null;
            if (TryMatchFeaturesAtScale(atlas, patch, sx, sy, ppc, roi, out double corr, out Point loc) && corr > best)
            {
                best = corr; sxBest = sx; syBest = sy; location = loc;
            }
        }

        bool reusedScale = cachedSx is > 0 && cachedSy is > 0;
        if (reusedScale)
        {
            Search(coarse, CoarsePxPerCell, cachedSx!.Value, cachedSy!.Value, 10);
            match = new(best, sxBest, syBest, location);
            return best >= 0.32;
        }
        if (best < 0.32)
        {
            double[] multipliers = zoom switch
            {
                >= .95 => [1.62, 1.66, 1.70],
                < 0.18 => [0.64, 0.72, 0.80, 0.90, 1.00, 1.12],
                < 0.68 => [1.14, 1.24, 1.36, 1.52, 1.72],
                >= 0.68 => [1.48, 1.70, 1.96, 2.28, 2.68],
                _ => [0.64, 0.80, 1.00, 1.26, 1.52, 1.96, 2.68]
            };
            foreach (double multiplier in multipliers)
                foreach (double aspect in new[] { 0.86, 0.91, 0.96 })
                    Search(low, 2, baseScale * multiplier, baseScale * multiplier * aspect, 10);
        }
        if (best < 0.35) { match = new(best, 0, 0, default); return false; }
        searchCenter ??= new GridCell((int)Math.Round(location.X / 2.0 + marker.X / sxBest),
            (int)Math.Round(location.Y / 2.0 + marker.Y / syBest));

        // Refine scale at low resolution, then confirm independently at 4 px/cell.
        foreach (double step in new[] { 0.04, 0.015 })
        {
            double sx = sxBest, sy = syBest;
            foreach (double dx in new[] { -step, 0, step })
                foreach (double dy in new[] { -step, 0, step })
                    Search(low, 2, sx * (1 + dx), sy * (1 + dy), 10);
        }
        double refinedX = sxBest, refinedY = syBest;
        best = -1;
        Search(coarse, CoarsePxPerCell, refinedX, refinedY, 10);
        {
            // Low-resolution scores can prefer a compressed shoreline. Resolve
            // both axes against terrain at the confirmation resolution.
            foreach (double dx in new[] { -0.03, 0, 0.03 })
                foreach (double aspect in new[] { 0.84, 0.87, 0.90, 0.93, 0.96, 0.99 })
                    Search(coarse, CoarsePxPerCell, refinedX * (1 + dx), refinedX * (1 + dx) * aspect, 10);
        }
        // Convert the patch origin back to the clean viewport's origin.
        location = new Point((int)Math.Round(location.X - x * CoarsePxPerCell / sxBest),
            (int)Math.Round(location.Y - y * CoarsePxPerCell / syBest));
        match = new(best, sxBest, syBest, location);
        return best >= 0.32;
    }

    private static bool TryMatchFeaturesAtScale(
        AtlasFeatures atlas,
        Mat cropBgr,
        double pxPerCellX,
        double pxPerCellY,
        double atlasPxPerCell,
        Rect? searchRect,
        out double maxCorr,
        out Point maxLoc)
    {
        maxCorr = -1.0;
        maxLoc = default;

        int tw = (int)Math.Round(cropBgr.Width * (atlasPxPerCell / pxPerCellX));
        int th = (int)Math.Round(cropBgr.Height * (atlasPxPerCell / pxPerCellY));
        if (tw < 20 || th < 20 || tw >= atlas.Width || th >= atlas.Height)
            return false;

        int ox = searchRect?.X ?? 0;
        int oy = searchRect?.Y ?? 0;
        int sw = searchRect?.Width ?? atlas.Width;
        int sh = searchRect?.Height ?? atlas.Height;
        if (sw < tw || sh < th)
            return false;

        using var resized = new Mat();
        Cv2.Resize(cropBgr, resized, new Size(tw, th), 0, 0, InterpolationFlags.Area);
        using var tpl = ComputeFeatures(resized);
        // CCoeffNormed reports a perfect match for constant templates. Require
        // measurable terrain edges before ocean or flat sand can provide a fix.
        double edgeEnergy = (Cv2.Norm(tpl.Gx, NormTypes.L2) + Cv2.Norm(tpl.Gy, NormTypes.L2)) /
            Math.Sqrt(tw * th);
        if (edgeEnergy < 2.0) return false;

        var roi = new Rect(ox, oy, sw, sh);
        using var srcGx = new Mat(atlas.Gx, roi);
        using var srcGy = new Mat(atlas.Gy, roi);
        using var srcB = new Mat(atlas.LabB, roi);
        using var srcA = new Mat(atlas.LabA, roi);

        using var rGx = new Mat();
        using var rGy = new Mat();
        using var rB = new Mat();
        using var rA = new Mat();
        Cv2.MatchTemplate(srcGx, tpl.Gx, rGx, TemplateMatchModes.CCoeffNormed);
        Cv2.MatchTemplate(srcGy, tpl.Gy, rGy, TemplateMatchModes.CCoeffNormed);
        Cv2.MatchTemplate(srcB, tpl.LabB, rB, TemplateMatchModes.CCoeffNormed);
        Cv2.MatchTemplate(srcA, tpl.LabA, rA, TemplateMatchModes.CCoeffNormed);

        using var combined = new Mat();
        using var edgeSum = new Mat();
        using var colorSum = new Mat();
        Cv2.AddWeighted(rGx, 0.50, rGy, 0.50, 0.0, edgeSum);
        Cv2.AddWeighted(rB, 0.62, rA, 0.38, 0.0, colorSum);
        Cv2.AddWeighted(edgeSum, 0.55, colorSum, 0.45, 0.0, combined);

        Cv2.MinMaxLoc(combined, out _, out maxCorr, out _, out Point relLoc);
        maxLoc = new Point(ox + relLoc.X, oy + relLoc.Y);
        return double.IsFinite(maxCorr);
    }

    private static double GetCellHeight(OfflineNavigationMap map, GridCell cell)
    {
        var navCell = map.Topology.GetCell(cell);
        if (navCell is not null) return navCell.HeightMeters;
        if (map.Nav is not null && map.Topology.Contains(cell) && float.IsFinite(map.Nav.Height[cell.Row, cell.Col]))
            return map.Nav.Height[cell.Row, cell.Col];
        return double.NaN;
    }

    private static IEnumerable<GridCell> EnumerateLateralNeighbors(GridCell center, double uCol, double uRow, NavigationTopology topo)
    {
        yield return center;
        int perpCol = (int)Math.Round(-uRow);
        int perpRow = (int)Math.Round(uCol);
        var left = new GridCell(center.Col + perpCol, center.Row + perpRow);
        var right = new GridCell(center.Col - perpCol, center.Row - perpRow);
        if (topo.Contains(left)) yield return left;
        if (topo.Contains(right)) yield return right;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _localAtlas?.Dispose();
            _localAtlas = null;
            _coarseAtlas?.Dispose();
            _coarseAtlas = null;
            _fineAtlas?.Dispose();
            _fineAtlas = null;
        }
    }
}
