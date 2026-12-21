using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.Backpack;

public sealed partial class BackpackScanner
{
    public static string TabLabel(BackpackTab tab) => tab switch
    {
        BackpackTab.Consumables => "消耗品",
        BackpackTab.Planting => "种植及材料",
        BackpackTab.Creatures => "生物",
        BackpackTab.Clothes => "服装",
        BackpackTab.Furniture => "家具",
        BackpackTab.Other => "其他",
        _ => tab.ToString()
    };

    public static BackpackAssetSummary InspectAssets(string? dataDirectory = null)
    {
        string root = dataDirectory ?? Path.Combine(AppPathResolver.InstallRoot, "data");
        string? assetsDir = dataDirectory == null ? AppPathResolver.BackpackAssetsDirectory : null;
        var icons = new BackpackIconLibrary(root, useRecognitionDataset: true, assetsDirectory: assetsDir);
        string itemsPath = dataDirectory == null
            ? Path.Combine(AppPathResolver.BackpackAssetsDirectory, "items_full.json")
            : Path.Combine(root, "backpack_assets", "items_full.json");
        var catalog = new BackpackCatalog(
            richDirectory: Path.Combine(root, "cache", "gameta-rich"),
            legacyDirectory: Path.Combine(root, "cache", "gameta"),
            itemTablePath: itemsPath);
        return new(
            DatasetTemplates: icons.DatasetTemplateCount,
            CatalogItems: catalog.GameTableItemsLoaded,
            RuntimePrototypes: icons.RuntimePrototypeCount,
            HasDataset: icons.DatasetTemplateCount > 0,
            HasCatalog: catalog.GameTableItemsLoaded > 0);
    }

    public async Task<BackpackResult> ResolveUncertainAsync(BackpackResult previous,
        BackpackScanOptions? options = null, IProgress<BackpackScanProgress>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(previous);
        options ??= new();
        options.Validate();
        var pendingByTab = previous.PendingSlots
            .GroupBy(s => s.Key.TabId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(s => s.Key));
        if (pendingByTab.Count == 0) return previous;
        if (Interlocked.Exchange(ref _active, 1) != 0) throw new InvalidOperationException("Backpack scan already running.");
        try
        {
            using var log = new BackpackDiagnostics(_data);
            log.SeedExisting(previous);
            string status = "failed";
            try
            {
                token.ThrowIfCancellationRequested();
                if (!ocr.IsAvailable) throw new InvalidOperationException("Backpack OCR unavailable.");
                progress?.Report(new("准备补充识别", $"共有 {previous.UnknownCount} 格待补充，正在加载图标库...",
                    null, 0, log.IdentifiedCount, log.UnknownCount));
                var icons = new BackpackIconLibrary(_data, options.UseGameAssetSeeds, _assetsDirectory);
                log.Event("resolveStart", new { pendingCount = previous.UnknownCount, tabs = pendingByTab.Keys.ToArray() });
                await session.OpenAsync(options.OpenKey, token).ConfigureAwait(false);

                var orderedTabs = options.Tabs.Where(pendingByTab.ContainsKey)
                    .Concat(pendingByTab.Keys.Where(t => !options.Tabs.Contains(t)))
                    .Distinct()
                    .ToArray();
                BackpackTab? prevTab = null;
                foreach (var tab in orderedTabs)
                {
                    await SwitchToTabAsync(tab, prevTab, options, log, token).ConfigureAwait(false);
                    await ResolveTabUncertainAsync(tab, pendingByTab[tab], options, icons, log, progress, token)
                        .ConfigureAwait(false);
                    prevTab = tab;
                }

                status = "completed";
                progress?.Report(new("补充识别完成", $"已识别 {log.IdentifiedCount} 格，剩余未知 {log.UnknownCount} 格",
                    null, 0, log.IdentifiedCount, log.UnknownCount));
                return log.Result;
            }
            catch (OperationCanceledException)
            {
                status = "cancelled";
                progress?.Report(new("已取消", "补充识别已停止", null, 0, log.IdentifiedCount, log.UnknownCount));
                throw;
            }
            catch (Exception ex)
            {
                log.Event("error", new { exception = ex.GetType().Name, ex.Message });
                throw;
            }
            finally
            {
                if (session is IBackpackLifecycle lifecycle) lifecycle.EndSession();
                log.Finish(status);
            }
        }
        finally { Volatile.Write(ref _active, 0); }
    }

