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
    private GametaCollectionDetail ParseCropDetail(string slug, JsonObject obj, string pageURL, DateTimeOffset now)
    {
        string name = Str(obj, "name") ?? slug;
        var facts = ParseFactList(obj["facts"] as JsonArray);

        GametaCollectionSeedInfo? seed = null;
        if (obj["seed"] is JsonObject so && !string.IsNullOrWhiteSpace(Str(so, "name")))
        {
            seed = new GametaCollectionSeedInfo(
                Str(so, "name")!,
                BuildHeroIpx(Str(so, "icon")),
                Str(so, "desc") ?? string.Empty);
        }

        var harvests = new List<GametaCropHarvestTier>();
        if (obj["harvest"] is JsonArray hArr)
        {
            foreach (var ho in hArr.OfType<JsonObject>())
            {
                var (minM, maxM) = ParseMarketRange(ho["market"] as JsonArray);
                harvests.Add(new GametaCropHarvestTier(
                    Name: Str(ho, "name") ?? string.Empty,
                    IconURL: BuildCardTileIpx(Str(ho, "icon")),
                    QualityTag: NormalizeQualityTag(Str(ho, "tag")),
                    SellPrice: Int(ho, "sell") ?? 0,
                    MarketMin: minM,
                    MarketMax: maxM));
            }
        }

        var crowns = new List<GametaCropCrownVariant>();
        if (obj["crowns"] is JsonArray cArr)
        {
            foreach (var co in cArr.OfType<JsonObject>())
            {
                var (minM, maxM) = ParseMarketRange(co["market"] as JsonArray);
                var cols = ParseColorDots(co["cols"] as JsonArray);
                var examples = new List<GametaCollectionRelatedItem>();
                if (co["ex"] is JsonArray exArr)
                {
                    foreach (var eo in exArr.OfType<JsonObject>())
                    {
                        string ename = Str(eo, "name") ?? string.Empty;
                        string eslug = Str(eo, "slug") ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(ename) && !string.IsNullOrWhiteSpace(eslug))
                        {
                            examples.Add(new GametaCollectionRelatedItem(
                                GametaCollectionKinds.Flowers,
                                eslug,
                                ename,
                                BuildSmallIpx(Str(eo, "icon"))));
                        }
                    }
                }

                crowns.Add(new GametaCropCrownVariant(
                    Name: Str(co, "name") ?? string.Empty,
                    IconURL: BuildCardTileIpx(Str(co, "icon")),
                    QualityTag: NormalizeQualityTag(Str(co, "tag")),
                    SellPrice: Int(co, "sell") ?? 0,
                    MarketMin: minM,
                    MarketMax: maxM,
                    NeedCount: Int(co, "need") ?? 0,
                    Colors: cols,
                    ExampleFlowers: examples));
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
                int plain = Int(mo, "plain") ?? 0;
                int top = Int(mo, "top") ?? 0;
                related.Add(new GametaCollectionRelatedItem(
                    GametaCollectionKinds.Crops,
                    mslug,
                    mname,
                    BuildCardTileIpx(Str(mo, "icon")),
                    "grey",
                    string.Empty,
                    plain > 0 && top > 0 ? $"{plain} → {top}" : string.Empty));
            }
        }

        return new GametaCollectionDetail(
            Kind: GametaCollectionKinds.Crops,
            Slug: slug,
            Name: name,
            IconURL: BuildHeroIpx(Str(obj, "icon")),
            BgURL: string.Empty,
            QualityTag: "blue",
            QualityLabel: Str(obj, "kindHead") ?? "作物",
            CatalogNo: string.Empty,
            ScientificName: string.Empty,
            GroupName: Str(obj, "kindHead") ?? "作物",
            Quote: Str(obj, "quote") ?? string.Empty,
            Leads: ParseStringArray(obj["lead"] as JsonArray),
            CodexText: string.Empty,
            RadiantText: string.Empty,
            Seasons: [],
            TimeLabel: string.Empty,
            TimeIconURL: string.Empty,
            NeighborWearable: false,
            Facts: facts,
            Seed: seed,
            CropHarvests: harvests,
            CropCrowns: crowns,
            FlowerVariants: [],
            GrowthStages: [],
            TreeShakeDrops: [],
            TreeChopDrops: [],
            ObtainWays: [],
            Tasks: [],
            OutfitPieces: [],
            RelatedItems: related,
            SourcePageURL: pageURL,
            UpdatedAt: now,
            FromCache: false);
    }

    private GametaCollectionDetail ParseFlowerDetail(string slug, JsonObject obj, string pageURL, DateTimeOffset now)
    {
        string name = Str(obj, "name") ?? slug;
        var variants = new List<GametaFlowerVariantRow>();

        if (obj["rows"] is JsonArray rowsArr)
        {
            foreach (var ro in rowsArr.OfType<JsonObject>())
            {
                var dyeColors = ParseColorDots(ro["dye"] as JsonArray);
                string crownColorName = string.Empty;
                string crownColorHex = string.Empty;
                var crownCrops = new List<GametaCollectionRelatedItem>();

                if (ro["crown"] is JsonObject co)
                {
                    crownColorName = Str(co, "name") ?? string.Empty;
                    crownColorHex = Str(co, "dot") ?? string.Empty;
                    if (co["list"] is JsonArray cl)
                    {
                        foreach (var cropObj in cl.OfType<JsonObject>())
                        {
                            string cslug = Str(cropObj, "slug") ?? string.Empty;
                            string cname = Str(cropObj, "name") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(cslug) && !string.IsNullOrWhiteSpace(cname))
                            {
                                crownCrops.Add(new GametaCollectionRelatedItem(
                                    GametaCollectionKinds.Crops,
                                    cslug,
                                    cname,
                                    BuildSmallIpx(Str(cropObj, "icon"))));
                            }
                        }
                    }
                }

                variants.Add(new GametaFlowerVariantRow(
                    Name: Str(ro, "name") ?? string.Empty,
                    IconURL: BuildCardTileIpx(Str(ro, "icon")),
                    QualityTag: NormalizeQualityTag(Str(ro, "tag")),
                    SellPrice: Int(ro, "sell") ?? 0,
                    DyeNeedCount: Int(ro, "need") ?? 0,
                    DyeColors: dyeColors,
                    CrownColorName: crownColorName,
                    CrownColorHex: crownColorHex,
                    CrownCrops: crownCrops));
            }
        }

        int minSell = variants.Count > 0 ? variants.Min(v => v.SellPrice) : 0;
        int maxSell = variants.Count > 0 ? variants.Max(v => v.SellPrice) : 0;
        var facts = new List<GametaCollectionFact>
        {
            new("颜色数量", $"{variants.Count} 种"),
            new("售价区间", maxSell > minSell ? $"{minSell} ~ {maxSell} 碎钱" : $"{minSell} 碎钱", BuildSmallIpx(DefaultDoughPath))
        };

        return new GametaCollectionDetail(
            Kind: GametaCollectionKinds.Flowers,
            Slug: slug,
            Name: name,
            IconURL: BuildHeroIpx(Str(obj, "icon")),
            BgURL: string.Empty,
            QualityTag: "purple",
            QualityLabel: "鲜花",
            CatalogNo: string.Empty,
            ScientificName: string.Empty,
            GroupName: $"{name} · {variants.Count}种颜色",
            Quote: string.Empty,
            Leads: ParseStringArray(obj["lead"] as JsonArray),
            CodexText: string.Empty,
            RadiantText: string.Empty,
            Seasons: [],
            TimeLabel: string.Empty,
            TimeIconURL: string.Empty,
            NeighborWearable: false,
            Facts: facts,
            Seed: null,
            CropHarvests: [],
            CropCrowns: [],
            FlowerVariants: variants,
            GrowthStages: [],
            TreeShakeDrops: [],
            TreeChopDrops: [],
            ObtainWays: [],
            Tasks: [],
            OutfitPieces: [],
            RelatedItems: [],
            SourcePageURL: pageURL,
            UpdatedAt: now,
            FromCache: false);
    }

    private GametaCollectionDetail ParseTreeDetail(string slug, JsonObject obj, string pageURL, DateTimeOffset now)
    {
        string name = Str(obj, "name") ?? slug;
        string doughIcon = BuildSmallIpx(Str(obj, "dough") ?? DefaultDoughPath);
        var facts = new List<GametaCollectionFact>();

        if (obj["facts"] is JsonArray fArr)
        {
            foreach (var fo in fArr.OfType<JsonObject>())
            {
                string k = Str(fo, "k") ?? string.Empty;
                string v = Str(fo, "v") ?? string.Empty;
                switch (k)
                {
                    case "seed" when !string.IsNullOrWhiteSpace(v):
                        facts.Add(new("种子", v));
                        break;
                    case "region" when !string.IsNullOrWhiteSpace(v):
                        facts.Add(new("分布地区", v));
                        break;
                    case "sell" when !string.IsNullOrWhiteSpace(v):
                        facts.Add(new("售价", $"{v} 碎钱", doughIcon));
                        break;
                    case "crown" when fo["cols"] is JsonArray cols:
                        var dots = ParseColorDots(cols);
                        if (dots.Count > 0)
                            facts.Add(new("果王色系", string.Join(" · ", dots.Select(d => d.Name)), ColorDotHex: dots[0].Hex));
                        break;
                    default:
                        string label = Str(fo, "label") ?? k;
                        if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(v))
                            facts.Add(new(label, v));
                        break;
                }
            }
        }

        var stages = new List<GametaCollectionDropItem>();
        if (obj["stages"] is JsonArray stArr)
        {
            foreach (var so in stArr.OfType<JsonObject>())
            {
                stages.Add(new GametaCollectionDropItem(
                    Str(so, "name") ?? string.Empty,
                    BuildCardTileIpx(Str(so, "icon"))));
            }
        }

        var shakeDrops = new List<GametaCollectionDropItem>();
        if (obj["shake"] is JsonObject shakeObj && shakeObj["fruit"] is JsonObject fruitObj)
        {
            string fname = Str(fruitObj, "name") ?? string.Empty;
            int fsell = Int(fruitObj, "sell") ?? 0;
            string rolls = shakeObj["rolls"] is JsonArray ra
                ? string.Join(" / ", ra.Select(n => $"{n}%"))
                : string.Empty;
            string note = fsell > 0 ? $"售价 {fsell} 碎钱" : string.Empty;
            if (!string.IsNullOrWhiteSpace(rolls))
                note = string.IsNullOrWhiteSpace(note) ? $"摇落概率 {rolls}" : $"{note} · 概率 {rolls}";
            if (!string.IsNullOrWhiteSpace(fname))
                shakeDrops.Add(new GametaCollectionDropItem(fname, BuildCardTileIpx(Str(fruitObj, "icon")), note));
        }

        var chopDrops = new List<GametaCollectionDropItem>();
        if (obj["chop"] is JsonObject chopObj)
        {
            if (chopObj["items"] is JsonArray ciArr)
            {
                foreach (var ci in ciArr.OfType<JsonObject>())
                {
                    string iname = Str(ci, "name") ?? string.Empty;
                    double? pct = DoubleVal(ci["pct"]);
                    string note = pct.HasValue ? $"掉落概率 {pct.Value:0.#}%" : string.Empty;
                    if (!string.IsNullOrWhiteSpace(iname))
                        chopDrops.Add(new GametaCollectionDropItem(iname, BuildCardTileIpx(Str(ci, "icon")), note));
                }
            }
            if (chopObj["cards"] is JsonObject cardObj)
            {
                string set = Str(cardObj, "set") ?? string.Empty;
                int n = Int(cardObj, "n") ?? 0;
                double? pct = DoubleVal(cardObj["pct"]);
                string title = !string.IsNullOrWhiteSpace(set) ? $"「{set}」创想卡" : "创想卡";
                string note = n > 0 && pct.HasValue ? $"共 {n} 张 · 概率 {pct.Value:0.#}%" : (pct.HasValue ? $"概率 {pct.Value:0.#}%" : string.Empty);
                chopDrops.Add(new GametaCollectionDropItem(title, BuildCardTileIpx(Str(cardObj, "icon")), note));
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
                related.Add(new GametaCollectionRelatedItem(
                    GametaCollectionKinds.Trees,
                    mslug,
                    mname,
                    BuildCardTileIpx(Str(mo, "icon")),
                    "grey",
                    Str(mo, "reg") ?? string.Empty));
            }
        }

        return new GametaCollectionDetail(
            Kind: GametaCollectionKinds.Trees,
            Slug: slug,
            Name: name,
            IconURL: BuildHeroIpx(Str(obj, "icon")),
            BgURL: string.Empty,
            QualityTag: "grey",
            QualityLabel: "树木植物",
            CatalogNo: string.Empty,
            ScientificName: string.Empty,
            GroupName: "树木与植物",
            Quote: Str(obj, "quote") ?? string.Empty,
            Leads: ParseStringArray(obj["lead"] as JsonArray),
            CodexText: string.Empty,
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
            GrowthStages: stages,
            TreeShakeDrops: shakeDrops,
            TreeChopDrops: chopDrops,
            ObtainWays: [],
            Tasks: [],
            OutfitPieces: [],
            RelatedItems: related,
            SourcePageURL: pageURL,
            UpdatedAt: now,
            FromCache: false);
    }
}
