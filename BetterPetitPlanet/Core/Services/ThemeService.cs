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

        // Boost Light/Dark secondary & tertiary text contrast across the entire app
        SetBrush(resources, "TextFillColorPrimaryBrush", isDark ? "#F8FAFC" : "#0F172A");
        SetBrush(resources, "TextFillColorSecondaryBrush", isDark ? "#CBD5E1" : "#334155");
        SetBrush(resources, "TextFillColorTertiaryBrush", isDark ? "#94A3B8" : "#475569");

        SetBrush(resources, "BppSurfaceCardBrush", isDark ? "#161B22" : "#FFFFFF");
        SetBrush(resources, "BppSurfaceElevatedBrush", isDark ? "#1F242C" : "#F5F7FA");
        SetBrush(resources, "BppBorderSubtleBrush", isDark ? "#2D333B" : "#E2E8F0");
        SetBrush(resources, "BppPreviewBgBrush", isDark ? "#0D1117" : "#111827");

        SetBrush(resources, "BppSkyBrush", isDark ? "#60C5F7" : "#0369A1");
        SetBrush(resources, "BppSkyTintBrush", isDark ? "#1E38BDF8" : "#140369A1");

        SetBrush(resources, "BppGoldBrush", isDark ? "#EAB308" : "#A16207");
        SetBrush(resources, "BppGoldTintBrush", isDark ? "#1CEAB308" : "#14A16207");

        SetBrush(resources, "BppGreenBrush", isDark ? "#4ADE80" : "#15803D");
        SetBrush(resources, "BppGreenTintBrush", isDark ? "#1C34D399" : "#1415803D");

        SetBrush(resources, "BppPurpleBrush", isDark ? "#C084FC" : "#6D28D9");
        SetBrush(resources, "BppPurpleTintBrush", isDark ? "#1EC084FC" : "#146D28D9");

        SetBrush(resources, "BppAmberBrush", isDark ? "#FBBF24" : "#B45309");
        SetBrush(resources, "BppAmberTintBrush", isDark ? "#1CF59E0B" : "#14B45309");

        SetBrush(resources, "BppRedBrush", isDark ? "#FB7185" : "#BE123C");
        SetBrush(resources, "BppRedTintBrush", isDark ? "#1CF43F5E" : "#14BE123C");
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
