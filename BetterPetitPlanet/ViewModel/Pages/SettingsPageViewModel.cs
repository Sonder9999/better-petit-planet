using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterPetitPlanet.ViewModel.Pages;

public partial class SettingsPageViewModel : ObservableObject
{
    private readonly IConfigService _configService;
    private readonly IThemeService _themeService;
    private readonly MainWindowViewModel _mainWindowViewModel;
    private readonly HomePageViewModel _homePageViewModel;
    private readonly bool _isInitializing;

    public IReadOnlyList<string> ThemeModeOptions { get; } = ["跟随系统 (Auto)", "深色 Fluent", "浅色 Fluent"];
    public IReadOnlyList<string> BackdropOptions { get; } = ["Mica", "Acrylic", "None"];

    [ObservableProperty]
    private string _processName = "PetitPlanet.exe";

    [ObservableProperty]
    private string _selectedThemeMode = "深色 Fluent";

    [ObservableProperty]
    private bool _autoSwitchThemeByTime;

    [ObservableProperty]
    private string _selectedBackdrop = "Mica";

    [ObservableProperty]
    private bool _showBetaFeatures = true;

    [ObservableProperty]
    private bool _enableHomeDynamicBackground = false;

    public string CurrentThemePreviewLabel => $"当前生效：{_themeService.EffectiveThemeDisplayLabel}";

    public SettingsPageViewModel(
        IConfigService configService,
        IThemeService themeService,
        MainWindowViewModel mainWindowViewModel,
        HomePageViewModel homePageViewModel)
    {
        _configService = configService;
        _themeService = themeService;
        _mainWindowViewModel = mainWindowViewModel;
        _homePageViewModel = homePageViewModel;

        _isInitializing = true;
        var general = _configService.Config.General;
        _processName = general.ProcessName;
        _selectedThemeMode = MapConfigToDisplayTheme(general.ThemeMode);
        _autoSwitchThemeByTime = general.AutoSwitchThemeByTime;
        _selectedBackdrop = string.IsNullOrWhiteSpace(general.WindowBackdrop) ? "Mica" : general.WindowBackdrop;
        _showBetaFeatures = general.ShowBetaFeatures;
        _enableHomeDynamicBackground = general.EnableHomeDynamicBackground;
        _isInitializing = false;

        _themeService.ThemeChanged += (_, _) => OnPropertyChanged(nameof(CurrentThemePreviewLabel));
    }

    [RelayCommand]
    private void OpenLogDirectory()
    {
        var logDir = Path.Combine(AppContext.BaseDirectory, "data", "logs");
        if (!Directory.Exists(logDir))
        {
            Directory.CreateDirectory(logDir);
        }
        System.Diagnostics.Process.Start(new ProcessStartInfo
        {
            FileName = logDir,
            UseShellExecute = true
        });
    }

    partial void OnProcessNameChanged(string value)
    {
        if (_isInitializing) return;
        _configService.Config.General.ProcessName = value;
        _configService.Save();
    }

    partial void OnSelectedThemeModeChanged(string value)
    {
        if (_isInitializing) return;
        ApplyAndSaveTheme();
    }

    partial void OnAutoSwitchThemeByTimeChanged(bool value)
    {
        if (_isInitializing) return;
        ApplyAndSaveTheme();
    }

    partial void OnSelectedBackdropChanged(string value)
    {
        if (_isInitializing) return;
        ApplyAndSaveTheme();
    }

    partial void OnShowBetaFeaturesChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.ShowBetaFeatures = value;
        _configService.Save();
        _mainWindowViewModel.ShowBetaFeatures = value;
    }

    partial void OnEnableHomeDynamicBackgroundChanged(bool value)
    {
        if (_isInitializing) return;
        _configService.Config.General.EnableHomeDynamicBackground = value;
        _configService.Save();
        _homePageViewModel.IsDynamicBackgroundEnabled = value;
    }

    private void ApplyAndSaveTheme()
    {
        var modeCode = MapDisplayToConfigTheme(SelectedThemeMode);
        _configService.Config.General.ThemeMode = modeCode;
        _configService.Config.General.AutoSwitchThemeByTime = AutoSwitchThemeByTime;
        _configService.Config.General.WindowBackdrop = SelectedBackdrop;
        _configService.Save();

        _themeService.ApplyTheme(modeCode, AutoSwitchThemeByTime, SelectedBackdrop);
        OnPropertyChanged(nameof(CurrentThemePreviewLabel));
    }

    private static string MapConfigToDisplayTheme(string? mode) => mode switch
    {
        "Auto" => "跟随系统 (Auto)",
        "Light" => "浅色 Fluent",
        _ => "深色 Fluent"
    };

    private static string MapDisplayToConfigTheme(string? display) => display switch
    {
        "跟随系统 (Auto)" => "Auto",
        "浅色 Fluent" => "Light",
        _ => "Dark"
    };
}
