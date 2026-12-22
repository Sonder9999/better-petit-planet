using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

public sealed record MapKey(int Scene = 2, int MapId = 0)
{
    public string Prefix => $"{Scene}_{MapId}";
}

public sealed record GameCacheSnapshot(
    string SnapshotRoot,
    string Uid,
    string NavmeshPath,
    IReadOnlyDictionary<string, string> LayerPaths,
    MapKey MapKey,
    string? UblkCachePath = null,
    DateTime? NavmeshLastWriteUtc = null,
    DateTime? LatestBtidLastWriteUtc = null,
    DateTime? UblkLastWriteUtc = null)
{
    public GameCacheSnapshot(
        string snapshotRoot,
        string uid,
        string navmeshPath,
        IReadOnlyDictionary<string, string> layerPaths)
        : this(snapshotRoot, uid, navmeshPath, layerPaths, new MapKey())
    {
    }

    public MapKey Key
    {
        get => MapKey;
        init => MapKey = value;
    }

    public IReadOnlyList<string> MissingLayers => GameCacheSnapshotService.RequiredLayers
        .Where(layer => !LayerPaths.ContainsKey(layer))
        .ToArray();
}

public sealed record DiscoveredCacheSet(
    string RootPath,
    string Uid,
    MapKey MapKey,
    string NavmeshDir,
    string BtidDir,
    string LatestNavmeshPath,
    DateTime LastWriteUtc,
    int LayerCount,
    string? UblkCachePath = null)
{
    public string DisplayLabel => $"UID {Uid} · {MapKey.Prefix}";
}

/// <summary>
/// Discovers the local Petit Planet BTID/NVDB terrain cache and copies an immutable
/// read-only snapshot (FileShare.ReadWrite) into BetterPetitPlanet's private data folder.
/// Supports auto-discovering any Scene-2 home island MapId
/// and gracefully handles absent optional BTID layers (such as Farmland or SeaCatchingArea).
/// Never modifies or locks any game files.
/// </summary>
public static partial class GameCacheSnapshotService
{
    public static readonly string[] KnownLayers =
        ["Beach", "Cliff", "Farmland", "Fishing", "OpenArea", "RiverBank", "SeaCatchingArea"];

    public static readonly string[] RequiredLayers = KnownLayers;

