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
    private sealed record PendingSlot(SlotKey Key, Point2d Point, Mat Slot, Quantity Quantity,
        StarRating Rating, bool MissingRating, IconPreprocessor Icon, IconMatch InitialMatch, string Tag, string? BadgeReview);

    private static int _active;
    private readonly string _data = dataDirectory ?? Path.Combine(AppPathResolver.InstallRoot, "data");
    private readonly string? _assetsDirectory = dataDirectory == null ? AppPathResolver.BackpackAssetsDirectory : null;
    private readonly IBackpackClickOcrResolver _clickOcr = new BackpackClickOcrResolver(session, catalog, ocr);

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
                bool loadSeeds = options.ScanMode != BackpackScanMode.ClickAllOcr && options.UseGameAssetSeeds;
                var iconRecognizer = new BackpackIconRecognizer(new BackpackIconLibrary(_data, loadSeeds, _assetsDirectory));
                if (catalog is BackpackCatalog cache)
                    log.Event("catalog", new { cache.FilesScanned, cache.FilesUsed, cache.GameTableItemsLoaded,
                        cache.Counts, cache.Errors, datasetTemplates = iconRecognizer.DatasetTemplateCount,
                        runtimePrototypes = iconRecognizer.RuntimePrototypeCount, mode = options.ScanMode });
                string readyNote = options.ScanMode == BackpackScanMode.ClickAllOcr
                    ? "纯点击 OCR 模式已就绪，正在切回游戏并打开背包..."
                    : $"已就绪（{iconRecognizer.DatasetTemplateCount} 个模板），正在切回游戏并打开背包...";
                progress?.Report(new("打开背包", readyNote));
                await session.OpenAsync(options.OpenKey, token).ConfigureAwait(false);

                if (options.ScanMode == BackpackScanMode.CaptureFirstOffline)
                    await ScanCaptureFirstOfflineAsync(options, iconRecognizer, log, progress, token).ConfigureAwait(false);
                else
                    await ScanCaptureAndClickAsync(options, iconRecognizer, log, progress, token).ConfigureAwait(false);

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
            finally
            {
                if (session is IBackpackLifecycle lifecycle) lifecycle.EndSession();
                log.Finish(status);
            }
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
                progress?.Report(new("离线识别",
                    $"截屏已完成（可自由操作游戏），正在离线匹配第 {i + 1}/{captured.Count} 页...",
                    page.Tab, captured.Count, log.IdentifiedCount, log.UnknownCount));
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
                if (options.ResolveTitle(await ocr.RecognizeAsync(title, token).ConfigureAwait(false)) == target) return;
                await session.WaitAsync(90, token).ConfigureAwait(false);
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

    private static double Difference(Mat a, Mat b, RelativeRegion region)
        => BackpackLayout.Difference(a, b, region);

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
        var before = ScrollbarThumbTracker.Read(frame);
        await session.ScrollAsync(ticks, token).ConfigureAwait(false);
        await session.WaitAsync(350, token).ConfigureAwait(false);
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
            (rows, alignment) = await ScrollDetentAsync(frame, rows, page, tab, options, log, token).ConfigureAwait(false);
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
            await session.WaitAsync(150, token).ConfigureAwait(false);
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
        IBackpackIconRecognizer icons, BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        using var coins = BackpackLayout.Coins.Crop(page.Frame);
        var gold = await log.ReadAsync("coins", coins, () => BackpackNumbers.ReadAsync(coins, true, token),
            page.Tab, page: page.Page).ConfigureAwait(false);
        log.Page(page.Tab, page.Page, page.FirstRow, page.Rows, gold, coins);
        var pageVisuals = new List<BackpackSlotVisual>();
        for (int row = 0; row < page.Rows.Length; row++)
        for (int col = 0; col < 4; col++)
        {
            token.ThrowIfCancellationRequested();
            var key = new SlotKey(page.Tab, page.FirstRow + row, col);
            if (!visited.Add(key)) continue;
            var point = BackpackLayout.Center(page.Rows[row], col);
            var region = BackpackLayout.Slot(point);
            using var slot = region.Crop(page.Frame);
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
            var visual = new BackpackSlotVisual(page.Tab, row, col, region,
                accepted ? BackpackSlotVisualState.FastMatched : BackpackSlotVisualState.Pending,
                item?.Name ?? match.Top1?.Item.Name, quantity.Count, rating);
            pageVisuals.Add(visual);
            progress?.Report(new("离线识别",
                accepted ? $"图标直出：{item!.Name}" : $"待补充：第 {row + 1} 行第 {col + 1} 列",
                page.Tab, page.Page + 1, log.IdentifiedCount, log.UnknownCount, visual, pageVisuals.ToArray()));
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
        bool useIconMatch = options.ScanMode != BackpackScanMode.ClickAllOcr;
        string stageLabel = useIconMatch ? "混合扫描" : "点击 OCR 扫描";
        for (int page = 0; page < options.PageLimit; page++)
        {
            progress?.Report(new(stageLabel, $"正在识别 {TabLabel(tab)} 第 {page + 1} 页...",
                tab, page + 1, log.IdentifiedCount, log.UnknownCount));
            guard = await ProcessPageOnlineAsync(frame, tab, page, first, rows, visited, guard, icons, useIconMatch, log, progress, token)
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
                    await ProcessPageOnlineAsync(frame, tab, page + 1, nextFirst, next, visited, guard, icons, useIconMatch, log, progress, token)
                        .ConfigureAwait(false);
                return;
            }
            first = nextFirst;
            rows = next;
        }
        throw new TimeoutException($"Page limit reached for {tab}.");
    }

    private async Task<DetailGuard> ProcessPageOnlineAsync(Mat frame, BackpackTab tab, int page, int first,
        double[] rows, HashSet<SlotKey> visited, DetailGuard guard, IBackpackIconRecognizer icons,
        bool useIconMatch, BackpackDiagnostics log, IProgress<BackpackScanProgress>? progress, CancellationToken token)
    {
        using var coins = BackpackLayout.Coins.Crop(frame);
        var gold = await log.ReadAsync("coins", coins, () => BackpackNumbers.ReadAsync(coins, true, token),
            tab, page: page).ConfigureAwait(false);
        log.Page(tab, page, first, rows, gold, coins);

        // Step 1: Extract slots; when icon matching is enabled, batch-match all slots in memory first (zero clicks).
        var uncertain = new List<(PendingSlot Slot, int VisibleRow, RelativeRegion Region)>();
        var pageVisuals = new List<BackpackSlotVisual>();
        try
        {
            for (int row = 0; row < rows.Length; row++)
            for (int col = 0; col < 4; col++)
            {
                token.ThrowIfCancellationRequested();
                var key = new SlotKey(tab, first + row, col);
                if (!visited.Add(key)) continue;
                var point = BackpackLayout.Center(rows[row], col);
                var region = BackpackLayout.Slot(point);
                var slot = region.Crop(frame);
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
                var match = useIconMatch
                    ? icons.Match(key.TabId, rating, icon)
                    : new IconMatch(null, null, .92, .06, false);
                string tag = $"{key.TabId}-{key.LogicalRow}-{key.Col}";
                string? badgeReview = quantity.UsedOcr || quantity.Count == null ? log.Review($"badge-{tag}", badge) : null;
                if (quantity.UsedOcr) log.BadgeFallback(key, quantity, badgeReview!);
                if (useIconMatch && match.Accepted)
                {
                    var item = match.Top1!.Item;
                    log.Record(new(key, item, quantity, new(null, item.Name, key.TabId, null, MatchSource.Icon),
                        match, false, match.Hardened, badgeReview != null ? log.Review(tag, slot) : null)
                    { BadgeReview = badgeReview, Rating = rating });
                    slot.Dispose();
                    var visual = new BackpackSlotVisual(tab, row, col, region,
                        BackpackSlotVisualState.FastMatched, item.Name, quantity.Count, rating);
                    pageVisuals.Add(visual);
                    progress?.Report(new("图标快路径匹配", $"图标直出：{item.Name}",
                        tab, page + 1, log.IdentifiedCount, log.UnknownCount, visual, pageVisuals.ToArray()));
                }
                else
                {
                    var pendingSlot = new PendingSlot(key, point, slot, quantity, rating, missingRating, icon, match, tag, badgeReview);
                    uncertain.Add((pendingSlot, row, region));
                    var visual = new BackpackSlotVisual(tab, row, col, region,
                        BackpackSlotVisualState.Pending, match.Top1?.Item.Name, quantity.Count, rating);
                    pageVisuals.Add(visual);
                }
            }

            if (uncertain.Count > 0)
            {
                progress?.Report(new("点击 OCR 补充", $"本页 {uncertain.Count} 格需点击详情确认...",
                    tab, page + 1, log.IdentifiedCount, log.UnknownCount, null, pageVisuals.ToArray()));
            }

            // Step 2: Run the independent Click + OCR module on all unresolved slots.
            foreach (var entry in uncertain)
            {
                var pending = entry.Slot;
                token.ThrowIfCancellationRequested();
                var match = useIconMatch
                    ? icons.Match(pending.Key.TabId, pending.Rating, pending.Icon)
                    : pending.InitialMatch;
                if (useIconMatch && match.Accepted && !pending.MissingRating)
                {
                    var item = match.Top1!.Item;
                    log.Record(new(pending.Key, item, pending.Quantity,
                        new(null, item.Name, pending.Key.TabId, null, MatchSource.Icon),
                        match, false, match.Hardened, pending.BadgeReview != null ? log.Review(pending.Tag, pending.Slot) : null)
                    { BadgeReview = pending.BadgeReview, Rating = pending.Rating });
                    UpdatePageVisual(pageVisuals, new BackpackSlotVisual(tab, entry.VisibleRow, pending.Key.Col,
                        entry.Region, BackpackSlotVisualState.FastMatched, item.Name, pending.Quantity.Count, pending.Rating));
                    continue;
                }

                var scanningVisual = new BackpackSlotVisual(tab, entry.VisibleRow, pending.Key.Col,
                    entry.Region, BackpackSlotVisualState.Scanning, pending.InitialMatch.Top1?.Item.Name,
                    pending.Quantity.Count, pending.Rating);
                UpdatePageVisual(pageVisuals, scanningVisual);
                progress?.Report(new("点击 OCR 识别中", $"正在查看第 {entry.VisibleRow + 1} 行第 {pending.Key.Col + 1} 列详情...",
                    tab, page + 1, log.IdentifiedCount, log.UnknownCount, scanningVisual, pageVisuals.ToArray()));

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

                var resolvedVisual = new BackpackSlotVisual(tab, entry.VisibleRow, pending.Key.Col, entry.Region,
                    learned != null ? BackpackSlotVisualState.ClickOcr : BackpackSlotVisualState.Pending,
                    learned?.Name ?? detail.Name.RawOcrText, pending.Quantity.Count, pending.Rating);
                UpdatePageVisual(pageVisuals, resolvedVisual);
                progress?.Report(new("点击 OCR 识别中",
                    learned != null ? $"OCR 确认：{learned.Name}" : $"未能确认第 {entry.VisibleRow + 1} 行第 {pending.Key.Col + 1} 列",
                    tab, page + 1, log.IdentifiedCount, log.UnknownCount, resolvedVisual, pageVisuals.ToArray()));
            }
        }
        finally
        {
            foreach (var entry in uncertain) entry.Slot.Slot.Dispose();
        }
        return guard;
    }

    private static void UpdatePageVisual(List<BackpackSlotVisual> list, BackpackSlotVisual item)
    {
        int idx = list.FindIndex(v => v.VisibleRow == item.VisibleRow && v.Col == item.Col);
        if (idx >= 0) list[idx] = item;
        else list.Add(item);
    }

    private async Task<ClickOcrResult> ReadDetailAsync(Mat frame, Mat slot,
        Point2d point, SlotKey key, IconPreprocessor icon, DetailGuard guard, BackpackDiagnostics log, CancellationToken token)
        => await _clickOcr.ResolveByClickAsync(frame, slot, point, key, icon, guard, log, token).ConfigureAwait(false);
}

