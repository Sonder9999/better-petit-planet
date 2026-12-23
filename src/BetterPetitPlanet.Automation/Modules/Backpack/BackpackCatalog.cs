using BetterPetitPlanet.Core;
using BetterPetitPlanet.Perception;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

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
    IReadOnlyList<string> ShortNamesEndingIn(BackpackTab tab, char suffix) => [];
}

public sealed class BackpackCatalog : IBackpackCatalogProvider
{
    // Read only the name fields in existing wiki caches. Automation has no HTTP dependency.
    private sealed record Category(List<Entry> Items);
    private sealed record Recipes
    {
        [JsonPropertyName("Recipes")] public List<Entry> Items { get; init; } = [];
    }
    private sealed record FlowerCatalog(List<FlowerGroup> Groups);
    private sealed record FlowerGroup(string ShortName, List<FlowerTree> Trees);
    private sealed record FlowerTree(List<FlowerNode> Nodes);
    private sealed record FlowerNode(string FullTitle);
    private sealed record Islands(List<Zone> Zones);
    private sealed record Zone(List<Islet> Islets);
    private sealed record Islet(List<Entry> Specialties, List<ItemGroup> CreatureGroups);
    private sealed record ItemGroup(List<Entry> Items);
    private sealed record Collection(string Kind, List<Entry> Items);
    private sealed record Entry(string Name);
    private sealed record GameItemRow(
        int Id,
        [property: JsonPropertyName("zh_Hans")] string? ZhHans,
        [property: JsonPropertyName("bag_type")] int BagType,
        string? Category,
        [property: JsonPropertyName("icon_s")] string? IconS,
        [property: JsonPropertyName("icon_b")] string? IconB);

    // Verified in the backpack detail card, absent from Gameta's recipe names.
    private static readonly (BackpackTab Tab, string Name)[] Supplements =
    [
        (BackpackTab.Consumables, "飞流星")
    ];
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly Dictionary<BackpackTab, HashSet<string>> _names = Enum.GetValues<BackpackTab>()
        .ToDictionary(t => t, _ => new HashSet<string>(StringComparer.Ordinal));
    private readonly Dictionary<(BackpackTab Tab, string Alias), string?> _aliases = new();
    private readonly Dictionary<string, ItemIdentity> _iconSeeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string?, string> _correct;
    private readonly List<string> _errors = [];
    public int FilesScanned { get; private set; }
    public int FilesUsed { get; private set; }
    public int GameTableItemsLoaded { get; private set; }
    public IReadOnlyList<string> Errors => _errors;
    public IReadOnlyDictionary<BackpackTab, int> Counts => _names.ToDictionary(p => p.Key, p => p.Value.Count);
    public IReadOnlyDictionary<string, ItemIdentity> IconSeeds => _iconSeeds;
    public int UniqueNames => _names.Values.SelectMany(set => set).Distinct().Count();

    public BackpackCatalog(AppPathResolver paths)
    {
        var language = new OCRLanguageData(paths).ForLocale("zh-Hans");
        _correct = language.NormalizeCollectible;
        Load(paths.CachePath("gameta-rich"), false);
        Load(paths.CachePath("gameta"), true);
        LoadItemTable(Path.Combine(paths.BackpackAssetsDirectory, "items_full.json"));
        foreach (var (tab, name) in Supplements) _names[tab].Add(name);
        foreach (var (tab, names) in _names)
        foreach (string name in names)
        {
            string alias = new(name.Where(char.IsLetterOrDigit).ToArray());
            if (alias.Length > 0 && name != alias && !_aliases.TryAdd((tab, alias), name))
                _aliases[(tab, alias)] = null;
        }
    }