    [GeneratedRegex(@"^Uid_([0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex UidDirRegex();

    [GeneratedRegex(@"^navmesh_([0-9]+)_([0-9]+)_[-0-9]+\.nav$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NavmeshFileRegex();

    public static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream(fs.CanSeek ? (int)Math.Min(fs.Length, int.MaxValue) : 0);
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    public static IReadOnlyList<DiscoveredCacheSet> DiscoverCacheSets(
        string? customRootOverride = null,
        string? gameExecutablePath = null,
        MapKey? filterKey = null)
    {
        var candidateRoots = CollectCandidateCacheRoots(gameExecutablePath, customRootOverride);
        if (candidateRoots.Count == 0)
            return [];

        var bestByGroup = new Dictionary<(string Root, string Uid, int Scene, int MapId), GameCacheSnapshot>();
        foreach (string root in candidateRoots)
        {
            foreach (var match in EnumerateValidSets(root, filterKey))
            {
                var groupKey = (
                    Path.GetFullPath(match.SnapshotRoot).ToUpperInvariant(),
                    match.Uid,
                    match.MapKey.Scene,
                    match.MapKey.MapId);
                if (!bestByGroup.TryGetValue(groupKey, out var existing) ||
                    File.GetLastWriteTimeUtc(match.NavmeshPath) > File.GetLastWriteTimeUtc(existing.NavmeshPath))
                {
                    bestByGroup[groupKey] = match;
                }
            }
        }

        return bestByGroup.Values
            .Select(item => new DiscoveredCacheSet(
                RootPath: item.SnapshotRoot,
                Uid: item.Uid,
                MapKey: item.MapKey,
                NavmeshDir: Path.GetDirectoryName(item.NavmeshPath) ?? Path.Combine(item.SnapshotRoot, "Navmesh", $"Uid_{item.Uid}"),
                BtidDir: Path.Combine(item.SnapshotRoot, "BlockTerrainInfo", $"Uid_{item.Uid}"),
                LatestNavmeshPath: item.NavmeshPath,
                LastWriteUtc: File.GetLastWriteTimeUtc(item.NavmeshPath),
                LayerCount: item.LayerPaths.Count,
                UblkCachePath: item.UblkCachePath))
            .OrderByDescending(item => item.LastWriteUtc)
            .ToList();
    }

    public static GameCacheSnapshot SyncReadOnlySnapshot(
        string destinationRoot,
        string? gameExecutablePath = null,
        MapKey? key = null,
        ILogger? logger = null,
        string? customRootOverride = null,
        string? uidFilter = null,
        bool requireUniqueUid = false,
        bool requireAllCoreLayers = false)
    {
        if (!string.IsNullOrWhiteSpace(uidFilter) && uidFilter.Any(c => c < '0' || c > '9'))
            throw new ArgumentException("UID must contain only digits.", nameof(uidFilter));

        var candidateRoots = CollectCandidateCacheRoots(gameExecutablePath, customRootOverride);
        if (candidateRoots.Count == 0)
        {
            throw new DirectoryNotFoundException(
                "未找到游戏本地缓存目录（LocalLow\\miHoYo）。请先在「设置」中配置游戏路径，或手动指定缓存目录。");
        }

        var discovered = new List<GameCacheSnapshot>();
        foreach (string root in candidateRoots)
        {
            foreach (var match in EnumerateValidSets(root, key, requireAllCoreLayers))
            {
                if (!string.IsNullOrWhiteSpace(uidFilter) &&
                    !string.Equals(match.Uid, uidFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                discovered.Add(match);
            }
        }

        if (discovered.Count == 0)
        {
            string targetHint = key is not null ? key.Prefix : "自己星球 (Scene 2)";
            throw new FileNotFoundException(
                $"在本地缓存中未找到有效的 {targetHint} 地形数据（Navmesh + BTID）。请先进入自己星球加载地图后再试。");
        }

        if (requireUniqueUid && string.IsNullOrWhiteSpace(uidFilter) &&
            discovered.Select(item => item.Uid).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            throw new InvalidOperationException("缓存中存在多个 UID，请明确指定当前账号 UID，不能仅凭修改时间选择账号。");
        }

        // Pick the newest matching navmesh across all discovered UIDs/folders/mapIds
        var latest = discovered
            .OrderByDescending(item => File.GetLastWriteTimeUtc(item.NavmeshPath).Ticks)
            .First();

        string destFull = Path.GetFullPath(destinationRoot);
        string srcFull = Path.GetFullPath(latest.SnapshotRoot);
        if (IsPathOverlapping(destFull, srcFull))
            throw new InvalidOperationException($"快照目标目录不能与游戏缓存目录重叠: {destFull}");

        var inputPaths = new List<string> { latest.NavmeshPath };
        inputPaths.AddRange(latest.LayerPaths.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value));
        string? ublkRelPath = null;
        if (!string.IsNullOrWhiteSpace(latest.UblkCachePath) && File.Exists(latest.UblkCachePath))
        {
            inputPaths.Add(latest.UblkCachePath);
            ublkRelPath = Path.GetRelativePath(srcFull, latest.UblkCachePath);
        }

        var relPaths = inputPaths.Select(p => Path.GetRelativePath(srcFull, p)).ToList();
        var beforeMeta = inputPaths.Select(p =>
        {
            var fi = new FileInfo(p);
            return (fi.Length, fi.LastWriteTimeUtc.Ticks);
        }).ToList();

        DateTime navmeshUtc = new(beforeMeta[0].Ticks, DateTimeKind.Utc);
        int btidCount = latest.LayerPaths.Count;
        DateTime? latestBtidUtc = btidCount > 0
            ? new DateTime(beforeMeta.Skip(1).Take(btidCount).Max(m => m.Ticks), DateTimeKind.Utc)
            : null;
        DateTime? ublkUtc = ublkRelPath is not null
            ? new DateTime(beforeMeta[^1].Ticks, DateTimeKind.Utc)
            : null;

        string digest = ComputeMetaDigest(relPaths, beforeMeta);
        string publishedDir = Path.Combine(destFull, digest);

        if (Directory.Exists(publishedDir) && relPaths.All(r => File.Exists(Path.Combine(publishedDir, r))))
        {
            logger?.LogInformation(
                "Reusing existing read-only cache snapshot for UID {Uid} ({MapKey}): {Dir}",
                latest.Uid, latest.MapKey.Prefix, publishedDir);
            return BuildSnapshotFromRoot(
                publishedDir,
                latest.Uid,
                Path.GetRelativePath(srcFull, latest.NavmeshPath),
                latest.LayerPaths.Keys,
                latest.MapKey,
                ublkRelPath,
                navmeshUtc,
                latestBtidUtc,
                ublkUtc);
        }

        Directory.CreateDirectory(destFull);
        string stagingDir = Path.Combine(destFull, $".sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            for (int i = 0; i < inputPaths.Count; i++)
            {
                string srcFile = inputPaths[i];
                string dstFile = Path.Combine(stagingDir, relPaths[i]);
                Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                CopyReadOnlyShared(srcFile, dstFile);
            }

            // Ensure game did not mutate cache files mid-copy
            for (int i = 0; i < inputPaths.Count; i++)
            {
                var fi = new FileInfo(inputPaths[i]);
                if (fi.Length != beforeMeta[i].Length || fi.LastWriteTimeUtc.Ticks != beforeMeta[i].Ticks)
                    throw new IOException("拷贝过程中游戏缓存发生更新，请稍后重试。");
            }

            if (Directory.Exists(publishedDir))
                Directory.Delete(publishedDir, recursive: true);
            Directory.Move(stagingDir, publishedDir);

            // Keep only the latest 2 immutable snapshots in each cache_snapshot root to prevent unbounded disk growth.
            BetterPetitPlanet.Core.Services.DiagnosticPolicy.PruneOldEntries(
                destFull,
                maxKeep: 2,
                directories: true,
                protectedPath: publishedDir);

            logger?.LogDebug(
                "Copied read-only BTID/NVDB snapshot for UID {Uid} ({MapKey}, {Count} files) to {Dir}",
                latest.Uid, latest.MapKey.Prefix, inputPaths.Count, publishedDir);

            return BuildSnapshotFromRoot(
                publishedDir,
                latest.Uid,
                Path.GetRelativePath(srcFull, latest.NavmeshPath),
                latest.LayerPaths.Keys,
                latest.MapKey,
                ublkRelPath,
                navmeshUtc,
                latestBtidUtc,
                ublkUtc);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
            }
        }
    }

    private static List<string> CollectCandidateCacheRoots(string? gameExecutablePath, string? customRootOverride = null)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 0. Explicit manual override directory takes priority when specified
        if (!string.IsNullOrWhiteSpace(customRootOverride) && Directory.Exists(customRootOverride))
        {
            AddIfHasNavmesh(roots, customRootOverride);
            if (roots.Count > 0)
                return [.. roots];
        }

        // 1. Standard Unity persistentDataPath: %USERPROFILE%\AppData\LocalLow\miHoYo\*
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string? appDataRoot = Directory.GetParent(localAppData)?.FullName;
            if (!string.IsNullOrWhiteSpace(appDataRoot))
            {
                string mihoyoDir = Path.Combine(appDataRoot, "LocalLow", "miHoYo");
                if (Directory.Exists(mihoyoDir))
                {
                    foreach (string sub in Directory.GetDirectories(mihoyoDir))
                        AddIfHasNavmesh(roots, sub);
                }
            }
        }

        // 2. Also probe relative to user-configured GameExecutablePath if provided
        if (!string.IsNullOrWhiteSpace(gameExecutablePath))
        {
            string? exeDir = File.Exists(gameExecutablePath)
                ? Path.GetDirectoryName(gameExecutablePath)
                : Directory.Exists(gameExecutablePath) ? gameExecutablePath : null;
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                AddIfHasNavmesh(roots, exeDir);
                foreach (string sub in Directory.GetDirectories(exeDir))
                    AddIfHasNavmesh(roots, sub);
            }
        }

        return [.. roots];
    }

    private static void AddIfHasNavmesh(HashSet<string> roots, string dir)
    {
        if (Directory.Exists(Path.Combine(dir, "Navmesh")) &&
            Directory.Exists(Path.Combine(dir, "BlockTerrainInfo")))
        {
            roots.Add(Path.GetFullPath(dir));
        }

        try
        {
            foreach (string sub in Directory.GetDirectories(dir))
            {
                if (Directory.Exists(Path.Combine(sub, "Navmesh")) &&
                    Directory.Exists(Path.Combine(sub, "BlockTerrainInfo")))
                {
                    roots.Add(Path.GetFullPath(sub));
                }
            }
        }
        catch { }
    }

    private static IEnumerable<GameCacheSnapshot> EnumerateValidSets(
        string root,
        MapKey? filterKey,
        bool requireAllCoreLayers = false)
    {
        string navRoot = Path.Combine(root, "Navmesh");
        string btidRoot = Path.Combine(root, "BlockTerrainInfo");
        if (!Directory.Exists(navRoot) || !Directory.Exists(btidRoot)) yield break;

        foreach (string uidDir in Directory.GetDirectories(navRoot, "Uid_*"))
        {
            string dirName = Path.GetFileName(uidDir);
            var m = UidDirRegex().Match(dirName);
            if (!m.Success) continue;
            string uid = m.Groups[1].Value;

            string layerDir = Path.Combine(btidRoot, dirName);
            if (!Directory.Exists(layerDir)) continue;

            string navPattern = filterKey is not null ? $"navmesh_{filterKey.Prefix}_*.nav" : "navmesh_2_*.nav";
            foreach (string nav in Directory.GetFiles(uidDir, navPattern))
            {
                var navMatch = NavmeshFileRegex().Match(Path.GetFileName(nav));
                if (!navMatch.Success) continue;
                int scene = int.Parse(navMatch.Groups[1].Value);
                int mapId = int.Parse(navMatch.Groups[2].Value);
                var key = new MapKey(scene, mapId);
                if (filterKey is not null && (key.Scene != filterKey.Scene || key.MapId != filterKey.MapId))
                    continue;

                var layers = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (string layer in KnownLayers)
                {
                    string path = Path.Combine(layerDir, $"{key.Prefix}_{layer}.bin");
                    if (File.Exists(path))
                        layers[layer] = path;
                }

                if (requireAllCoreLayers)
                {
                    // Some islands/edits omit Farmland or Fishing; the five core terrain layers must exist.
                    if (RequiredLayers.Any(layer => layer != "Farmland" && layer != "Fishing" && !layers.ContainsKey(layer)))
                        continue;
                }
                else if (!layers.ContainsKey("Beach") && !layers.ContainsKey("OpenArea"))
                {
                    // Require at least one core ground layer (Beach or OpenArea) alongside Navmesh.
                    continue;
                }

                string? ublkPath = FindMatchingUblkCache(root, uid, key);
                yield return new GameCacheSnapshot(root, uid, nav, layers, key, ublkPath);
            }
        }
    }

    private static string? FindMatchingUblkCache(string root, string uidText, MapKey key)
    {
        if (!uint.TryParse(uidText, out uint uid))
            return null;

        string ugcDir = Path.Combine(root, "SceneCache", "SceneUgcCache");
        if (!Directory.Exists(ugcDir))
            return null;

        string? bestPath = null;
        long bestTicks = long.MinValue;
        try
        {
            foreach (string file in Directory.GetFiles(ugcDir, "*.cache"))
            {
                if (!UblkTerrainParser.TryReadHeaderFromFile(file, out var hdr))
                    continue;
                if (hdr.Scene == (uint)key.Scene && hdr.MapId == (uint)key.MapId && hdr.Uid == uid)
                {
                    long ticks = File.GetLastWriteTimeUtc(file).Ticks;
                    if (ticks > bestTicks)
                    {
                        bestTicks = ticks;
                        bestPath = file;
                    }
                }
            }
        }
        catch { }

        return bestPath;
    }

    private static GameCacheSnapshot BuildSnapshotFromRoot(
        string root,
        string uid,
        string navRelPath,
        IEnumerable<string> presentLayers,
        MapKey key,
        string? ublkRelPath = null,
        DateTime? navmeshLastWriteUtc = null,
        DateTime? latestBtidLastWriteUtc = null,
        DateTime? ublkLastWriteUtc = null)
    {
        var layers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string layer in presentLayers)
        {
            string p = Path.Combine(root, "BlockTerrainInfo", $"Uid_{uid}", $"{key.Prefix}_{layer}.bin");
            if (File.Exists(p))
                layers[layer] = p;
        }
        string? ublkFull = !string.IsNullOrWhiteSpace(ublkRelPath)
            ? Path.Combine(root, ublkRelPath)
            : null;
        if (ublkFull is not null && !File.Exists(ublkFull))
            ublkFull = null;

        return new GameCacheSnapshot(
            root,
            uid,
            Path.Combine(root, navRelPath),
            layers,
            key,
            ublkFull,
            navmeshLastWriteUtc,
            latestBtidLastWriteUtc,
            ublkLastWriteUtc);
    }

    private static void CopyReadOnlyShared(string sourcePath, string destinationPath)
    {
        DateTime srcUtc = File.GetLastWriteTimeUtc(sourcePath);
        using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.CopyTo(dst);
        }
        try { File.SetLastWriteTimeUtc(destinationPath, srcUtc); } catch { }
    }

    private static string ComputeMetaDigest(List<string> relPaths, List<(long Length, long Ticks)> meta)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < relPaths.Count; i++)
            sb.Append(relPaths[i]).Append('|').Append(meta[i].Length).Append('|').Append(meta[i].Ticks).Append('\n');
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }

    private static bool IsPathOverlapping(string a, string b)
    {
        string na = a.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string nb = b.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return na.StartsWith(nb, StringComparison.OrdinalIgnoreCase) ||
               nb.StartsWith(na, StringComparison.OrdinalIgnoreCase);
    }
}
