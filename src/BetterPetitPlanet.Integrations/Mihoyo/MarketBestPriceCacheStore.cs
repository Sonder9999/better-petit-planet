using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.Integrations.Mihoyo;

/// <summary>
/// 按当前市集刷新时段（RefreshEndUnix）隔离的本地最高价缓存：
/// 解决“换一批”时单批未刷出高价导致 Top3 回落的问题，
/// 并在当前时段过期或切换至新时段（如 12:00 / 20:00 刷新或跨天）时自动作废旧数据。
/// </summary>
public sealed class MarketBestPriceCacheStore
{
    private readonly object _sync = new();
    private readonly AppPathResolver _paths;
    private readonly TimeProvider _clock;

    public MarketBestPriceCacheStore(AppPathResolver paths, TimeProvider? clock = null)
    {
        _paths = paths;
        _clock = clock ?? TimeProvider.System;
    }

    private string SnapshotPath(MarketBoardType board) =>
        _paths.StatePath($"market_best_{board.ToString().ToLowerInvariant()}.json");

    public IReadOnlyList<MarketListing> LoadValidBest(
        MarketBoardType boardType,
        long currentRefreshEndUnix,
        long? nowUnix = null)
    {
        lock (_sync)
        {
            long now = nowUnix ?? _clock.GetUtcNow().ToUnixTimeSeconds();
            var snapshot = ReadSnapshot(boardType);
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
            long now = nowUnix ?? _clock.GetUtcNow().ToUnixTimeSeconds();
            var byItem = new Dictionary<int, MarketListing>();

            bool slotActive = currentRefreshEndUnix > 0 && now < currentRefreshEndUnix;
            if (slotActive)
            {
                var existing = ReadSnapshot(boardType);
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
                if (entry is null || entry.BoardType != boardType || entry.IsStalePeriod || entry.ItemId <= 0)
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
                WriteSnapshot(boardType, new MarketBestPriceSnapshot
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

    private MarketBestPriceSnapshot? ReadSnapshot(MarketBoardType board) =>
        JSONStorage.Read<MarketBestPriceSnapshot>(SnapshotPath(board)) ??
        JSONStorage.Read<MarketBestPriceSnapshot>(_paths.DataPath("market_best_cache.json"));

    private void WriteSnapshot(MarketBoardType board, MarketBestPriceSnapshot snapshot)
    {
        try { JSONStorage.Write(SnapshotPath(board), snapshot); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Market.CacheWriteFailed ErrorType={0}", error.GetType().Name);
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
