using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.App.Windows;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.AutoFishing;
using BetterPetitPlanet.Automation.Modules.Backpack;
using BetterPetitPlanet.Automation.Modules.MapScanner;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.App.Infrastructure;

/// <summary>
/// Coordinates click-through, capture-excluded in-game floating HUD overlays across
/// AutoFishing (fixed + coast/inland patrol), MapScanner, and BackpackScanner.
/// Zero timers run when no automation module or backpack scan is active.
/// </summary>
public sealed class LiveOverlayCoordinator : IDisposable
{
    private static readonly Color Emerald = Color.FromRgb(52, 211, 153);
    private static readonly Color Gold = Color.FromRgb(244, 200, 93);
    private static readonly Color Sky = Color.FromRgb(56, 189, 248);
    private static readonly Color Amber = Color.FromRgb(251, 146, 60);
    private static readonly Color Coral = Color.FromRgb(248, 113, 113);

    private readonly IAutomationHost _host;
    private readonly IGameWindowMonitor _windows;
    private readonly IConfigService _config;
    private readonly UILocalization _text;
    private readonly Dictionary<string, ModuleStatus> _activeModules = new(StringComparer.Ordinal);
    private LiveAutomationOverlayWindow? _automationWindow;
    private BackpackLiveOverlayWindow? _backpackWindow;
    private DispatcherTimer? _alignTimer;
    private bool _backpackActive;
    private bool _disposed;

    public LiveOverlayCoordinator(IAutomationHost host, IGameWindowMonitor windows, IConfigService config, UILocalization text)
    {
        _host = host;
        _windows = windows;
        _config = config;
        _text = text;
        _host.StatusChanged += OnModuleStatusChanged;
    }

    public void RefreshEnabled()
    {
        RunOnUi(() =>
        {
            if (!_config.Config.General.EnableLiveOverlay)
            {
                _automationWindow?.HideSmooth();
                _backpackWindow?.HideSmooth();
                StopAlignTimer();
            }
            else
            {
                SyncWindows();
            }
        });
    }

    public void BeginBackpackScan()
    {
        RunOnUi(() =>
        {
            if (_disposed || !_config.Config.General.EnableLiveOverlay) return;
            _backpackActive = true;
            _backpackWindow ??= new BackpackLiveOverlayWindow(_text);
            _backpackWindow.ResetSession();
            EnsureAlignTimer();
            SyncWindows();
        });
    }

    public void UpdateBackpackProgress(BackpackScanProgress progress)
    {
        RunOnUi(() =>
        {
            if (_disposed || !_backpackActive || _backpackWindow is null) return;
            _backpackWindow.UpdateProgress(progress);
            SyncWindows();
        });
    }

    public void EndBackpackScan()
    {
        RunOnUi(() =>
        {
            _backpackActive = false;
            _backpackWindow?.HideSmooth();
            UpdateTimerNeed();
        });
    }

