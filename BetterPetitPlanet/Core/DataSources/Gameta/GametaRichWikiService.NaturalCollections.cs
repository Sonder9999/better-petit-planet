using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Text.Json.Nodes;
using BetterPetitPlanet.Core.DataSources.Contracts;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

public sealed partial class GametaRichWikiService
{
    private Dictionary<string, GametaCollectionCatalog> ParseFaunaCatalogs(JsonObject root, DateTimeOffset now)
    {
        var result = new Dictionary<string, GametaCollectionCatalog>(StringComparer.OrdinalIgnoreCase);
        if (root["kinds"] is not JsonObject kindsObj)
            return result;

        string doughIcon = BuildSmallIpx(Str(root, "dough") ?? DefaultDoughPath);
        var mapping = new (string JSONKey, string Kind, string Title, string Desc)[]
        {
            ("fish", GametaCollectionKinds.Fish, "鱼类", "全海域与河流湖泊鱼类：栖息地、出没时段、季节与售价"),
            ("bug", GametaCollectionKinds.Bugs, "虫类", "全场景昆虫：栖息地、出没时段、季节与售价"),
            ("shore", GametaCollectionKinds.ShoreCreatures, "海滨生物", "潮间带海滨生物：出没时段、季节与售价")
        };

        foreach (var (jsonKey, kind, title, desc) in mapping)
        {
            if (kindsObj[jsonKey] is not JsonObject subObj || subObj["groups"] is not JsonArray groupsArr)
                continue;

            var groups = new List<GametaCollectionGroup>();
            var items = new List<GametaCollectionSummaryItem>();

            foreach (var grp in groupsArr.OfType<JsonObject>())
            {
                string groupKey = Str(grp, "key") ?? string.Empty;
                string groupName = Str(grp, "head") ?? groupKey;
                var listArr = grp["list"] as JsonArray;
                if (listArr is null) continue;

                string groupIcon = string.Empty;
                int grpCount = 0;

                foreach (var itemObj in listArr.OfType<JsonObject>())
                {
                    string slug = Str(itemObj, "slug") ?? string.Empty;
                    string name = Str(itemObj, "name") ?? slug;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string relIcon = Str(itemObj, "icon") ?? string.Empty;
                    if (string.IsNullOrEmpty(groupIcon) && !string.IsNullOrEmpty(relIcon))
                        groupIcon = BuildSmallIpx(relIcon);

                    string tag = NormalizeQualityTag(Str(itemObj, "tag"));
                    int no = Int(itemObj, "no") ?? 0;
                    string catalogNo = no > 0 ? no.ToString("D3", CultureInfo.InvariantCulture) : string.Empty;
                    string timeLabel = Str(itemObj, "time") ?? string.Empty;
                    string timeKey = Str(itemObj, "tk") ?? string.Empty;
                    string timeIcon = BuildSmallIpx(Str(itemObj, "timePic"));
                    int price = Int(itemObj, "price") ?? 0;
                    bool[] seasons = ParseSeasonFlags(itemObj["sea"] as JsonArray);

                    items.Add(new GametaCollectionSummaryItem(
                        Kind: kind,
                        Slug: slug,
                        Name: name,
                        GroupKey: groupKey,
                        GroupName: groupName,
                        GroupIconURL: groupIcon,
                        IconURL: BuildCardTileIpx(relIcon),
                        QualityTag: tag,
                        QualityLabel: GetQualityLabel(tag),
                        CatalogNo: catalogNo,
                        Subtitle: groupName,
                        SecondaryBadge: timeLabel,
                        PriceText: price > 0 ? price.ToString(CultureInfo.InvariantCulture) : string.Empty,
                        PriceIconURL: doughIcon,
                        TimeKey: timeKey,
                        TimeLabel: timeLabel,
                        TimeIconURL: timeIcon,
                        Seasons: seasons));
                    grpCount++;
                }

                if (grpCount > 0)
                    groups.Add(new GametaCollectionGroup(groupKey, groupName, groupIcon, Count: grpCount));
            }

            result[kind] = new GametaCollectionCatalog(kind, title, desc, groups, items, now, FromCache: false);
        }

        return result;
    }

