using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed class WikiDisplaySettingsStore : INotifyPropertyChanged
{
    private readonly string _file;
    private readonly object _gate = new();
    private volatile Settings _settings;

    public WikiDisplaySettingsStore(AppPathResolver paths)
    {
        _file = paths.StatePath("wiki_display_settings.json");
        _settings = JSONStorage.Read<Settings>(_file)
            ?? JSONStorage.Read<Settings>(paths.DataPath("wiki_display_settings.json")) ?? new();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool ShowRecipeIngredients
    {
        get => _settings.ShowRecipeIngredients;
        set => Set(settings => settings with { ShowRecipeIngredients = value });
    }

    public bool ShowRecipeEffects
    {
        get => _settings.ShowRecipeEffects;
        set => Set(settings => settings with { ShowRecipeEffects = value });
    }

    public bool ShowRecipeMasteryLevels
    {
        get => _settings.ShowRecipeMasteryLevels;
        set => Set(settings => settings with { ShowRecipeMasteryLevels = value });
    }

    public bool ShowRecipeObtainWays
    {
        get => _settings.ShowRecipeObtainWays;
        set => Set(settings => settings with { ShowRecipeObtainWays = value });
    }

    public bool ShowNeighborBondLevels
    {
        get => _settings.ShowNeighborBondLevels;
        set => Set(settings => settings with { ShowNeighborBondLevels = value });
    }

    public bool ShowNeighborLovesAndLikes
    {
        get => _settings.ShowNeighborLovesAndLikes;
        set => Set(settings => settings with { ShowNeighborLovesAndLikes = value });
    }

    public bool ShowNeighborGifts
    {
        get => _settings.ShowNeighborGifts;
        set => Set(settings => settings with { ShowNeighborGifts = value });
    }

    public bool ShowNeighborKeepsakes
    {
        get => _settings.ShowNeighborKeepsakes;
        set => Set(settings => settings with { ShowNeighborKeepsakes = value });
    }

    public bool ShowNeighborJourney
    {
        get => _settings.ShowNeighborJourney;
        set => Set(settings => settings with { ShowNeighborJourney = value });
    }

    public bool ShowNeighborHouses
    {
        get => _settings.ShowNeighborHouses;
        set => Set(settings => settings with { ShowNeighborHouses = value });
    }

    public bool ShowIsletSpecialties
    {
        get => _settings.ShowIsletSpecialties;
        set => Set(settings => settings with { ShowIsletSpecialties = value });
    }

    public bool ShowIsletCreatures
    {
        get => _settings.ShowIsletCreatures;
        set => Set(settings => settings with { ShowIsletCreatures = value });
    }

    public bool ShowIsletSkills
    {
        get => _settings.ShowIsletSkills;
        set => Set(settings => settings with { ShowIsletSkills = value });
    }

    public bool HideCollectedIsletItems
    {
        get => _settings.HideCollectedIsletItems;
        set => Set(settings => settings with { HideCollectedIsletItems = value });
    }

    public bool HideCommonIsletItems
    {
        get => _settings.HideCommonIsletItems;
        set => Set(settings => settings with { HideCommonIsletItems = value });
    }

    private void Set(Func<Settings, Settings> edit, [CallerMemberName] string? propertyName = null)
    {
        lock (_gate)
        {
            var updated = edit(_settings);
            if (updated == _settings)
                return;
            JSONStorage.Write(_file, updated);
            _settings = updated;
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed record Settings
    {
        public bool ShowRecipeIngredients { get; init; } = true;
        public bool ShowRecipeEffects { get; init; } = true;
        public bool ShowRecipeMasteryLevels { get; init; } = true;
        public bool ShowRecipeObtainWays { get; init; } = true;
        public bool ShowNeighborBondLevels { get; init; } = true;
        public bool ShowNeighborLovesAndLikes { get; init; } = true;
        public bool ShowNeighborGifts { get; init; } = true;
        public bool ShowNeighborKeepsakes { get; init; } = true;
        public bool ShowNeighborJourney { get; init; } = true;
        public bool ShowNeighborHouses { get; init; } = true;
        public bool ShowIsletSpecialties { get; init; } = true;
        public bool ShowIsletCreatures { get; init; } = true;
        public bool ShowIsletSkills { get; init; } = true;
        public bool HideCollectedIsletItems { get; init; } = false;
        public bool HideCommonIsletItems { get; init; } = true;
    }
}
