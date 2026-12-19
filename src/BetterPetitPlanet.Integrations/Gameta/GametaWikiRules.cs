using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.Integrations.Gameta;

internal sealed record GametaWikiRules
{
    private const string RulesPath = "Data/gameta-wiki-rules.json";
    private static readonly GametaWikiRules Empty = new();

    public IngredientQualityRule[] IngredientQuality { get; init; } = [];
    public string[] NoEffectNames { get; init; } = [];
    public string[] CommonBasicItems { get; init; } = [];
    public Dictionary<string, int> StarseaCategoryOrder { get; init; } = [];

    public static GametaWikiRules Load(AppDataSnapshot snapshot, string locale)
    {
        var rules = JSONStorage.Read<Dictionary<string, GametaWikiRules>>(snapshot.AssetPath(RulesPath));
        while (rules is not null)
        {
            if (rules.TryGetValue(locale, out var localized) && localized is not null)
                return localized;
            int separator = locale.LastIndexOf('-');
            if (separator < 0)
                break;
            locale = locale[..separator];
        }
        return Empty;
    }

    public bool IsNoEffect(string? name) =>
        name is not null && (NoEffectNames ?? []).Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

    public GametaRecipeIngredient ClassifyIngredient(GametaRecipeIngredient ingredient)
    {
        string name = ingredient.DisplayName;
        foreach (var rule in IngredientQuality ?? [])
        {
            if (rule.Suffix is { Length: > 0 } suffix && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return ingredient with { QualityTier = rule.Tier, DisplayName = name[..^suffix.Length].TrimEnd() };
            if (rule.Prefix is { Length: > 0 } prefix && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return ingredient with
                {
                    QualityTier = rule.Tier,
                    DisplayName = name[prefix.Length..].Replace(" " + prefix, " ", StringComparison.OrdinalIgnoreCase)
                };
        }
        return ingredient;
    }

    public GametaStarseaCatalog ClassifyStarsea(GametaStarseaCatalog catalog) => catalog with
    {
        Zones = catalog.Zones.Select(zone => zone with
        {
            Islets = zone.Islets.Select(islet => islet with
            {
                Specialties = islet.Specialties.Select(ClassifyBadge).ToArray(),
                CreatureGroups = islet.CreatureGroups.Select(group => group with
                {
                    CategoryOrder = StarseaCategoryOrder?.GetValueOrDefault(group.CategoryName.Trim(), 9) ?? 9,
                    Items = group.Items.Select(ClassifyBadge).ToArray()
                }).ToArray()
            }).ToArray()
        }).ToArray()
    };

    private GametaStarseaAssetBadge ClassifyBadge(GametaStarseaAssetBadge badge) =>
        badge with { IsCommonBasic = (CommonBasicItems ?? []).Contains(badge.Name.Trim(), StringComparer.OrdinalIgnoreCase) };

    public sealed record IngredientQualityRule(int Tier, string? Prefix, string? Suffix);
}
