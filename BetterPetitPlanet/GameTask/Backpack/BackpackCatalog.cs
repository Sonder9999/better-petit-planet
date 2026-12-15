using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using BetterPetitPlanet.GameTask.Common;

namespace BetterPetitPlanet.GameTask.Backpack;

public enum BackpackTab { Consumables, Planting, Creatures, Clothes, Furniture, Other }
public enum StarRating { None, One, Two, Three, ThreeShiny }
public enum MatchSource { Category, Correction, Global, Unlisted, Ambiguous, Unknown, Icon }
public sealed record NameMatch(string? RawOcrText, string? CalibratedName, BackpackTab? CatalogCategory,
    int? MatchDistance, MatchSource MatchSource)
{
    public BackpackTab? ConflictingCategory { get; init; }

    internal bool VerifiedFor(BackpackTab tab) => CatalogCategory == tab && ConflictingCategory == null
        && MatchSource is MatchSource.Category or MatchSource.Correction && !string.IsNullOrWhiteSpace(CalibratedName);
}

public interface IBackpackCatalogProvider
{
    NameMatch Calibrate(BackpackTab tab, string? text);
}

public sealed class BackpackCatalog : IBackpackCatalogProvider
{
    private sealed record Collection(string Kind, List<Entry> Items);
    private sealed record Entry(string Name);
    // Verified in the backpack detail card, absent from Gameta's recipe names.
    private static readonly (BackpackTab Tab, string Name)[] Supplements =
    [
        (BackpackTab.Consumables, "飞流星")
    ];
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly Dictionary<BackpackTab, HashSet<string>> _names = Enum.GetValues<BackpackTab>()
        .ToDictionary(t => t, _ => new HashSet<string>(StringComparer.Ordinal));
    private readonly Dictionary<(BackpackTab Tab, string Alias), string?> _aliases = new();
    private readonly CollectibleOcrCorrectionMap _corrections;
    private readonly List<string> _errors = [];
    public int FilesScanned { get; private set; }
    public int FilesUsed { get; private set; }
    public IReadOnlyList<string> Errors => _errors;
    public IReadOnlyDictionary<BackpackTab, int> Counts => _names.ToDictionary(p => p.Key, p => p.Value.Count);
    public int UniqueNames => _names.Values.SelectMany(set => set).Distinct().Count();

    public BackpackCatalog(string? richDirectory = null, CollectibleOcrCorrectionMap? corrections = null,
        string? legacyDirectory = null)
    {
        _corrections = corrections ?? CollectibleOcrNormalizer.GetCurrentMap();
        string cache = Path.Combine(AppContext.BaseDirectory, "data", "cache");
        Load(richDirectory ?? Path.Combine(cache, "gameta-rich"), false);
        if (richDirectory == null || legacyDirectory != null)
            Load(legacyDirectory ?? Path.Combine(cache, "gameta"), true);
        foreach (var (tab, name) in Supplements) _names[tab].Add(name);
        foreach (var (tab, names) in _names)
        foreach (string name in names)
        {
            string alias = new(name.Where(char.IsLetterOrDigit).ToArray());
            if (alias.Length > 0 && name != alias && !_aliases.TryAdd((tab, alias), name))
                _aliases[(tab, alias)] = null;
        }
    }

    private void Load(string directory, bool legacy)
    {
        if (!Directory.Exists(directory)) return;
        foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
        {
            FilesScanned++;
            string key = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
            if (key.StartsWith("neighbor", StringComparison.Ordinal) || key == "collections_manifest") continue;
            try
            {
                var bytes = File.ReadAllBytes(file);
                T Read<T>() => JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new JsonException(key);
                if (legacy)
                {
                    var category = Read<GametaCachedCategory>();
                    foreach (var item in category.Items) Add(category.Category.ToString().ToLowerInvariant(), item.Name);
                }
                else if (key.StartsWith("collections_", StringComparison.Ordinal))
                {
                    var collection = Read<Collection>();
                    foreach (var item in collection.Items) Add(collection.Kind, item.Name);
                }
                else if (key == "recipes_catalog")
                {
                    foreach (var recipe in Read<GametaRecipesCatalog>().Recipes) Add("recipes", recipe.Name);
                }
                else if (key.StartsWith("recipe_", StringComparison.Ordinal)) Add("recipes", Read<GametaRecipeDetail>().Name);
                else if (key == "flower_breeding")
                {
                    foreach (var group in Read<GametaFlowerBreedingCatalog>().Groups)
                    {
                        Add("flowers", group.ShortName);
                        foreach (var node in group.Trees.SelectMany(t => t.Nodes)) Add("flowers", node.FullTitle);
                    }
                }
                else if (key == "starsea_catalog")
                {
                    foreach (var island in Read<GametaStarseaCatalog>().Zones.SelectMany(z => z.Islets))
                    {
                        foreach (var item in island.Specialties) Add("materials", item.Name);
                        foreach (var item in island.CreatureGroups.SelectMany(g => g.Items)) Add("creatures", item.Name);
                    }
                }
                else continue;
                FilesUsed++;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NullReferenceException or ArgumentNullException)
            {
                _errors.Add($"{key}: {ex.Message}");
            }
        }
    }

