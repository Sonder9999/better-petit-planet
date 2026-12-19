using System.Windows;
using BetterPetitPlanet.Core.Config;
using Microsoft.Win32;
using Wpf.Ui.Appearance;

namespace BetterPetitPlanet.App.Infrastructure;

public static class AppTheme
{
    private const string WarmUri = "pack://application:,,,/BetterPetitPlanet.App;component/Resources/PetitWarmTheme.xaml";
    private const string DarkUri = "pack://application:,,,/BetterPetitPlanet.App;component/Resources/PetitDarkTheme.xaml";
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static Application? _attachedApp;
    private static UITheme _configuredTheme = UITheme.Warm;
    private static bool _listeningSystemTheme;

    public static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool ResolveIsDark(UITheme theme) => theme switch
    {
        UITheme.Dark => true,
        UITheme.Auto => IsSystemDarkTheme(),
        _ => false
    };

    public static void Apply(Application app, UITheme theme)
    {
        _attachedApp = app;
        _configuredTheme = theme;
        UpdateSystemListener(theme == UITheme.Auto);

        bool isDark = ResolveIsDark(theme);

        try
        {
            ApplicationThemeManager.Apply(
                isDark ? ApplicationTheme.Dark : ApplicationTheme.Light,
                Wpf.Ui.Controls.WindowBackdropType.None,
                updateAccent: false);
        }
        catch
        {
            // Ignore during early startup before window handle exists
        }

        var targetUri = new Uri(isDark ? DarkUri : WarmUri, UriKind.Absolute);
        var dictionaries = app.Resources.MergedDictionaries;
        int existingIndex = -1;
        for (int i = 0; i < dictionaries.Count; i++)
        {
            var src = dictionaries[i].Source?.OriginalString;
            if (src is not null &&
                (src.Contains("PetitWarmTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                 src.Contains("PetitDarkTheme.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                existingIndex = i;
                break;
            }
        }

        var nextDict = new ResourceDictionary { Source = targetUri };
        if (existingIndex >= 0)
            dictionaries[existingIndex] = nextDict;
        else
            dictionaries.Add(nextDict);
    }

    public static void Detach()
    {
        UpdateSystemListener(false);
        _attachedApp = null;
    }

    private static void UpdateSystemListener(bool listen)
    {
        if (listen == _listeningSystemTheme)
            return;

        if (listen)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _listeningSystemTheme = true;
        }
        else
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _listeningSystemTheme = false;
        }
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General || _configuredTheme != UITheme.Auto)
            return;

        var app = _attachedApp;
        if (app is null)
            return;

        _ = app.Dispatcher.BeginInvoke(() =>
        {
            if (_configuredTheme == UITheme.Auto && _attachedApp is { } current)
                Apply(current, UITheme.Auto);
        });
    }
}
