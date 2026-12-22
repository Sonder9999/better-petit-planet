using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

public sealed record ItemIdentity(BackpackTab Tab, string Name, StarRating Rating);
public sealed record IconCandidate(ItemIdentity Item, double Score);
public sealed record IconMatch(IconCandidate? Top1, IconCandidate? Top2, double THigh, double MSafe, bool Hardened)
{
    // Color variants of the same bag/flower can share nearly all pixels
    // inside the safe mask, even when their labels are different.
    public bool RequiresDetail => Top1?.Item is { Tab: BackpackTab.Planting, Name: var name } &&
        (name.EndsWith("种子", StringComparison.Ordinal) || name.EndsWith("花苞", StringComparison.Ordinal) ||
         name.EndsWith("花苗", StringComparison.Ordinal));
    public bool Accepted => Top1 != null && !RequiresDetail && Top1.Score >= THigh &&
        Top1.Score - (Top2?.Score ?? 0) >= MSafe;
}

public interface IBackpackIconRecognizer
{
    int DatasetTemplateCount { get; }
    int RuntimePrototypeCount { get; }
    IconPreprocessor ExtractFeature(Mat slot);
    IconMatch Match(BackpackTab tab, StarRating rating, IconPreprocessor icon);
    bool Learn(ItemIdentity item, IconPreprocessor icon);
}

public sealed class BackpackIconLibrary : IBackpackIconRecognizer
{
    private sealed record Prototype(ItemIdentity Item)
    {
        public bool Verified { get; init; }
        public int Samples { get; set; }
        public double THigh { get; set; } = .92;
        public double MSafe { get; set; } = .06;
        public List<Guid> Images { get; init; } = [];
        [JsonIgnore] public List<IconPreprocessor> Features { get; } = [];
    }
    private sealed record Pair(ItemIdentity A, ItemIdentity B);
    private sealed class LibraryIndex
    {
        public List<Prototype> Items { get; init; } = [];
        [JsonPropertyName("confusion_pairs")] public List<Pair> Pairs { get; init; } = [];
    }

    private sealed class DatasetIndexFile
    {
        [JsonPropertyName("total_templates")] public int TotalTemplates { get; init; }
        [JsonPropertyName("masks")] public DatasetMasks? Masks { get; init; }
        [JsonPropertyName("templates")] public List<DatasetTemplateRow> Templates { get; init; } = [];
    }

    private sealed class DatasetMasks
    {
        [JsonPropertyName("core_safe")] public string? CoreSafe { get; init; }
        [JsonPropertyName("quality_ring")] public string? QualityRing { get; init; }
    }

    private sealed class DatasetTemplateRow
    {
        [JsonPropertyName("quality")] public int Quality { get; init; }
        [JsonPropertyName("primary_zh")] public string? PrimaryZh { get; init; }
        [JsonPropertyName("item_names_zh")] public List<string>? ItemNamesZh { get; init; }
        [JsonPropertyName("bag_types")] public List<int>? BagTypes { get; init; }
        [JsonPropertyName("categories")] public List<string>? Categories { get; init; }
        [JsonPropertyName("is_ambiguous_multi_item")] public bool IsAmbiguousMultiItem { get; init; }
        [JsonPropertyName("composite_rel")] public string? CompositeRel { get; init; }
    }

    private sealed record SeedTemplateEntry(ItemIdentity Item, ItemQuality Quality, string FilePath, bool AmbiguousInTab);
    private sealed record LoadedSeed(ItemIdentity Item, ItemQuality Quality, IconPreprocessor Feature, bool AmbiguousInTab);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly LibraryIndex _index;
    private readonly string _path, _images;
    private readonly Dictionary<BackpackTab, List<SeedTemplateEntry>> _seedManifest = new();
    private readonly ConcurrentDictionary<BackpackTab, LoadedSeed[]> _loadedTabSeeds = new();
    private readonly object _seedLock = new();
    public byte[]? CoreSafeMask { get; private set; }
    public byte[]? QualityRingMask { get; private set; }
    public int ConfusionCount => _index.Pairs.Count;
    public int RuntimePrototypeCount => _index.Items.Count(p => p.Verified && p.Features.Count > 0);
    public int DatasetTemplateCount { get; private set; }
    public int SeededCount => _loadedTabSeeds.Values.Sum(v => v.Length);

