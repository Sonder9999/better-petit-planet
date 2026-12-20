using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Mihoyo;

/// <summary>
/// 按当前市集刷新时段（RefreshEndUnix）隔离的本地最高价缓存：
/// 解决“换一批”时单批未刷出高价导致 Top3 回落的问题，
/// 并在当前时段过期或切换至新时段（如 12:00 / 20:00 刷新或跨天）时自动作废旧数据。
/// </summary>
public sealed class MarketBestPriceCacheStore
{
    public const string DefaultRelativeCachePath = "data/market_best_cache.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private readonly string _cacheFilePath;

    public MarketBestPriceCacheStore()
        : this(Path.Combine(AppPathResolver.InstallRoot, DefaultRelativeCachePath.Replace('/', Path.DirectorySeparatorChar)))
    {
    }

    internal MarketBestPriceCacheStore(string cacheFilePath)
    {
        _cacheFilePath = cacheFilePath ?? throw new ArgumentNullException(nameof(cacheFilePath));
    }

    public IReadOnlyList<MarketListing> LoadValidBest(
        MarketBoardType boardType,
        long currentRefreshEndUnix,
        long? nowUnix = null)
    {
        lock (_sync)
        {
            long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var snapshot = ReadSnapshotNoThrow();
            if (!IsSnapshotValidForSlot(snapshot, boardType, currentRefreshEndUnix, now))
            {
                return Array.Empty<MarketListing>();
            }

            return snapshot!.BestByItem
                .Where(e => !e.IsStalePeriod && e.ItemId > 0)
                .OrderByDescending(e => e.Price)
                .ThenByDescending(e => !string.IsNullOrWhiteSpace(e.VisitCode))
                .ThenBy(e => e.ItemId)
                .ToList();
        }
    }

    public IReadOnlyList<MarketListing> MergeAndSave(
        MarketBoardType boardType,
        long currentRefreshEndUnix,
        IEnumerable<MarketListing> incomingEntries,
        long? nowUnix = null)
    {
        lock (_sync)
        {
            long now = nowUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var byItem = new Dictionary<int, MarketListing>();

            bool slotActive = currentRefreshEndUnix > 0 && now < currentRefreshEndUnix;
            if (slotActive)
            {
                var existing = ReadSnapshotNoThrow();
                if (IsSnapshotValidForSlot(existing, boardType, currentRefreshEndUnix, now))
                {
                    foreach (var item in existing!.BestByItem)
                    {
                        if (!item.IsStalePeriod && item.ItemId > 0)
                        {
                            byItem[item.ItemId] = item;
                        }
                    }
                }
            }

            foreach (var entry in incomingEntries)
            {
                if (entry is null || entry.IsStalePeriod || entry.ItemId <= 0)
                {
                    continue;
                }

                if (!byItem.TryGetValue(entry.ItemId, out var current) || IsBetter(entry, current))
                {
                    byItem[entry.ItemId] = entry;
                }
            }

            var merged = byItem.Values
                .OrderByDescending(e => e.Price)
                .ThenByDescending(e => !string.IsNullOrWhiteSpace(e.VisitCode))
                .ThenBy(e => e.ItemId)
                .ToList();

            if (slotActive)
            {
                WriteSnapshotNoThrow(new MarketBestPriceSnapshot
                {
                    BoardType = boardType.ToString(),
                    RefreshEndUnix = currentRefreshEndUnix,
                    UpdatedAtUnix = now,
                    BestByItem = merged
                });
            }

            return merged;
        }
    }

    private static bool IsBetter(MarketListing candidate, MarketListing existing)
    {
        if (candidate.Price != existing.Price)
        {
            return candidate.Price > existing.Price;
        }

        bool candidateHasCode = !string.IsNullOrWhiteSpace(candidate.VisitCode);
        bool existingHasCode = !string.IsNullOrWhiteSpace(existing.VisitCode);
        return candidateHasCode && !existingHasCode;
    }

    private static bool IsSnapshotValidForSlot(
        MarketBestPriceSnapshot? snapshot,
        MarketBoardType boardType,
        long currentRefreshEndUnix,
        long nowUnix)
    {
        if (snapshot is null || snapshot.BestByItem is null || snapshot.BestByItem.Count == 0)
        {
            return false;
        }

        if (!string.Equals(snapshot.BoardType, boardType.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 严格时间限制：已过本时段截止时间则立即作废（绝不沿用昨天或上一时段最高价）
        if (snapshot.RefreshEndUnix <= 0 || nowUnix >= snapshot.RefreshEndUnix)
        {
            return false;
        }

        // 如果服务端给出了新的时段截止时间且与缓存不一致，也立即作废旧时段缓存
        if (currentRefreshEndUnix > 0 && snapshot.RefreshEndUnix != currentRefreshEndUnix)
        {
            return false;
        }

        return true;
    }

    private MarketBestPriceSnapshot? ReadSnapshotNoThrow()
    {
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return null;
            }

            string json = File.ReadAllText(_cacheFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<MarketBestPriceSnapshot>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void WriteSnapshotNoThrow(MarketBestPriceSnapshot snapshot)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            string tempPath = _cacheFilePath + ".tmp";
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _cacheFilePath, overwrite: true);
        }
        catch
        {
            // 本地缓存写入失败不影响主流程展示
        }
    }

    private sealed class MarketBestPriceSnapshot
    {
        public string BoardType { get; set; } = string.Empty;
        public long RefreshEndUnix { get; set; }
        public long UpdatedAtUnix { get; set; }
        public List<MarketListing> BestByItem { get; set; } = [];
    }
}
