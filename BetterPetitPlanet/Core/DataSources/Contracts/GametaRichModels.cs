using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.Core.DataSources.Contracts;

#region 菜谱 (Recipes)

public sealed record GametaRecipeGroup(
    string Slug,
    string Name,
    int Count,
    string IconUrl);

public sealed record GametaRecipeIngredient(
    string Name,
    int Count,
    string IconUrl)
{
    public string CountBadge => Count > 1 ? $"x{Count}" : string.Empty;
    public bool HasCountBadge => Count > 1;

    /// <summary>
    /// 食材品质等级：0=普通，1=特优（紫色），2=顶级（金色）。
    /// </summary>
    public int QualityTier
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Name)) return 0;
            if (Name.Contains("顶级", StringComparison.Ordinal)) return 2;
            if (Name.Contains("特优", StringComparison.Ordinal)) return 1;
            return 0;
        }
    }

    /// <summary>
    /// 去除“(特优)”/“(顶级)”括号标记后的紧凑展示名（品质通过字体颜色区分）。
    /// </summary>
    public string DisplayName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Name)) return string.Empty;
            string cleaned = Name
                .Replace("(特优)", "", StringComparison.Ordinal)
                .Replace("（特优）", "", StringComparison.Ordinal)
                .Replace("(顶级)", "", StringComparison.Ordinal)
                .Replace("（顶级）", "", StringComparison.Ordinal);
            return System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", "").Trim();
        }
    }
}

public sealed record GametaRecipeSummary(
    string Slug,
    string Name,
    string GroupSlug,
    string GroupName,
    string TypeName,
    string CardBgUrl,
    string DishImageUrl,
    IReadOnlyList<GametaRecipeIngredient> Ingredients,
    string EffectName,
    string EffectIconUrl)
{
    public bool HasEffect => !string.IsNullOrWhiteSpace(EffectName) && EffectName != "无效果";
    public string DisplayEffect => HasEffect ? EffectName : "无效果";

    /// <summary>
    /// 菜谱品质等级（依据卡背图 rcard_X）：1=蓝色(rcard_2), 2=紫色(rcard_3), 3=金色(rcard_4), 4=更高阶。
    /// </summary>
    public int QualityRank
    {
        get
        {
            if (string.IsNullOrWhiteSpace(CardBgUrl)) return 1;
            var m = System.Text.RegularExpressions.Regex.Match(CardBgUrl, @"rcard_(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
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
    string IconUrl = "");

public sealed record GametaRecipeEffectDetail(
    string Name,
    string Description,
    int? ChancePercent,
    string IconUrl)
{
    public string ChanceLabel => ChancePercent.HasValue && ChancePercent.Value > 0 ? $"{ChancePercent.Value}% 概率" : string.Empty;
}

public sealed record GametaRecipeObtainWay(
    string Title,
    string Description,
    string IconUrl,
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
    public string LevelLabel => $"Lv.{Level} {Name}";
    public string ExpRangeLabel => FromExp <= 0 ? "初始" : $"从{FromExp}起";
    public string Star1Label => Star1Rate > 0 ? $"{Star1Rate}%" : "—";
    public string Star2Label => Star2Rate > 0 ? $"{Star2Rate}%" : "—";
    public string PriceBonusLabel => ExtraPrice > 0 ? $"+{ExtraPrice}%" : "基础价格";
    public string UnlocksLabel => string.IsNullOrWhiteSpace(Unlocks) ? "—" : Unlocks;
}

public sealed record GametaRecipeUpgradeHint(
    string Slug,
    string Name,
    string DishImageUrl,
    string TypeName);

public sealed record GametaRecipeDetail(
    string Slug,
    string Name,
    string GroupName,
    string TypeName,
    string DishImageUrl,
    string CardBgUrl,
    string Lead,
    string QuoteLine,
    string CookwareName,
    string CookwareIconUrl,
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
    string ArtUrl);

public sealed record GametaNeighborTrait(
    string Name,
    string IconUrl);

public sealed record GametaNeighborFriend(
    string Slug,
    string Name,
    string HeadUrl);

public sealed record GametaNeighborBondLevel(
    int Level,
    string TaskName,
    string RewardTitle,
    string RewardDesc,
    string RewardIconUrl)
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
    string IconUrl);

public sealed record GametaNeighborTag(
    string Name,
    string IconUrl,
    bool IsDislike = false);

public sealed record GametaNeighborKeepsake(
    int Level,
    string Name,
    string IconUrl)
{
    public string LevelLabel => $"Lv.{Level}";
}

public sealed record GametaNeighborJourneyTask(
    string Title,
    string Task,
    int Count,
    string RewardName,
    string RewardIconUrl)
{
    public string RewardLabel => Count > 0 ? $"{RewardName} ×{Count}" : RewardName;
}

public sealed record GametaNeighborJourneyGroup(
    string Name,
    string IconUrl,
    IReadOnlyList<GametaNeighborJourneyTask> Tasks);

public sealed record GametaNeighborHouse(
    int Stage,
    string Name,
    string YardSize,
    string IndoorsSize,
    string UnlockHow,
    string ImageUrl);

public sealed record GametaNeighborDetail(
    string Slug,
    string Name,
    string Nickname,
    string Planet,
    string Galaxy,
    string Birthday,
    string Schedule,
    string Lead,
    string ArtUrl,
    string HeadUrl,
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
    string HeadUrl,
    string IsletText,
    string ExclusionNote);

public sealed record GametaStarseaAssetBadge(
    string Name,
    string IconUrl,
    int Rarity);

public sealed record GametaStarseaCreatureGroup(
    string CategoryName,
    IReadOnlyList<GametaStarseaAssetBadge> Items);

public sealed record GametaStarseaSkillNeighbor(
    string Name,
    string HeadUrl,
    string SkillTag);

public sealed record GametaStarseaSkillGroup(
    string SkillName,
    IReadOnlyList<GametaStarseaSkillNeighbor> Neighbors);

public sealed record GametaStarseaIslet(
    int Id,
    string Slug,
    string Name,
    string Style,
    string PinIconUrl,
    string PhotoUrl,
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
    string StationImageUrl,
    string MapImageUrl,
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
    string ImageUrl);

public sealed record GametaBreedingTree(
    double Width,
    double Height,
    IReadOnlyList<GametaBreedingLine> Lines,
    IReadOnlyList<GametaBreedingNode> Nodes);

public sealed record GametaFlowerBreedingGroup(
    string Slug,
    string Name,
    string ShortName,
    string IconUrl,
    IReadOnlyList<GametaBreedingTree> Trees);

public sealed record GametaFlowerBreedingCatalog(
    string Subtitle,
    IReadOnlyList<GametaFlowerBreedingGroup> Groups,
    DateTimeOffset UpdatedAt,
    bool FromCache);

#endregion