    private void Add(string kind, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        BackpackTab tab = kind switch
        {
            "recipes" => BackpackTab.Consumables,
            "fish" or "bugs" or "shore-creatures" or "shorecreatures" or "creatures" => BackpackTab.Creatures,
            "crops" or "flowers" or "materials" => BackpackTab.Planting,
            "clothes" => BackpackTab.Clothes,
            "furniture" => BackpackTab.Furniture,
            _ => BackpackTab.Other
        };
        var names = _names[tab];
        names.Add(name);
        if (kind is "crops" or "flowers")
        {
            names.Add(name + "种子");
            names.Add(name + (kind == "flowers" ? "花苞" : "苗"));
        }
    }

    public NameMatch Calibrate(BackpackTab tab, string? text)
    {
        string raw = CollectibleOcrCorrectionMap.Empty.Normalize(text).Trim('·', '•');
        if (raw.Length is 0 or > 40 || !raw.Any(char.IsLetter))
            return new(text, null, null, null, MatchSource.Unknown);
        string mapped = _corrections.Normalize(raw);
        var local = _names[tab];
        if (local.Contains(raw)) return new(text, raw, tab, 0, MatchSource.Category);
        if (mapped != raw && local.Contains(mapped)) return new(text, mapped, tab, 0, MatchSource.Correction);
        if (_aliases.TryGetValue((tab, mapped), out string? alias))
            return new(text, alias, tab, 0, alias == null ? MatchSource.Ambiguous : MatchSource.Category);
        if (mapped.Length < 2) return new(text, null, null, null, MatchSource.Unknown);
        string[] candidates = local.Where(n => WithinOne(n, mapped)).Take(2).ToArray();
        if (candidates.Length == 1)
        {
            var conflict = _names.Where(p => p.Key != tab && (p.Value.Contains(raw) || p.Value.Contains(mapped)))
                .Select(p => (BackpackTab?)p.Key).FirstOrDefault();
            return new(text, candidates[0], tab, 1, MatchSource.Category) { ConflictingCategory = conflict };
        }
        if (candidates.Length > 1) return new(text, null, tab, 1, MatchSource.Ambiguous);

        // Cross-tab candidates are suggestions for review. Never train the locked tab with one.
        foreach (int distance in new[] { 0, 1 })
        {
            var others = _names.Where(pair => pair.Key != tab).SelectMany(pair => pair.Value
                .Where(n => distance == 0 ? n == mapped : WithinOne(n, mapped))
                .Select(n => (pair.Key, Name: n))).Take(2).ToArray();
            if (others.Length == 1) return new(text, others[0].Name, others[0].Key, distance, MatchSource.Global);
            if (others.Length > 1) return new(text, null, null, distance, MatchSource.Ambiguous);
        }
        return new(text, mapped, null, null, mapped != raw ? MatchSource.Correction : MatchSource.Unlisted);
    }

    private static bool WithinOne(string a, string b)
    {
        if (a.Length > b.Length) (a, b) = (b, a);
        if (b.Length - a.Length > 1) return false;
        int i = 0;
        while (i < a.Length && a[i] == b[i]) i++;
        return i == a.Length || a.AsSpan(i + (a.Length == b.Length ? 1 : 0)).SequenceEqual(b.AsSpan(i + 1));
    }
}
