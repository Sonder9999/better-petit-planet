using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Config;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.Core.Services;

public sealed class ThemeService : IThemeService
{
    private readonly IConfigService _configService;
    private DispatcherTimer? _scheduleTimer;
    private bool _initialized;

    public ApplicationTheme CurrentEffectiveTheme { get; private set; } = ApplicationTheme.Dark;
    public string CurrentThemeMode { get; private set; } = "Dark";
    public bool AutoSwitchByTime { get; private set; }
    public string CurrentBackdrop { get; private set; } = "Mica";

    public string EffectiveThemeDisplayLabel => CurrentThemeMode switch
    {
        "Auto" when AutoSwitchByTime => CurrentEffectiveTheme == ApplicationTheme.Dark ? "按时段自动 · 当前深色" : "按时段自动 · 当前浅色",
        "Auto" => CurrentEffectiveTheme == ApplicationTheme.Dark ? "跟随系统 · 当前深色" : "跟随系统 · 当前浅色",
        "Light" => "浅色 Fluent",
        _ => "深色 Fluent"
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
        CurrentThemeMode = string.IsNullOrWhiteSpace(themeMode) ? "Dark" : themeMode;
        AutoSwitchByTime = autoSwitchByTime;
        CurrentBackdrop = string.IsNullOrWhiteSpace(backdrop) ? "Mica" : backdrop;

        var targetTheme = ResolveEffectiveTheme(CurrentThemeMode, AutoSwitchByTime);
        var targetBackdrop = ParseBackdrop(CurrentBackdrop);

        void ApplyOnUi()
        {
            ApplicationThemeManager.Apply(targetTheme, targetBackdrop, updateAccent: true);
            UpdateSemanticBrushes(targetTheme);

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
            "Light" => ApplicationTheme.Light,
            "Dark" => ApplicationTheme.Dark,
            "Auto" => IsSystemLightTheme() ? ApplicationTheme.Light : ApplicationTheme.Dark,
            _ => ApplicationTheme.Dark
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
            return false;
        }
    }

    private static WindowBackdropType ParseBackdrop(string backdrop) => backdrop switch
    {
        "Acrylic" => WindowBackdropType.Acrylic,
        "None" => WindowBackdropType.None,
        _ => WindowBackdropType.Mica
    };

    private static void UpdateSemanticBrushes(ApplicationTheme theme)
    {
        var resources = Application.Current?.Resources;
        if (resources == null) return;

        bool isDark = theme == ApplicationTheme.Dark;

        SetBrush(resources, "BppSurfaceCardBrush", isDark ? "#161B22" : "#FFFFFF");
        SetBrush(resources, "BppSurfaceElevatedBrush", isDark ? "#21262D" : "#F3F6FA");
        SetBrush(resources, "BppBorderSubtleBrush", isDark ? "#30363D" : "#D8E0EA");
        SetBrush(resources, "BppPreviewBgBrush", isDark ? "#0B0F19" : "#111827");

        SetBrush(resources, "BppSkyBrush", isDark ? "#38BDF8" : "#0284C7");
        SetBrush(resources, "BppSkyTintBrush", isDark ? "#2238BDF8" : "#1A0284C7");

        SetBrush(resources, "BppGoldBrush", isDark ? "#FFB900" : "#B45309");
        SetBrush(resources, "BppGoldTintBrush", isDark ? "#24FFB900" : "#1FB45309");

        SetBrush(resources, "BppGreenBrush", isDark ? "#34D399" : "#059669");
        SetBrush(resources, "BppGreenTintBrush", isDark ? "#2234D399" : "#1A059669");

        SetBrush(resources, "BppPurpleBrush", isDark ? "#C084FC" : "#7C3AED");
        SetBrush(resources, "BppPurpleTintBrush", isDark ? "#26C084FC" : "#1A7C3AED");

        SetBrush(resources, "BppAmberBrush", isDark ? "#F59E0B" : "#D97706");
        SetBrush(resources, "BppAmberTintBrush", isDark ? "#24F59E0B" : "#1AD97706");

        SetBrush(resources, "BppRedBrush", isDark ? "#F43F5E" : "#DC2626");
        SetBrush(resources, "BppRedTintBrush", isDark ? "#24F43F5E" : "#1ADC2626");
    }

    private static void SetBrush(ResourceDictionary resources, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _scheduleTimer?.Stop();
    }
}
