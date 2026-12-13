namespace BetterPetitPlanet.Core.Config;

public sealed class ChildSessionConfig
{
    public int DesktopWidth { get; set; } = 1920;
    public int DesktopHeight { get; set; } = 1080;
    public bool AutoLaunchChildApp { get; set; } = true;
    public bool AutoLaunchGame { get; set; }
    public bool AutoCleanStartupApps { get; set; } = true;
    public bool WatchModeEnabled { get; set; } = true;
    public bool AudioMuted { get; set; } = true;
    public bool TopmostEnabled { get; set; }
    public bool SmartSizingEnabled { get; set; } = true;
    public bool KeepAspectRatio { get; set; } = true;
    public bool SendSystemShortcutsToRemote { get; set; }
    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;
    public double WindowWidth { get; set; } = 960;
    public double WindowHeight { get; set; } = 576;
    public double PatrolDistance { get; set; } = 5;
}
