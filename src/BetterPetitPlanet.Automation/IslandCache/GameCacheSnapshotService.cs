using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BetterPetitPlanet.Automation.IslandCache;

public sealed record MapKey(int Scene = 2, int MapId = 10000031)
{
    public string Prefix => $"{Scene}_{MapId}";
}

public sealed record GameCacheSnapshot(
    string SnapshotRoot,
    string UID,
    string NavmeshPath,
    IReadOnlyDictionary<string, string> LayerPaths,
    MapKey MapKey,
    string? UBLKCachePath)
{
    internal static readonly string[] RequiredLayers =
        ["Beach", "Cliff", "Farmland", "Fishing", "OpenArea", "RiverBank", "SeaCatchingArea"];

    public DateTime NavmeshUTC { get; init; }
    public DateTime LatestBTIDUTC { get; init; }
    public DateTime? UBLKUTC { get; init; }
}

internal sealed partial class IslandCacheSession
{
    /// <summary>
    /// Discovers the local Petit Planet BTID/NVDB terrain cache and copies an immutable
    /// read-only snapshot (FileShare.ReadWrite) into BetterPetitPlanet's private data folder.
    /// Never modifies or locks any game files.
    /// </summary>
    private static partial class GameCacheSnapshotService
    {
        [GeneratedRegex(@"^Uid_([0-9]+)$", RegexOptions.CultureInvariant)]
        private static partial Regex UIDDirRegex();

        [GeneratedRegex(@"^navmesh_([0-9]+)_([0-9]+)_[^\\/]+\.nav$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
        private static partial Regex NavmeshFileRegex();

        public static IReadOnlyList<GameCacheSnapshot> DiscoverCacheSets(
            IEnumerable<string> searchRoots, MapKey? key, CancellationToken stop)
        {
            var discovered = new List<GameCacheSnapshot>();
            foreach (string root in CollectCandidateCacheRoots(searchRoots, stop))
            {
                stop.ThrowIfCancellationRequested();
                discovered.AddRange(EnumerateValidSets(root, key));
            }
            return discovered.OrderByDescending(item => File.GetLastWriteTimeUtc(item.NavmeshPath))
                .DistinctBy(item => (item.SnapshotRoot, item.UID, item.MapKey)).ToArray();
        }

        internal static GameCacheSnapshot SyncSelectedSnapshot(
            string destinationRoot, GameCacheSnapshot selected, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            // Re-resolve the latest save file in this exact root, account and map after rotations.
            var latest = EnumerateValidSets(selected.SnapshotRoot, selected.MapKey)
                .Where(item => item.UID == selected.UID)
                .MaxBy(item => File.GetLastWriteTimeUtc(item.NavmeshPath))
                ?? throw new FileNotFoundException("MapCacheTerrainUnavailable");
            return PublishSnapshot(destinationRoot, latest, stop);
        }

        private static GameCacheSnapshot PublishSnapshot(
            string destinationRoot, GameCacheSnapshot latest, CancellationToken stop)
        {
            string destFull = Path.GetFullPath(destinationRoot);
            string srcFull = Path.GetFullPath(latest.SnapshotRoot);
            if (IsPathOverlapping(destFull, srcFull))
                throw new InvalidOperationException("MapCachePathsOverlap");

            var inputPaths = new List<string> { latest.NavmeshPath };
            inputPaths.AddRange(latest.LayerPaths.Values);

            if (latest.UBLKCachePath is { } cache) inputPaths.Add(cache);
            var relPaths = inputPaths.Select(p => Path.GetRelativePath(srcFull, p)).ToList();
            var beforeMeta = inputPaths.Select(p =>
            {
                var fi = new FileInfo(p);
                return (fi.Length, fi.LastWriteTimeUtc.Ticks);
            }).ToList();

            string digest = ComputeMetaDigest(relPaths, beforeMeta);
            string publishedDir = Path.Combine(destFull, digest);

            if (Directory.Exists(publishedDir) && relPaths.All(r => File.Exists(Path.Combine(publishedDir, r))))
            {
                return PublishedSnapshot();
            }

            GameCacheSnapshot PublishedSnapshot()
            {
                string Published(string path) => Path.Combine(publishedDir, Path.GetRelativePath(srcFull, path));
                return latest with
                {
                    NavmeshUTC = new DateTime(beforeMeta[0].Ticks, DateTimeKind.Utc),
                    LatestBTIDUTC = new DateTime(beforeMeta.Skip(1).Take(latest.LayerPaths.Count).Max(m => m.Ticks), DateTimeKind.Utc),
                    UBLKUTC = latest.UBLKCachePath is null ? null : new DateTime(beforeMeta[^1].Ticks, DateTimeKind.Utc),
                    SnapshotRoot = publishedDir,
                    NavmeshPath = Published(latest.NavmeshPath),
                    LayerPaths = latest.LayerPaths.ToDictionary(pair => pair.Key, pair => Published(pair.Value)),
                    UBLKCachePath = latest.UBLKCachePath is { } path ? Published(path) : null
                };
            }

            Directory.CreateDirectory(destFull);
            string stagingDir = Path.Combine(destFull, $".sync-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDir);

            try
            {
                for (int i = 0; i < inputPaths.Count; i++)
                {
                    stop.ThrowIfCancellationRequested();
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
                        throw new IOException("MapCacheSourceChanged");
                }

                stop.ThrowIfCancellationRequested();
                try
                {
                    Directory.Move(stagingDir, publishedDir);
                }
                catch (IOException) when (relPaths.All(relative => File.Exists(Path.Combine(publishedDir, relative))))
                {
                    // Another scan published the same snapshot.
                }


                return PublishedSnapshot();
            }
            finally
            {
                if (Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, recursive: true); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Trace.TraceWarning("MapCacheCleanupFailed ErrorType={0}", error.GetType().Name);
                    }
                }
            }
        }

        private static IEnumerable<string> CollectCandidateCacheRoots(IEnumerable<string> searchRoots, CancellationToken stop)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 2,
                IgnoreInaccessible = true,
                AttributesToSkip = 0
            };
            foreach (string root in searchRoots)
            {
                stop.ThrowIfCancellationRequested();
                if (!Directory.Exists(root))
                    continue;
                foreach (string directory in Directory.EnumerateDirectories(root, "Navmesh", options))
                {
                    stop.ThrowIfCancellationRequested();
                    // The marker directory is one level below its candidate cache root.
                    string candidate = Path.GetDirectoryName(Path.GetFullPath(directory))!;
                    if (seen.Add(candidate))
                        yield return candidate;
                }
            }
        }

