using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.Common;

namespace BetterPetitPlanet.GameTask.Backpack;

public enum BackpackScanMode
{
    /// <summary>
    /// Capture each page, batch-match all slots by icon first, and click only uncertain/unknown slots.
    /// </summary>
    CaptureAndClickUncertain,

    /// <summary>
    /// Scroll and capture all tabs first with zero slot clicks to release user input immediately,
    /// then run icon matching and badge recognition offline (uncertain slots go to review_queue).
    /// </summary>
    CaptureFirstOffline,

    /// <summary>
    /// Pure click + detail-panel OCR mode independent of offline icon templates.
    /// </summary>
    ClickAllOcr
}

public sealed record BackpackScanOptions
{
    public string OpenKey { get; init; } = "E";
    public BackpackTab[] Tabs { get; init; } = Enum.GetValues<BackpackTab>();
    public int WheelTicks { get; init; } = 1;
    public int PageLimit { get; init; } = 100;
    public BackpackScanMode ScanMode { get; init; } = BackpackScanMode.CaptureAndClickUncertain;
    public bool UseGameAssetSeeds { get; init; } = true;
    public IReadOnlyDictionary<string, BackpackTab> Titles { get; init; } = new Dictionary<string, BackpackTab>
    {
        ["消耗品"] = BackpackTab.Consumables,
        ["种植及材料"] = BackpackTab.Planting,
        ["种植与材料"] = BackpackTab.Planting,
        ["生物"] = BackpackTab.Creatures,
        ["服装"] = BackpackTab.Clothes,
        ["服饰"] = BackpackTab.Clothes,
        ["家具"] = BackpackTab.Furniture,
        ["其他"] = BackpackTab.Other,
        ["其它"] = BackpackTab.Other,
        ["杂物"] = BackpackTab.Other
    };

    public BackpackTab? ResolveTitle(string? text)
    {
        string value = CollectibleOcrCorrectionMap.Empty.Normalize(text).Trim('·', '•', '.', '。');
        return Titles.TryGetValue(value, out var tab) ? tab : null;
    }

    internal void Validate()
    {
        if (OpenKey is not ("B" or "E" or "I" or "Tab")) throw new ArgumentException("Expected B, E, I, or Tab.", nameof(OpenKey));
        if (WheelTicks is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(WheelTicks));
        if (PageLimit < 1) throw new ArgumentOutOfRangeException(nameof(PageLimit));
        if (!Enum.IsDefined(ScanMode)) throw new ArgumentOutOfRangeException(nameof(ScanMode));
        if (Tabs.Length == 0 || Tabs.Distinct().Count() != Tabs.Length ||
            Tabs.Any(t => !Enum.IsDefined(t) || !Titles.Values.Contains(t)))
            throw new ArgumentException("Expected distinct tabs with known titles.", nameof(Tabs));
    }
}