    private GametaCollectionCatalog ParseCropsCatalog(JsonObject root, DateTimeOffset now)
    {
        string doughIcon = BuildSmallIpx(Str(root, "dough") ?? DefaultDoughPath);
        var groups = new List<GametaCollectionGroup>();
        var items = new List<GametaCollectionSummaryItem>();

        if (root["groups"] is JsonArray groupsArr)
        {
            foreach (var grp in groupsArr.OfType<JsonObject>())
            {
                string groupKey = Str(grp, "key") ?? string.Empty;
                string groupName = Str(grp, "head") ?? groupKey;
                var listArr = grp["list"] as JsonArray;
                if (listArr is null) continue;

                string groupIcon = string.Empty;
                int grpCount = 0;

                foreach (var obj in listArr.OfType<JsonObject>())
                {
                    string slug = Str(obj, "slug") ?? string.Empty;
                    string name = Str(obj, "name") ?? slug;
                    string relIcon = Str(obj, "icon") ?? string.Empty;
                    if (string.IsNullOrEmpty(groupIcon) && !string.IsNullOrEmpty(relIcon))
                        groupIcon = BuildSmallIpx(relIcon);

                    int harvests = Int(obj, "harvests") ?? 1;
                    int level = Int(obj, "level") ?? 0;
                    int plain = Int(obj, "plain") ?? 0;
                    int top = Int(obj, "top") ?? 0;

                    string subtitle = level > 0 ? $"{harvests}次采摘 · 种植Lv.{level}" : $"{harvests}次采摘";
                    string priceText = plain > 0 && top > 0 ? $"{plain} → {top}" : (plain > 0 ? plain.ToString(CultureInfo.InvariantCulture) : string.Empty);

                    items.Add(new GametaCollectionSummaryItem(
                        Kind: GametaCollectionKinds.Crops,
                        Slug: slug,
                        Name: name,
                        GroupKey: groupKey,
                        GroupName: groupName,
                        GroupIconURL: groupIcon,
                        IconURL: BuildCardTileIpx(relIcon),
                        QualityTag: "grey",
                        Subtitle: subtitle,
                        SecondaryBadge: $"{harvests}次采摘",
                        PriceText: priceText,
                        PriceIconURL: doughIcon,
                        HarvestCount: harvests,
                        PlantLevel: level));
                    grpCount++;
                }

                if (grpCount > 0)
                    groups.Add(new GametaCollectionGroup(groupKey, groupName, groupIcon, Count: grpCount));
            }
        }

        return new GametaCollectionCatalog(
            GametaCollectionKinds.Crops,
            "作物",
            "全部作物的采摘次数、解锁种植等级、普通与果王售价及焕彩果王配方",
            groups,
            items,
            now,
            FromCache: false);
    }

    private GametaCollectionCatalog ParseFlowersCatalog(JsonObject root, DateTimeOffset now)
    {
        string doughIcon = BuildSmallIpx(Str(root, "dough") ?? DefaultDoughPath);
        var groups = new List<GametaCollectionGroup>();
        var items = new List<GametaCollectionSummaryItem>();

        if (root["groups"] is JsonArray groupsArr)
        {
            foreach (var grp in groupsArr.OfType<JsonObject>())
            {
                string groupKey = Str(grp, "key") ?? string.Empty;
                string head = Str(grp, "head") ?? groupKey;
                string groupIcon = BuildSmallIpx(Str(grp, "face"));
                var listArr = grp["list"] as JsonArray;
                if (listArr is null) continue;

                string groupName = $"{head} · {listArr.Count}种颜色";
                int grpCount = 0;

                foreach (var obj in listArr.OfType<JsonObject>())
                {
                    string name = Str(obj, "name") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string sp = Str(obj, "sp") ?? groupKey;
                    string relIcon = Str(obj, "icon") ?? string.Empty;
                    string tag = NormalizeQualityTag(Str(obj, "tag"));
                    int sell = Int(obj, "sell") ?? 0;

                    var colors = new List<string>();
                    string firstHex = string.Empty;
                    if (obj["dye"] is JsonArray dyeArr)
                    {
                        foreach (var d in dyeArr.OfType<JsonObject>())
                        {
                            string cname = Str(d, "name") ?? string.Empty;
                            string hex = Str(d, "dot") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(cname)) colors.Add(cname);
                            if (string.IsNullOrEmpty(firstHex) && !string.IsNullOrWhiteSpace(hex)) firstHex = hex;
                        }
                    }

                    string colorLabel = string.Join(" · ", colors);

                    items.Add(new GametaCollectionSummaryItem(
                        Kind: GametaCollectionKinds.Flowers,
                        Slug: sp,
                        Name: name,
                        GroupKey: groupKey,
                        GroupName: groupName,
                        GroupIconURL: groupIcon,
                        IconURL: BuildCardTileIpx(relIcon),
                        QualityTag: tag,
                        QualityLabel: GetQualityLabel(tag),
                        Subtitle: colorLabel,
                        PriceText: sell > 0 ? sell.ToString(CultureInfo.InvariantCulture) : string.Empty,
                        PriceIconURL: doughIcon,
                        ColorDotHex: firstHex,
                        ColorTags: colors,
                        SearchKeywords: head));
                    grpCount++;
                }

                if (grpCount > 0)
                    groups.Add(new GametaCollectionGroup(groupKey, head, groupIcon, Count: grpCount));
            }
        }

