using BetterPetitPlanet.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

public sealed partial class BackpackScanner(IBackpackSession session, IBackpackCatalogProvider catalog,
    BackpackTextRecognizer ocr, AppPathResolver paths, bool diagnostics = false)
{
    private readonly record struct CapturedPage(BackpackTab Tab, int Page, int FirstRow, double[] Rows, Mat Frame);
    private readonly IBackpackClickOCRResolver _details = new BackpackClickOCRResolver(session, catalog, ocr);
    private sealed record PendingSlot(SlotKey Key, Point2d Point, Mat Slot, Quantity Quantity,
        StarRating Rating, IconPreprocessor Icon, string Tag, string? BadgeReview);

    private static int _active;
    private readonly string? _data = diagnostics ? paths.DataDirectory : null;

    public Task<BackpackResult> ScanAsync(BackpackScanOptions? options = null, CancellationToken token = default)
        => ScanAsync(options, null, token);

    public async Task<BackpackResult> ScanAsync(BackpackScanOptions? options,
        IProgress<BackpackScanProgress>? progress, CancellationToken token = default)
    {
        options ??= new();
        options.Validate();
        if (Interlocked.Exchange(ref _active, 1) != 0) throw new InvalidOperationException("Backpack scan already running.");
        try
        {
            using var log = new BackpackDiagnostics(_data);
            string status = "failed";
            try
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new(BackpackStage.Loading));
                var icons = new BackpackIconLibrary(paths, options);
                if (catalog is BackpackCatalog cache)
                    log.Event("catalog", new { cache.FilesScanned, cache.FilesUsed, cache.GameTableItemsLoaded,
                        cache.Counts, cache.Errors, datasetTemplates = icons.DatasetTemplateCount,
                        runtimePrototypes = icons.RuntimePrototypeCount, mode = options.ScanMode });
                progress?.Report(new(BackpackStage.Opening));
                await session.OpenAsync(token).ConfigureAwait(false);

                if (options.ScanMode == BackpackScanMode.CaptureFirstOffline)
                    await ScanCaptureFirstOfflineAsync(options, icons, log, progress, token).ConfigureAwait(false);
                else
                    await ScanCaptureAndClickAsync(options, icons, log, progress, token).ConfigureAwait(false);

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

    private async Task ScanCaptureAndClickAsync(BackpackScanOptions options, IBackpackIconRecognizer icons,
        BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        BackpackTab? previous = null;
        foreach (var target in options.Tabs)
        {
            await SwitchToTabAsync(target, previous, options, log, token).ConfigureAwait(false);
            await ScanTabOnlineAsync(target, options, icons, log, progress, token).ConfigureAwait(false);
            previous = target;
        }
    }

    private async Task ScanCaptureFirstOfflineAsync(BackpackScanOptions options, IBackpackIconRecognizer icons,
        BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        var captured = new List<CapturedPage>();
        try
        {
            // Phase 1: Pure scroll-and-capture across all tabs with zero slot clicks.
            BackpackTab? previous = null;
            foreach (var target in options.Tabs)
            {
                await SwitchToTabAsync(target, previous, options, log, token).ConfigureAwait(false);
                await CaptureTabPagesAsync(target, options, log, captured, progress, token).ConfigureAwait(false);
                previous = target;
            }

            // Phase 2: Offline batch icon matching and badge recognition (no game input).
            var visited = new HashSet<SlotKey>();
            for (int i = 0; i < captured.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var page = captured[i];
                progress?.Report(new(BackpackStage.Offline,
                    page.Tab, i + 1, log.IdentifiedCount, log.UnknownCount));
                await ProcessPageOfflineAsync(page, visited, icons, log, progress, token).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var page in captured) page.Frame.Dispose();
        }
    }

    private async Task SwitchToTabAsync(BackpackTab target, BackpackTab? previous, BackpackScanOptions options,
        BackpackDiagnostics log, CancellationToken token)
    {
        bool initial = previous == null;
        BackpackTab locked;
        if (initial)
        {
            locked = await WaitForInitialOpenAsync(target, options, log, token).ConfigureAwait(false);
        }
        else
        {
            using var current = session.Capture(token);
            locked = await LockAsync(current, previous!.Value, options, log, token, initial: false).ConfigureAwait(false);
        }

        if (locked != target)
        {
            await session.ClickAsync(BackpackLayout.TabCenter(target), token).ConfigureAwait(false);
            await session.WaitAsync(250, token).ConfigureAwait(false);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                using var frame = session.Capture(token);
                using var title = BackpackLayout.Title.Crop(frame);
                if (options.ResolveTitle(await ocr.RecognizeAsync(title, token)) == target) return;
                await session.WaitAsync(90, token);
            }
            throw new TimeoutException($"Backpack tab did not settle: {target}.");
        }
    }

    private async Task<BackpackTab> WaitForInitialOpenAsync(BackpackTab fallbackTab, BackpackScanOptions options,
        BackpackDiagnostics log, CancellationToken token)
    {
        const int maxAttempts = 8;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var frame = session.Capture(token);
            using var title = BackpackLayout.Title.Crop(frame);
            string? raw = await log.ReadAsync("title", title, () => ocr.RecognizeAsync(title, token),
                fallbackTab).ConfigureAwait(false);
            var actual = options.ResolveTitle(raw);
            if (actual != null)
            {
                log.Event("category", new { raw, expected = (BackpackTab?)null, actual, locked = true, attempt, review = (string?)null });
                return actual.Value;
            }

            if (attempt < maxAttempts)
            {
                await session.WaitAsync(150, token).ConfigureAwait(false);
                continue;
            }

            log.Event("category", new { raw, expected = (BackpackTab?)null, actual, locked = false, attempt, review = log.Review("title", title) });
            throw new InvalidDataException($"Backpack category mismatch: '{raw}', expected .");
        }

        throw new InvalidDataException("Backpack category mismatch: '', expected .");
    }

    private async Task<BackpackTab> LockAsync(Mat frame, BackpackTab tab, BackpackScanOptions options,
        BackpackDiagnostics log, CancellationToken token, bool initial = false)
    {
        using var title = BackpackLayout.Title.Crop(frame);
        BackpackTab? expected = initial ? null : tab;
        string? raw = await log.ReadAsync("title", title, () => ocr.RecognizeAsync(title, token),
            tab).ConfigureAwait(false);
        var actual = options.ResolveTitle(raw);
        bool locked = actual != null && (expected == null || actual == expected);
        log.Event("category", new { raw, expected, actual, locked, review = locked ? null : log.Review("title", title) });
        if (!locked) throw new InvalidDataException($"Backpack category mismatch: '{raw}', expected {expected}.");
        return actual!.Value;
    }

    private async Task<Mat> StablePageAsync(BackpackTab tab, BackpackScanOptions options,
        BackpackDiagnostics log, CancellationToken token)
    {
        for (int i = 0; i < 8; i++)
        {
            using var a = session.Capture(token);
            await session.WaitAsync(55, token).ConfigureAwait(false);
            using var b = session.Capture(token);
            if (BackpackLayout.Difference(a, b, BackpackLayout.Grid) > 1.5) continue;
            await LockAsync(b, tab, options, log, token).ConfigureAwait(false);
            return b.Clone();
        }
        throw new TimeoutException("Backpack grid did not settle.");
    }

    private async Task ConfirmBoundaryAsync(Mat frame, int ticks, BackpackTab tab, int page,
        BackpackScanOptions options, BackpackDiagnostics log, CancellationToken token)
    {
        var before = ScrollbarThumbTracker.Read(frame);
        await session.ScrollAsync(ticks, token).ConfigureAwait(false);
        await session.WaitAsync(350, token);
        using var after = await StablePageAsync(tab, options, log, token).ConfigureAwait(false);
        var current = ScrollbarThumbTracker.Read(after);
        double phase = BackpackLayout.DetectRows(after)[0] - BackpackLayout.DetectRows(frame)[0];
        bool confirmed = (ticks > 0 ? current.AtTop : current.AtBottom) &&
            current.HasScrollbar == before.HasScrollbar &&
            Math.Abs((current.ThumbCenterNorm - before.ThumbCenterNorm) ?? 0) < .0005 &&
            Math.Abs(phase) < .00463 && BackpackLayout.Difference(frame, after, BackpackLayout.Grid) < 1.8;
        log.Event("boundaryProbe", new { tab, page, ticks, phase, before, current, confirmed });
        if (!confirmed) throw new InvalidDataException("Backpack moved during boundary probe.");
    }

    private async Task<(double[] Rows, ScrollAlignment Alignment)> ScrollAsync(Mat frame, double[] rows,
        int page, BackpackTab tab, BackpackScanOptions options, BackpackDiagnostics log, CancellationToken token)
    {
        int advanced = 0;
        ScrollAlignment alignment = default;
        for (int i = 0; i < options.WheelTicks && !alignment.AtBottom; i++)
        {
            (rows, alignment) = await ScrollDetentAsync(frame, rows, page, tab, options, log, token);
            advanced += alignment.RowsAdvanced;
        }
        return (rows, alignment with { RowsAdvanced = advanced });
    }

    private async Task<(double[] Rows, ScrollAlignment Alignment)> ScrollDetentAsync(Mat frame, double[] rows,
        int page, BackpackTab tab, BackpackScanOptions options, BackpackDiagnostics log, CancellationToken token)
    {
        bool rewind = page < 0;
        int direction = rewind ? 1 : -1;
        var from = ScrollbarThumbTracker.Read(frame);
        var samples = new List<Mat>();
        try
        {
            await session.ScrollAsync(direction, token).ConfigureAwait(false);
            for (int i = 0; i < 6; i++)
            {
                await session.WaitAsync(15, token).ConfigureAwait(false);
                using var sample = session.Capture(token);
                samples.Add(BackpackLayout.GrayGrid(sample));
            }
            await session.WaitAsync(150, token);
            using var after = await StablePageAsync(tab, options, log, token).ConfigureAwait(false);
            double? motion = null;
            try
            {
                var next = BackpackLayout.DetectRows(after);
                double? Track() => motion = ScrollRowAligner.Track(samples, frame.Size(), rows[0], next[0], rewind, token);
                var alignment = rewind ? ScrollRowAligner.Align(after, next, frame, rows, Track, true)
                    : ScrollRowAligner.Align(frame, rows, after, next, Track, false);
                var to = ScrollbarThumbTracker.Read(after);
                if (alignment.AtBottom)
                    await ConfirmBoundaryAsync(after, direction, tab, page, options, log, token).ConfigureAwait(false);
                log.Event(rewind ? "rewind" : "scroll", new { tab, page, alignment.RowsAdvanced,
                    alignment.DeltaY, alignment.Error, alignment.AtBottom, motion, from, to });
                after.CopyTo(frame);
                return (next, alignment);
            }
            catch (InvalidDataException ex)
            {
                using var oldGrid = BackpackLayout.Grid.Crop(frame);
                using var newGrid = BackpackLayout.Grid.Crop(after);
                log.Event("alignmentUncertain", new { tab, page, rewind, motion, ex.Message, from, to = ScrollbarThumbTracker.Read(after),
                    oldY = rows[0], diff = BackpackLayout.Difference(frame, after, BackpackLayout.Grid),
                    before = log.Review("before", oldGrid), after = log.Review("after", newGrid) });
                throw;
            }
        }
        finally { foreach (var sample in samples) sample.Dispose(); }
    }

    private async Task<double[]> RewindTabToTopAsync(Mat frame, BackpackTab tab, BackpackScanOptions options,
        BackpackDiagnostics log, CancellationToken token)
    {
        double[] rows = BackpackLayout.DetectRows(frame);
        // A previously visited tab can retain its scroll offset.
        for (int attempt = 0; ; attempt++)
        {
            if (attempt >= options.PageLimit) throw new TimeoutException("Could not reach top of backpack.");
            var top = await ScrollAsync(frame, rows, -1, tab, options, log, token).ConfigureAwait(false);
            rows = top.Rows;
            if (top.Alignment.AtBottom) return rows;
        }
    }

    private async Task CaptureTabPagesAsync(BackpackTab tab, BackpackScanOptions options, BackpackDiagnostics log,
        List<CapturedPage> output, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        using var frame = await StablePageAsync(tab, options, log, token).ConfigureAwait(false);
        double[] rows = await RewindTabToTopAsync(frame, tab, options, log, token).ConfigureAwait(false);
        int first = 0;
        for (int page = 0; page < options.PageLimit; page++)
        {
            output.Add(new CapturedPage(tab, page, first, rows, frame.Clone()));
            var captureSlots = BuildPageSlotVisuals(tab, rows, BackpackSlotVisualState.Scanning);
            progress?.Report(new(BackpackStage.Capture, tab, output.Count, log.IdentifiedCount, log.UnknownCount, captureSlots));
            var (next, alignment) = await ScrollAsync(frame, rows, page, tab, options, log, token).ConfigureAwait(false);
            int nextFirst = first + alignment.RowsAdvanced;
            if (alignment.AtBottom)
            {
                // Preserve newly revealed bottom row if visible complete row count grew on the settled final frame.
                if (nextFirst + next.Length > first + rows.Length)
                    output.Add(new CapturedPage(tab, page + 1, nextFirst, next, frame.Clone()));
                return;
            }
            first = nextFirst;
            rows = next;
        }
        throw new TimeoutException($"Page limit reached for {tab}.");
    }

    private async Task ProcessPageOfflineAsync(CapturedPage page, HashSet<SlotKey> visited,
        IBackpackIconRecognizer icons, BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        using var coins = BackpackLayout.Coins.Crop(page.Frame);
        var gold = await log.ReadAsync("coins", coins, () => BackpackNumbers.ReadAsync(coins, true, token),
            page.Tab, page: page.Page).ConfigureAwait(false);
        log.Page(page.Tab, page.Page, page.FirstRow, page.Rows, gold, coins);
        var visuals = new List<BackpackSlotVisual>(page.Rows.Length * 4);
        for (int row = 0; row < page.Rows.Length; row++)
        for (int col = 0; col < 4; col++)
        {
            token.ThrowIfCancellationRequested();
            var key = new SlotKey(page.Tab, page.FirstRow + row, col);
            if (!visited.Add(key)) continue;
            var point = BackpackLayout.Center(page.Rows[row], col);
            var box = BackpackLayout.Slot(point);
            using var slot = box.Crop(page.Frame);
            if (BackpackLayout.IsEmpty(slot))
            {
                log.Empty(key);
                visuals.Add(new(page.Tab, row, col, box.X, box.Y, box.Width, box.Height, BackpackSlotVisualState.Empty));
                continue;
            }
            using var badge = BackpackLayout.Badge(point).Crop(page.Frame);
            var quantity = await log.ReadAsync("badge", badge, () => BackpackNumbers.ReadAsync(badge, false, token),
                key.TabId, key, slot).ConfigureAwait(false);
            var rating = key.TabId == BackpackTab.Creatures ? CreatureRating.Read(slot) : StarRating.None;
            var icon = icons.ExtractFeature(slot);
            var match = icons.Match(key.TabId, rating, icon);
            string tag = $"{key.TabId}-{key.LogicalRow}-{key.Col}";
            string? badgeReview = quantity.UsedOcr || quantity.Count == null ? log.Review($"badge-{tag}", badge) : null;
            if (quantity.UsedOcr) log.BadgeFallback(key, quantity, badgeReview);
            bool accepted = match.Accepted;
            ItemIdentity? item = accepted ? match.Top1!.Item : null;
            NameMatch name = accepted
                ? new(null, item!.Name, key.TabId, null, MatchSource.Icon)
                : new(null, null, null, null, MatchSource.Unknown);
            bool review = item == null || badgeReview != null;
            log.Record(new(key, item, quantity, name, match, false, match.Hardened,
                review ? log.Review(tag, slot) : null) { BadgeReview = badgeReview, Rating = rating });
            var active = new BackpackSlotVisual(page.Tab, row, col, box.X, box.Y, box.Width, box.Height,
                accepted ? BackpackSlotVisualState.FastMatched : BackpackSlotVisualState.Pending,
                item?.Name, quantity.Count, rating);
            visuals.Add(active);
            progress?.Report(new(BackpackStage.Offline, page.Tab, page.Page + 1, log.IdentifiedCount, log.UnknownCount,
                visuals.ToArray(), active));
        }
    }

    private async Task ScanTabOnlineAsync(BackpackTab tab, BackpackScanOptions options, IBackpackIconRecognizer icons,
        BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        using var frame = await StablePageAsync(tab, options, log, token).ConfigureAwait(false);
        double[] rows = await RewindTabToTopAsync(frame, tab, options, log, token).ConfigureAwait(false);
        var visited = new HashSet<SlotKey>();
        var guard = new DetailGuard(false, null);
        int first = 0;
        for (int page = 0; page < options.PageLimit; page++)
        {
            var initialSlots = BuildPageSlotVisuals(tab, rows, BackpackSlotVisualState.Scanning);
            progress?.Report(new(options.ScanMode == BackpackScanMode.ClickOcrOnly
                ? BackpackStage.ClickOcr : BackpackStage.Hybrid,
                tab, page + 1, log.IdentifiedCount, log.UnknownCount, initialSlots));
            guard = await ProcessPageOnlineAsync(frame, tab, page, first, rows, visited, guard, icons, log,
                options.ScanMode == BackpackScanMode.ClickOcrOnly ? BackpackStage.ClickOcr : BackpackStage.Hybrid,
                progress, token)
                .ConfigureAwait(false);
            using var before = session.Capture(token);
            await LockAsync(before, tab, options, log, token).ConfigureAwait(false);
            before.CopyTo(frame);
            var (next, alignment) = await ScrollAsync(frame, rows, page, tab, options, log, token).ConfigureAwait(false);
            int nextFirst = first + alignment.RowsAdvanced;
            if (alignment.AtBottom)
            {
                // Fix QA P1: process any newly visible unvisited rows on the settled bottom frame before returning.
                if (nextFirst + next.Length > first + rows.Length)
                    await ProcessPageOnlineAsync(frame, tab, page + 1, nextFirst, next, visited, guard, icons, log,
                        options.ScanMode == BackpackScanMode.ClickOcrOnly ? BackpackStage.ClickOcr : BackpackStage.Hybrid,
                        progress, token)
                        .ConfigureAwait(false);
                return;
            }
            first = nextFirst;
            rows = next;
        }
        throw new TimeoutException($"Page limit reached for {tab}.");
    }

    private static BackpackSlotVisual[] BuildPageSlotVisuals(BackpackTab tab, double[] rows, BackpackSlotVisualState state)
    {
        var list = new BackpackSlotVisual[rows.Length * 4];
        int idx = 0;
        for (int row = 0; row < rows.Length; row++)
        for (int col = 0; col < 4; col++)
        {
            var box = BackpackLayout.Slot(BackpackLayout.Center(rows[row], col));
            list[idx++] = new(tab, row, col, box.X, box.Y, box.Width, box.Height, state);
        }
        return list;
    }

    private async Task<DetailGuard> ProcessPageOnlineAsync(Mat frame, BackpackTab tab, int page, int first,
        double[] rows, HashSet<SlotKey> visited, DetailGuard guard, IBackpackIconRecognizer icons,
        BackpackDiagnostics log, BackpackStage stage, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        using var coins = BackpackLayout.Coins.Crop(frame);
        var gold = await log.ReadAsync("coins", coins, () => BackpackNumbers.ReadAsync(coins, true, token),
            tab, page: page).ConfigureAwait(false);
        log.Page(tab, page, first, rows, gold, coins);

        var visuals = new Dictionary<(int Row, int Col), BackpackSlotVisual>();
        // Step 1: Batch-match all slots on the page in memory first (zero clicks).
        var uncertain = new List<PendingSlot>();
        try
        {
            for (int row = 0; row < rows.Length; row++)
            for (int col = 0; col < 4; col++)
            {
                token.ThrowIfCancellationRequested();
                var key = new SlotKey(tab, first + row, col);
                if (!visited.Add(key)) continue;
                var point = BackpackLayout.Center(rows[row], col);
                var box = BackpackLayout.Slot(point);
                using var slot = box.Crop(frame);
                if (BackpackLayout.IsEmpty(slot))
                {
                    log.Empty(key);
                    visuals[(row, col)] = new(tab, row, col, box.X, box.Y, box.Width, box.Height, BackpackSlotVisualState.Empty);
                    continue;
                }
                using var badge = BackpackLayout.Badge(point).Crop(frame);
                var quantity = await log.ReadAsync("badge", badge, () => BackpackNumbers.ReadAsync(badge, false, token),
                    key.TabId, key, slot).ConfigureAwait(false);
                var rating = key.TabId == BackpackTab.Creatures ? CreatureRating.Read(slot) : StarRating.None;
                var icon = icons.ExtractFeature(slot);
                var match = icons.Match(key.TabId, rating, icon);
                string tag = $"{key.TabId}-{key.LogicalRow}-{key.Col}";
                string? badgeReview = quantity.UsedOcr || quantity.Count == null ? log.Review($"badge-{tag}", badge) : null;
                if (quantity.UsedOcr) log.BadgeFallback(key, quantity, badgeReview);
                if (match.Accepted)
                {
                    var item = match.Top1!.Item;
                    log.Record(new(key, item, quantity, new(null, item.Name, key.TabId, null, MatchSource.Icon),
                        match, false, match.Hardened, badgeReview != null ? log.Review(tag, slot) : null)
                    { BadgeReview = badgeReview, Rating = rating });
                    var active = new BackpackSlotVisual(tab, row, col, box.X, box.Y, box.Width, box.Height,
                        BackpackSlotVisualState.FastMatched, item.Name, quantity.Count, rating);
                    visuals[(row, col)] = active;
                    progress?.Report(new(stage, tab, page + 1, log.IdentifiedCount, log.UnknownCount,
                        visuals.Values.ToArray(), active));
                }
                else
                {
                    uncertain.Add(new(key, point, slot.Clone(), quantity, rating, icon, tag, badgeReview));
                    visuals[(row, col)] = new(tab, row, col, box.X, box.Y, box.Width, box.Height,
                        BackpackSlotVisualState.Scanning, null, quantity.Count, rating);
                }
            }

            // Step 2: Click only uncertain slots, re-checking the icon library in case an earlier slot on this page learned it.
            foreach (var pending in uncertain)
            {
                token.ThrowIfCancellationRequested();
                var match = icons.Match(pending.Key.TabId, pending.Rating, pending.Icon);
                if (match.Accepted)
                {
                    var item = match.Top1!.Item;
                    log.Record(new(pending.Key, item, pending.Quantity,
                        new(null, item.Name, pending.Key.TabId, null, MatchSource.Icon),
                        match, false, match.Hardened, pending.BadgeReview != null ? log.Review(pending.Tag, pending.Slot) : null)
                    { BadgeReview = pending.BadgeReview, Rating = pending.Rating });
                    continue;
                }
                var detail = await _details.ResolveAsync(frame, pending.Slot, pending.Point, pending.Key, pending.Icon,
                    guard, log, token).ConfigureAwait(false);
                ItemIdentity? learned = null;
                bool confusion = match.Hardened;
                if (detail.Confirmed && detail.Name.CalibratedName is { } label)
                {
                    learned = new(pending.Key.TabId, label, pending.Rating);
                    confusion |= icons.Learn(learned, pending.Icon);
                    guard = new(true, pending.Icon);
                }
                else if (detail.Confirmed)
                {
                    guard = new(true, pending.Icon);
                }
                bool review = learned == null || pending.BadgeReview != null || match.Top1 != null;
                log.Record(new(pending.Key, learned, pending.Quantity, detail.Name, match, true, confusion,
                    review ? log.Review(pending.Tag, pending.Slot) : null)
                { DetailTimedOut = detail.TimedOut, BadgeReview = pending.BadgeReview, Rating = pending.Rating });
            }
        }
        finally
        {
            foreach (var pending in uncertain) pending.Slot.Dispose();
        }
        return guard;
    }

}
