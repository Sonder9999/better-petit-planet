using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using BetterPetitPlanet.Core.DataSources.Contracts;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

public sealed partial class GametaRichWikiService
{
    private GametaCollectionDetail ParseFurnitureDetail(string slug, JsonObject obj, string pageURL, DateTimeOffset now)
    {
        string name = Str(obj, "name") ?? slug;
        string tag = NormalizeQualityTag(Str(obj, "tag"));
        string kindName = Str(obj, "kind") ?? "家具";
        string doughIcon = BuildSmallIpx(DefaultDoughPath);

        var facts = new List<GametaCollectionFact>
        {
            new("家具分类", kindName, BuildSmallIpx(Str(obj, "kindIcon"))),
            new("品质", GetQualityLabel(tag))
        };

        if (obj["size"] is JsonArray sizeArr && sizeArr.Count >= 2 && IntVal(sizeArr[0]) is int sw && IntVal(sizeArr[1]) is int sh)
            facts.Add(new("占地尺寸", $"{sw} × {sh} 格"));

        if (Str(obj, "set") is string set && !string.IsNullOrWhiteSpace(set))
            facts.Add(new("所属套组", set));

        if (Int(obj, "buy") is int buy && buy > 0)
            facts.Add(new("购买价格", $"{buy:N0} 碎钱", doughIcon));

        if (Int(obj, "sell") is int sell && sell > 0)
            facts.Add(new("出售价格", $"{sell:N0} 碎钱", doughIcon));

        var materials = ParseStringArray(obj["materials"] as JsonArray);
        if (materials.Count > 0)
            facts.Add(new("材质", string.Join(" · ", materials)));

        if (obj["colors"] is JsonArray colArr)
        {
            var cnames = colArr.OfType<JsonObject>().Select(c => Str(c, "name")).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            if (cnames.Length > 0)
                facts.Add(new("颜色", string.Join(" · ", cnames)));
        }

        if (BoolVal(obj["dyeable"]) == true)
            facts.Add(new("染色", "支持染色"));

        var ways = new List<GametaCollectionObtainWay>();
        if (obj["ways"] is JsonArray waysArr)
        {
            foreach (var wo in waysArr.OfType<JsonObject>())
            {
                string wk = Str(wo, "k") ?? string.Empty;
                if (wk == "craft")
                {
                    var mats = new List<GametaCollectionDropItem>();
                    if (wo["mats"] is JsonArray matsArr)
                    {
                        foreach (var mo in matsArr.OfType<JsonObject>())
                        {
                            string mname = Str(mo, "name") ?? string.Empty;
                            int cnt = Int(mo, "n") ?? 1;
                            if (!string.IsNullOrWhiteSpace(mname))
                                mats.Add(new GametaCollectionDropItem(mname, BuildSmallIpx(Str(mo, "icon")), Count: cnt));
                        }
                    }
                    ways.Add(new GametaCollectionObtainWay("手工图桌制作", "收集以下材料可在手工图桌打造", string.Empty, mats));
                }
                else if (wk == "buy")
                {
                    int wp = Int(wo, "price") ?? 0;
                    ways.Add(new GametaCollectionObtainWay("商店购买", wp > 0 ? $"格连商店售价 {wp:N0} 碎钱" : "商店购买", doughIcon, []));
                }
                else
                {
                    string wt = Str(wo, "text") ?? Str(wo, "head") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(wt))
                        ways.Add(new GametaCollectionObtainWay("获取来源", wt, string.Empty, []));
                }
            }
        }

        var related = new List<GametaCollectionRelatedItem>();
        if (obj["more"] is JsonArray moreArr)
        {
            foreach (var mo in moreArr.OfType<JsonObject>())
            {
                string mslug = Str(mo, "slug") ?? string.Empty;
                string mname = Str(mo, "name") ?? mslug;
                if (string.IsNullOrWhiteSpace(mslug)) continue;
                int? mp = Int(mo, "price");
                string mhow = Str(mo, "how") ?? string.Empty;
                string ptext = mp is > 0 ? $"{mp.Value:N0} 碎钱" : (mhow == "craft" ? "制作" : string.Empty);
                related.Add(new GametaCollectionRelatedItem(
                    GametaCollectionKinds.Furniture,
                    mslug,
                    mname,
                    BuildCardTileIpx(Str(mo, "icon")),
                    NormalizeQualityTag(Str(mo, "tag")),
                    Str(mo, "kind") ?? string.Empty,
                    ptext));
            }
        }