        return new GametaCollectionCatalog(
            GametaCollectionKinds.Flowers,
            "鲜花",
            "全部花种颜色、售价、魔发小铺染发用量与果王培育对应",
            groups,
            items,
            now,
            FromCache: false);
    }

    private GametaCollectionCatalog ParseTreesCatalog(JsonObject root, DateTimeOffset now)
    {
        string doughIcon = BuildSmallIpx(Str(root, "dough") ?? DefaultDoughPath);
        var groups = new List<GametaCollectionGroup>();
        var items = new List<GametaCollectionSummaryItem>();

        if (root["groups"] is JsonArray groupsArr)
        {
            foreach (var grp in groupsArr.OfType<JsonObject>())
            {
                string kk = Str(grp, "kk") ?? string.Empty;
                string groupName = kk switch
                {
                    "fruit" => "果树",
                    "tree" => "其他树木",
                    "shrub" => "灌木",
                    "forage" => "采摘材料",
                    _ => string.IsNullOrWhiteSpace(kk) ? "树木" : kk
                };

                var listArr = grp["list"] as JsonArray;
                if (listArr is null) continue;

                string groupIcon = string.Empty;
                int grpCount = 0;

                foreach (var obj in listArr.OfType<JsonObject>())
                {
                    string slug = Str(obj, "slug") ?? string.Empty;
                    string name = Str(obj, "name") ?? slug;
                    string relIcon = Str(obj, "icon") ?? string.Empty;
                    if (string.IsNullOrEmpty(groupIcon) && !string.IsNullOrEmpty(relIcon))
                        groupIcon = BuildSmallIpx(relIcon);

                    string reg = Str(obj, "reg") ?? string.Empty;
                    int sell = Int(obj, "sell") ?? 0;
                    string fruitName = obj["fruit"] is JsonObject fo ? (Str(fo, "name") ?? string.Empty) : string.Empty;

                    string subtitle = !string.IsNullOrWhiteSpace(fruitName) && !string.IsNullOrWhiteSpace(reg)
                        ? $"{fruitName} · {reg}"
                        : (!string.IsNullOrWhiteSpace(fruitName) ? fruitName : reg);

                    items.Add(new GametaCollectionSummaryItem(
                        Kind: GametaCollectionKinds.Trees,
                        Slug: slug,
                        Name: name,
                        GroupKey: kk,
                        GroupName: groupName,
                        GroupIconURL: groupIcon,
                        IconURL: BuildCardTileIpx(relIcon),
                        QualityTag: "grey",
                        Subtitle: subtitle,
                        SecondaryBadge: reg,
                        PriceText: sell > 0 ? sell.ToString(CultureInfo.InvariantCulture) : string.Empty,
                        PriceIconURL: doughIcon,
                        SearchKeywords: $"{fruitName} {reg}"));
                    grpCount++;
                }

                if (grpCount > 0)
                    groups.Add(new GametaCollectionGroup(kk, groupName, groupIcon, Count: grpCount));
            }
        }

        return new GametaCollectionCatalog(
            GametaCollectionKinds.Trees,
            "树木",
            "果树、其他树木、灌木与采摘材料的果实、木材掉落与生长地点",
            groups,
            items,
            now,
            FromCache: false);
    }
}