    private void OnModuleStatusChanged(object? sender, ModuleStatus status)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            if (status.IsActive)
                _activeModules[status.ModuleId] = status;
            else
                _activeModules.Remove(status.ModuleId);
            SyncWindows();
        });
    }

    private void SyncWindows()
    {
        if (_disposed || !_config.Config.General.EnableLiveOverlay)
            return;

        var win = _windows.GetSnapshot();
        bool showGame = win.HasWindow && !win.IsMinimized && win.ClientScreenRect.Width >= 320 && win.ClientScreenRect.Height >= 200;

        if (_backpackActive)
        {
            _automationWindow?.HideSmooth();
            if (showGame && _backpackWindow is not null)
            {
                _backpackWindow.AlignToPhysicalClient(win.ClientScreenRect);
                if (!_backpackWindow.IsVisible) _backpackWindow.ShowSmooth();
            }
            else
            {
                _backpackWindow?.HideSmooth();
            }
            EnsureAlignTimer();
            return;
        }

        var primary = SelectPrimaryModule();
        if (primary is null || !showGame)
        {
            _automationWindow?.HideSmooth();
            UpdateTimerNeed();
            return;
        }

        _automationWindow ??= new LiveAutomationOverlayWindow();
        _automationWindow.AlignToPhysicalClient(win.ClientScreenRect);
        _automationWindow.UpdateState(BuildHudState(primary, win.ClientScreenRect));
        if (!_automationWindow.IsVisible) _automationWindow.ShowSmooth();
        EnsureAlignTimer();
    }

    private ModuleStatus? SelectPrimaryModule()
    {
        if (_activeModules.TryGetValue(AutoFishingModule.Id, out var fishing)) return fishing;
        if (_activeModules.TryGetValue("map-scanner", out var map)) return map;
        return _activeModules.Values.FirstOrDefault();
    }

    private LiveOverlayHudState BuildHudState(ModuleStatus status, System.Drawing.Rectangle client)
    {
        string stopHint = _text.Get("UI.Overlay.StopHint");
        if (status.ModuleId == AutoFishingModule.Id && status.Telemetry is FishingTelemetry ft)
        {
            string title = ft.PatrolMode == FishingPatrolMode.Fixed
                ? _text.Get("UI.Page.AutoFishing")
                : _text.Get($"UI.Fishing.Patrol.Mode.{ft.PatrolMode}");
            string primary = ft.PatrolMode != FishingPatrolMode.Fixed && ft.PatrolPhase != FishingPatrolPhase.FishingStop
                ? _text.Get($"UI.Fishing.Patrol.Phase.{ft.PatrolPhase}")
                : _text.Get($"UI.Fishing.Stage.{ft.Stage}");
            string? secondary = ft.PatrolMode != FishingPatrolMode.Fixed && ft.PatrolTotalStops > 0
                ? _text.Get("UI.Overlay.Fishing.PatrolMeta",
                    ("loop", Math.Max(1, ft.PatrolLoop)),
                    ("stop", ft.PatrolStopIndex),
                    ("total", ft.PatrolTotalStops),
                    ("caught", ft.PatrolCaughtCount))
                : null;
            var accent = ft.Code == FishingStatusCode.PausedOutOfFood ? Amber
                : ft.Stage is FishingStage.Hooking or FishingStage.Reeling ? Emerald
                : ft.PatrolPhase is FishingPatrolPhase.Moving or FishingPatrolPhase.AligningWaterline ? Sky
                : Gold;
            return new(title, primary, secondary, stopHint, accent, ConvertFishingBoxes(ft, client));
        }

        if (status.ModuleId == "map-scanner" && status.Telemetry is MapScannerTelemetry mt)
        {
            string title = _text.Get("UI.Page.MapScanner");
            string primary = _text.Get($"UI.Map.Stage.{mt.Stage}");
            string? secondary = mt.CapturedTiles > 0
                ? _text.Get("UI.Map.TileProgress", ("count", mt.CapturedTiles), ("row", mt.CurrentRow + 1), ("column", mt.CurrentCol + 1))
                : null;
            return new(title, primary, secondary, stopHint, Gold, []);
        }

        string fallbackTitle = _text.Get(status.LocalizationKey);
        string fallbackStatus = _text.Get($"UI.ModuleStatus.{status.Code}");
        return new(fallbackTitle, fallbackStatus, null, stopHint, Sky, []);
    }

    private IReadOnlyList<LiveOverlayBox> ConvertFishingBoxes(FishingTelemetry ft, System.Drawing.Rectangle client)
    {
        if (ft.Boxes.IsDefaultOrEmpty || client.Width <= 0 || client.Height <= 0)
            return [];
        var list = new List<LiveOverlayBox>(ft.Boxes.Length);
        foreach (var b in ft.Boxes)
        {
            if (b.ClientBounds.Width <= 0 || b.ClientBounds.Height <= 0) continue;
            var (accent, dashed, label) = b.Kind switch
            {
                FishingOverlayKind.Shadow => (b.Shadow == ShadowType.GoldenShadow ? Gold : Sky, false,
                    b.Confidence > 0 ? $"{_text.Get("UI.Overlay.Fishing.Shadow")} {b.Confidence:P0}" : _text.Get("UI.Overlay.Fishing.Shadow")),
                FishingOverlayKind.AimRingSolid => (Emerald, false, _text.Get("UI.Overlay.Fishing.Locked")),
                FishingOverlayKind.AimRingDashed => (Amber, true, _text.Get("UI.Overlay.Fishing.Aiming")),
                FishingOverlayKind.AimRingInvalid => (Coral, true, ""),
                FishingOverlayKind.WaterHook => (Emerald, false, _text.Get("UI.Overlay.Fishing.Bite")),
                FishingOverlayKind.Line => (Gold, false, ""),
                _ => (Sky, true, "")
            };
            list.Add(new LiveOverlayBox(
                b.ClientBounds.X / (double)client.Width,
                b.ClientBounds.Y / (double)client.Height,
                b.ClientBounds.Width / (double)client.Width,
                b.ClientBounds.Height / (double)client.Height,
                label, accent, dashed));
        }
        return list;
    }

    private void EnsureAlignTimer()
    {
        if (_alignTimer is null)
        {
            _alignTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
            _alignTimer.Tick += (_, _) => SyncWindows();
        }
        if (!_alignTimer.IsEnabled) _alignTimer.Start();
    }

    private void UpdateTimerNeed()
    {
        if (!_backpackActive && _activeModules.Count == 0)
            StopAlignTimer();
    }

    private void StopAlignTimer()
    {
        if (_alignTimer is { IsEnabled: true }) _alignTimer.Stop();
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.StatusChanged -= OnModuleStatusChanged;
        RunOnUi(() =>
        {
            StopAlignTimer();
            _automationWindow?.Close();
            _backpackWindow?.Close();
            _automationWindow = null;
            _backpackWindow = null;
        });
    }
}