    private void LoadItemTable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        FilesScanned++;
        try
        {
            var rows = JsonSerializer.Deserialize<List<GameItemRow>>(File.ReadAllBytes(path), Json);
            if (rows == null) return;
            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.ZhHans)) continue;
                string name = row.ZhHans.Trim();
                if (name.Contains("测试", StringComparison.Ordinal) || name.Contains("占位", StringComparison.Ordinal))
                    continue;
                var category = row.BagType switch
                {
                    110 when name == "露卡" => BackpackTab.Consumables,
                    110 or 6 when name.EndsWith("券") || name.EndsWith("礼盒") => BackpackTab.Other,
                    _ => MapGameItemTab(row.BagType, row.Category)
                };
                if (category is not { } tab) continue;
                _names[tab].Add(name);
                GameTableItemsLoaded++;
                var identity = new ItemIdentity(tab, name, StarRating.None);
                RegisterIconSeed(row.IconS, identity);
                RegisterIconSeed(row.IconB, identity);
            }
            FilesUsed++;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _errors.Add($"items_full: {ex.Message}");
        }
    }

    private void RegisterIconSeed(string? iconPath, ItemIdentity identity)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return;
        string stem = Path.GetFileNameWithoutExtension(iconPath).Trim();
        if (stem.Length > 0) _iconSeeds.TryAdd(stem, identity);
    }

    internal static BackpackTab? MapGameItemTab(int bagType, string? category)
    {
        string cat = category ?? string.Empty;
        if (bagType is 18 or 19) return BackpackTab.Consumables;
        if (bagType is 59 or 80 || cat.Contains("抽奖券")) return BackpackTab.Other;
        if (bagType is 44 or 60 or 204 or 300 or 37 or 81 or 852 or 853
            || cat.Contains("食物") || cat.Contains("菜谱") || cat.Contains("特饮")
            || cat.Contains("烟花") || cat.Contains("礼包") || cat.Contains("肥")
            || cat.Contains("漂流星") || cat.Contains("宝箱") || cat.Contains("扩容券"))
            return BackpackTab.Consumables;
        if (bagType is 7 or 50 or 63 or 26 or 66
            || cat.Contains("河鱼") || cat.Contains("海鱼") || cat.Contains("螃蟹")
            || cat.Contains("蝴蝶") || cat.Contains("甲虫") || cat.Contains("飞蛾")
            || cat.Contains("龙虾") || cat.Contains("虾") || cat.Contains("贝壳")
            || cat.Contains("蜻蜓") || cat.Contains("蜜蜂") || cat.Contains("海星")
            || cat.Contains("蜗牛") || cat.Contains("海胆") || cat.Contains("赶海生物")
            || cat.Contains("沙滩生物") || cat.Contains("蚂蚁") || cat.Contains("螳螂")
            || cat.Contains("蜥蜴") || cat.Contains("沙蚕") || cat.Contains("珊瑚"))
            return BackpackTab.Creatures;
        if (bagType is 27 or 74 or 75 or 77 or 73 or 76 or 8 or 69 or 3 or 1 or 2 or 32 or 15 or 22 or 72
            || cat.Contains("花株") || cat.Contains("种子") || cat.Contains("果苗")
            || cat.Contains("果实") || cat.Contains("生长苗") || cat.Contains("枯萎苗")
            || cat.Contains("材料") || cat.Contains("Diy素材") || cat.Contains("矿产")
            || cat.Contains("木材") || cat.Contains("蘑菇") || cat.Contains("食材"))
            return BackpackTab.Planting;
        if (bagType is 20 or 501
            || cat.Contains("服装") || cat.Contains("鞋") || cat.Contains("帽")
            || cat.Contains("头饰") || cat.Contains("外套") || cat.Contains("裙")
            || cat.Contains("裤") || cat.Contains("袜") || cat.Contains("手套")
            || cat.Contains("衬衫") || cat.Contains("卫衣") || cat.Contains("毛衣")
            || cat.Contains("饰品") || cat.Contains("眼镜") || cat.Contains("头盔"))
            return BackpackTab.Clothes;
        if (bagType is 9 or 500 or 800 or 29 or 35 or 31
            || cat.Contains("家具") || cat.Contains("盆栽") || cat.Contains("椅")
            || cat.Contains("桌") || cat.Contains("柜") || cat.Contains("灯")
            || cat.Contains("床") || cat.Contains("地板") || cat.Contains("墙面")
            || cat.Contains("地毯") || cat.Contains("装饰") || cat.Contains("建筑")
            || cat.Contains("创想卡") || cat.Contains("图纸"))
            return BackpackTab.Furniture;
        if (bagType is 10 or 101 or 82 or 83 or 84 or 320 or 41)
            return BackpackTab.Other;
        return null;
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
                    var category = Read<Category>();
                    foreach (var item in category.Items) Add(key, item.Name);
                }
                else if (key.StartsWith("collections_", StringComparison.Ordinal))
                {
                    var collection = Read<Collection>();
                    foreach (var item in collection.Items) Add(collection.Kind, item.Name);
                }
                else if (key == "recipes_catalog")
                {
                    foreach (var recipe in Read<Recipes>().Items) Add("recipes", recipe.Name);
                }
                else if (key.StartsWith("recipe_", StringComparison.Ordinal)) Add("recipes", Read<Entry>().Name);
                else if (key == "flower_breeding")
                {
                    foreach (var group in Read<FlowerCatalog>().Groups)
                    {
                        Add("flowers", group.ShortName);
                        foreach (var node in group.Trees.SelectMany(t => t.Nodes)) Add("flowers", node.FullTitle);
                    }
                }
                else if (key == "starsea_catalog")
                {
                    foreach (var island in Read<Islands>().Zones.SelectMany(z => z.Islets))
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

    public IReadOnlyList<string> ShortNamesEndingIn(BackpackTab tab, char suffix) =>
        _names[tab].Where(n => n.Length == 2 && n[1] == suffix && n[0] is >= '一' and <= '鿿').ToArray();

    public NameMatch Calibrate(BackpackTab tab, string? text)
    {
        string raw = OCRLanguageData.NormalizeText(text).Trim('·', '•');
        if (raw.Length is 0 or > 40 || !raw.Any(char.IsLetter))
            return new(text, null, null, null, MatchSource.Unknown);
        string mapped = _correct(raw);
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
