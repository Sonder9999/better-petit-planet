using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Integrations.Contracts;

public static class GametaCollectionKinds
{
    public const string Fish = "fish";
    public const string Bugs = "bugs";
    public const string ShoreCreatures = "shore-creatures";
    public const string Crops = "crops";
    public const string Flowers = "flowers";
    public const string Trees = "trees";
    public const string Furniture = "furniture";
    public const string Clothes = "clothes";
    public const string Outfits = "outfits";
    public const string Materials = "materials";

    public static bool IsCreature(string kind) =>
        kind is Fish or Bugs or ShoreCreatures;

    public static string GetTitleKey(string kind) => kind switch
    {
        Fish => "UI.Wiki.Category.Fish",
        Bugs => "Wiki.Collection.Kind.bugs",
        ShoreCreatures => "UI.Wiki.Category.ShoreCreatures",
        Crops => "UI.Wiki.Category.Crops",
        Flowers => "UI.Wiki.Category.Flowers",
        Trees => "Wiki.Collection.Kind.trees",
        Furniture => "Wiki.Collection.Kind.furniture",
        Clothes => "Wiki.Collection.Kind.clothes",
        Outfits => "Wiki.Collection.Kind.outfits",
        Materials => "UI.Wiki.Category.Materials",
        _ => kind
    };
}

public sealed record GametaCollectionColorDot(
    string Name,
    string Hex);

public sealed record GametaCollectionRelatedItem(
    string Kind,
    string Slug,
    string Name,
    string IconURL,
    string QualityTag = "grey",
    string Subtitle = "",
    string PriceText = "");

public sealed record GametaCollectionGroup(
    string Key,
    string Name,
    string IconURL,
    string ParentGroup = "",
    int Count = 0);

public sealed record GametaCollectionSummaryItem(
    string Kind,
    string Slug,
    string Name,
    string GroupKey,
    string GroupName,
    string GroupIconURL,
    string IconURL,
    string QualityTag = "grey",
    string QualityLabel = "",
    string CatalogNo = "",
    string Subtitle = "",
    string SecondaryBadge = "",
    string PriceText = "",
    string PriceIconURL = "",
    string TimeKey = "",
    string TimeLabel = "",
    string TimeIconURL = "",
    bool[]? Seasons = null,
    int HarvestCount = 0,
    int PlantLevel = 0,
    string ColorDotHex = "",
    IReadOnlyList<string>? ColorTags = null,
    string AcquireWay = "",
    bool NeighborWearable = false,
    string SearchKeywords = "",
    string DetailBgURL = "",
    IReadOnlyList<GametaCollectionRelatedItem>? EmbeddedCraftables = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int OutfitPieceCount = 0);

public sealed record GametaCollectionCatalog(
    string Kind,
    string Title,
    string Description,
    IReadOnlyList<GametaCollectionGroup> Groups,
    IReadOnlyList<GametaCollectionSummaryItem> Items,
    DateTimeOffset UpdatedAt,
    bool FromCache);

public sealed record GametaCollectionFact(
    string Label,
    string Value,
    string IconURL = "",
    string ColorDotHex = "")
{
    [JsonIgnore]
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconURL);

    [JsonIgnore]
    public bool HasColorDot => !string.IsNullOrWhiteSpace(ColorDotHex);
}

public sealed record GametaCollectionSeedInfo(
    string Name,
    string IconURL,
    string Description);

public sealed record GametaCropHarvestTier(
    string Name,
    string IconURL,
    string QualityTag,
    int SellPrice,
    int MarketMin,
    int MarketMax)
{
    [JsonIgnore]
    public bool HasMarketRange => MarketMax > 0;
}

public sealed record GametaCropCrownVariant(
    string Name,
    string IconURL,
    string QualityTag,
    int SellPrice,
    int MarketMin,
    int MarketMax,
    int NeedCount,
    IReadOnlyList<GametaCollectionColorDot> Colors,
    IReadOnlyList<GametaCollectionRelatedItem> ExampleFlowers);

public sealed record GametaFlowerVariantRow(
    string Name,
    string IconURL,
    string QualityTag,
    int SellPrice,
    int DyeNeedCount,
    IReadOnlyList<GametaCollectionColorDot> DyeColors,
    string CrownColorName,
    string CrownColorHex,
    IReadOnlyList<GametaCollectionRelatedItem> CrownCrops)
{
    [JsonIgnore]
    public bool HasCrownCrops => CrownCrops.Count > 0;
}

public sealed record GametaCollectionDropItem(
    string Name,
    string IconURL,
    string Note = "",
    int Count = 0)
{
    [JsonIgnore]
    public string CountLabel => Count > 0 ? $"×{Count}" : Note;

    [JsonIgnore]
    public bool HasCountLabel => !string.IsNullOrWhiteSpace(CountLabel);
}

public sealed record GametaCollectionObtainWay(
    string Title,
    string Description,
    string IconURL,
    IReadOnlyList<GametaCollectionDropItem> Materials)
{
    [JsonIgnore]
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconURL);

    [JsonIgnore]
    public bool HasMaterials => Materials.Count > 0;
}

