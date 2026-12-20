using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.Backpack;

public sealed class CompositeBackpackTextRecognizer : ICollectibleTextRecognizer
{
    private static readonly Lazy<DirectMlOcrEngine> SharedDirectMl = new(() => new DirectMlOcrEngine());
    private readonly WindowsOcrTextRecognizer _fallback = new();

    public bool IsAvailable => SharedDirectMl.Value.IsAvailable || _fallback.IsAvailable;

    public async Task<string?> RecognizeAsync(Mat textImage, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (textImage.Empty())
            return null;

        if (SharedDirectMl.Value.IsAvailable)
        {
            string? dml = SharedDirectMl.Value.Recognize(textImage);
            if (!string.IsNullOrWhiteSpace(dml))
                return dml.Trim();
        }

        return _fallback.IsAvailable
            ? await _fallback.RecognizeAsync(textImage, cancellationToken).ConfigureAwait(false)
            : null;
    }
}

public sealed partial class BackpackScanner(IBackpackSession session, IBackpackCatalogProvider catalog,
    ICollectibleTextRecognizer ocr, string? dataDirectory = null)
{
    private readonly record struct CapturedPage(BackpackTab Tab, int Page, int FirstRow, double[] Rows, Mat Frame);
    private readonly record struct DetailGuard(bool HasOpenDetail, IconPreprocessor? LastClickedIcon);
    private sealed record PendingSlot(SlotKey Key, Point2d Point, Mat Slot, Quantity Quantity,
        StarRating Rating, bool MissingRating, IconPreprocessor Icon, IconMatch InitialMatch, string Tag, string? BadgeReview);

    private static int _active;
    private readonly string _data = dataDirectory ?? Path.Combine(AppPathResolver.InstallRoot, "data");

    public BackpackScanner(GameProcessDetector detector)
        : this(new BackpackSession(detector), new BackpackCatalog(), new CompositeBackpackTextRecognizer()) { }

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
                if (!ocr.IsAvailable) throw new InvalidOperationException("Backpack OCR unavailable.");
                progress?.Report(new("初始化", "正在加载图标识别模板与道具目录..."));
                var icons = new BackpackIconLibrary(_data, options.UseGameAssetSeeds);
                if (catalog is BackpackCatalog cache)
                    log.Event("catalog", new { cache.FilesScanned, cache.FilesUsed, cache.GameTableItemsLoaded,
                        cache.Counts, cache.Errors, datasetTemplates = icons.DatasetTemplateCount,
                        runtimePrototypes = icons.RuntimePrototypeCount, mode = options.ScanMode });
                progress?.Report(new("打开背包", $"已就绪（{icons.DatasetTemplateCount} 个模板），正在打开背包..."));
                await session.OpenAsync(options.OpenKey, token).ConfigureAwait(false);
                await session.WaitAsync(450, token).ConfigureAwait(false);

                if (options.ScanMode == BackpackScanMode.CaptureFirstOffline)
                    await ScanCaptureFirstOfflineAsync(options, icons, log, progress, token).ConfigureAwait(false);
                else
                    await ScanCaptureAndClickAsync(options, icons, log, progress, token).ConfigureAwait(false);

                status = "completed";
                progress?.Report(new("扫描完成", $"已识别 {log.IdentifiedCount} 格，待补充 {log.UnknownCount} 格",
                    null, 0, log.IdentifiedCount, log.UnknownCount));
                return log.Result;
            }
            catch (OperationCanceledException)
            {
                status = "cancelled";
                progress?.Report(new("已取消", "背包扫描已停止", null, 0, log.IdentifiedCount, log.UnknownCount));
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

    private async Task ScanCaptureAndClickAsync(BackpackScanOptions options, BackpackIconLibrary icons,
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

    private async Task ScanCaptureFirstOfflineAsync(BackpackScanOptions options, BackpackIconLibrary icons,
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
                progress?.Report(new("离线识别",
                    $"截屏已完成（可自由操作游戏），正在离线匹配第 {i + 1}/{captured.Count} 页...",
                    page.Tab, captured.Count, log.IdentifiedCount, log.UnknownCount));
                await ProcessPageOfflineAsync(page, visited, icons, log, token).ConfigureAwait(false);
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
            await session.WaitAsync(420, token).ConfigureAwait(false);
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

    private static double Difference(Mat a, Mat b, RelativeRegion region)
    {
        using var left = region.Crop(a);
        using var right = region.Crop(b);
        return BackpackLayout.Difference(left, right);
    }

    private async Task<Mat> StablePageAsync(BackpackTab tab, BackpackScanOptions options,
        BackpackDiagnostics log, CancellationToken token)
    {
        for (int i = 0; i < 8; i++)
        {
            using var a = session.Capture(token);
            await session.WaitAsync(55, token).ConfigureAwait(false);
            using var b = session.Capture(token);
            if (Difference(a, b, BackpackLayout.Grid) > 1.5) continue;
            await LockAsync(b, tab, options, log, token).ConfigureAwait(false);
            return b.Clone();
        }
        throw new TimeoutException("Backpack grid did not settle.");
    }

    private async Task ConfirmBoundaryAsync(Mat frame, int ticks, BackpackTab tab, int page,
        BackpackScanOptions options, BackpackDiagnostics log, CancellationToken token)
    {
        using var reference = BackpackLayout.GrayGrid(frame);
        await session.ScrollAsync(ticks, token).ConfigureAwait(false);
        double peak = 0;
        for (int i = 0; i < 16; i++)
        {
            await session.WaitAsync(12, token).ConfigureAwait(false);
            using var sample = session.Capture(token);
            using var grid = BackpackLayout.GrayGrid(sample);
            peak = Math.Max(peak, BackpackLayout.Difference(reference, grid));
        }
        using var after = await StablePageAsync(tab, options, log, token).ConfigureAwait(false);
        using var probe = BackpackLayout.Grid.Crop(after);
        bool confirmed = peak < .65 && Difference(frame, after, BackpackLayout.Grid) < .65;
        log.Event("boundaryProbe", new { tab, page, ticks, peak, confirmed,
            review = confirmed ? null : log.Review("probe", probe) });
        if (!confirmed) throw new InvalidDataException("Backpack moved during boundary probe.");
    }

    private async Task<(double[] Rows, ScrollAlignment Alignment)> ScrollAsync(Mat frame, double[] rows,
        int page, BackpackTab tab, BackpackScanOptions options, BackpackDiagnostics log, CancellationToken token)
    {
        bool rewind = page < 0;
        var samples = new List<Mat>();
        try
        {
            await session.ScrollAsync(rewind ? options.WheelTicks : -options.WheelTicks, token).ConfigureAwait(false);
            for (int i = 0; i < 12; i++)
            {
                await session.WaitAsync(15, token).ConfigureAwait(false);
                using var sample = session.Capture(token);
                samples.Add(BackpackLayout.GrayGrid(sample));
            }
            using var after = await StablePageAsync(tab, options, log, token).ConfigureAwait(false);
            double? motion = null;
            try
            {
                var next = BackpackLayout.DetectRows(after);
                double? Track() => motion = ScrollRowAligner.Track(samples, frame.Size(), rows[0], next[0], rewind, token);
                bool needsProbe;
                var alignment = rewind ? ScrollRowAligner.Align(after, next, frame, rows, Track, out needsProbe)
                    : ScrollRowAligner.Align(frame, rows, after, next, Track, out needsProbe);
                if (needsProbe)
                {
                    using var reference = BackpackLayout.GrayGrid(frame);
                    if (samples.Any(sample => BackpackLayout.Difference(reference, sample) >= .65))
                        throw new InvalidDataException("Unresolved motion on periodic backpack grid.");
                    int ticks = options.WheelTicks == 1 ? 2 : 1;
                    await ConfirmBoundaryAsync(after, rewind ? ticks : -ticks, tab, page, options, log, token)
                        .ConfigureAwait(false);
                }
                log.Event(rewind ? "rewind" : "scroll", new { tab, page, alignment.RowsAdvanced,
                    alignment.DeltaY, alignment.Error, alignment.AtBottom, motion });
                after.CopyTo(frame);
                return (next, alignment);
            }
            catch (InvalidDataException ex)
            {
                using var oldGrid = BackpackLayout.Grid.Crop(frame);
                using var newGrid = BackpackLayout.Grid.Crop(after);
                log.Event("alignmentUncertain", new { tab, page, rewind, motion, ex.Message,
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
            progress?.Report(new("截屏采集中", $"正在截屏 {TabLabel(tab)}（已采 {output.Count} 页）", tab, output.Count));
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
        BackpackIconLibrary icons, BackpackDiagnostics log, CancellationToken token)
    {
        using var coins = BackpackLayout.Coins.Crop(page.Frame);
        var gold = await log.ReadAsync("coins", coins, () => BackpackNumbers.ReadAsync(coins, true, token),
            page.Tab, page: page.Page).ConfigureAwait(false);
        log.Page(page.Tab, page.Page, page.FirstRow, page.Rows, gold, coins);
        for (int row = 0; row < page.Rows.Length; row++)
        for (int col = 0; col < 4; col++)
        {
            token.ThrowIfCancellationRequested();
            var key = new SlotKey(page.Tab, page.FirstRow + row, col);
            if (!visited.Add(key)) continue;
            var point = BackpackLayout.Center(page.Rows[row], col);
            using var slot = BackpackLayout.Slot(point).Crop(page.Frame);
            if (BackpackLayout.IsEmpty(slot)) { log.Empty(key); continue; }
            using var badge = BackpackLayout.Badge(point).Crop(page.Frame);
            var quantity = await log.ReadAsync("badge", badge, () => BackpackNumbers.ReadAsync(badge, false, token),
                key.TabId, key, slot).ConfigureAwait(false);
            var rating = key.TabId == BackpackTab.Creatures ? CreatureRating.Read(slot) : StarRating.None;
            var icon = icons.ExtractFeature(slot);
            var match = icons.Match(key.TabId, rating, icon);
            string tag = $"{key.TabId}-{key.LogicalRow}-{key.Col}";
            string? badgeReview = quantity.UsedOcr || quantity.Count == null ? log.Review($"badge-{tag}", badge) : null;
            if (quantity.UsedOcr) log.BadgeFallback(key, quantity, badgeReview!);
            bool accepted = match.Accepted;
            ItemIdentity? item = accepted ? match.Top1!.Item : null;
            NameMatch name = accepted
                ? new(null, item!.Name, key.TabId, null, MatchSource.Icon)
                : new(null, null, null, null, MatchSource.Unknown);
            bool review = item == null || badgeReview != null;
            log.Record(new(key, item, quantity, name, match, false, match.Hardened,
                review ? log.Review(tag, slot) : null) { BadgeReview = badgeReview, Rating = rating });
        }
    }

    private async Task ScanTabOnlineAsync(BackpackTab tab, BackpackScanOptions options, BackpackIconLibrary icons,
        BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        using var frame = await StablePageAsync(tab, options, log, token).ConfigureAwait(false);
        double[] rows = await RewindTabToTopAsync(frame, tab, options, log, token).ConfigureAwait(false);
        var visited = new HashSet<SlotKey>();
        var guard = new DetailGuard(false, null);
        int first = 0;
        for (int page = 0; page < options.PageLimit; page++)
        {
            progress?.Report(new("混合扫描", $"正在识别 {TabLabel(tab)} 第 {page + 1} 页...",
                tab, page + 1, log.IdentifiedCount, log.UnknownCount));
            guard = await ProcessPageOnlineAsync(frame, tab, page, first, rows, visited, guard, icons, log, token)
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
                    await ProcessPageOnlineAsync(frame, tab, page + 1, nextFirst, next, visited, guard, icons, log, token)
                        .ConfigureAwait(false);
                return;
            }
            first = nextFirst;
            rows = next;
        }
        throw new TimeoutException($"Page limit reached for {tab}.");
    }

    private async Task<DetailGuard> ProcessPageOnlineAsync(Mat frame, BackpackTab tab, int page, int first,
        double[] rows, HashSet<SlotKey> visited, DetailGuard guard, BackpackIconLibrary icons,
        BackpackDiagnostics log, CancellationToken token)
    {
        using var coins = BackpackLayout.Coins.Crop(frame);
        var gold = await log.ReadAsync("coins", coins, () => BackpackNumbers.ReadAsync(coins, true, token),
            tab, page: page).ConfigureAwait(false);
        log.Page(tab, page, first, rows, gold, coins);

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
                var slot = BackpackLayout.Slot(point).Crop(frame);
                if (BackpackLayout.IsEmpty(slot))
                {
                    slot.Dispose();
                    log.Empty(key);
                    continue;
                }
                using var badge = BackpackLayout.Badge(point).Crop(frame);
                var quantity = await log.ReadAsync("badge", badge, () => BackpackNumbers.ReadAsync(badge, false, token),
                    key.TabId, key, slot).ConfigureAwait(false);
                var rating = key.TabId == BackpackTab.Creatures ? CreatureRating.Read(slot) : StarRating.None;
                const bool missingRating = false;
                var icon = icons.ExtractFeature(slot);
                var match = icons.Match(key.TabId, rating, icon);
                string tag = $"{key.TabId}-{key.LogicalRow}-{key.Col}";
                string? badgeReview = quantity.UsedOcr || quantity.Count == null ? log.Review($"badge-{tag}", badge) : null;
                if (quantity.UsedOcr) log.BadgeFallback(key, quantity, badgeReview!);
                if (match.Accepted)
                {
                    var item = match.Top1!.Item;
                    log.Record(new(key, item, quantity, new(null, item.Name, key.TabId, null, MatchSource.Icon),
                        match, false, match.Hardened, badgeReview != null ? log.Review(tag, slot) : null)
                    { BadgeReview = badgeReview, Rating = rating });
                    slot.Dispose();
                }
                else
                {
                    uncertain.Add(new(key, point, slot, quantity, rating, missingRating, icon, match, tag, badgeReview));
                }
            }

            // Step 2: Click only uncertain slots, re-checking the icon library in case an earlier slot on this page learned it.
            foreach (var pending in uncertain)
            {
                token.ThrowIfCancellationRequested();
                var match = icons.Match(pending.Key.TabId, pending.Rating, pending.Icon);
                if (match.Accepted && !pending.MissingRating)
                {
                    var item = match.Top1!.Item;
                    log.Record(new(pending.Key, item, pending.Quantity,
                        new(null, item.Name, pending.Key.TabId, null, MatchSource.Icon),
                        match, false, match.Hardened, pending.BadgeReview != null ? log.Review(pending.Tag, pending.Slot) : null)
                    { BadgeReview = pending.BadgeReview, Rating = pending.Rating });
                    continue;
                }
                var detail = await ReadDetailAsync(frame, pending.Slot, pending.Point, pending.Key, pending.Icon,
                    guard, log, token).ConfigureAwait(false);
                ItemIdentity? learned = null;
                bool confusion = match.Hardened;
                if (!pending.MissingRating && detail.Confirmed && detail.Name.CalibratedName is { } label)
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

    private async Task<(NameMatch Name, bool Confirmed, bool TimedOut)> ReadDetailAsync(Mat frame, Mat slot,
        Point2d point, SlotKey key, IconPreprocessor icon, DetailGuard guard, BackpackDiagnostics log, CancellationToken token)
    {
        using var before = session.Capture(token);
        var region = BackpackLayout.Slot(point);
        if (Difference(frame, before, BackpackLayout.Title) > 2 || Difference(frame, before, region) > 10)
            throw new InvalidDataException("Backpack changed before selection.");
        log.Fallback(key);
        await session.ClickAsync(point, token).ConfigureAwait(false);
        await session.WaitAsync(150, token).ConfigureAwait(false);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            using var a = session.Capture(token);
            await session.WaitAsync(60, token).ConfigureAwait(false);
            using var b = session.Capture(token);
            if (Difference(frame, b, BackpackLayout.Title) > 2)
                throw new InvalidDataException("Backpack category changed during selection.");
            if (Difference(a, b, BackpackLayout.Detail) > 1 || Difference(a, b, BackpackLayout.Grid) > 1.5)
                continue;
            bool changedName = Difference(before, b, BackpackLayout.Detail) >= 1;
            bool changedPreview = Difference(before, b, BackpackLayout.Preview) >= 4 &&
                Difference(a, b, BackpackLayout.Preview) <= 1;
            bool selected = BackpackLayout.GainedSelection(before, b, point);
            bool hasSelection = selected || BackpackLayout.HasSelection(b, point);
            // Fix QA P1: once a detail card is already open on this tab, gold border alone cannot prove detail refresh
            // unless the newly clicked slot visually matches the previously displayed item (same-item multi-slot case).
            bool sameItemSelection = hasSelection && guard.LastClickedIcon != null && icon.Score(guard.LastClickedIcon) >= .82;
            bool detailReady = changedName || changedPreview || (!guard.HasOpenDetail && hasSelection) || sameItemSelection;
            if (!detailReady) continue;
            using var first = BackpackLayout.Detail.Crop(a);
            using var second = BackpackLayout.Detail.Crop(b);
            // Windows OCR exposes no confidence. Require agreement across two stable frames.
            log.NameOcr(key);
            var name = catalog.Calibrate(key.TabId, await log.ReadAsync("detail", first,
                () => ocr.RecognizeAsync(first, token), key.TabId, key, slot).ConfigureAwait(false));
            var check = catalog.Calibrate(key.TabId, await log.ReadAsync("detailCheck", second,
                () => ocr.RecognizeAsync(second, token), key.TabId, key, slot).ConfigureAwait(false));
            bool confirmed = name.VerifiedFor(key.TabId) && check.VerifiedFor(key.TabId) &&
                name.CalibratedName == check.CalibratedName;
            log.Event("detail", new { key, name, check, confirmed, changedName, changedPreview, selected,
                sameItemSelection, review = confirmed ? null : log.Review("detail", second) });
            return (name, confirmed, false);
        }
        log.Timeout(key);
        return (new(null, null, null, null, MatchSource.Unknown), false, true);
    }
}
