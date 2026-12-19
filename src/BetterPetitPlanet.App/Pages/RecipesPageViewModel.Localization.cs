using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.App.Pages;

public partial class RecipesPageViewModel
{
    public IReadOnlyList<GametaRecipeFact> DetailFacts => SelectedDetail?.Facts
        .Select(fact => fact with { Label = _text.Get(fact.Label) }).ToArray() ?? [];

    public IReadOnlyList<RecipeEffectRow> DetailEffects => SelectedDetail?.Effects
        .Select(effect => new RecipeEffectRow(
            effect.Name,
            effect.Description,
            effect.IconURL,
            effect.ChancePercent > 0
                ? _text.Get("UI.Recipes.EffectChance", ("chance", effect.ChancePercent))
                : string.Empty))
        .ToArray() ?? [];

    public IReadOnlyList<RecipeMasteryRow> DetailMasteryLevels => SelectedDetail?.MasteryLevels?
        .Select(level => new RecipeMasteryRow(
            $"Lv.{level.Level} {level.Name}".Trim(),
            level.FromExp > 0
                ? _text.Get("UI.Recipes.MasteryExperience", ("experience", level.FromExp))
                : _text.Get("Wiki.Recipe.Initial"),
            level.Star1Label,
            level.Star2Label,
            level.ExtraPrice > 0 ? $"+{level.ExtraPrice}%" : _text.Get("UI.Recipes.BasePrice"),
            level.UnlocksLabel))
        .ToArray() ?? [];

    private void NotifyDetailTextChanged()
    {
        OnPropertyChanged(nameof(DetailFacts));
        OnPropertyChanged(nameof(DetailEffects));
        OnPropertyChanged(nameof(DetailMasteryLevels));
    }

    public sealed record RecipeEffectRow(string Name, string Description, string IconURL, string ChanceLabel);

    public sealed record RecipeMasteryRow(string LevelLabel, string ExperienceLabel, string Star1Label,
        string Star2Label, string PriceLabel, string UnlocksLabel);
}
