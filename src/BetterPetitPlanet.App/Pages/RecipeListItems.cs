using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;

namespace BetterPetitPlanet.App.Pages;

public partial class RecipeGroupTabViewModel : ObservableObject
{
    public string Slug { get; init; } = string.Empty;
    [ObservableProperty]
    private string _name = string.Empty;
    public int Count { get; init; }
    public string IconURL { get; init; } = string.Empty;
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconURL);

    [ObservableProperty]
    private bool _isSelected;
}

public partial class PantryIngredientOptionViewModel : ObservableObject
{
    public string Name { get; init; } = string.Empty;
    public string IconURL { get; init; } = string.Empty;
    public int UsageCount { get; init; }
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconURL);

    [ObservableProperty]
    private bool _isSelected;
}

public partial class RecipeCardViewModel : ObservableObject
{
    private readonly UILocalization _text;
    private readonly Action<string, bool>? _onUnlockToggled;
    private bool _suppressCallback;

    public bool IsSettingsCard { get; }
    public bool IsRecipeCard => !IsSettingsCard;

    public GametaRecipeSummary? Summary { get; }
    public string Slug => Summary?.Slug ?? string.Empty;
    public string Name => Summary?.Name ?? _text.Get("UI.Recipes.DisplaySettings");
    public string GroupSlug => Summary?.GroupSlug ?? string.Empty;
    public string GroupName => Summary?.GroupName ?? string.Empty;
    public string TypeName => Summary?.TypeName ?? string.Empty;
    public string CardBgURL => Summary?.CardBgURL ?? string.Empty;
    public string DishImageURL => Summary?.DishImageURL ?? string.Empty;
    public IReadOnlyList<GametaRecipeIngredient> Ingredients => Summary?.Ingredients ?? [];
    public string EffectName => Summary?.EffectName ?? string.Empty;
    public string EffectIconURL => Summary?.EffectIconURL ?? string.Empty;
    public bool HasEffect => Summary?.HasEffect ?? false;
    public int QualityRank => Summary?.QualityRank ?? 0;

    /// <summary>
    /// 标准化去重后的所需食材名集合（用于手头食材反查）。
    /// </summary>
    public IReadOnlyList<string> NormalizedIngredientNames { get; }

    [ObservableProperty]
    private bool _isUnlocked;

    /// <summary>
    /// 手头食材反查匹配等级：-1=未启用，0=可立即制作，1=缺 1 种食材。
    /// </summary>
    [ObservableProperty]
    private int _pantryMatchTier = -1;

    [ObservableProperty]
    private string _missingIngredientName = string.Empty;

    public bool HasPantryStatus => PantryMatchTier >= 0;
    public bool IsPantryReady => PantryMatchTier == 0;
    public bool IsPantryMissingOne => PantryMatchTier == 1;
    public string PantryStatusLabel => PantryMatchTier switch
    {
        0 => _text.Get("UI.Recipes.ReadyToCook"),
        1 => _text.Get("UI.Recipes.MissingIngredient", ("ingredient", MissingIngredientName)),
        _ => string.Empty
    };

    public RecipeCardViewModel(GametaRecipeSummary summary, bool isUnlocked, Action<string, bool> onUnlockToggled, UILocalization text)
    {
        IsSettingsCard = false;
        _text = text;
        Summary = summary;
        _isUnlocked = isUnlocked;
        _onUnlockToggled = onUnlockToggled;
        NormalizedIngredientNames = summary.Ingredients
            .Select(i => i.DisplayName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private RecipeCardViewModel(UILocalization text)
    {
        _text = text;
        IsSettingsCard = true;
        NormalizedIngredientNames = [];
    }

    public static RecipeCardViewModel CreateSettingsCard(UILocalization text) => new(text);

    internal void RefreshText() => OnPropertyChanged(nameof(PantryStatusLabel));

    public void SyncUnlockedSilent(bool value)
    {
        if (IsUnlocked == value) return;
        _suppressCallback = true;
        IsUnlocked = value;
        _suppressCallback = false;
    }

    public void SetPantryMatch(int matchTier, string? missingName)
    {
        string normalizedMissing = missingName ?? string.Empty;
        if (PantryMatchTier == matchTier && MissingIngredientName == normalizedMissing)
        {
            return;
        }

        PantryMatchTier = matchTier;
        MissingIngredientName = normalizedMissing;
        OnPropertyChanged(nameof(HasPantryStatus));
        OnPropertyChanged(nameof(IsPantryReady));
        OnPropertyChanged(nameof(IsPantryMissingOne));
        OnPropertyChanged(nameof(PantryStatusLabel));
    }

    partial void OnIsUnlockedChanged(bool value)
    {
        if (!_suppressCallback && !IsSettingsCard)
        {
            _onUnlockToggled?.Invoke(Slug, value);
        }
    }
}
