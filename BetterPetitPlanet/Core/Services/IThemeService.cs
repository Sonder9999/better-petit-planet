using System;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace BetterPetitPlanet.Core.Services;

public interface IThemeService : IDisposable
{
    ApplicationTheme CurrentEffectiveTheme { get; }
    string CurrentThemeMode { get; }
    bool AutoSwitchByTime { get; }
    string CurrentBackdrop { get; }
    string EffectiveThemeDisplayLabel { get; }

    event EventHandler<ApplicationTheme>? ThemeChanged;

    void Initialize();
    void ApplyTheme(string themeMode, bool autoSwitchByTime, string backdrop);
    void ApplyWindowBackdrop(FluentWindow window);
}
