using BetterPetitPlanet.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

public sealed partial class BackpackScanner
{
    public static BackpackAssetSummary InspectAssets(AppPathResolver paths)
    {
        var icons = new BackpackIconLibrary(paths, new());
        var catalog = new BackpackCatalog(paths);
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
                progress?.Report(new(BackpackStage.Loading,
                    null, 0, log.IdentifiedCount, log.UnknownCount));
                var icons = new BackpackIconLibrary(paths, options);
                log.Event("resolveStart", new { pendingCount = previous.UnknownCount, tabs = pendingByTab.Keys.ToArray() });
                await session.OpenAsync(token).ConfigureAwait(false);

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
                progress?.Report(new(BackpackStage.Completed,
                    null, 0, log.IdentifiedCount, log.UnknownCount));
                return log.Result;
            }
            catch (OperationCanceledException)
            {
                status = "cancelled";
                progress?.Report(new(BackpackStage.Cancelled, null, 0, log.IdentifiedCount, log.UnknownCount));
                throw;
            }
            catch (Exception ex)
            {
                log.Event("error", new { exception = ex.GetType().Name, ex.Message });
                throw;
            }
            finally { log.Finish(status); }
        }
        finally { Volatile.Write(ref _active, 0); }
    }

    private async Task ResolveTabUncertainAsync(BackpackTab tab, Dictionary<SlotKey, BackpackSlot> targets,
        BackpackScanOptions options, IBackpackIconRecognizer icons, BackpackDiagnostics log,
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
        IBackpackIconRecognizer icons, BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress,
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
                progress?.Report(new(BackpackStage.Resolve,
                    tab, 0, log.IdentifiedCount, log.UnknownCount));
                continue;
            }

            progress?.Report(new(BackpackStage.Resolve,
                tab, 0, log.IdentifiedCount, log.UnknownCount));
            var detail = await _details.ResolveAsync(frame, slot, point, key, icon, guard, log, token).ConfigureAwait(false);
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