public sealed record GametaCollectionPieceItem(
    string Kind,
    string Slug,
    string Name,
    string IconURL,
    string QualityTag,
    string QualityLabel,
    string SlotName,
    string StyleText,
    string SourceText,
    string PriceText,
    string PriceIconURL)
{
    [JsonIgnore]
    public string PriceSummary => string.IsNullOrWhiteSpace(PriceText) ? SourceText : $"{SourceText} · {PriceText}".Trim(' ', '·');
}

public sealed record GametaCollectionDetail(
    string Kind,
    string Slug,
    string Name,
    string IconURL,
    string BgURL,
    string QualityTag,
    string QualityLabel,
    string CatalogNo,
    string ScientificName,
    string GroupName,
    string Quote,
    IReadOnlyList<string> Leads,
    string CodexText,
    string RadiantText,
    bool[] Seasons,
    string TimeLabel,
    string TimeIconURL,
    bool NeighborWearable,
    IReadOnlyList<GametaCollectionFact> Facts,
    GametaCollectionSeedInfo? Seed,
    IReadOnlyList<GametaCropHarvestTier> CropHarvests,
    IReadOnlyList<GametaCropCrownVariant> CropCrowns,
    IReadOnlyList<GametaFlowerVariantRow> FlowerVariants,
    IReadOnlyList<GametaCollectionDropItem> GrowthStages,
    IReadOnlyList<GametaCollectionDropItem> TreeShakeDrops,
    IReadOnlyList<GametaCollectionDropItem> TreeChopDrops,
    IReadOnlyList<GametaCollectionObtainWay> ObtainWays,
    IReadOnlyList<string> Tasks,
    IReadOnlyList<GametaCollectionPieceItem> OutfitPieces,
    IReadOnlyList<GametaCollectionRelatedItem> RelatedItems,
    string SourcePageURL,
    DateTimeOffset UpdatedAt,
    bool FromCache)
{
    [JsonIgnore]
    public bool HasCatalogNo => !string.IsNullOrWhiteSpace(CatalogNo);

    [JsonIgnore]
    public bool HasScientificName => !string.IsNullOrWhiteSpace(ScientificName);

    [JsonIgnore]
    public bool HasQuote => !string.IsNullOrWhiteSpace(Quote);

    [JsonIgnore]
    public bool HasCodex => !string.IsNullOrWhiteSpace(CodexText);

    [JsonIgnore]
    public bool HasRadiant => !string.IsNullOrWhiteSpace(RadiantText);

    [JsonIgnore]
    public bool HasSeasons => Seasons is { Length: 4 };

    [JsonIgnore]
    public bool SpringOn => Seasons is { Length: 4 } && Seasons[0];

    [JsonIgnore]
    public bool SummerOn => Seasons is { Length: 4 } && Seasons[1];

    [JsonIgnore]
    public bool AutumnOn => Seasons is { Length: 4 } && Seasons[2];

    [JsonIgnore]
    public bool WinterOn => Seasons is { Length: 4 } && Seasons[3];

    [JsonIgnore]
    public bool HasFacts => Facts.Count > 0;

    [JsonIgnore]
    public bool HasSeed => Seed is not null;

    [JsonIgnore]
    public bool HasCropHarvests => CropHarvests.Count > 0;

    [JsonIgnore]
    public bool HasCropCrowns => CropCrowns.Count > 0;

    [JsonIgnore]
    public bool HasFlowerVariants => FlowerVariants.Count > 0;

    [JsonIgnore]
    public bool HasGrowthStages => GrowthStages.Count > 0;

    [JsonIgnore]
    public bool HasTreeShakeDrops => TreeShakeDrops.Count > 0;

    [JsonIgnore]
    public bool HasTreeChopDrops => TreeChopDrops.Count > 0;

    [JsonIgnore]
    public bool HasObtainWays => ObtainWays.Count > 0;

    [JsonIgnore]
    public bool HasTasks => Tasks.Count > 0;

    [JsonIgnore]
    public bool HasOutfitPieces => OutfitPieces.Count > 0;

    [JsonIgnore]
    public bool HasRelatedItems => RelatedItems.Count > 0;

    [JsonIgnore]
    public string RelatedSectionKey => Kind switch
    {
        GametaCollectionKinds.Materials => "Wiki.Collection.Related.Materials",
        GametaCollectionKinds.Fish or GametaCollectionKinds.Bugs or GametaCollectionKinds.ShoreCreatures => "Wiki.Collection.Related.Creatures",
        GametaCollectionKinds.Trees => "Wiki.Collection.Related.Trees",
        GametaCollectionKinds.Furniture => "Wiki.Collection.Related.Furniture",
        GametaCollectionKinds.Clothes => "Wiki.Collection.Related.Clothes",
        _ => "Wiki.Collection.Related.More"
    };

    [JsonIgnore]
    public string CodexSectionKey => Kind switch
    {
        GametaCollectionKinds.Outfits => "Wiki.Collection.Codex.Outfit",
        GametaCollectionKinds.Furniture or GametaCollectionKinds.Clothes or GametaCollectionKinds.Materials => "Wiki.Collection.Codex.Item",
        _ => "Wiki.Collection.Codex.Entry"
    };
}
