using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Backpack;

public sealed record ItemIdentity(BackpackTab Tab, string Name, StarRating Rating);
public sealed record IconCandidate(ItemIdentity Item, double Score);
public sealed record IconMatch(IconCandidate? Top1, IconCandidate? Top2, double THigh, double MSafe, bool Hardened)
{
    public bool Accepted => Top1 != null && Top1.Score >= THigh && Top1.Score - (Top2?.Score ?? 0) >= MSafe;
}

public sealed class BackpackIconLibrary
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

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly LibraryIndex _index;
    private readonly Dictionary<ItemIdentity, List<IconPreprocessor>> _seeded = new();
    private readonly string _path, _images;
    public int ConfusionCount => _index.Pairs.Count;
    public int SeededCount { get; private set; }

    public BackpackIconLibrary(string dataDirectory, IReadOnlyDictionary<string, ItemIdentity>? iconSeeds = null)
    {
        string root = Path.Combine(dataDirectory, "backpack_icons");
        _path = Path.Combine(root, "index.json");
        _images = Path.Combine(root, "prototypes");
        Directory.CreateDirectory(_images);
        _index = File.Exists(_path) ? JsonSerializer.Deserialize<LibraryIndex>(File.ReadAllBytes(_path), Json)
            ?? throw new InvalidDataException("Invalid backpack icon index.") : new();
        // Legacy indexes may contain unlisted OCR guesses. Retain them on disk only.
        foreach (var entry in _index.Items.Where(p => p.Verified))
        foreach (var id in entry.Images)
        {
            using var mat = Cv2.ImDecode(File.ReadAllBytes(ImagePath(id)), ImreadModes.Color);
            if (mat.Empty()) throw new InvalidDataException($"Invalid backpack prototype {id}.");
            entry.Features.Add(new(mat, true));
        }
        if (iconSeeds is { Count: > 0 })
            LoadGameAssetSeeds(dataDirectory, iconSeeds);
    }

    private string ImagePath(Guid id) => Path.Combine(_images, $"{id:N}.png");

    private void LoadGameAssetSeeds(string dataDirectory, IReadOnlyDictionary<string, ItemIdentity> iconSeeds)
    {
        string? assetDir = ResolveAssetDirectory(dataDirectory);
        if (assetDir == null) return;
        string iconsDir = Path.Combine(assetDir, "icons");
        if (!Directory.Exists(iconsDir)) return;

        using var slotBg = LoadSlotBackground(Path.Combine(assetDir, "slot_bg.png"));
        foreach (string file in Directory.EnumerateFiles(iconsDir, "*.png"))
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            string key = stem.StartsWith("sp_", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("tex_", StringComparison.OrdinalIgnoreCase)
                ? stem[(stem.IndexOf('_') + 1)..] : stem;
            if (!iconSeeds.TryGetValue(key, out var identity) && !iconSeeds.TryGetValue(stem, out identity))
                continue;
            try
            {
                using var raw = Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Unchanged);
                if (raw.Empty()) continue;
                using var composited = CompositeOnSlot(raw, slotBg);
                var feature = new IconPreprocessor(composited, true);
                if (!_seeded.TryGetValue(identity, out var list))
                    _seeded[identity] = list = [];
                if (list.Count < 2)
                {
                    list.Add(feature);
                    SeededCount++;
                }
            }
            catch (Exception ex) when (ex is IOException or OpenCVException or UnauthorizedAccessException)
            {
                // Skip unreadable local asset files without breaking live scanning.
            }
        }
    }

    private static string? ResolveAssetDirectory(string dataDirectory)
    {
        string direct = Path.Combine(dataDirectory, "backpack_assets");
        if (Directory.Exists(direct)) return direct;
        string cwd = Path.Combine(Directory.GetCurrentDirectory(), "data", "backpack_assets");
        return Directory.Exists(cwd) ? cwd : null;
    }

    private static Mat LoadSlotBackground(string path)
    {
        const int side = 72;
        if (File.Exists(path))
        {
            using var raw = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            if (!raw.Empty())
            {
                var resized = new Mat();
                Cv2.Resize(raw, resized, new Size(side, side), interpolation: InterpolationFlags.Area);
                return resized;
            }
        }
        return new Mat(side, side, MatType.CV_8UC3, new Scalar(236, 245, 250));
    }

    private static Mat CompositeOnSlot(Mat sprite, Mat background)
    {
        const int side = 72;
        const int inner = 58;
        var canvas = background.Clone();
        double scale = Math.Min((double)inner / Math.Max(1, sprite.Width), (double)inner / Math.Max(1, sprite.Height));
        int w = Math.Max(1, (int)Math.Round(sprite.Width * scale));
        int h = Math.Max(1, (int)Math.Round(sprite.Height * scale));
        int ox = (side - w) / 2, oy = (side - h) / 2;

        using var scaled = new Mat();
        Cv2.Resize(sprite, scaled, new Size(w, h), interpolation: InterpolationFlags.Area);
        if (scaled.Channels() == 4)
        {
            var src = scaled.GetGenericIndexer<Vec4b>();
            var dst = canvas.GetGenericIndexer<Vec3b>();
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var px = src[y, x];
                if (px.Item3 == 0) continue;
                float a = px.Item3 / 255f;
                var bg = dst[oy + y, ox + x];
                dst[oy + y, ox + x] = new Vec3b(
                    (byte)Math.Clamp(px.Item0 * a + bg.Item0 * (1f - a), 0, 255),
                    (byte)Math.Clamp(px.Item1 * a + bg.Item1 * (1f - a), 0, 255),
                    (byte)Math.Clamp(px.Item2 * a + bg.Item2 * (1f - a), 0, 255));
            }
        }
        else
        {
            using var bgr = scaled.Channels() == 1 ? scaled.CvtColor(ColorConversionCodes.GRAY2BGR) : scaled.Clone();
            using var roi = new Mat(canvas, new Rect(ox, oy, w, h));
            bgr.CopyTo(roi);
        }
        return canvas;
    }

    public IconMatch Match(BackpackTab tab, StarRating rating, IconPreprocessor icon)
    {
        var scores = new Dictionary<ItemIdentity, (double Score, double THigh, double MSafe, bool Hardened)>();
        foreach (var entry in _index.Items.Where(p => p.Item.Tab == tab && p.Item.Rating == rating && p.Features.Count > 0))
        {
            double score = entry.Features.Max(icon.Score);
            scores[entry.Item] = (score, entry.THigh, entry.MSafe, entry.THigh >= .96);
        }
        foreach (var (seedItem, features) in _seeded)
        {
            if (seedItem.Tab != tab) continue;
            if (seedItem.Rating != rating && !(tab == BackpackTab.Creatures && seedItem.Rating == StarRating.None))
                continue;
            var resolved = seedItem.Rating == rating ? seedItem : seedItem with { Rating = rating };
            double score = features.Max(icon.Score);
            if (!scores.TryGetValue(resolved, out var existing) || score > existing.Score)
                scores[resolved] = (score, .92, .06, false);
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

    // Explicit human review of a raw slot crop from the run's review_queue.
    public void ConfirmReviewed(ItemIdentity item, Mat slot)
    {
        if (!Enum.IsDefined(item.Tab) || !Enum.IsDefined(item.Rating) || string.IsNullOrWhiteSpace(item.Name)
            || (item.Tab == BackpackTab.Creatures) != (item.Rating != StarRating.None) || slot.Empty()
            || BackpackLayout.IsEmpty(slot))
            throw new ArgumentException("Invalid reviewed backpack item or slot.");
        Learn(item, new IconPreprocessor(slot));
    }

    internal bool Learn(ItemIdentity item, IconPreprocessor icon)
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
