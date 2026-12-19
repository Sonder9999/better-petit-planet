using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaRichWikiService
{
    private const string ManifestCacheFile = "collections_manifest.json";
    private const string DefaultDoughPath = "/ui/cur_200002.webp";

    // 进程级限流与同键请求合并：防止频繁切换或重复点击触发 Gameta 限流
    private static readonly SemaphoreSlim RemoteCollectionGate = new(2, 2);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CollectionKeyLocks = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex ModulePreloadRegex = new(
        @"<link\b[^>]*rel=""modulepreload""[^>]*href=""(?<href>/petit-planet/_nuxt/[^""]+\.js)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ManifestEntryRegex = new(
        @"""\.\./data/(?<path>[^""]+\.json)""\s*:\s*\(\)\s*=>[^`""']*import\([`""']\./(?<chunk>[^`""']+\.js)[`""']\)",
        RegexOptions.Compiled);

    private static readonly Regex HighlightTagRegex = new(
        @"</?style(?:=[^>]*)?>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record CollectionManifestCache(
        Dictionary<string, string> Chunks,
        DateTimeOffset UpdatedAt);

    public async Task<GametaCollectionCatalog> GetCollectionCatalogAsync(
        string kind,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        string normalizedKind = NormalizeCollectionKind(kind);
        string cacheFile = $"collections_{normalizedKind}.json";

        // 优先命中本地磁盘缓存（无需拿远端限流信号量）
        var cached = await TryReadCacheAsync<GametaCollectionCatalog>(cacheFile, ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && cached.Items.Count > 0 && IsCollectionCacheFresh(cached.UpdatedAt))
        {
            return cached with { FromCache = true };
        }

        // 按数据模块维度加锁（鱼/虫/海滨共享 fauna 模块），避免重复并发请求同一远端文件
        string moduleName = GetModuleFileName(normalizedKind);
        var keyLock = CollectionKeyLocks.GetOrAdd($"{_options.CacheKey}:mod:{moduleName}", static _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 双重检查：等待期间可能已被其他请求写入本地缓存
            var recheck = await TryReadCacheAsync<GametaCollectionCatalog>(cacheFile, ct).ConfigureAwait(false);
            if (!forceRefresh && recheck is not null && recheck.Items.Count > 0 && IsCollectionCacheFresh(recheck.UpdatedAt))
            {
                return recheck with { FromCache = true };
            }

            try
            {
                var node = await FetchDataModuleAsync(moduleName, forceRefresh, ct).ConfigureAwait(false);
                if (node is JsonObject root)
                {
                    var now = _clock.GetUtcNow();
                    if (moduleName == "fauna.json")
                    {
                        var allFauna = await Task.Run(() => ParseFaunaCatalogs(root, now), ct).ConfigureAwait(false);
                        foreach (var (subKind, catalog) in allFauna)
                        {
                            if (catalog.Items.Count > 0)
                                await WriteCacheAsync($"collections_{subKind}.json", catalog, ct).ConfigureAwait(false);
                        }
                        if (allFauna.TryGetValue(normalizedKind, out var matched) && matched.Items.Count > 0)
                            return matched;
                    }
                    else
                    {
                        var parsed = await Task.Run(() => ParseSingleModuleCatalog(normalizedKind, root, now), ct).ConfigureAwait(false);
                        if (parsed.Items.Count > 0)
                        {
                            await WriteCacheAsync(cacheFile, parsed, ct).ConfigureAwait(false);
                            return parsed;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Gameta.CollectionsFetchUnavailable Kind={Kind} ErrorType={ErrorType}", normalizedKind, ex.GetType().Name);
            }

            if (recheck is not null && recheck.Items.Count > 0)
                return recheck with { FromCache = true };
            if (cached is not null && cached.Items.Count > 0)
                return cached with { FromCache = true };

            return new GametaCollectionCatalog(
                normalizedKind,
                GametaCollectionKinds.GetTitleKey(normalizedKind),
                string.Empty,
                [],
                [],
                _clock.GetUtcNow(),
                FromCache: false);
        }
        finally
        {
            keyLock.Release();
        }
    }

    private bool IsCollectionCacheFresh(DateTimeOffset updatedAt)
    {
        // 万象收藏图鉴数据稳定，本地缓存至少保持 24 小时，减少远端请求避免限流
        var ttl = _cacheTTL > TimeSpan.FromHours(24) ? _cacheTTL : TimeSpan.FromHours(24);
        return _clock.GetUtcNow() - updatedAt <= ttl;
    }

    private async Task<JsonNode?> FetchDataModuleAsync(string moduleFileName, bool forceManifestRefresh, CancellationToken ct)
    {
        var chunks = await GetDataManifestAsync(forceManifestRefresh, ct).ConfigureAwait(false);
        string? chunkFile = ResolveManifestChunk(chunks, moduleFileName);

        // 若旧 manifest 找不到或站方重建导致 404，自动刷新一次 manifest
        if (string.IsNullOrWhiteSpace(chunkFile) && !forceManifestRefresh)
        {
            chunks = await GetDataManifestAsync(forceRefresh: true, ct).ConfigureAwait(false);
            chunkFile = ResolveManifestChunk(chunks, moduleFileName);
        }

        if (string.IsNullOrWhiteSpace(chunkFile))
            return null;

        string url = $"{BaseURL}/petit-planet/_nuxt/{chunkFile}";
        string? js = await FetchWithRateLimitOrNullAsync(url, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(js) && !forceManifestRefresh)
        {
            chunks = await GetDataManifestAsync(forceRefresh: true, ct).ConfigureAwait(false);
            chunkFile = ResolveManifestChunk(chunks, moduleFileName);
            if (!string.IsNullOrWhiteSpace(chunkFile))
            {
                js = await FetchWithRateLimitOrNullAsync($"{BaseURL}/petit-planet/_nuxt/{chunkFile}", ct).ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(js))
            return null;

        return await Task.Run(() => JsObjectLiteralParser.ParseModuleDefaultExport(js), ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, string>> GetDataManifestAsync(bool forceRefresh, CancellationToken ct)
    {
        var cached = await TryReadCacheAsync<CollectionManifestCache>(ManifestCacheFile, ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && cached.Chunks.Count > 0 && IsCollectionCacheFresh(cached.UpdatedAt))
            return cached.Chunks;

        var gate = CollectionKeyLocks.GetOrAdd($"{_options.CacheKey}:manifest", static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var recheck = await TryReadCacheAsync<CollectionManifestCache>(ManifestCacheFile, ct).ConfigureAwait(false);
            if (!forceRefresh && recheck is not null && recheck.Chunks.Count > 0 && IsCollectionCacheFresh(recheck.UpdatedAt))
                return recheck.Chunks;

            string html = await FetchWithRateLimitAsync($"{BaseURL}{LocaleBase}/crops/", ct).ConfigureAwait(false);
            var preloads = ModulePreloadRegex.Matches(html)
                .Select(m => m.Groups["href"].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Reverse()
                .ToList();

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string href in preloads)
            {
                string? js = await FetchWithRateLimitOrNullAsync(ToFullURL(href), ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(js) || !js.Contains("../data/", StringComparison.Ordinal))
                    continue;

                foreach (Match entry in ManifestEntryRegex.Matches(js))
                {
                    string dataPath = entry.Groups["path"].Value;
                    string chunk = entry.Groups["chunk"].Value;
                    map[dataPath] = chunk;
                }

                if (map.Count > 0)
                    break;
            }

            if (map.Count > 0)
            {
                await WriteCacheAsync(ManifestCacheFile, new CollectionManifestCache(map, _clock.GetUtcNow()), ct).ConfigureAwait(false);
                return map;
            }

            return recheck?.Chunks ?? cached?.Chunks ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            gate.Release();
        }
    }

    private string? ResolveManifestChunk(Dictionary<string, string> chunks, string moduleFileName)
    {
        string localeKey = _options.Locale.Equals("en", StringComparison.OrdinalIgnoreCase)
            ? moduleFileName
            : $"{_options.Locale}/{moduleFileName}";

        if (chunks.TryGetValue(localeKey, out var localized))
            return localized;
        if (chunks.TryGetValue($"zh-hans/{moduleFileName}", out var zh))
            return zh;
        if (chunks.TryGetValue(moduleFileName, out var fallback))
            return fallback;
        return null;
    }

    private async Task<string> FetchWithRateLimitAsync(string url, CancellationToken ct)
    {
        await RemoteCollectionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await FetchStringWithRetryAsync(url, ct).ConfigureAwait(false);
        }
        finally
        {
            RemoteCollectionGate.Release();
        }
    }

    private async Task<string?> FetchWithRateLimitOrNullAsync(string url, CancellationToken ct)
    {
        await RemoteCollectionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await FetchStringOrNullAsync(url, ct).ConfigureAwait(false);
        }
        finally
        {
            RemoteCollectionGate.Release();
        }
    }

    private GametaCollectionCatalog ParseSingleModuleCatalog(string kind, JsonObject root, DateTimeOffset now) => kind switch
    {
        GametaCollectionKinds.Crops => ParseCropsCatalog(root, now),
        GametaCollectionKinds.Flowers => ParseFlowersCatalog(root, now),
        GametaCollectionKinds.Trees => ParseTreesCatalog(root, now),
        GametaCollectionKinds.Furniture => ParseFurnitureCatalog(root, now),
        GametaCollectionKinds.Clothes => ParseClothesCatalog(root, now),
        GametaCollectionKinds.Outfits => ParseOutfitsCatalog(root, now),
        GametaCollectionKinds.Materials => ParseMaterialsCatalog(root, now),
        _ => new GametaCollectionCatalog(kind, GametaCollectionKinds.GetTitleKey(kind), string.Empty, [], [], now, false)
    };

    private static string NormalizeCollectionKind(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return GametaCollectionKinds.Crops;
        return kind.Trim().ToLowerInvariant() switch
        {
            "fish" => GametaCollectionKinds.Fish,
            "bug" or "bugs" => GametaCollectionKinds.Bugs,
            "shore" or "shore-creatures" => GametaCollectionKinds.ShoreCreatures,
            "crop" or "crops" => GametaCollectionKinds.Crops,
            "flower" or "flowers" => GametaCollectionKinds.Flowers,
            "tree" or "trees" => GametaCollectionKinds.Trees,
            "furniture" => GametaCollectionKinds.Furniture,
            "clothes" => GametaCollectionKinds.Clothes,
            "outfit" or "outfits" => GametaCollectionKinds.Outfits,
            "material" or "materials" => GametaCollectionKinds.Materials,
            _ => kind.Trim().ToLowerInvariant()
        };
    }

    private static string GetModuleFileName(string normalizedKind) => normalizedKind switch
    {
        GametaCollectionKinds.Fish or GametaCollectionKinds.Bugs or GametaCollectionKinds.ShoreCreatures => "fauna.json",
        GametaCollectionKinds.Crops => "crops.json",
        GametaCollectionKinds.Flowers => "flowers.json",
        GametaCollectionKinds.Trees => "trees.json",
        GametaCollectionKinds.Furniture => "furniture.json",
        GametaCollectionKinds.Clothes => "clothes.json",
        GametaCollectionKinds.Outfits => "outfits.json",
        GametaCollectionKinds.Materials => "materials.json",
        _ => $"{normalizedKind}.json"
    };

    private static string NormalizeQualityTag(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "blue" => "blue",
        "purple" => "purple",
        "gold" => "gold",
        "prismatic" => "prismatic",
        _ => "grey"
    };

    private static string GetQualityKey(string tag) => $"Wiki.Collection.Quality.{tag}";

    private static string MapFurnitureParentGroup(string? raw) => (raw ?? string.Empty).Trim() switch
    {
        "Basic Furniture" => "Wiki.Collection.Furniture.Basic",
        "Functional" => "Wiki.Collection.Furniture.Functional",
        "Surfaces" => "Wiki.Collection.Furniture.Surfaces",
        "Decor" => "Wiki.Collection.Furniture.Decor",
        "Plants" => "Wiki.Collection.Furniture.Plants",
        "Outdoors" => "Wiki.Collection.Furniture.Outdoors",
        var other => other
    };

    private static bool[] ParseSeasonFlags(JsonArray? arr)
    {
        if (arr is null || arr.Count < 4) return [];
        return
        [
            BoolVal(arr[0]) == true,
            BoolVal(arr[1]) == true,
            BoolVal(arr[2]) == true,
            BoolVal(arr[3]) == true
        ];
    }

    private static int? IntVal(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out int i)) return i;
            if (v.TryGetValue<long>(out long l)) return (int)l;
            if (v.TryGetValue<double>(out double d)) return (int)Math.Round(d);
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out int si)) return si;
        }
        return null;
    }

    private string BuildCardTileIpx(string? relPath) => BuildIpxPath(relPath, "q_80&fit_inside&s_132x92");
    private string BuildClothesTileIpx(string? relPath) => BuildIpxPath(relPath, "w_124&q_80");
    private string BuildOutfitTileIpx(string? relPath) => BuildIpxPath(relPath, "h_260&q_80");
    private string BuildOutfitBgIpx(string? relPath) => BuildIpxPath(relPath, "w_200");
    private string BuildSmallIpx(string? relPath) => BuildIpxPath(relPath, "q_80&fit_inside&s_36x36");
    private string BuildHeroIpx(string? relPath) => BuildIpxPath(relPath, "q_80");

    private string BuildIpxPath(string? relPath, string modifiers)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return string.Empty;
        string trimmed = relPath.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        if (trimmed.StartsWith("/petit-planet/", StringComparison.OrdinalIgnoreCase))
        {
            return ToFullURL(trimmed);
        }
        string rel = trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        return $"{BaseURL}/petit-planet/_ipx/{modifiers}{rel}";
    }

    private static string StripGameRichTags(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return HighlightTagRegex.Replace(raw, string.Empty).Trim();
    }
}