    private async Task ResolveTabUncertainAsync(BackpackTab tab, Dictionary<SlotKey, BackpackSlot> targets,
        BackpackScanOptions options, BackpackIconLibrary icons, BackpackDiagnostics log,
        IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        using var frame = await StablePageAsync(tab, options, log, token).ConfigureAwait(false);
        double[] rows = await RewindTabToTopAsync(frame, tab, options, log, token).ConfigureAwait(false);
        var remaining = new HashSet<SlotKey>(targets.Keys);
        var guard = new DetailGuard(false, null);
        int first = 0;
        for (int page = 0; page < options.PageLimit && remaining.Count > 0; page++)
        {
            guard = await ResolvePageTargetsAsync(frame, tab, first, rows, targets, remaining, guard,
                icons, log, progress, token).ConfigureAwait(false);
            if (remaining.Count == 0) return;

            using var before = session.Capture(token);
            await LockAsync(before, tab, options, log, token).ConfigureAwait(false);
            before.CopyTo(frame);
            var (next, alignment) = await ScrollAsync(frame, rows, page, tab, options, log, token).ConfigureAwait(false);
            int nextFirst = first + alignment.RowsAdvanced;
            if (alignment.AtBottom)
            {
                if (nextFirst + next.Length > first + rows.Length && remaining.Count > 0)
                    await ResolvePageTargetsAsync(frame, tab, nextFirst, next, targets, remaining, guard,
                        icons, log, progress, token).ConfigureAwait(false);
                return;
            }
            first = nextFirst;
            rows = next;
        }
    }

    private async Task<DetailGuard> ResolvePageTargetsAsync(Mat frame, BackpackTab tab, int first, double[] rows,
        Dictionary<SlotKey, BackpackSlot> targets, HashSet<SlotKey> remaining, DetailGuard guard,
        BackpackIconLibrary icons, BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress,
        CancellationToken token)
    {
        for (int row = 0; row < rows.Length; row++)
        for (int col = 0; col < 4; col++)
        {
            var key = new SlotKey(tab, first + row, col);
            if (!remaining.Remove(key)) continue;
            token.ThrowIfCancellationRequested();

            var prevSlot = targets[key];
            var point = BackpackLayout.Center(rows[row], col);
            using var slot = BackpackLayout.Slot(point).Crop(frame);
            if (BackpackLayout.IsEmpty(slot)) continue;

            var rating = tab == BackpackTab.Creatures ? CreatureRating.Read(slot) : StarRating.None;
            var icon = icons.ExtractFeature(slot);
            string tag = $"{key.TabId}-{key.LogicalRow}-{key.Col}";

            // Re-check icon library first in case an earlier click in this pass already learned this item.
            var match = icons.Match(tab, rating, icon);
            if (match.Accepted)
            {
                var item = match.Top1!.Item;
                log.ReplaceOrRecord(new(key, item, prevSlot.Quantity,
                    new(null, item.Name, tab, null, MatchSource.Icon),
                    match, false, match.Hardened, prevSlot.BadgeReview != null ? log.Review(tag, slot) : null)
                { BadgeReview = prevSlot.BadgeReview, Rating = rating });
                progress?.Report(new("补充识别中", $"{TabLabel(tab)} 复用已学习图标：{item.Name}",
                    tab, 0, log.IdentifiedCount, log.UnknownCount));
                continue;
            }

            progress?.Report(new("补充识别中", $"正在点击 {TabLabel(tab)} 第 {key.LogicalRow + 1} 行第 {key.Col + 1} 格...",
                tab, 0, log.IdentifiedCount, log.UnknownCount));
            var detail = await ReadDetailAsync(frame, slot, point, key, icon, guard, log, token).ConfigureAwait(false);
            ItemIdentity? learned = null;
            bool confusion = match.Hardened;
            if (detail.Confirmed && detail.Name.CalibratedName is { } label)
            {
                learned = new(tab, label, rating);
                confusion |= icons.Learn(learned, icon);
                guard = new(true, icon);
            }
            else if (detail.Confirmed)
            {
                guard = new(true, icon);
            }
            bool review = learned == null || prevSlot.BadgeReview != null || match.Top1 != null;
            log.ReplaceOrRecord(new(key, learned, prevSlot.Quantity, detail.Name, match, true, confusion,
                review ? log.Review(tag, slot) : null)
            { DetailTimedOut = detail.TimedOut, BadgeReview = prevSlot.BadgeReview, Rating = rating });
        }
        return guard;
    }
}
