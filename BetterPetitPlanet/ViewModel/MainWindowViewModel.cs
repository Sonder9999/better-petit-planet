using System;
using System.Windows;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.ViewModel;

public partial class MainWindowViewModel : ObservableObject
{
    // Shared templates can live inside a Frame with a separate page data context.
    public static IRelayCommand OpenIslandCacheCommand { get; } = new RelayCommand(() =>
        App.GetService<MainWindowViewModel>().NavigateByKeyCommand.Execute("MinimapNavigation"));

    public static IRelayCommand OpenMapScannerCommand { get; } = new RelayCommand(() =>
        App.GetService<MainWindowViewModel>().NavigateByKeyCommand.Execute("MapScanner"));

    private readonly IConfigService _configService;
    private readonly IThemeService _themeService;
    private bool _isInitializing;

    [ObservableProperty]
    private string _windowTitle = "BetterPetitPlanet";

    [ObservableProperty]
    private string _currentPageTitle = "总览";

    [ObservableProperty]
    private string _currentPageSubtitle = "星布谷地桌面伴侣";

    [ObservableProperty]
    private string _activeNavKey = "Home";

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private WindowState _windowState = WindowState.Normal;

    [ObservableProperty]
    private bool _showBetaFeatures = true;

    [ObservableProperty]
    private bool _compactWindowMode;

    [ObservableProperty]
    private bool _isAutoCollapsed;

    public bool IsSidebarCollapsed => CompactWindowMode || IsAutoCollapsed;
    public double SidebarWidth => IsSidebarCollapsed ? 64.0 : 200.0;
    public string WindowModeBadgeText => IsSidebarCollapsed ? "紧凑 960x600" : "标准 1120x680";
    public string ThemeBadgeText => _themeService.EffectiveThemeDisplayLabel;
    public bool IsDarkTheme => _themeService.CurrentEffectiveTheme == ApplicationTheme.Dark;
    public SymbolRegular ThemeToggleIcon => IsDarkTheme
        ? SymbolRegular.WeatherSunny24
        : SymbolRegular.WeatherMoon24;
    public string ThemeToggleTooltip => IsDarkTheme
        ? "切换为浅色暖调主题"
        : "切换为深色可可主题";

    public event EventHandler<bool>? CompactModeRequested;
    public event EventHandler<string>? NavigationRequested;

    // Per-module visibility: requires both user Settings toggle AND code-level BetaFeatureFlags
    public bool ShowBetaPlayAndMapHeader => ShowBetaFeatures && BetaFeatureFlags.AnyPlayAndMapEnabled;
    public bool ShowRhythmGame => ShowBetaFeatures && BetaFeatureFlags.RhythmGame;
    public bool ShowMapScanner => ShowBetaFeatures && BetaFeatureFlags.MapScanner;
    public bool ShowBlueprintGuide => ShowBetaFeatures && BetaFeatureFlags.BlueprintGuide;
    public bool ShowModelingPreview => ShowBetaFeatures && BetaFeatureFlags.ModelingPreview;
    public bool ShowMinimapNavigation => ShowBetaFeatures && BetaFeatureFlags.MinimapNavigation;

    public bool ShowBetaDailyHeader => ShowBetaFeatures && BetaFeatureFlags.AnyDailyAutomationEnabled;
    public bool ShowBackpackScanner => ShowBetaFeatures && BetaFeatureFlags.BackpackScanner;
    public bool ShowAutoFishing => ShowBetaFeatures && BetaFeatureFlags.AutoFishing;
    public bool ShowBeachcombing => ShowBetaFeatures && BetaFeatureFlags.Beachcombing;
    public bool ShowBugCatching => ShowBetaFeatures && BetaFeatureFlags.BugCatching;
    public bool ShowAutoTree => ShowBetaFeatures && BetaFeatureFlags.AutoTree;
    public bool ShowAutoFlower => ShowBetaFeatures && BetaFeatureFlags.AutoFlower;
    public bool ShowTreeFlowerFarm => ShowBetaFeatures && BetaFeatureFlags.TreeFlowerFarm;
    public bool ShowDailyRoutine => true;

    public bool ShowBetaLabHeader => ShowBetaFeatures && BetaFeatureFlags.AnyEncyclopediaAndLabEnabled;
    public bool ShowRecipes => BetaFeatureFlags.Recipes;
    public bool ShowVisionLab => ShowBetaFeatures && BetaFeatureFlags.VisionLab;

    public MainWindowViewModel(IConfigService configService, IThemeService themeService)
    {
        _configService = configService;
        _themeService = themeService;
        _isInitializing = true;
        _showBetaFeatures = _configService.Config.General.ShowBetaFeatures;
        _compactWindowMode = _configService.Config.General.CompactWindowMode;
        _isInitializing = false;
        _themeService.ThemeChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ThemeBadgeText));
            OnPropertyChanged(nameof(IsDarkTheme));
            OnPropertyChanged(nameof(ThemeToggleIcon));
            OnPropertyChanged(nameof(ThemeToggleTooltip));
        };
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        string nextMode = IsDarkTheme ? "Light" : "Dark";
        var general = _configService.Config.General;
        general.ThemeMode = nextMode;
        general.AutoSwitchThemeByTime = false;
        _configService.Save();
        _themeService.ApplyTheme(nextMode, autoSwitchByTime: false, general.WindowBackdrop);
    }

    public void UpdateAutoCollapseForWidth(double windowWidth)
    {
        bool shouldCollapse = windowWidth > 0 && windowWidth < 1024;
        if (IsAutoCollapsed != shouldCollapse)
        {
            IsAutoCollapsed = shouldCollapse;
        }
    }

    [RelayCommand]
    private void ToggleCompactMode()
    {
        CompactWindowMode = !CompactWindowMode;
    }

    [RelayCommand]
    private void NavigateByKey(string? navKey)
    {
        if (string.IsNullOrWhiteSpace(navKey)) return;
        ActiveNavKey = navKey;
        NavigationRequested?.Invoke(this, navKey);
    }

    partial void OnCompactWindowModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSidebarCollapsed));
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(WindowModeBadgeText));
        if (_isInitializing) return;
        _configService.Config.General.CompactWindowMode = value;
        _configService.Save();
        CompactModeRequested?.Invoke(this, value);
    }

    partial void OnIsAutoCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSidebarCollapsed));
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(WindowModeBadgeText));
    }

    partial void OnShowBetaFeaturesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowBetaPlayAndMapHeader));
        OnPropertyChanged(nameof(ShowRhythmGame));
        OnPropertyChanged(nameof(ShowMapScanner));
        OnPropertyChanged(nameof(ShowBlueprintGuide));
        OnPropertyChanged(nameof(ShowModelingPreview));
        OnPropertyChanged(nameof(ShowMinimapNavigation));
        OnPropertyChanged(nameof(ShowBetaDailyHeader));
        OnPropertyChanged(nameof(ShowBackpackScanner));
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
