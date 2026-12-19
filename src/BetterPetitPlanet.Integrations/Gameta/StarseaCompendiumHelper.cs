using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.Core.Localization;
using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.Integrations.Gameta;

/// <summary>
/// 图鉴条目聚合模型（汇总全星域 36 座星屿的特产与特有生物）。
/// </summary>
public sealed record StarseaCompendiumEntry(
    string Name,
    string Category,
    string IconURL,
    int Rarity,
    bool IsCommonBasic,
    IReadOnlyList<string> SourceIslets)
{
    public int SourceCount => SourceIslets.Count;
    public string GetSourceSummary(ILocalizationService localization) => SourceCount switch
    {
        0 => localization.GetString("Wiki.Starsea.NoSources"),
        <= 2 => string.Join(" / ", SourceIslets),
        _ => localization.GetString("Wiki.Starsea.SourceSummary", new Dictionary<string, object?>
        {
            ["first"] = SourceIslets[0],
            ["count"] = SourceCount
        })
    };

    public string GetSourceTooltip(ILocalizationService localization) => SourceCount == 0
        ? localization.GetString("Wiki.Starsea.NoSources")
        : localization.GetString("Wiki.Starsea.SourceList", new Dictionary<string, object?>
        {
            ["count"] = SourceCount,
            ["islets"] = string.Join("\n", SourceIslets)
        });
}

/// <summary>
/// 岛屿物产与图鉴筛选、排序及聚合辅助逻辑。
/// </summary>
public static class StarseaCompendiumHelper
{
    public const string CategorySpecialties = "Wiki.Starsea.Specialties";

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
            bool common = badge.IsCommonBasic;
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
            if (ignoreCommonBasic && badge.IsCommonBasic) return;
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
        var map = new Dictionary<string, (string Category, int Order, GametaStarseaAssetBadge Badge, List<string> Sources)>(
            StringComparer.OrdinalIgnoreCase);

        void Register(string category, int order, GametaStarseaAssetBadge badge, string sourceLabel)
        {
            if (string.IsNullOrWhiteSpace(badge.Name)) return;
            if (!map.TryGetValue(badge.Name, out var entry))
            {
                entry = (category, order, badge, new List<string>());
                map[badge.Name] = entry;
            }
            else if (badge.Rarity > entry.Badge.Rarity)
            {
                entry.Badge = string.IsNullOrWhiteSpace(badge.IconURL) ? badge with { IconURL = entry.Badge.IconURL } : badge;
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
                    Register(CategorySpecialties, 0, spec, sourceLabel);
                }

                foreach (var group in islet.CreatureGroups)
                {
                    string cat = string.IsNullOrWhiteSpace(group.CategoryName) ? "Wiki.Starsea.OtherCreatures" : group.CategoryName.Trim();
                    foreach (var creature in group.Items)
                    {
                        Register(cat, group.CategoryOrder, creature, sourceLabel);
                    }
                }
            }
        }

        return map.OrderBy(kv => kv.Value.Order)
            .ThenByDescending(kv => kv.Value.Badge.Rarity)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new StarseaCompendiumEntry(
                Name: kv.Key,
                Category: kv.Value.Category,
                IconURL: kv.Value.Badge.IconURL,
                Rarity: kv.Value.Badge.Rarity,
                IsCommonBasic: kv.Value.Badge.IsCommonBasic,
                SourceIslets: kv.Value.Sources))
            .ToList();
    }
}
