using System.Windows;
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

    public MainWindowViewModel(IConfigService configService, IThemeService themeService)
    {
        _configService = configService;
        _themeService = themeService;
        _showBetaFeatures = _configService.Config.General.ShowBetaFeatures;
        _themeService.ThemeChanged += (_, _) => OnPropertyChanged(nameof(ThemeBadgeText));
    }

    [RelayCommand]
    private void Closing()
    {
        _configService.Save();
    }
}
