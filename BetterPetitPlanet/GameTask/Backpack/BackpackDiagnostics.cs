using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Backpack;

public readonly record struct SlotKey(BackpackTab TabId, int LogicalRow, int Col);
public enum BackpackSlotVisualState { Scanning, FastMatched, ClickOcr, Pending, Empty }
public sealed record BackpackSlotVisual(BackpackTab Tab, int VisibleRow, int Col, RelativeRegion Region,
    BackpackSlotVisualState State, string? Label = null, int? Quantity = null, StarRating Rating = StarRating.None);
public sealed record BackpackScanProgress(string Stage, string Detail, BackpackTab? CurrentTab = null,
    int PagesCaptured = 0, int IdentifiedSlots = 0, int UnknownSlots = 0,
    BackpackSlotVisual? ActiveSlot = null, IReadOnlyList<BackpackSlotVisual>? PageSlots = null);
public sealed record BackpackAssetSummary(int DatasetTemplates, int CatalogItems, int RuntimePrototypes,
    bool HasDataset, bool HasCatalog);
public sealed record BackpackSlot(SlotKey Key, ItemIdentity? Item, Quantity Quantity, NameMatch Name,
    IconMatch Match, bool Clicked, bool Confusion, string? Review)
{
    public bool DetailTimedOut { get; init; }
    public bool UsedNameOcr => Clicked && !DetailTimedOut;
    public string? BadgeReview { get; init; }
    public StarRating Rating { get; init; }
}
public sealed record BackpackTotal(ItemIdentity Item, int Count, int Slots, bool LowerBound);
public sealed record BackpackResult(string DiagnosticsDirectory, int? Coins, IReadOnlyList<BackpackSlot> Slots)
{
    public int IdentifiedCount => Slots.Count(s => s.Item != null);
    public int UnknownCount => Slots.Count(s => s.Item == null);
    public double FastPathRate => Slots.Count == 0 ? 0 : (double)Slots.Count(s => !s.Clicked) / Slots.Count;
    public BackpackSlot[] PendingSlots => Slots.Where(s => s.Item == null).ToArray();
    public BackpackTotal[] Totals => Slots.Where(s => s.Item != null).GroupBy(s => s.Item!)
        .Select(g => new BackpackTotal(g.Key, g.Sum(s => s.Quantity.Count ?? 0), g.Count(),
            g.Any(s => s.Quantity.LowerBound || s.Quantity.Count == null))).ToArray();
}

internal sealed class BackpackDiagnostics : IDisposable
{
    private const int MaxRetainedRuns = 10;
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private readonly bool _diskEnabled;
    private readonly string _root;
    private readonly StreamWriter? _events;
    private readonly List<BackpackSlot> _slots = [];
    private int _empty, _attempts, _nameOcr, _timeouts, _badgeOcr, _coinOcr;
    public int? Coins { get; private set; }
    public BackpackResult Result => new(_root, Coins, _slots.ToArray());

