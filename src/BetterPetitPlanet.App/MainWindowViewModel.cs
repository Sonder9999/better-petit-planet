using System;
using System.Windows;
using System.Windows.Markup;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Core.Config;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.App;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly UILocalization _localization;
    private readonly IConfigService _config;

    public bool BlueprintGuideEnabled => _config.Config.General.EnableBlueprintGuide;

    public ShellUpdates Updates { get; }

    public event EventHandler<string>? NavigationRequested;

    [ObservableProperty]
    private string _activeNavKey = "Home";

    private string _pageTitleKey = "UI.Page.Overview";
    private string? _pageSubtitleKey = "UI.Shell.Subtitle.Home";

    public string CurrentPageTitle => _localization.Get(_pageTitleKey);
    public string CurrentPageSubtitle => _pageSubtitleKey is { } key ? _localization.Get(key) : string.Empty;

    [ObservableProperty]
    private bool _isSidebarCollapsed;

    [ObservableProperty]
    private GridLength _sidebarWidth = new(200);

    public XmlLanguage Language => _localization.Language;

    public UITheme Theme => _config.Config.General.UITheme;

    public bool IsDarkTheme => AppTheme.ResolveIsDark(Theme);

    public SymbolRegular ThemeIcon => IsDarkTheme
        ? SymbolRegular.WeatherSunny24
        : SymbolRegular.WeatherMoon24;

    public string ThemeTooltip => IsDarkTheme
        ? _localization.Get("UI.Shell.ThemeToWarm")
        : _localization.Get("UI.Shell.ThemeToDark");

    public MainWindowViewModel(UILocalization localization, ShellUpdates updates, IConfigService config)
    {
        _localization = localization;
        _config = config;
        Updates = updates;
        _localization.Changed += (_, _) => RefreshText();
    }

    private void RefreshText()
    {
        OnPropertyChanged(nameof(Language));
        NotifyThemeChanged();
        NotifyPageTextChanged();
    }

    internal void SetPageText(string titleKey, string? subtitleKey)
    {
        _pageTitleKey = titleKey;
        _pageSubtitleKey = subtitleKey;
        NotifyPageTextChanged();
    }

    private void NotifyPageTextChanged()
    {
        OnPropertyChanged(nameof(CurrentPageTitle));
        OnPropertyChanged(nameof(CurrentPageSubtitle));
    }

    [RelayCommand]
    private void CycleTheme()
    {
        var next = IsDarkTheme ? UITheme.Warm : UITheme.Dark;

        try
        {
            _config.Update(current => current with
            {
                General = current.General with { UITheme = next }
            });
            if (Application.Current is { } app)
                AppTheme.Apply(app, next);
            NotifyThemeChanged();
        }
        catch
        {
            // Keep current theme if config write fails
        }
    }

    public void NotifyThemeChanged()
    {
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(ThemeIcon));
        OnPropertyChanged(nameof(ThemeTooltip));
    }

    public void RequestNavigate(string key)
    {
        if (!string.IsNullOrWhiteSpace(key))
            NavigationRequested?.Invoke(this, key);
    }

    public void UpdateAutoCollapseForWidth(double windowWidth)
    {
        bool shouldCollapse = windowWidth < 1024;
        if (IsSidebarCollapsed != shouldCollapse)
        {
            IsSidebarCollapsed = shouldCollapse;
            SidebarWidth = new GridLength(shouldCollapse ? 64 : 200);
        }
    }
}
