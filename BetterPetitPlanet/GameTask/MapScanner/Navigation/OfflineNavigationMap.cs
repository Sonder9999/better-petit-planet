using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

/// <summary>Explicit, read-only snapshot loading. Never discovers the game or its live cache.</summary>
public sealed record OfflineNavigationMap(NavigationTopology Topology, IReadOnlyList<string> EvidencePaths)
{
    public TerrainModel? Terrain { get; init; }
    public NavGrid? Nav { get; init; }
    public byte[,]? CoastGround { get; init; }
    public float[,]? Surface1Coverage { get; init; }
    public RichCachePerception? Perception { get; init; }
    public CoastGeometry? Coast { get; init; }
    internal GameCacheFusionResult? Fusion { get; init; }
    public bool UsedUblk { get; init; }
    public bool SkippedStaleUblk { get; init; }

    public static bool IsUblkFresh(DateTime navUtc, DateTime? latestBtidUtc, DateTime ublkUtc)
    {
        DateTime latestLive = latestBtidUtc.HasValue && latestBtidUtc.Value > navUtc
            ? latestBtidUtc.Value
            : navUtc;
        return ublkUtc >= latestLive - TimeSpan.FromSeconds(5);
    }

    public static OfflineNavigationMap Load(
        string snapshotRoot,
        NavigationScope scope,
        NavigationBuildOptions? options = null,
        bool enableStepJumps = false,
        bool preferFreshUblkOnly = true,
        bool includeCoastGeometry = false) =>
        Load(snapshotRoot, scope, options, enableStepJumps, preferFreshUblkOnly, includeCoastGeometry, false);

    internal static OfflineNavigationMap Load(string snapshotRoot, NavigationScope scope,
        NavigationBuildOptions? options, bool enableStepJumps, bool preferFreshUblkOnly,
        bool includeCoastGeometry, bool inferGrid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotRoot);
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        if (scope.Uid.Any(c => c < '0' || c > '9'))
            throw new ArgumentException("Snapshot UID must contain digits only.", nameof(scope));

        string root = Path.GetFullPath(snapshotRoot);
        var key = new MapKey(scope.Scene, scope.MapId);
        string navDirectory = Path.Combine(root, "Navmesh", "Uid_" + scope.Uid);
        string[] navPaths = Directory.GetFiles(navDirectory, $"navmesh_{key.Prefix}_*.nav");
        if (navPaths.Length != 1)
            throw new InvalidDataException("Specify a snapshot with exactly one matching NVDB file.");

        string layerDirectory = Path.Combine(root, "BlockTerrainInfo", "Uid_" + scope.Uid);
        var layers = GameCacheSnapshotService.RequiredLayers
            .Select(layer => (Layer: layer, Path: Path.Combine(layerDirectory, $"{key.Prefix}_{layer}.bin")))
            .Where(p => File.Exists(p.Path))
            .ToDictionary(p => p.Layer, p => p.Path, StringComparer.Ordinal);
        if (GameCacheSnapshotService.RequiredLayers.Where(layer => layer != "Farmland" && layer != "Fishing").Any(layer => !layers.ContainsKey(layer)))
            throw new InvalidDataException("The five required core BTID layers must all exist (Farmland and Fishing are optional).");

        string? ublkPath = UblkTerrainParser.FindMatchingFile(root, key, scope.Uid);
        DateTime navUtc = File.GetLastWriteTimeUtc(navPaths[0]);
        DateTime? latestBtidUtc = layers.Count > 0 ? layers.Values.Max(File.GetLastWriteTimeUtc) : null;
        DateTime? ublkUtc = ublkPath is not null ? File.GetLastWriteTimeUtc(ublkPath) : null;

        var bytes = GameCacheSnapshotService.ReadAllBytesShared(navPaths[0]);
        var polygons = BtidNvdbParser.ParseNvdb(bytes, key: key);
        var regions = BtidNvdbParser.ReadLayers(new GameCacheSnapshot(root, scope.Uid, navPaths[0], layers, key), key);
        if (inferGrid)
            scope = scope with { Grid = BtidNvdbParser.InferGrid(regions.Values.SelectMany(c => c), polygons) };

        bool skippedStaleUblk = false;
        UblkTerrainData? ublk = null;
        if (ublkPath is not null)
        {
            if (!preferFreshUblkOnly || (ublkUtc.HasValue && IsUblkFresh(navUtc, latestBtidUtc, ublkUtc.Value)))
            {
                ublk = UblkTerrainParser.TryParseFile(ublkPath, scope.Grid);
            }
            else
            {
                skippedStaleUblk = true;
            }
        }

        var snapshot = new GameCacheSnapshot(
            root, scope.Uid, navPaths[0], layers, key,
            UblkCachePath: ublk is not null ? ublkPath : null,
            NavmeshLastWriteUtc: navUtc,
            LatestBtidLastWriteUtc: latestBtidUtc,
            UblkLastWriteUtc: ublkUtc);

        var nav = BtidNvdbParser.RasterizeSurfaces(bytes, scope.Grid, key, polygons);
        var masks = BtidNvdbParser.BuildMasks(regions, scope.Grid, rejectClippedCells: true);
        var fused = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, masks, grid: scope.Grid, ublk: ublk);
        var coast = includeCoastGeometry && fused.Perception is not null
            ? CoastGeometry.Extract(fused.Model, nav, fused.Perception, scope.Grid.MetersPerCell)
            : null;
        if (coast is not null)
        {
            options ??= new NavigationBuildOptions();
            if (coast.DockMask.Count > 0)
            {
                var dock = new StaticObstacleFootprint("dock_mask", coast.DockMask.ToArray(), "Raised NVDB deck over exterior water");
                options = options with { Obstacles = [.. options.Obstacles, dock] };
            }
            if (coast.ShallowShoal is not null)
            {
                options = options with { WalkableShallowShoals = coast.ShallowShoal };
            }
        }

        var evidence = new List<string> { navPaths[0] };
        evidence.AddRange(layers.Values);
        if (ublk is not null && ublkPath is not null) evidence.Add(ublkPath);

        return new OfflineNavigationMap(
            NavigationTopology.Build(fused.Model, nav, scope, options, fused.Perception, enableStepJumps),
            Array.AsReadOnly(evidence.ToArray()))
        {
            Perception = fused.Perception,
            Fusion = inferGrid ? fused : null,
            Terrain = fused.Model,
            Nav = nav,
            CoastGround = fused.CoastGround,
            Surface1Coverage = nav.Surface1Coverage,
            Coast = coast,
            UsedUblk = ublk is not null,
            SkippedStaleUblk = skippedStaleUblk,
        };
    }
}