    private readonly bool _clickOnly;

    internal BackpackIconLibrary(BetterPetitPlanet.Core.AppPathResolver paths, BackpackScanOptions options)
        : this(paths.DataDirectory, options.UseGameAssetSeeds && options.ScanMode != BackpackScanMode.ClickOcrOnly,
            paths.BackpackAssetsDirectory)
    {
        _clickOnly = options.ScanMode == BackpackScanMode.ClickOcrOnly ||
            (options.ScanMode == BackpackScanMode.CaptureAndClickUncertain && DatasetTemplateCount == 0);
    }

    public BackpackIconLibrary(string dataDirectory, bool useRecognitionDataset = true, string? assetsDirectory = null)
    {
        string root = Path.Combine(dataDirectory, "backpack_icons");
        _path = Path.Combine(root, "index.json");
        _images = Path.Combine(root, "prototypes");
        Directory.CreateDirectory(_images);
        _index = File.Exists(_path) ? JsonSerializer.Deserialize<LibraryIndex>(File.ReadAllBytes(_path), Json)
            ?? throw new InvalidDataException("Invalid backpack icon index.") : new();
        if (useRecognitionDataset)
            LoadRecognitionDatasetManifest(assetsDirectory ?? Path.Combine(dataDirectory, "backpack_assets"));
        // Legacy indexes may contain unlisted OCR guesses. Retain them on disk only.
        foreach (var entry in _index.Items.Where(p => p.Verified))
        foreach (var id in entry.Images)
        {
            using var mat = Cv2.ImDecode(File.ReadAllBytes(ImagePath(id)), ImreadModes.Color);
            if (mat.Empty()) throw new InvalidDataException($"Invalid backpack prototype {id}.");
            entry.Features.Add(new(mat, true, CoreSafeMask, QualityRingMask));
        }
    }

    private string ImagePath(Guid id) => Path.Combine(_images, $"{id:N}.png");

    public IconPreprocessor ExtractFeature(Mat slot) => new(slot, false, CoreSafeMask, QualityRingMask);