    public BackpackDiagnostics(string dataDirectory)
    {
        bool isDefaultDataDir = BetterPetitPlanet.Core.Services.DiagnosticPolicy.PathsEqual(
            dataDirectory,
            Path.Combine(BetterPetitPlanet.Core.Config.AppPathResolver.InstallRoot, "data"));
        _diskEnabled = !isDefaultDataDir || BetterPetitPlanet.Core.Services.DiagnosticPolicy.IsDiagnosticArtifactsEnabled;
        if (!_diskEnabled)
        {
            _root = string.Empty;
            return;
        }

        string diagRoot = Path.Combine(dataDirectory, "backpack_scanner", "diagnostics");
        _root = Path.Combine(diagRoot, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_root, "review_queue"));
        BetterPetitPlanet.Core.Services.DiagnosticPolicy.PruneOldEntries(
            diagRoot, MaxRetainedRuns, directories: true, protectedPath: _root);
        _events = new StreamWriter(Path.Combine(_root, "events.jsonl")) { AutoFlush = true };
    }

    public void Event(string type, object data)
    {
        if (!_diskEnabled || _events is null) return;
        _events.WriteLine(JsonSerializer.Serialize(
            new { timestamp = DateTimeOffset.UtcNow, type, data }, BackpackIconLibrary.Json));
    }

    public string Review(string tag, Mat crop)
    {
        if (!_diskEnabled) return string.Empty;
        string path = Path.Combine("review_queue", $"{tag}-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(Path.Combine(_root, path), crop.ToBytes(".png"));
        return path;
    }

    public async Task<T> ReadAsync<T>(string stage, Mat crop, Func<Task<T>> recognize, BackpackTab tab,
        SlotKey? key = null, Mat? slot = null, int? page = null)
    {
        try { return await recognize().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Event("ocrFailure", new
            {
                stage, tab, key, page, exception = ex.GetType().Name, ex.Message,
                review = Review(stage, crop), slotReview = slot == null ? null : Review("slot", slot)
            });
            throw;
        }
    }

    public void Page(BackpackTab tab, int page, int first, double[] rows, Quantity gold, Mat coins)
    {
        Coins = gold.Count ?? Coins;
        if (gold.UsedOcr) _coinOcr++;
        Event("page", new { tab, page, first, rows, coins = gold.Count, gold.UsedOcr,
            review = gold.Count == null || gold.UsedOcr ? Review("coins", coins) : null });
    }

    public void Empty(SlotKey key) { _empty++; Event("empty", key); }
    public void Fallback(SlotKey key) { _attempts++; Event("fallback", key); }
    public void NameOcr(SlotKey key) { _nameOcr++; Event("nameOcr", key); }
    public void Timeout(SlotKey key) { _timeouts++; Event("staleDetail", key); }
    public void BadgeFallback(SlotKey key, Quantity quantity, string review)
    {
        _badgeOcr++;
        Event("badgeFallback", new { key, quantity, review });
    }

    public void SeedExisting(BackpackResult previous)
    {
        Coins = previous.Coins;
        _slots.Clear();
        _slots.AddRange(previous.Slots);
    }

    public void Record(BackpackSlot slot)
    {
        _slots.Add(slot);
        Event("slot", slot);
    }

    public void ReplaceOrRecord(BackpackSlot slot)
    {
        int index = _slots.FindIndex(s => s.Key == slot.Key);
        if (index >= 0) _slots[index] = slot;
        else _slots.Add(slot);
        Event("slotResolved", slot);
    }

    public int IdentifiedCount => _slots.Count(s => s.Item != null);
    public int UnknownCount => _slots.Count(s => s.Item == null);

    public void Finish(string status)
    {
        if (!_diskEnabled || string.IsNullOrEmpty(_root))
            return;
        var totals = Result.Totals;
        var summary = new
        {
            status, Coins, totalSlots = _slots.Count + _empty, occupiedSlots = _slots.Count, emptySlots = _empty,
            totalItems = _slots.Sum(s => s.Quantity.Count ?? 0), identifiedItems = totals.Sum(t => t.Count),
            unidentifiedItems = _slots.Where(s => s.Item == null).Sum(s => s.Quantity.Count ?? 0),
            totalItemsLowerBound = _slots.Any(s => s.Quantity.LowerBound || s.Quantity.Count == null),
            unknownNames = _slots.Count(s => s.Item == null), unknownQuantities = _slots.Count(s => s.Quantity.Count == null),
            fastPathRate = (double)_slots.Count(s => !s.Clicked) / Math.Max(1, _slots.Count),
            fallbackAttempts = _attempts, ocrFallbacks = _nameOcr, detailTimeouts = _timeouts,
            badgeOcrFallbacks = _badgeOcr, coinOcrFallbacks = _coinOcr,
            catalogHits = _slots.Count(s => s.UsedNameOcr && s.Item != null
                && s.Name.VerifiedFor(s.Key.TabId)), unknown = _slots.Count(s => s.Item == null || s.Quantity.Count == null),
            elapsedMs = _timer.ElapsedMilliseconds, totals
        };
        File.WriteAllBytes(Path.Combine(_root, "summary.json"), JsonSerializer.SerializeToUtf8Bytes(summary, BackpackIconLibrary.Json));
    }

    public void Dispose() => _events?.Dispose();
}
