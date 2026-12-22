using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;

using Cache = BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

public enum AtlasAlignmentStatus
{
    NotChecked = 0,
    Aligned = 1,
    ScanMissing = 2,
    AlignmentFailed = 3
}

/// <summary>
/// Read-only island navigation map source discovering live game caches via GameCacheSnapshotService
/// (preferred) or local cache_snapshot subdirectories, binding live_stitched_square + live_registration
/// and default entrance anchor without ever writing to game directories.
/// Cache topology (NVDB + BTID) loads independently and is never blocked by missing or unaligned scans.
/// </summary>
public sealed class IslandCacheNavMapSource(
    string? snapshotRoot = null,
    string? uid = null,
    IslandAtlasBinding? binding = null,
    Anchor? entrance = null,
    ImmutableArray<StairConnection> stairs = default,
    string? atlasOutputDir = null) : INavMapSource
{
    public string? ResolvedAtlasDirectory { get; private set; }
    public AtlasAlignmentStatus AtlasStatus { get; private set; } = AtlasAlignmentStatus.NotChecked;
    public string? AtlasAlignmentMode { get; private set; }

    public ValueTask<INavGridProvider> LoadAsync(string mapId, CancellationToken ct = default) =>
        new(Task.Run(() => LoadWithEvidence(mapId, ct).Grid, ct));

    internal (INavGridProvider Grid, OfflineNavigationMap Evidence) LoadWithEvidence(string mapId, CancellationToken ct)
    {
        var set = Select(mapId);
        var before = Fingerprint(set, ct);
        var key = set.MapKey;
        var scope = new NavigationScope(set.Uid, key.Scene, key.MapId, new Cache.WorldGrid());
        var options = new NavigationBuildOptions { Stairs = stairs.IsDefault ? [] : stairs };
        var map = OfflineNavigationMap.Load(set.RootPath, scope, options, enableStepJumps: true,
            preferFreshUblkOnly: true, includeCoastGeometry: true, inferGrid: true);
        ct.ThrowIfCancellationRequested();

        var grid = map.Topology.Scope.Grid;
        var spec = new GridSpec(grid.Width, grid.Height, grid.MetersPerCell, .6, 0);

        IslandAtlasBinding? effectiveBinding = binding;
        string? resolvedAtlasDir = binding?.Directory;
        Atlas? atlas = null;
        AtlasAlignmentMode = null;

        if (effectiveBinding is null)
        {
            try
            {
                resolvedAtlasDir = IslandAtlasBinding.ResolveAtlasDirectory(atlasOutputDir);
                effectiveBinding = IslandAtlasBinding.TryEnsureWorldAligned(
                    resolvedAtlasDir, before, spec, map.Fusion, ct, dockMask: map.Coast?.DockMask);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Serilog.Log.Warning(ex, "Optional map scan alignment failed for {MapKey}; continuing with cache-only topology", key.Prefix);
                effectiveBinding = null;
            }
        }
        ResolvedAtlasDirectory = resolvedAtlasDir;

        if (effectiveBinding is not null)
        {
            try
            {
                atlas = effectiveBinding.Read(before, spec);
                AtlasStatus = AtlasAlignmentStatus.Aligned;
                AtlasAlignmentMode = IslandAtlasBinding.TryReadAlignmentMode(effectiveBinding.Directory)
                    ?? MapScanner.MapWorldRegistration.ModeFullFourEdge;
            }
            catch (Exception ex) when (binding is null && ex is not OperationCanceledException)
            {
                // Non-explicit auto-discovered atlas did not match this map's dimensions/alignment.
                Serilog.Log.Warning(ex, "Auto-discovered atlas in {Dir} rejected for map {MapKey}; continuing with cache-only topology", resolvedAtlasDir, key.Prefix);
                atlas = null;
                AtlasStatus = AtlasAlignmentStatus.AlignmentFailed;
            }
        }
        else
        {
            AtlasStatus = string.IsNullOrWhiteSpace(resolvedAtlasDir)
                ? AtlasAlignmentStatus.ScanMissing
                : AtlasAlignmentStatus.AlignmentFailed;
        }

        Anchor resolvedEntrance = entrance ?? IslandAtlasBinding.ResolveEntrance(
            atlas is not null ? resolvedAtlasDir : null,
            spec,
            map.Fusion is { } fusion && Cache.IslandTerrainDiagnostics.CheckHexiaAlignment(fusion));
        if (entrance is null)
        {
            var entCell = map.Topology.GetCell(new GridCell(
                (int)Math.Round(resolvedEntrance.Point.Col),
                (int)Math.Round(resolvedEntrance.Point.Row)));
            if (entCell is not null && entCell.Layer != resolvedEntrance.Layer)
                resolvedEntrance = resolvedEntrance with { Layer = entCell.Layer };
        }
        var landmarks = atlas is not null && effectiveBinding is not null
            ? effectiveBinding.Points.Select(p => p.Landmark).ToImmutableArray()
            : ImmutableArray<Anchor>.Empty;

        var metadata = new MapMetadata(
            new MapKey(key.Prefix, before),
            spec,
            atlas,
            resolvedEntrance,
            landmarks,
            SupportsMapUi: true,
            SupportsRescue: true);

        var result = IslandGridAdapter.Convert(map, metadata, ct);
        if (Fingerprint(set, ct) != before)
            throw new InvalidDataException("Island snapshot changed while loading.");
        return (result, map);
    }

    public string SnapshotDigest(string mapId, CancellationToken ct = default) => Fingerprint(Select(mapId), ct);

    public IReadOnlyList<Cache.DiscoveredCacheSet> DiscoverEligibleSets()
    {
        var collected = new List<(bool IsLive, Cache.DiscoveredCacheSet Set)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSets(IEnumerable<Cache.DiscoveredCacheSet> sets, bool isLive)
        {
            foreach (var s in sets)
            {
                if (s.MapKey.Scene != 2) continue;
                if (uid is not null && !string.Equals(s.Uid, uid, StringComparison.OrdinalIgnoreCase)) continue;
                string dedup = $"{Path.GetFullPath(s.RootPath)}|{s.Uid}|{s.MapKey.Prefix}";
                if (seen.Add(dedup))
                    collected.Add((isLive, s));
            }
        }

        // 1. Live read-only game cache discovery first when no explicit single-snapshot override locks us.
        bool explicitSingleRoot = !string.IsNullOrWhiteSpace(snapshotRoot) && IsDirectCacheRoot(snapshotRoot);
        if (!explicitSingleRoot)
        {
            try { AddSets(Cache.GameCacheSnapshotService.DiscoverCacheSets(), isLive: true); }
            catch { }
        }

        // 2. Explicit snapshotRoot (either direct root or parent cache_snapshot folder containing <hash> dirs).
        if (!string.IsNullOrWhiteSpace(snapshotRoot) && Directory.Exists(snapshotRoot))
        {
            foreach (string sub in EnumerateCacheRoots(snapshotRoot, maxDepth: 2))
            {
                var found = Cache.GameCacheSnapshotService.DiscoverCacheSets(customRootOverride: sub)
                    .Where(s => string.Equals(
                        Path.TrimEndingDirectorySeparator(sub),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.RootPath)),
                        StringComparison.OrdinalIgnoreCase));
                AddSets(found, isLive: false);
            }
        }

        // 3. Relative upward probe for local/release cache_snapshot folders when not locked to a single root.
        if (!explicitSingleRoot)
        {
            foreach (string snapParent in ProbeSnapshotParents())
            {
                foreach (string sub in EnumerateCacheRoots(snapParent, maxDepth: 2))
                {
                    var found = Cache.GameCacheSnapshotService.DiscoverCacheSets(customRootOverride: sub)
                        .Where(s => string.Equals(
                            Path.TrimEndingDirectorySeparator(sub),
                            Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.RootPath)),
                            StringComparison.OrdinalIgnoreCase));
                    AddSets(found, isLive: false);
                }
            }
        }

        return collected
            .OrderByDescending(x => x.IsLive)
            .ThenByDescending(x => x.Set.LastWriteUtc)
            .ThenByDescending(x => x.Set.LayerCount)
            .Select(x => x.Set)
            .ToArray();
    }

    private Cache.DiscoveredCacheSet Select(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Map ID required.", nameof(id));

        string trimmed = id.Trim();
        bool autoMatch = trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.Equals("island", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.Equals("default", StringComparison.OrdinalIgnoreCase);

        string normalized = autoMatch
            ? trimmed
            : trimmed.All(char.IsDigit) ? "2_" + trimmed : trimmed;

        var eligible = DiscoverEligibleSets();
        if (eligible.Count == 0)
            throw new DirectoryNotFoundException("No valid island cache or snapshot directories found.");

        var matches = autoMatch
            ? eligible
            : eligible.Where(s => string.Equals(s.MapKey.Prefix, normalized, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (matches.Count == 0)
            throw new FileNotFoundException($"Island cache not found for map '{id}'.");

        return matches[0];
    }

    private static bool IsDirectCacheRoot(string dir) =>
        Directory.Exists(Path.Combine(dir, "Navmesh")) &&
        Directory.Exists(Path.Combine(dir, "BlockTerrainInfo"));

    private static IEnumerable<string> EnumerateCacheRoots(string root, int maxDepth)
    {
        string full = Path.GetFullPath(root);
        if (IsDirectCacheRoot(full))
        {
            yield return full;
            yield break;
        }
        if (maxDepth <= 0) yield break;

        string[] children;
        try { children = Directory.GetDirectories(full); }
        catch { yield break; }

        foreach (string child in children)
        {
            foreach (string match in EnumerateCacheRoots(child, maxDepth - 1))
                yield return match;
        }
    }

    private static IEnumerable<string> ProbeSnapshotParents()
    {
        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();
        foreach (string rel in new[]
        {
            Path.Combine(AppPathResolver.InstallRoot, "data", "blueprint_guide", "cache_snapshot"),
            Path.Combine(AppPathResolver.InstallRoot, "data", "map_scanner", "cache_snapshot"),
            Path.Combine(AppPathResolver.InstallRoot, "data", "navigation", "cache_snapshot")
        })
        {
            if (Directory.Exists(rel))
            {
                string full = Path.GetFullPath(rel);
                if (yielded.Add(full)) results.Add(full);
            }
        }
        string? cursor = AppContext.BaseDirectory;
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(cursor); depth++)
        {
            string[] rels =
            [
                Path.Combine(cursor, "data", "blueprint_guide", "cache_snapshot"),
                Path.Combine(cursor, "data", "map_scanner", "cache_snapshot"),
                Path.Combine(cursor, "release", "data", "blueprint_guide", "cache_snapshot"),
                Path.Combine(cursor, "release", "data", "map_scanner", "cache_snapshot")
            ];
            foreach (string candidate in rels)
            {
                if (Directory.Exists(candidate))
                {
                    string full = Path.GetFullPath(candidate);
                    if (yielded.Add(full)) results.Add(full);
                }
            }
            cursor = Directory.GetParent(cursor)?.FullName;
        }
        return results;
    }

    private static string Fingerprint(Cache.DiscoveredCacheSet set, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(set.Uid + "|" + set.MapKey.Prefix));
        Add(set.LatestNavmeshPath);
        foreach (string name in Cache.GameCacheSnapshotService.RequiredLayers)
        {
            string path = Path.Combine(set.BtidDir, $"{set.MapKey.Prefix}_{name}.bin");
            if (!File.Exists(path)) continue;
            Add(path);
        }
        if (Cache.UblkTerrainParser.FindMatchingFile(set.RootPath, set.MapKey, set.Uid) is { } ublk)
            Add(ublk);
        return Convert.ToHexString(hash.GetHashAndReset());

        void Add(string path)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(path)));
            hash.AppendData(BitConverter.GetBytes(File.GetLastWriteTimeUtc(path).Ticks));
            hash.AppendData(SHA256.HashData(Cache.GameCacheSnapshotService.ReadAllBytesShared(path)));
        }
    }
}