    private void LoadRecognitionDatasetManifest(string dataDirectory)
    {
        string datasetDir = Path.Combine(dataDirectory, "recognition_dataset");
        string indexPath = Path.Combine(datasetDir, "dataset_index.json");
        if (!File.Exists(indexPath)) return;
        try
        {
            var manifest = JsonSerializer.Deserialize<DatasetIndexFile>(File.ReadAllBytes(indexPath), Json);
            if (manifest == null) return;
            CoreSafeMask = LoadMask72(datasetDir, manifest.Masks?.CoreSafe);
            QualityRingMask = LoadMask72(datasetDir, manifest.Masks?.QualityRing);

            foreach (var row in manifest.Templates)
            {
                if (string.IsNullOrWhiteSpace(row.CompositeRel)) continue;
                string fullPath = Path.Combine(datasetDir, row.CompositeRel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath)) continue;
                var quality = Enum.IsDefined((ItemQuality)row.Quality) ? (ItemQuality)row.Quality : ItemQuality.Unknown;
                DatasetTemplateCount++;
                var resolvedTabs = ResolveTemplateTabs(row);
                foreach (var (tab, name, ambiguousInTab) in resolvedTabs)
                {
                    if (!_seedManifest.TryGetValue(tab, out var list))
                        _seedManifest[tab] = list = [];
                    list.Add(new(new ItemIdentity(tab, name, StarRating.None), quality, fullPath, ambiguousInTab));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Backpack dataset unavailable: {0}", ex.Message);
        }
    }

    private static List<(BackpackTab Tab, string Name, bool AmbiguousInTab)> ResolveTemplateTabs(DatasetTemplateRow row)
    {
        var results = new List<(BackpackTab, string, bool)>();
        var bagTypes = row.BagTypes ?? [];
        var categories = row.Categories ?? [];
        var names = (row.ItemNamesZh ?? []).Where(n => !string.IsNullOrWhiteSpace(n)
            && !n.Contains("测试", StringComparison.Ordinal) && !n.Contains("占位", StringComparison.Ordinal)).Distinct().ToList();
        if (names.Count == 0 && !string.IsNullOrWhiteSpace(row.PrimaryZh))
            names.Add(row.PrimaryZh.Trim());
        if (names.Count == 0) return results;

        var tabs = new HashSet<BackpackTab>();
        foreach (int bt in bagTypes)
        {
            if (BackpackCatalog.MapGameItemTab(bt, null) is { } t) tabs.Add(t);
        }
        if (tabs.Count == 0)
            foreach (string cat in categories)
                if (BackpackCatalog.MapGameItemTab(-1, cat) is { } t) tabs.Add(t);
        foreach (var tab in tabs)
        {
            string picked = PickNameForTab(tab, names, row.PrimaryZh);
            bool ambiguousInTab = row.IsAmbiguousMultiItem && names.Count > 1 && tabs.Count == 1;
            results.Add((tab, picked, ambiguousInTab));
        }
        return results;
    }

    private static string PickNameForTab(BackpackTab tab, List<string> names, string? primary)
    {
        if (names.Count == 1) return names[0];
        if (tab == BackpackTab.Furniture)
        {
            var nonCard = names.FirstOrDefault(n => !n.StartsWith("创想卡", StringComparison.Ordinal));
            if (nonCard != null) return nonCard;
        }
        if (tab == BackpackTab.Consumables)
        {
            var card = names.FirstOrDefault(n => n.StartsWith("创想卡", StringComparison.Ordinal));
            if (card != null) return card;
            var nonRecipe = names.FirstOrDefault(n => !n.StartsWith("菜谱", StringComparison.Ordinal));
            if (nonRecipe != null) return nonRecipe;
        }
        return !string.IsNullOrWhiteSpace(primary) ? primary.Trim() : names[0];
    }

    private static byte[]? LoadMask72(string datasetDir, string? relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return null;
        string path = Path.Combine(datasetDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) return null;
        using var raw = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
        if (raw.Empty()) return null;
        using var resized = new Mat();
        Cv2.Resize(raw, resized, new Size(IconPreprocessor.Side, IconPreprocessor.Side), interpolation: InterpolationFlags.Nearest);
        resized.GetArray(out byte[] data);
        return data;
    }

    private LoadedSeed[] EnsureTabSeedsLoaded(BackpackTab tab)
    {
        if (_loadedTabSeeds.TryGetValue(tab, out var cached)) return cached;
        lock (_seedLock)
        {
            if (_loadedTabSeeds.TryGetValue(tab, out cached)) return cached;
            if (!_seedManifest.TryGetValue(tab, out var entries) || entries.Count == 0)
            {
                _loadedTabSeeds[tab] = [];
                return [];
            }
            var loaded = new ConcurrentBag<LoadedSeed>();
            Parallel.ForEach(entries, entry =>
            {
                try
                {
                    using var mat = Cv2.ImDecode(File.ReadAllBytes(entry.FilePath), ImreadModes.Color);
                    if (mat.Empty()) return;
                    var feature = new IconPreprocessor(mat, true, CoreSafeMask, QualityRingMask);
                    loaded.Add(new(entry.Item, entry.Quality, feature, entry.AmbiguousInTab));
                }
                catch (Exception ex) when (ex is IOException or OpenCVException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning("Backpack icon unavailable: {0}", ex.Message);
                }
            });
            var array = loaded.ToArray();
            _loadedTabSeeds[tab] = array;
            return array;
        }
    }

    public IconMatch Match(BackpackTab tab, StarRating rating, IconPreprocessor icon)
    {
        if (_clickOnly) return new(null, null, 1, 1, false);
        var scores = new Dictionary<ItemIdentity, (double Score, double THigh, double MSafe, bool Hardened)>();
        foreach (var entry in _index.Items.Where(p => p.Item.Tab == tab && p.Item.Rating == rating && p.Features.Count > 0))
        {
            double score = entry.Features.Max(icon.Score);
            // Seed packets and flower variants share most of their artwork.
            // A single learned prototype must not override the next similar slot.
            double minimum = tab == BackpackTab.Planting ? Math.Max(.97, entry.THigh) : entry.THigh;
            scores[entry.Item] = (score, minimum, entry.MSafe, minimum >= .96);
        }

        var seeds = EnsureTabSeedsLoaded(tab);
        if (seeds.Length > 0)
        {
            bool filterQuality = icon.Quality != ItemQuality.Unknown;
            ScoreSeeds(seeds, tab, rating, icon, filterQuality ? icon.Quality : null, scores);
            double bestSoFar = scores.Count > 0 ? scores.Values.Max(v => v.Score) : 0;
            if (filterQuality && bestSoFar < .85)
                ScoreSeeds(seeds, tab, rating, icon, null, scores);
        }

        var best = scores.OrderByDescending(p => p.Value.Score).Take(2).ToArray();
        if (best.Length == 0) return new(null, null, .92, .06, false);
        var top = best[0];
        // Without a runner-up, the margin cannot reject a similar unseen item.
        double threshold = best.Length == 1 ? Math.Max(.96, top.Value.THigh) : top.Value.THigh;
        return new(new IconCandidate(top.Key, top.Value.Score),
            best.Length == 2 ? new IconCandidate(best[1].Key, best[1].Value.Score) : null,
            threshold, top.Value.MSafe, top.Value.Hardened);
    }

    private static void ScoreSeeds(LoadedSeed[] seeds, BackpackTab tab, StarRating rating, IconPreprocessor icon,
        ItemQuality? qualityFilter, Dictionary<ItemIdentity, (double Score, double THigh, double MSafe, bool Hardened)> scores)
    {
        foreach (var seed in seeds)
        {
            if (qualityFilter != null && seed.Quality != ItemQuality.Unknown && seed.Quality != qualityFilter)
                continue;
            var resolved = tab == BackpackTab.Creatures && seed.Item.Rating == StarRating.None
                ? seed.Item with { Rating = rating } : seed.Item;
            double score = seed.Feature.Score(icon);
            double tHigh = seed.AmbiguousInTab ? .98 : .82;
            double mSafe = seed.AmbiguousInTab ? .09 : .06;
            if (!scores.TryGetValue(resolved, out var existing) || score > existing.Score)
                scores[resolved] = (score, tHigh, mSafe, seed.AmbiguousInTab);
        }
    }

    // Explicit human review of a raw slot crop from the run's review_queue.
    public void ConfirmReviewed(ItemIdentity item, Mat slot)
    {
        if (!Enum.IsDefined(item.Tab) || !Enum.IsDefined(item.Rating) || string.IsNullOrWhiteSpace(item.Name)
            || (item.Tab == BackpackTab.Creatures) != (item.Rating != StarRating.None) || slot.Empty()
            || BackpackLayout.IsEmpty(slot))
            throw new ArgumentException("Invalid reviewed backpack item or slot.");
        Learn(item, ExtractFeature(slot));
    }

    public bool Learn(ItemIdentity item, IconPreprocessor icon)
    {
        var entry = _index.Items.Find(p => p.Verified && p.Item == item);
        if (entry == null)
        {
            entry = new(item) { Verified = true };
            _index.Items.Add(entry);
        }
        bool confusion = false;
        foreach (var other in _index.Items.Where(p => p.Item != item && p.Item.Tab == item.Tab
                     && p.Item.Rating == item.Rating && p.Features.Any(f => f.Score(icon) > .86)))
        {
            if (!_index.Pairs.Contains(new(item, other.Item)) && !_index.Pairs.Contains(new(other.Item, item)))
                _index.Pairs.Add(new(item, other.Item));
            entry.THigh = other.THigh = .96;
            entry.MSafe = other.MSafe = .09;
            confusion = true;
        }
        entry.Samples++;
        if (entry.Images.Count < 5 && entry.Features.All(p => p.Score(icon) < .94))
        {
            var id = Guid.NewGuid();
            File.WriteAllBytes(ImagePath(id), icon.Png);
            entry.Images.Add(id);
            entry.Features.Add(icon);
        }
        File.WriteAllBytes(_path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(_index, Json));
        File.Move(_path + ".tmp", _path, true);
        return confusion;
    }
}