        return new GametaCollectionDetail(
            Kind: GametaCollectionKinds.Furniture,
            Slug: slug,
            Name: name,
            IconURL: BuildHeroIpx(Str(obj, "icon")),
            BgURL: string.Empty,
            QualityTag: tag,
            QualityLabel: GetQualityLabel(tag),
            CatalogNo: string.Empty,
            ScientificName: string.Empty,
            GroupName: kindName,
            Quote: string.Empty,
            Leads: ParseStringArray(obj["lead"] as JsonArray),
            CodexText: Str(obj, "text") ?? string.Empty,
            RadiantText: string.Empty,
            Seasons: [],
            TimeLabel: string.Empty,
            TimeIconURL: string.Empty,
            NeighborWearable: false,
            Facts: facts,
            Seed: null,
            CropHarvests: [],
            CropCrowns: [],
            FlowerVariants: [],
            GrowthStages: [],
            TreeShakeDrops: [],
            TreeChopDrops: [],
            ObtainWays: ways,
            Tasks: [],
            OutfitPieces: [],
            RelatedItems: related,
            SourcePageURL: pageURL,
            UpdatedAt: now,
            FromCache: false);
    }

    private GametaCollectionDetail ParseClothesDetail(string slug, JsonObject obj, string pageURL, DateTimeOffset now)
    {
        string name = Str(obj, "name") ?? slug;
        string tag = NormalizeQualityTag(Str(obj, "tag"));
        string qLabel = Str(obj, "q") ?? GetQualityLabel(tag);
        string tab = Str(obj, "tab") ?? "服装";
        bool nb = BoolVal(obj["nb"]) == true;

        var facts = new List<GametaCollectionFact>
        {
            new("衣橱分类", tab),
            new("品质", qLabel)
        };
        if (Str(obj, "kind") is string k && !string.IsNullOrWhiteSpace(k)) facts.Add(new("款式", k));
        if (Str(obj, "styles") is string st && !string.IsNullOrWhiteSpace(st)) facts.Add(new("风格", st));
        if (Str(obj, "colors") is string cols && !string.IsNullOrWhiteSpace(cols)) facts.Add(new("颜色", cols));
        if (Str(obj, "material") is string mat && !string.IsNullOrWhiteSpace(mat)) facts.Add(new("材质", mat));
        if (Str(obj, "set") is string set && !string.IsNullOrWhiteSpace(set)) facts.Add(new("所属套装", set));
        if (nb) facts.Add(new("友邻穿搭", "友邻也可穿戴"));

        if (obj["buy"] is JsonObject buyObj && Str(buyObj, "price") is string bp && !string.IsNullOrWhiteSpace(bp))
        {
            string shop = Str(buyObj, "shop") ?? "商店";
            facts.Add(new("购买价格", $"{bp} ({shop})", BuildSmallIpx(Str(buyObj, "coin"))));
        }

        var ways = new List<GametaCollectionObtainWay>();
        if (obj["ways"] is JsonArray waysArr)
        {
            foreach (var wo in waysArr.OfType<JsonObject>())
            {
                string head = Str(wo, "head") ?? "获取途径";
                string text = Str(wo, "text") ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(head) || !string.IsNullOrWhiteSpace(text))
                    ways.Add(new GametaCollectionObtainWay(head, text, BuildSmallIpx(Str(wo, "icon")), []));
            }
        }

        var setPieces = ParseClothesPieces(obj["setPieces"] as JsonArray);
        var related = new List<GametaCollectionRelatedItem>();
        if (obj["more"] is JsonArray moreArr)
        {
            foreach (var mo in moreArr.OfType<JsonObject>())
            {
                string mslug = Str(mo, "slug") ?? string.Empty;
                string mname = Str(mo, "name") ?? mslug;
                if (string.IsNullOrWhiteSpace(mslug)) continue;
                string wtext = mo["where"] is JsonObject wo ? (Str(wo, "text") ?? string.Empty) : string.Empty;
                related.Add(new GametaCollectionRelatedItem(
                    GametaCollectionKinds.Clothes,
                    mslug,
                    mname,
                    BuildClothesTileIpx(Str(mo, "pic")),
                    NormalizeQualityTag(Str(mo, "tag")),
                    Str(mo, "style") ?? string.Empty,
                    wtext));
            }
        }

        string lead = Str(obj, "lead") ?? string.Empty;

        return new GametaCollectionDetail(
            Kind: GametaCollectionKinds.Clothes,
            Slug: slug,
            Name: name,
            IconURL: BuildHeroIpx(Str(obj, "pic")),
            BgURL: string.Empty,
            QualityTag: tag,
            QualityLabel: qLabel,
            CatalogNo: string.Empty,
            ScientificName: string.Empty,
            GroupName: tab,
            Quote: Str(obj, "line") ?? string.Empty,
            Leads: string.IsNullOrWhiteSpace(lead) ? [] : [lead],
            CodexText: string.Empty,
            RadiantText: string.Empty,
            Seasons: [],
            TimeLabel: string.Empty,
            TimeIconURL: string.Empty,
            NeighborWearable: nb,
            Facts: facts,
            Seed: null,
            CropHarvests: [],
            CropCrowns: [],
            FlowerVariants: [],
            GrowthStages: [],
            TreeShakeDrops: [],
            TreeChopDrops: [],
            ObtainWays: ways,
            Tasks: [],
            OutfitPieces: setPieces,
            RelatedItems: related,
            SourcePageURL: pageURL,
            UpdatedAt: now,
            FromCache: false);
    }

    private GametaCollectionDetail ParseOutfitDetail(string slug, JsonObject obj, string pageURL, DateTimeOffset now)
    {
        string name = Str(obj, "name") ?? slug;
        string tag = NormalizeQualityTag(Str(obj, "tag"));
        string qLabel = Str(obj, "q") ?? GetQualityLabel(tag);
        int n = Int(obj, "n") ?? 0;

        var facts = new List<GametaCollectionFact>
        {
            new("品质", qLabel),
            new("单品数量", $"{n} 件")
        };

        if (obj["where"] is JsonObject whereObj && Str(whereObj, "text") is string wt && !string.IsNullOrWhiteSpace(wt))
            facts.Add(new("获取来源", wt, BuildSmallIpx(Str(whereObj, "icon"))));

        if (Str(obj, "ends") is string ends && !string.IsNullOrWhiteSpace(ends))
            facts.Add(new("活动截止", ends));

        if (obj["facts"] is JsonObject fo)
        {
            if (fo["exchange"] is JsonObject exObj && Str(exObj, "total") is string total && !string.IsNullOrWhiteSpace(total))
            {
                string coinName = Str(exObj, "coinName") ?? string.Empty;
                facts.Add(new("全套兑换", $"{total} {coinName}".Trim(), BuildSmallIpx(Str(exObj, "coin"))));
            }
            if (fo["qualities"] is JsonArray qArr)
            {
                var parts = qArr.OfType<JsonObject>()
                    .Select(q => $"{Str(q, "q")}×{Int(q, "n") ?? 0}")
                    .Where(s => !s.StartsWith("×", StringComparison.Ordinal))
                    .ToArray();
                if (parts.Length > 0)
                    facts.Add(new("品质构成", string.Join(" · ", parts)));
            }
        }

        var ways = new List<GametaCollectionObtainWay>();
        if (obj["ways"] is JsonArray waysArr)
        {
            foreach (var wo in waysArr.OfType<JsonObject>())
            {
                string head = Str(wo, "head") ?? "获取方式";
                string text = Str(wo, "text") ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(head) || !string.IsNullOrWhiteSpace(text))
                    ways.Add(new GametaCollectionObtainWay(head, text, BuildSmallIpx(Str(wo, "icon")), []));
            }
        }

        var pieces = ParseClothesPieces(obj["pieces"] as JsonArray);
        var related = new List<GametaCollectionRelatedItem>();
        if (obj["more"] is JsonArray moreArr)
        {
            foreach (var mo in moreArr.OfType<JsonObject>())
            {
                string mslug = Str(mo, "slug") ?? string.Empty;
                string mname = Str(mo, "name") ?? mslug;
                if (string.IsNullOrWhiteSpace(mslug)) continue;
                int mn = Int(mo, "n") ?? 0;
                related.Add(new GametaCollectionRelatedItem(
                    GametaCollectionKinds.Outfits,
                    mslug,
                    mname,
                    BuildOutfitTileIpx(Str(mo, "pic")),
                    NormalizeQualityTag(Str(mo, "tag")),
                    mn > 0 ? $"{Str(mo, "q")} · {mn}件" : (Str(mo, "q") ?? string.Empty)));
            }
        }

        string lead = Str(obj, "lead") ?? string.Empty;

        return new GametaCollectionDetail(
            Kind: GametaCollectionKinds.Outfits,
            Slug: slug,
            Name: name,
            IconURL: BuildHeroIpx(Str(obj, "pic")),
            BgURL: BuildOutfitBgIpx(Str(obj, "bg")),
            QualityTag: tag,
            QualityLabel: qLabel,
            CatalogNo: string.Empty,
            ScientificName: string.Empty,
            GroupName: "外观套装",
            Quote: string.Empty,
            Leads: string.IsNullOrWhiteSpace(lead) ? [] : [lead],
            CodexText: Str(obj, "story") ?? string.Empty,
            RadiantText: string.Empty,
            Seasons: [],
            TimeLabel: string.Empty,
            TimeIconURL: string.Empty,
            NeighborWearable: false,
            Facts: facts,
            Seed: null,
            CropHarvests: [],
            CropCrowns: [],
            FlowerVariants: [],
            GrowthStages: [],
            TreeShakeDrops: [],
            TreeChopDrops: [],
            ObtainWays: ways,
            Tasks: [],
            OutfitPieces: pieces,
            RelatedItems: related,
            SourcePageURL: pageURL,
            UpdatedAt: now,
            FromCache: false);
    }
}
