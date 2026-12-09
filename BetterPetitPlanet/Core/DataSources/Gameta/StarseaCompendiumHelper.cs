using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.Core.DataSources.Contracts;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

/// <summary>
/// 图鉴条目聚合模型（汇总全星域 36 座星屿的特产与特有生物）。
/// </summary>
public sealed record StarseaCompendiumEntry(
    string Name,
    string Category,
    string IconUrl,
    int Rarity,
    bool IsCommonBasic,
    IReadOnlyList<string> SourceIslets)
{
    public int SourceCount => SourceIslets.Count;
    public string SourceSummary => SourceIslets.Count == 0
        ? "暂无产出记录"
        : (SourceIslets.Count <= 2
            ? string.Join(" / ", SourceIslets)
            : $"{SourceIslets[0]} 等 {SourceIslets.Count} 座星屿");
    public string SourceTooltip => SourceIslets.Count == 0
        ? "暂无产出记录"
        : $"产出星屿（{SourceIslets.Count}）：\n" + string.Join("\n", SourceIslets);
}

/// <summary>
/// 岛屿物产与图鉴筛选、排序及聚合辅助逻辑。
/// </summary>
public static class StarseaCompendiumHelper
{
    public const string CategorySpecialties = "特产与植物";

    /// <summary>
    /// 常见基础物产（如矿石与基础果蔬），默认可在岛屿视图中折叠隐藏以避免反复刷屏。
    /// </summary>
    private static readonly HashSet<string> CommonBasicItemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "石英",
        "铁矿石",
        "碎石",
        "流金石",
        "芒果",
        "蓝莓",
        "火龙果",
        "大蒜"
    };

    public static bool IsCommonBasicItem(string? name) =>
        !string.IsNullOrWhiteSpace(name) && CommonBasicItemNames.Contains(name.Trim());

    public static IReadOnlyCollection<string> GetCommonBasicItemNames() => CommonBasicItemNames;

    /// <summary>
    /// 对岛屿的物产/生物列表按「未收录优先 -> 高稀有度优先 -> 原顺序」排序，并按开关过滤已收录与常见基础物产。
    /// </summary>
    public static (IReadOnlyList<GametaStarseaAssetBadge> Visible, int HiddenCollectedCount, int HiddenCommonCount)
        FilterAndPrioritize(
            IEnumerable<GametaStarseaAssetBadge> source,
            Func<string, bool> isCollected,
            bool hideCollected,
            bool hideCommonBasic)
    {
        var indexed = new List<(GametaStarseaAssetBadge Badge, bool Collected, int Index)>();
        int hiddenCollected = 0;
        int hiddenCommon = 0;
        int idx = 0;

        foreach (var badge in source)
        {
            bool common = IsCommonBasicItem(badge.Name);
            bool collected = isCollected(badge.Name);

            if (hideCommonBasic && common)
            {
                hiddenCommon++;
                idx++;
                continue;
            }

            if (hideCollected && collected)
            {
                hiddenCollected++;
                idx++;
                continue;
            }

            indexed.Add((badge, collected, idx));
            idx++;
        }

        indexed.Sort((a, b) =>
        {
            int cmpCollected = a.Collected.CompareTo(b.Collected); // false (未收录) 在前
            if (cmpCollected != 0) return cmpCollected;
            int cmpRarity = b.Badge.Rarity.CompareTo(a.Badge.Rarity); // 高稀有度在前
            if (cmpRarity != 0) return cmpRarity;
            return a.Index.CompareTo(b.Index);
        });

        var result = new List<GametaStarseaAssetBadge>(indexed.Count);
        foreach (var item in indexed)
        {
            result.Add(item.Badge);
        }

        return (result, hiddenCollected, hiddenCommon);
    }

    /// <summary>
    /// 统计单座星屿中尚未收录的物产与生物数量（可选忽略常见基础物产）。
    /// </summary>
    public static (int UncollectedCount, int TotalCount) CountIsletProgress(
        GametaStarseaIslet islet,
        Func<string, bool> isCollected,
        bool ignoreCommonBasic)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int total = 0;
        int uncollected = 0;

        void Visit(GametaStarseaAssetBadge badge)
        {
            if (string.IsNullOrWhiteSpace(badge.Name)) return;
            if (ignoreCommonBasic && IsCommonBasicItem(badge.Name)) return;
            if (!seen.Add(badge.Name)) return;
            total++;
            if (!isCollected(badge.Name))
            {
                uncollected++;
            }
        }

        foreach (var spec in islet.Specialties) Visit(spec);
        foreach (var group in islet.CreatureGroups)
        {
            foreach (var creature in group.Items) Visit(creature);
        }

        return (uncollected, total);
    }

    /// <summary>
    /// 从全星域数据汇总去重后的图鉴条目列表。
    /// </summary>
    public static IReadOnlyList<StarseaCompendiumEntry> BuildCompendiumEntries(GametaStarseaCatalog catalog)
    {
        var map = new Dictionary<string, (string Category, string IconUrl, int Rarity, List<string> Sources)>(StringComparer.OrdinalIgnoreCase);

        void Register(string category, GametaStarseaAssetBadge badge, string sourceLabel)
        {
            if (string.IsNullOrWhiteSpace(badge.Name)) return;
            if (!map.TryGetValue(badge.Name, out var entry))
            {
                entry = (category, badge.IconUrl, badge.Rarity, new List<string>());
                map[badge.Name] = entry;
            }
            else if (badge.Rarity > entry.Rarity)
            {
                entry = (entry.Category, string.IsNullOrWhiteSpace(badge.IconUrl) ? entry.IconUrl : badge.IconUrl, badge.Rarity, entry.Sources);
                map[badge.Name] = entry;
            }

            if (!entry.Sources.Contains(sourceLabel, StringComparer.OrdinalIgnoreCase))
            {
                entry.Sources.Add(sourceLabel);
            }
        }

        foreach (var zone in catalog.Zones)
        {
            foreach (var islet in zone.Islets)
            {
                string sourceLabel = $"{zone.ShortName} · {islet.Name}";
                foreach (var spec in islet.Specialties)
                {
                    Register(CategorySpecialties, spec, sourceLabel);
                }

                foreach (var group in islet.CreatureGroups)
                {
                    string cat = string.IsNullOrWhiteSpace(group.CategoryName) ? "其他生物" : group.CategoryName.Trim();
                    foreach (var creature in group.Items)
                    {
                        Register(cat, creature, sourceLabel);
                    }
                }
            }
        }

        return map
            .Select(kv => new StarseaCompendiumEntry(
                Name: kv.Key,
                Category: kv.Value.Category,
                IconUrl: kv.Value.IconUrl,
                Rarity: kv.Value.Rarity,
                IsCommonBasic: IsCommonBasicItem(kv.Key),
                SourceIslets: kv.Value.Sources))
            .OrderBy(e => GetCategoryOrder(e.Category))
            .ThenByDescending(e => e.Rarity)
            .ThenBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
    }

    public static int GetCategoryOrder(string category) => category switch
    {
        CategorySpecialties => 0,
        "昆虫" => 1,
        "海鱼" => 2,
        "河鱼" => 3,
        "海岸生物" => 4,
        _ => 9
    };
}