        private static IEnumerable<GameCacheSnapshot> EnumerateValidSets(string root, MapKey? filterKey)
        {
            string navRoot = Path.Combine(root, "Navmesh");
            string btidRoot = Path.Combine(root, "BlockTerrainInfo");
            if (!Directory.Exists(navRoot) || !Directory.Exists(btidRoot)) yield break;

            foreach (string uidDir in Directory.GetDirectories(navRoot, "Uid_*"))
            {
                string dirName = Path.GetFileName(uidDir);
                var m = UIDDirRegex().Match(dirName);
                if (!m.Success) continue;
                string uid = m.Groups[1].Value;

                string layerDir = Path.Combine(btidRoot, dirName);
                if (!Directory.Exists(layerDir)) continue;

                string navPattern = filterKey is not null ? $"navmesh_{filterKey.Prefix}_*.nav" : "navmesh_2_*.nav";
                foreach (string nav in Directory.GetFiles(uidDir, navPattern))
                {
                    var navMatch = NavmeshFileRegex().Match(Path.GetFileName(nav));
                    if (!navMatch.Success) continue;
                    if (!int.TryParse(navMatch.Groups[1].Value, out int scene) ||
                        !int.TryParse(navMatch.Groups[2].Value, out int mapId)) continue;
                    var key = new MapKey(scene, mapId);
                    if (filterKey is not null && (key.Scene != filterKey.Scene || key.MapId != filterKey.MapId))
                        continue;

                    var layers = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (string layer in GameCacheSnapshot.RequiredLayers)
                    {
                        string path = Path.Combine(layerDir, $"{key.Prefix}_{layer}.bin");
                        if (File.Exists(path))
                            layers[layer] = path;
                    }

                    // Require at least one core ground layer (Beach or OpenArea) alongside Navmesh.
                    if (!layers.ContainsKey("Beach") && !layers.ContainsKey("OpenArea"))
                        continue;

                    string? ublkPath = FindMatchingUBLKCache(root, uid, key);
                    yield return new GameCacheSnapshot(root, uid, nav, layers, key, ublkPath);
                }
            }
        }

        private static string? FindMatchingUBLKCache(string root, string uidText, MapKey key)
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
                    if (!UBLKTerrainParser.TryReadHeaderFromFile(file, out var hdr))
                        continue;
                    if (hdr.Scene == (uint)key.Scene && hdr.MapId == (uint)key.MapId && hdr.UID == uid)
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
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("MapUBLKDiscoveryFailed ErrorType={0}", error.GetType().Name);
            }

            return bestPath;
        }

        private static void CopyReadOnlyShared(string sourcePath, string destinationPath)
        {
            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            src.CopyTo(dst);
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
}
