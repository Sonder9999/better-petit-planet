using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using BetterPetitPlanet.Core.Localization;

namespace BetterPetitPlanet.Integrations.Contracts;

#region 菜谱 (Recipes)

public sealed record GametaRecipeGroup(
    string Slug,
    string Name,
    int Count,
    string IconURL);

public sealed record GametaRecipeIngredient(
    string Name,
    int Count,
    string IconURL)
{
    public string CountBadge => Count > 1 ? $"x{Count}" : string.Empty;
    public bool HasCountBadge => Count > 1;

    [JsonIgnore]
    public int QualityTier { get; init; }

    [JsonIgnore]
    public string DisplayName { get; init; } = Name?.Trim() ?? string.Empty;
}

public sealed record GametaRecipeSummary(
    string Slug,
    string Name,
    string GroupSlug,
    string GroupName,
    string TypeName,
    string CardBgURL,
    string DishImageURL,
    IReadOnlyList<GametaRecipeIngredient> Ingredients,
    string EffectName,
    string EffectIconURL)
{
    [JsonIgnore]
    public bool IsNoEffect { get; init; }

    [JsonIgnore]
    public bool HasEffect => !IsNoEffect && !string.IsNullOrWhiteSpace(EffectName);
    public string GetDisplayEffect(ILocalizationService localization) =>
        HasEffect ? EffectName : localization.GetString("Wiki.Recipe.NoEffect");

    /// <summary>
    /// 菜谱品质等级（依据卡背图 rcard_X）：1=蓝色(rcard_2), 2=紫色(rcard_3), 3=金色(rcard_4), 4=更高阶。
    /// </summary>
    public int QualityRank
    {
        get
        {
            if (string.IsNullOrWhiteSpace(CardBgURL)) return 1;
            var m = System.Text.RegularExpressions.Regex.Match(CardBgURL, @"rcard_(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int idx))
            {
                return idx switch
                {
                    <= 2 => 1, // 蓝
                    3 => 2,    // 紫
                    4 => 3,    // 金
                    _ => 4
                };
            }
            return 1;
        }
    }
}

public sealed record GametaRecipeFact(
    string Label,
    string Value,
    string IconURL = "");

public sealed record GametaRecipeEffectDetail(
    string Name,
    string Description,
    int? ChancePercent,
    string IconURL)
{
    public string GetChanceLabel(ILocalizationService localization) => ChancePercent > 0
        ? localization.GetString("Wiki.Recipe.Chance", new Dictionary<string, object?> { ["value"] = ChancePercent })
        : string.Empty;
}

public sealed record GametaRecipeObtainWay(
    string Title,
    string Description,
    string IconURL,
    IReadOnlyList<GametaNeighborFriend> RelatedNeighbors);

public sealed record GametaRecipeMasteryLevel(
    int Level,
    string Name,
    int FromExp,
    int Star1Rate,
    int Star2Rate,
    int ExtraPrice,
    string Unlocks)
{
    public string GetLevelLabel(ILocalizationService localization) =>
        localization.GetString("Wiki.Recipe.Level", new Dictionary<string, object?> { ["level"] = Level, ["name"] = Name });

    public string GetExpRangeLabel(ILocalizationService localization) => FromExp <= 0
        ? localization.GetString("Wiki.Recipe.Initial")
        : localization.GetString("Wiki.Recipe.Experience", new Dictionary<string, object?> { ["value"] = FromExp });
    public string Star1Label => Star1Rate > 0 ? $"{Star1Rate}%" : "—";
    public string Star2Label => Star2Rate > 0 ? $"{Star2Rate}%" : "—";
    public string GetPriceBonusLabel(ILocalizationService localization) =>
        ExtraPrice > 0 ? $"+{ExtraPrice}%" : localization.GetString("Wiki.Recipe.BasePrice");
    public string UnlocksLabel => string.IsNullOrWhiteSpace(Unlocks) ? "—" : Unlocks;
}

public sealed record GametaRecipeUpgradeHint(
    string Slug,
    string Name,
    string DishImageURL,
    string TypeName);

public sealed record GametaRecipeDetail(
    string Slug,
    string Name,
    string GroupName,
    string TypeName,
    string DishImageURL,
    string CardBgURL,
    string Lead,
    string QuoteLine,
    string CookwareName,
    string CookwareIconURL,
    IReadOnlyList<GametaRecipeFact> Facts,
    IReadOnlyList<GametaRecipeIngredient> Ingredients,
    IReadOnlyList<GametaRecipeEffectDetail> Effects,
    IReadOnlyList<string> LovedByNeighbors,
    IReadOnlyList<GametaRecipeObtainWay>? ObtainWays = null,
    IReadOnlyList<GametaRecipeMasteryLevel>? MasteryLevels = null,
    GametaRecipeUpgradeHint? BetterRecipe = null);

public sealed record GametaRecipesCatalog(
    IReadOnlyList<GametaRecipeGroup> Groups,
    IReadOnlyList<GametaRecipeSummary> Recipes,
    DateTimeOffset UpdatedAt,
    bool FromCache);

#endregion

#region 友邻 (Neighbors)

public sealed record GametaNeighborSummary(
    string Slug,
    string Name,
    string Nickname,
    string Birthday,
    string Planet,
    string ArtURL);

public sealed record GametaNeighborTrait(
    string Name,
    string IconURL);

public sealed record GametaNeighborFriend(
    string Slug,
    string Name,
    string HeadURL);

public sealed record GametaNeighborBondLevel(
    int Level,
    string TaskName,
    string RewardTitle,
    string RewardDesc,
    string RewardIconURL)
{
    public string LevelLabel => $"Lv.{Level}";
    public string RewardSummary => string.IsNullOrWhiteSpace(RewardTitle)
        ? RewardDesc
        : (string.IsNullOrWhiteSpace(RewardDesc) ? RewardTitle : $"{RewardTitle}：{RewardDesc}");
    public bool HasReward => !string.IsNullOrWhiteSpace(RewardSummary);
}

public sealed record GametaNeighborItemCard(
    string Name,
    string Kind,
    string IconURL);

public sealed record GametaNeighborTag(
    string Name,
    string IconURL,
    bool IsDislike = false);

public sealed record GametaNeighborKeepsake(
    int Level,
    string Name,
    string IconURL)
{
    public string LevelLabel => $"Lv.{Level}";
}

public sealed record GametaNeighborJourneyTask(
    string Title,
    string Task,
    int Count,
    string RewardName,
    string RewardIconURL)
{
    public string RewardLabel => Count > 0 ? $"{RewardName} ×{Count}" : RewardName;
}

public sealed record GametaNeighborJourneyGroup(
    string Name,
    string IconURL,
    IReadOnlyList<GametaNeighborJourneyTask> Tasks);

public sealed record GametaNeighborHouse(
    int Stage,
    string Name,
    string YardSize,
    string IndoorsSize,
    string UnlockHow,
    string ImageURL);

public sealed record GametaNeighborDetail(
    string Slug,
    string Name,
    string Nickname,
    string Planet,
    string Galaxy,
    string Birthday,
    string Schedule,
    string Lead,
    string ArtURL,
    string HeadURL,
    IReadOnlyList<GametaNeighborTrait> Traits,
    IReadOnlyList<GametaNeighborFriend> Friends,
    IReadOnlyList<GametaNeighborBondLevel> BondLevels,
    IReadOnlyList<GametaNeighborItemCard> Loves,
    IReadOnlyList<GametaNeighborTag> Likes,
    IReadOnlyList<GametaNeighborTag> Dislikes,
    IReadOnlyList<GametaNeighborItemCard> Gifts,
    IReadOnlyList<GametaNeighborKeepsake>? Keepsakes = null,
    IReadOnlyList<GametaNeighborJourneyGroup>? JourneyGroups = null,
    IReadOnlyList<GametaNeighborHouse>? Houses = null,
    string Dream = "");

public sealed record GametaNeighborsCatalog(
    IReadOnlyList<GametaNeighborSummary> Neighbors,
    DateTimeOffset UpdatedAt,
    bool FromCache);

#endregion

#region 星海地图 (Starsea Map)

public sealed record GametaStarseaEncounter(
    string Name,
    string Slug,
    string HeadURL,
    string IsletText,
    string ExclusionNote);

public sealed record GametaStarseaAssetBadge(
    string Name,
    string IconURL,
    int Rarity)
{
    [JsonIgnore]
    public bool IsCommonBasic { get; init; }
}

public sealed record GametaStarseaCreatureGroup(
    string CategoryName,
    IReadOnlyList<GametaStarseaAssetBadge> Items)
{
    [JsonIgnore]
    public int CategoryOrder { get; init; } = 9;
}

public sealed record GametaStarseaSkillNeighbor(
    string Name,
    string HeadURL,
    string SkillTag);

public sealed record GametaStarseaSkillGroup(
    string SkillName,
    IReadOnlyList<GametaStarseaSkillNeighbor> Neighbors);

public sealed record GametaStarseaIslet(
    int Id,
    string Slug,
    string Name,
    string Style,
    string PinIconURL,
    string PhotoURL,
    double XPercent,
    double YPercent,
    string OpenTiming,
    IReadOnlyList<GametaStarseaAssetBadge> Specialties,
    IReadOnlyList<GametaStarseaCreatureGroup> CreatureGroups,
    IReadOnlyList<GametaStarseaSkillGroup> SkillGroups)
{
    public int TotalCreatureCount
    {
        get
        {
            int total = 0;
            foreach (var g in CreatureGroups) total += g.Items.Count;
            return total;
        }
    }
}

public sealed record GametaStarseaZone(
    string Code,
    string Slug,
    string Name,
    string ShortName,
    string StationImageURL,
    string MapImageURL,
    double MapWidth,
    double MapHeight,
    IReadOnlyList<GametaStarseaEncounter> Encounters,
    IReadOnlyList<GametaStarseaIslet> Islets);

public sealed record GametaStarseaCatalog(
    IReadOnlyList<GametaStarseaZone> Zones,
    DateTimeOffset UpdatedAt,
    bool FromCache);

#endregion

#region 鲜花杂交 (Flower Breeding)

public sealed record GametaBreedingLine(
    double X1,
    double Y1,
    double X2,
    double Y2);

public sealed record GametaBreedingNode(
    double Left,
    double Top,
    string ColorLabel,
    string FullTitle,
    string QualityClass,
    string ImageURL);

public sealed record GametaBreedingTree(
    double Width,
    double Height,
    IReadOnlyList<GametaBreedingLine> Lines,
    IReadOnlyList<GametaBreedingNode> Nodes);

public sealed record GametaFlowerBreedingGroup(
    string Slug,
    string Name,
    string ShortName,
    string IconURL,
    IReadOnlyList<GametaBreedingTree> Trees);

public sealed record GametaFlowerBreedingCatalog(
    string Subtitle,
    IReadOnlyList<GametaFlowerBreedingGroup> Groups,
    DateTimeOffset UpdatedAt,
    bool FromCache);

#endregion
