using System;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Config;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.Core.Services;

public sealed class ThemeService : IThemeService
{
    private const string WarmThemeUri = "pack://application:,,,/Resources/PetitWarmTheme.xaml";
    private const string DarkThemeUri = "pack://application:,,,/Resources/PetitDarkTheme.xaml";

    private readonly IConfigService _configService;
    private DispatcherTimer? _scheduleTimer;
    private bool _initialized;

    public ApplicationTheme CurrentEffectiveTheme { get; private set; } = ApplicationTheme.Light;
    public string CurrentThemeMode { get; private set; } = "Light";
    public bool AutoSwitchByTime { get; private set; }
    public string CurrentBackdrop { get; private set; } = "None";

    public string EffectiveThemeDisplayLabel => CurrentThemeMode switch
    {
        "Auto" when AutoSwitchByTime => CurrentEffectiveTheme == ApplicationTheme.Dark ? "昼夜自动 · 深可可暗色" : "昼夜自动 · 暖色浅色",
        "Auto" => CurrentEffectiveTheme == ApplicationTheme.Dark ? "跟随系统 · 深可可暗色" : "跟随系统 · 暖色浅色",
        "Dark" => "深可可暗色",
        _ => "暖色浅色"
    };

    public event EventHandler<ApplicationTheme>? ThemeChanged;

    public ThemeService(IConfigService configService)
    {
        _configService = configService;
    }

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _scheduleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(1)
        };
        _scheduleTimer.Tick += (_, _) =>
        {
            if (AutoSwitchByTime)
            {
                ApplyTheme(CurrentThemeMode, AutoSwitchByTime, CurrentBackdrop);
            }
        };
        _scheduleTimer.Start();

        var general = _configService.Config.General;
        ApplyTheme(general.ThemeMode, general.AutoSwitchThemeByTime, general.WindowBackdrop);
    }

    public void ApplyTheme(string themeMode, bool autoSwitchByTime, string backdrop)
    {
        CurrentThemeMode = string.IsNullOrWhiteSpace(themeMode) ? "Light" : themeMode;
        AutoSwitchByTime = autoSwitchByTime;
        CurrentBackdrop = string.IsNullOrWhiteSpace(backdrop) ? "None" : backdrop;

        var targetTheme = ResolveEffectiveTheme(CurrentThemeMode, AutoSwitchByTime);
        var targetBackdrop = ParseBackdrop(CurrentBackdrop);

        void ApplyOnUi()
        {
            ApplicationThemeManager.Apply(targetTheme, targetBackdrop, updateAccent: false);
            SwapPetitThemeDictionary(targetTheme);

            if (Application.Current?.MainWindow is FluentWindow fluentWindow)
            {
                fluentWindow.WindowBackdropType = targetBackdrop;
            }

            CurrentEffectiveTheme = targetTheme;
            ThemeChanged?.Invoke(this, targetTheme);
        }

        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(ApplyOnUi);
        }
        else
        {
            ApplyOnUi();
        }
    }

    public void ApplyWindowBackdrop(FluentWindow window)
    {
        window.WindowBackdropType = ParseBackdrop(CurrentBackdrop);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && CurrentThemeMode == "Auto" && !AutoSwitchByTime)
        {
            ApplyTheme(CurrentThemeMode, AutoSwitchByTime, CurrentBackdrop);
        }
    }

    private static ApplicationTheme ResolveEffectiveTheme(string mode, bool autoByTime)
    {
        if (autoByTime)
        {
            int hour = DateTime.Now.Hour;
            return hour is >= 7 and < 19 ? ApplicationTheme.Light : ApplicationTheme.Dark;
        }

        return mode switch
        {
            "Dark" => ApplicationTheme.Dark,
            "Light" => ApplicationTheme.Light,
            "Auto" => IsSystemLightTheme() ? ApplicationTheme.Light : ApplicationTheme.Dark,
            _ => ApplicationTheme.Light
        };
    }

    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int intVal && intVal != 0;
        }
        catch
        {
            return true;
        }
    }

    private static WindowBackdropType ParseBackdrop(string backdrop) => backdrop switch
    {
        "Acrylic" => WindowBackdropType.Acrylic,
        "Mica" => WindowBackdropType.Mica,
        _ => WindowBackdropType.None
    };

    private static void SwapPetitThemeDictionary(ApplicationTheme theme)
    {
        var merged = Application.Current?.Resources?.MergedDictionaries;
        if (merged == null) return;

        string targetUri = theme == ApplicationTheme.Dark ? DarkThemeUri : WarmThemeUri;
        var existing = merged.FirstOrDefault(d =>
            d.Source != null &&
            (d.Source.OriginalString.EndsWith("PetitWarmTheme.xaml", StringComparison.OrdinalIgnoreCase)
             || d.Source.OriginalString.EndsWith("PetitDarkTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var replacement = new ResourceDictionary { Source = new Uri(targetUri, UriKind.Absolute) };

        if (existing != null)
        {
            int index = merged.IndexOf(existing);
            merged[index] = replacement;
        }
        else
        {
            merged.Add(replacement);
        }
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _scheduleTimer?.Stop();
    }
}
