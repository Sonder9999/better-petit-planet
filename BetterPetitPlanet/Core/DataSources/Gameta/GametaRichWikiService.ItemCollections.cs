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
    private GametaCollectionCatalog ParseFurnitureCatalog(JsonObject root, DateTimeOffset now)
    {
        string doughIcon = BuildSmallIpx(DefaultDoughPath);
        var groups = new List<GametaCollectionGroup>();
        var items = new List<GametaCollectionSummaryItem>();

        if (root["kinds"] is JsonArray kindsArr)
        {
            foreach (var kindObj in kindsArr.OfType<JsonObject>())
            {
                string groupSlug = Str(kindObj, "slug") ?? string.Empty;
                string groupName = Str(kindObj, "name") ?? groupSlug;
                string groupIcon = BuildSmallIpx(Str(kindObj, "icon"));
                string parentGroup = MapFurnitureParentGroup(Str(kindObj, "group"));
                var listArr = kindObj["list"] as JsonArray;
                if (listArr is null) continue;

                int grpCount = 0;
                foreach (var obj in listArr.OfType<JsonObject>())
                {
                    string slug = Str(obj, "slug") ?? string.Empty;
                    string name = Str(obj, "name") ?? slug;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string relIcon = Str(obj, "icon") ?? string.Empty;
                    string tag = NormalizeQualityTag(Str(obj, "tag"));
                    string how = Str(obj, "how") ?? "other";
                    int? price = Int(obj, "price");

                    string sizeText = string.Empty;
                    if (obj["size"] is JsonArray sizeArr && sizeArr.Count >= 2)
                    {
                        int? w = IntVal(sizeArr[0]);
                        int? h = IntVal(sizeArr[1]);
                        if (w > 0 && h > 0) sizeText = $"{w}×{h}";
                    }

                    var colorTags = obj["colors"] is JsonArray ca
                        ? ca.Select(n => n?.ToString() ?? string.Empty).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray()
                        : [];

                    string howLabel = how switch
                    {
                        "craft" => "制作",
                        "buy" => "购买",
                        _ => "其他"
                    };

                    string priceText = price is > 0
                        ? price.Value.ToString("N0", CultureInfo.InvariantCulture)
                        : (how == "craft" ? "制作" : string.Empty);

                    items.Add(new GametaCollectionSummaryItem(
                        Kind: GametaCollectionKinds.Furniture,
                        Slug: slug,
                        Name: name,
                        GroupKey: groupSlug,
                        GroupName: groupName,
                        GroupIconURL: groupIcon,
                        IconURL: BuildCardTileIpx(relIcon),
                        QualityTag: tag,
                        QualityLabel: GetQualityLabel(tag),
                        Subtitle: string.IsNullOrEmpty(sizeText) ? groupName : $"{groupName} · {sizeText}",
                        SecondaryBadge: string.IsNullOrEmpty(sizeText) ? howLabel : sizeText,
                        PriceText: priceText,
                        PriceIconURL: price is > 0 ? doughIcon : string.Empty,
                        ColorTags: colorTags,
                        AcquireWay: how,
                        SearchKeywords: $"{parentGroup} {string.Join(" ", colorTags)}"));
                    grpCount++;
                }

                if (grpCount > 0)
                    groups.Add(new GametaCollectionGroup(groupSlug, groupName, groupIcon, parentGroup, grpCount));
            }
        }

        return new GametaCollectionCatalog(
            GametaCollectionKinds.Furniture,
            "家具",
            "全家具图鉴：支持按分类、颜色与获取方式筛选，点击查看制作图纸与详情",
            groups,
            items,
            now,
            FromCache: false);
    }

    private GametaCollectionCatalog ParseClothesCatalog(JsonObject root, DateTimeOffset now)
    {
        var items = new List<GametaCollectionSummaryItem>();
        var groupCounts = new Dictionary<string, (string Key, string Name, int Count)>(StringComparer.OrdinalIgnoreCase);

        if (root["cards"] is JsonArray cardsArr)
        {
            foreach (var obj in cardsArr.OfType<JsonObject>())
            {
                string slug = Str(obj, "slug") ?? string.Empty;
                string name = Str(obj, "name") ?? slug;
                if (string.IsNullOrWhiteSpace(name)) continue;

                string tabEn = Str(obj, "tabEn") ?? "Other";
                string tab = Str(obj, "tab") ?? tabEn;
                string relPic = Str(obj, "pic") ?? string.Empty;
                string tag = NormalizeQualityTag(Str(obj, "tag"));
                string qLabel = Str(obj, "q") ?? GetQualityLabel(tag);
                string style = Str(obj, "style") ?? string.Empty;
                string look = Str(obj, "look") ?? string.Empty;
                string setName = Str(obj, "set") ?? string.Empty;
                bool nb = BoolVal(obj["nb"]) == true;

                string whereText = string.Empty;
                string priceText = string.Empty;
                string priceIcon = string.Empty;
                if (obj["where"] is JsonObject whereObj)
                {
                    whereText = Str(whereObj, "text") ?? string.Empty;
                    priceText = Str(whereObj, "price") ?? string.Empty;
                    string coin = Str(whereObj, "coin") ?? string.Empty;
                    priceIcon = !string.IsNullOrWhiteSpace(coin) ? BuildSmallIpx(coin) : string.Empty;
                }

                string subtitle = string.Join(" · ", new[] { qLabel, tab, style }.Where(s => !string.IsNullOrWhiteSpace(s)));
                string badge = !string.IsNullOrWhiteSpace(priceText) ? $"{whereText} {priceText}".Trim() : whereText;
                string tabIcon = BuildSmallIpx($"/ui/tab_{tabEn}.webp");

                if (groupCounts.TryGetValue(tabEn, out var existing))
                    groupCounts[tabEn] = (tabEn, tab, existing.Count + 1);
                else
                    groupCounts[tabEn] = (tabEn, tab, 1);

                items.Add(new GametaCollectionSummaryItem(
                    Kind: GametaCollectionKinds.Clothes,
                    Slug: slug,
                    Name: name,
                    GroupKey: tabEn,
                    GroupName: tab,
                    GroupIconURL: tabIcon,
                    IconURL: BuildClothesTileIpx(relPic),
                    QualityTag: tag,
                    QualityLabel: qLabel,
                    Subtitle: subtitle,
                    SecondaryBadge: badge,
                    PriceText: !string.IsNullOrWhiteSpace(priceText) ? priceText : whereText,
                    PriceIconURL: priceIcon,
                    AcquireWay: whereText,
                    NeighborWearable: nb,
                    SearchKeywords: $"{look} {setName} {whereText}"));
            }
        }

        string[] preferredOrder =
        [
            "One-Pieces", "Tops", "Bottoms", "Socks", "Footwear",
            "Headwear", "Face-Accessories", "Ear-Accessories", "Hand-Accessories",
            "Handhelds", "Back-Accessories", "Hairstyle", "Eyes", "Brows", "Skin-Tone"
        ];

        var groups = groupCounts.Values
            .OrderBy(g =>
            {
                int idx = Array.FindIndex(preferredOrder, k => k.Equals(g.Key, StringComparison.OrdinalIgnoreCase));
                return idx >= 0 ? idx : 99;
            })
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .Select(g => new GametaCollectionGroup(g.Key, g.Name, BuildSmallIpx($"/ui/tab_{g.Key}.webp"), Count: g.Count))
            .ToList();

        return new GametaCollectionCatalog(
            GametaCollectionKinds.Clothes,
            "服装",
            "全部服装、发型与饰品单品，支持按部位、品质与友邻可穿筛选",
            groups,
            items,
            now,
            FromCache: false);
    }

    private GametaCollectionCatalog ParseOutfitsCatalog(JsonObject root, DateTimeOffset now)
    {
        var groups = new List<GametaCollectionGroup>();
        var items = new List<GametaCollectionSummaryItem>();

        if (root["groups"] is JsonArray groupsArr)
        {
            foreach (var grp in groupsArr.OfType<JsonObject>())
            {
                string key = Str(grp, "key") ?? string.Empty;
                string groupName = key switch
                {
                    "banner" => "星海唤舟卡池套装",
                    "tv" => "电视购套装",
                    "shop" => "商店套装",
                    "gift" => "礼物与奖励套装",
                    _ => string.IsNullOrWhiteSpace(key) ? "外观套装" : key
                };

                var setsArr = grp["sets"] as JsonArray;
                if (setsArr is null) continue;

                int grpCount = 0;
                foreach (var obj in setsArr.OfType<JsonObject>())
                {
                    string slug = Str(obj, "slug") ?? string.Empty;
                    string name = Str(obj, "name") ?? slug;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string relPic = Str(obj, "pic") ?? string.Empty;
                    string relBg = Str(obj, "bg") ?? string.Empty;
                    string tag = NormalizeQualityTag(Str(obj, "tag"));
                    string qLabel = Str(obj, "q") ?? GetQualityLabel(tag);
                    int pieceCount = Int(obj, "n") ?? 0;
                    string ends = Str(obj, "ends") ?? string.Empty;

                    string whereText = string.Empty;
                    string whereIcon = string.Empty;
                    if (obj["where"] is JsonObject wo)
                    {
                        whereText = Str(wo, "text") ?? string.Empty;
                        whereIcon = BuildSmallIpx(Str(wo, "icon"));
                    }

                    string findPieces = obj["find"] is JsonArray fa
                        ? string.Join(" ", fa.Select(n => n?.ToString() ?? string.Empty))
                        : string.Empty;

                    items.Add(new GametaCollectionSummaryItem(
                        Kind: GametaCollectionKinds.Outfits,
                        Slug: slug,
                        Name: name,
                        GroupKey: key,
                        GroupName: groupName,
                        GroupIconURL: whereIcon,
                        IconURL: BuildOutfitTileIpx(relPic),
                        QualityTag: tag,
                        QualityLabel: qLabel,
                        Subtitle: pieceCount > 0 ? $"{qLabel} · {pieceCount}件" : qLabel,
                        SecondaryBadge: !string.IsNullOrWhiteSpace(ends) ? $"截至 {ends}" : string.Empty,
                        PriceText: whereText,
                        PriceIconURL: whereIcon,
                        AcquireWay: key,
                        SearchKeywords: $"{whereText} {findPieces}",
                        DetailBgURL: BuildOutfitBgIpx(relBg)));
                    grpCount++;
                }

                if (grpCount > 0)
                    groups.Add(new GametaCollectionGroup(key, groupName, BuildSmallIpx("/ui/tab_Outfits.webp"), Count: grpCount));
            }
        }

        return new GametaCollectionCatalog(
            GametaCollectionKinds.Outfits,
            "套装",
            "全外观与卡池套装，点击查看完整包含单品及获取来源",
            groups,
            items,
            now,
            FromCache: false);
    }

    private GametaCollectionCatalog ParseMaterialsCatalog(JsonObject root, DateTimeOffset now)
    {
        string doughIcon = BuildSmallIpx(Str(root, "dough") ?? DefaultDoughPath);
        var groups = new List<GametaCollectionGroup>();
        var items = new List<GametaCollectionSummaryItem>();

        if (root["groups"] is JsonArray groupsArr)
        {
            foreach (var grp in groupsArr.OfType<JsonObject>())
            {
                string key = Str(grp, "key") ?? string.Empty;
                string head = Str(grp, "head") ?? key;
                var listArr = grp["list"] as JsonArray;
                if (listArr is null) continue;

                string groupIcon = string.Empty;
                int grpCount = 0;

                foreach (var obj in listArr.OfType<JsonObject>())
                {
                    string slug = Str(obj, "slug") ?? string.Empty;
                    string name = Str(obj, "name") ?? slug;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string relIcon = Str(obj, "icon") ?? string.Empty;
                    if (string.IsNullOrEmpty(groupIcon) && !string.IsNullOrEmpty(relIcon))
                        groupIcon = BuildSmallIpx(relIcon);

                    string desc = Str(obj, "desc") ?? string.Empty;
                    int sell = Int(obj, "sell") ?? 0;
                    var whereList = obj["where"] is JsonArray wa
                        ? wa.Select(n => n?.ToString() ?? string.Empty).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray()
                        : [];

                    var craftables = new List<GametaCollectionRelatedItem>();
                    if (obj["furn"] is JsonArray fa)
                    {
                        foreach (var fo in fa.OfType<JsonObject>())
                        {
                            string fname = Str(fo, "name") ?? string.Empty;
                            string fslug = Str(fo, "slug") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(fname) && !string.IsNullOrWhiteSpace(fslug))
                            {
                                craftables.Add(new GametaCollectionRelatedItem(
                                    GametaCollectionKinds.Furniture,
                                    fslug,
                                    fname,
                                    BuildCardTileIpx(Str(fo, "icon"))));
                            }
                        }
                    }

                    string whereLabel = whereList.Length > 0 ? string.Join(" · ", whereList) : head;
                    string craftBadge = craftables.Count > 0 ? $"可制作 {craftables.Count} 件家具" : string.Empty;

                    items.Add(new GametaCollectionSummaryItem(
                        Kind: GametaCollectionKinds.Materials,
                        Slug: slug,
                        Name: name,
                        GroupKey: key,
                        GroupName: head,
                        GroupIconURL: groupIcon,
                        IconURL: BuildCardTileIpx(relIcon),
                        QualityTag: "grey",
                        Subtitle: whereLabel,
                        SecondaryBadge: craftBadge,
                        PriceText: sell > 0 ? sell.ToString(CultureInfo.InvariantCulture) : string.Empty,
                        PriceIconURL: doughIcon,
                        AcquireWay: whereLabel,
                        SearchKeywords: desc,
                        EmbeddedCraftables: craftables));
                    grpCount++;
                }

                if (grpCount > 0)
                    groups.Add(new GametaCollectionGroup(key, head, groupIcon, Count: grpCount));
            }
        }

        return new GametaCollectionCatalog(
            GametaCollectionKinds.Materials,
            "材料",
            "伐木、敲矿、沙滩拾取等全部杂物材料、售价与可制作家具",
            groups,
            items,
            now,
            FromCache: false);
    }
}
