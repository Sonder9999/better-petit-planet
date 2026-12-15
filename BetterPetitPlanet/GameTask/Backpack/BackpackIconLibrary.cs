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
    private readonly string _path, _images;
    public int ConfusionCount => _index.Pairs.Count;

    public BackpackIconLibrary(string dataDirectory)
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
    }

    private string ImagePath(Guid id) => Path.Combine(_images, $"{id:N}.png");

    public IconMatch Match(BackpackTab tab, StarRating rating, IconPreprocessor icon)
    {
        var best = _index.Items.Where(p => p.Item.Tab == tab && p.Item.Rating == rating && p.Features.Count > 0)
            .Select(p => (Entry: p, Hit: new IconCandidate(p.Item, p.Features.Max(icon.Score))))
            .OrderByDescending(p => p.Hit.Score).Take(2).ToArray();
        if (best.Length == 0) return new(null, null, .92, .06, false);
        var top = best[0].Entry;
        // Without a runner-up, the margin cannot reject a similar unseen item.
        double threshold = best.Length == 1 ? Math.Max(.96, top.THigh) : top.THigh;
        return new(best[0].Hit, best.Length == 2 ? best[1].Hit : null, threshold, top.MSafe, top.THigh >= .96);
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
