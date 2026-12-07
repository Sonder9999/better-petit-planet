using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly IConfigService _configService;
    private readonly IThemeService _themeService;

    [ObservableProperty]
    private string _windowTitle = "BetterPetitPlanet - 更好的星布谷地";

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private WindowState _windowState = WindowState.Normal;

    [ObservableProperty]
    private bool _showBetaFeatures = true;

    public string ThemeBadgeText => _themeService.EffectiveThemeDisplayLabel;

    // Per-module visibility: requires both user Settings toggle AND code-level BetaFeatureFlags
    public bool ShowBetaPlayAndMapHeader => ShowBetaFeatures && BetaFeatureFlags.AnyPlayAndMapEnabled;
    public bool ShowRhythmGame => ShowBetaFeatures && BetaFeatureFlags.RhythmGame;
    public bool ShowMapScanner => ShowBetaFeatures && BetaFeatureFlags.MapScanner;
    public bool ShowModelingPreview => ShowBetaFeatures && BetaFeatureFlags.ModelingPreview;
    public bool ShowMinimapNavigation => ShowBetaFeatures && BetaFeatureFlags.MinimapNavigation;

    public bool ShowBetaDailyHeader => ShowBetaFeatures && BetaFeatureFlags.AnyDailyAutomationEnabled;
    public bool ShowAutoFishing => ShowBetaFeatures && BetaFeatureFlags.AutoFishing;
    public bool ShowBeachcombing => ShowBetaFeatures && BetaFeatureFlags.Beachcombing;
    public bool ShowBugCatching => ShowBetaFeatures && BetaFeatureFlags.BugCatching;
    public bool ShowAutoTree => ShowBetaFeatures && BetaFeatureFlags.AutoTree;
    public bool ShowAutoFlower => ShowBetaFeatures && BetaFeatureFlags.AutoFlower;
    public bool ShowTreeFlowerFarm => ShowBetaFeatures && BetaFeatureFlags.TreeFlowerFarm;
    public bool ShowDailyRoutine => ShowBetaFeatures && BetaFeatureFlags.DailyRoutine;

    public bool ShowBetaLabHeader => ShowBetaFeatures && BetaFeatureFlags.AnyEncyclopediaAndLabEnabled;
    public bool ShowRecipes => ShowBetaFeatures && BetaFeatureFlags.Recipes;
    public bool ShowVisionLab => ShowBetaFeatures && BetaFeatureFlags.VisionLab;

    public MainWindowViewModel(IConfigService configService, IThemeService themeService)
    {
        _configService = configService;
        _themeService = themeService;
        _showBetaFeatures = _configService.Config.General.ShowBetaFeatures;
        _themeService.ThemeChanged += (_, _) => OnPropertyChanged(nameof(ThemeBadgeText));
    }

    partial void OnShowBetaFeaturesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowBetaPlayAndMapHeader));
        OnPropertyChanged(nameof(ShowRhythmGame));
        OnPropertyChanged(nameof(ShowMapScanner));
        OnPropertyChanged(nameof(ShowModelingPreview));
        OnPropertyChanged(nameof(ShowMinimapNavigation));
        OnPropertyChanged(nameof(ShowBetaDailyHeader));
        OnPropertyChanged(nameof(ShowAutoFishing));
        OnPropertyChanged(nameof(ShowBeachcombing));
        OnPropertyChanged(nameof(ShowBugCatching));
        OnPropertyChanged(nameof(ShowAutoTree));
        OnPropertyChanged(nameof(ShowAutoFlower));
        OnPropertyChanged(nameof(ShowTreeFlowerFarm));
        OnPropertyChanged(nameof(ShowDailyRoutine));
        OnPropertyChanged(nameof(ShowBetaLabHeader));
        OnPropertyChanged(nameof(ShowRecipes));
        OnPropertyChanged(nameof(ShowVisionLab));
    }

    [RelayCommand]
    private void Closing()
    {
        _configService.Save();
    }
}
