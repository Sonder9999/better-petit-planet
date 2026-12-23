using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterPetitPlanet.App.Pages;
using BetterPetitPlanet.App.Windows;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Automation.Modules.Backpack;
using BetterPetitPlanet.Automation.Modules.BlueprintGuide;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Runtime;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.App.Infrastructure;

/// <summary>
/// Coordinates click-through, capture-excluded in-game floating HUD overlays across
/// AutoFishing (fixed + coast/inland patrol), live Navigation path-planning radar,
/// MapScanner, and BackpackScanner. Zero timers run when idle.
/// </summary>
public sealed class LiveOverlayCoordinator : IDisposable
{
    private readonly LiveOverlayHudAdapters _adapters;
    private ModuleStatus? _projectedStatus;
    private System.Drawing.Size _projectedSize;
    private LiveOverlayHudState? _hud;
    private BackpackScanProgress? _backpackProgress;
    private readonly IAutomationHost _host;
    private readonly IGameWindowMonitor _windows;
    private readonly IConfigService _config;
    private readonly UILocalization _text;
    private readonly INavigationService? _navigation;
    private readonly IIslandCacheSession? _cache;
    private readonly Dictionary<string, ModuleStatus> _activeModules = new(StringComparer.Ordinal);
    private LiveAutomationOverlayWindow? _automationWindow;
    private BackpackLiveOverlayWindow? _backpackWindow;
    private NavMiniOverlayWindow? _navRadarWindow;
    private DispatcherTimer? _alignTimer;
    private NavigationLiveSnapshot? _latestNav;
    private BitmapSource? _navBaseMap;
    private INavGridProvider? _renderedGrid;
    private Guid? _renderedRevisionId;
    private MinimapBaseLayer _renderedBaseLayer;
    private string? _renderedAtlasPath;
    private bool _rendering;
    private bool _backpackActive;
    private volatile bool _disposed;

    public LiveOverlayCoordinator(
        IAutomationHost host,
        IGameWindowMonitor windows,
        IConfigService config,
        UILocalization text,
        INavigationService? navigation = null,
        IIslandCacheSession? cache = null)
    {
        _host = host;
        _windows = windows;
        _config = config;
        _text = text;
        _adapters = new(text);
        _text.Changed += OnLocaleChanged;
        _navigation = navigation;
        _cache = cache;
        _host.StatusChanged += OnModuleStatusChanged;
        if (_navigation is not null)
        {
            _navigation.SnapshotUpdated += OnNavigationSnapshotUpdated;
            _latestNav = _navigation.LatestSnapshot;
        }
        if (_cache is not null)
            _cache.Changed += OnCacheChanged;
        if (_latestNav is { IsActive: true } || (_config.Config.Minimap.ShowFloatingHUD && _cache?.Current is not null))
            RefreshEnabled();
    }

    private void OnCacheChanged(IslandCacheState state) => RunOnUi(SyncWindows);

    public void RefreshEnabled() => RunOnUi(SyncWindows);

    private void OnLocaleChanged(object? sender, EventArgs e) => RunOnUi(() =>
    {
        _projectedStatus = null;
        SyncWindows();
    });

    public void BeginBackpackScan() => RunOnUi(() =>
    {
        if (_disposed) return;
        _backpackActive = true;
        _backpackProgress = null;
        _backpackWindow?.ResetSession();
        SyncWindows();
    });

    public void UpdateBackpackProgress(BackpackScanProgress progress) => RunOnUi(() =>
    {
        if (_disposed || !_backpackActive) return;
        _backpackProgress = progress;
        _backpackWindow?.UpdateProgress(progress);
        SyncWindows();
    });

    public void EndBackpackScan() => RunOnUi(() =>
    {
        _backpackActive = false;
        _backpackProgress = null;
        SyncWindows();
    });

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

    private void OnNavigationSnapshotUpdated(NavigationLiveSnapshot snapshot)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            // Posted notifications from concurrent sessions can reach the dispatcher out of order.
            _latestNav = _navigation?.LatestSnapshot ?? snapshot;
            SyncWindows();
        });
    }

    private async void RefreshNavBaseMap(bool navigating)
    {
        var grid = navigating ? _latestNav?.RadarGrid : null;
        var revision = _cache?.Current;
        var layer = _config.Config.Minimap.BaseLayer;
        string? atlasPath = layer != MinimapBaseLayer.Cache && revision?.Atlas is { } atlas && File.Exists(atlas.ImagePath)
            ? atlas.ImagePath
            : null;
        Guid? revisionId = revision?.RevisionId;

        if (ReferenceEquals(grid, _renderedGrid) &&
            revisionId == _renderedRevisionId &&
            layer == _renderedBaseLayer &&
            string.Equals(atlasPath, _renderedAtlasPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _navBaseMap = null;
        if (_rendering || (grid is null && revision is null)) return;
        _renderedGrid = grid;
        _renderedRevisionId = revisionId;
        _renderedBaseLayer = layer;
        _renderedAtlasPath = atlasPath;
        _rendering = true;
        try
        {
            var bmp = await Task.Run(() =>
            {
                BitmapSource cacheImage;
                if (grid is not null)
                {
                    var rendered = NavigationRadarRenderer.RenderBaseMap(grid, 640);
                    cacheImage = BitmapSource.Create(rendered.Width, rendered.Height, 96, 96,
                        PixelFormats.Bgra32, null, rendered.BgraPixels, rendered.Stride);
                    cacheImage.Freeze();
                }
                else
                {
                    cacheImage = IslandCacheMapRenderer.Render(
                        revision!.FusedTerrain,
                        revision.Diagnostics,
                        BlueprintLayerFilter.DeltaOverview,
                        new IslandCacheOverlayOptions(ShowFishingSpots: true, ShowTrees: true, ShowWaterBodyBoxes: false));
                }

                return atlasPath is not null
                    ? IslandCachePageViewModel.ComposeAtlasPreview(cacheImage, atlasPath, layer == MinimapBaseLayer.Hybrid)
                    : cacheImage;
            });
            if (!_disposed && ReferenceEquals(_renderedGrid, grid) && _renderedRevisionId == revisionId && _renderedBaseLayer == layer)
            {
                _navBaseMap = bmp;
                _navRadarWindow?.UpdateState(_latestNav, _navBaseMap,
                    _config.Config.Minimap.ViewMode == MinimapViewMode.FollowPlayer);
            }
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Radar base map failed: {0}", error.GetType().Name);
        }
        finally { _rendering = false; }
    }

    private void ReconcileActiveModules()
    {
        var live = _host.GetStatuses();
        if (live.IsDefaultOrEmpty)
            return;

        foreach (var status in live)
        {
            if (status.IsActive)
                _activeModules[status.ModuleId] = status;
            else
                _activeModules.Remove(status.ModuleId);
        }
    }

    private void SyncWindows()
    {
        if (_disposed) return;
        ReconcileActiveModules();
        bool navigating = _latestNav is { IsActive: true };
        var minimap = _config.Config.Minimap;
        bool showStandaloneMinimap = minimap.ShowFloatingHUD && _cache?.Current is not null;
        bool showNavRadar = navigating || showStandaloneMinimap;
        if (!showNavRadar) ClearBaseMap();
        if (!_config.Config.General.EnableLiveOverlay ||
            (!_backpackActive && _activeModules.Count == 0 && !showNavRadar))
        {
            CloseWindows();
            return;
        }

        // Keep polling while active even if the game started in the background.
        EnsureAlignTimer();
        var win = _windows.GetSnapshot();
        var client = win.ClientScreenRect;
        if (!win.HasWindow || !win.IsForeground || win.IsMinimized || client.Width < 320 || client.Height < 200)
        {
            _automationWindow?.HideSmooth();
            _navRadarWindow?.HideSmooth();
            _backpackWindow?.HideSmooth();
            return;
        }

        if (_backpackActive)
        {
            _automationWindow?.HideSmooth();
            _navRadarWindow?.HideSmooth();
            if (_backpackWindow is null)
            {
                _backpackWindow = new BackpackLiveOverlayWindow(_text);
                if (_backpackProgress is not null) _backpackWindow.UpdateProgress(_backpackProgress);
            }
            _backpackWindow.AlignToPhysicalClient(client);
            _backpackWindow.ShowSmooth();
            return;
        }
        _backpackWindow?.HideSmooth();

        var primary = _adapters.SelectPrimary(_activeModules);
        if (primary is not null)
        {
            _automationWindow ??= new LiveAutomationOverlayWindow();
            _automationWindow.AlignToPhysicalClient(client);
            if (!ReferenceEquals(primary, _projectedStatus) || client.Size != _projectedSize)
            {
                _hud = _adapters.Project(primary, client.Size);
                _projectedStatus = primary;
                _projectedSize = client.Size;
                _automationWindow.UpdateState(_hud);
            }
            _automationWindow.ShowSmooth();
        }
        else
        {
            _projectedStatus = null;
            _hud = null;
            _automationWindow?.HideSmooth();
        }

        if (showNavRadar)
        {
            RefreshNavBaseMap(navigating);
            if (_navRadarWindow is null)
            {
                _navRadarWindow = new NavMiniOverlayWindow(_text);
                _navRadarWindow.PositionChanged += SaveRadarPosition;
            }
            var options = _config.Config.General;
            _navRadarWindow.Radar.Opacity = Math.Clamp(minimap.HUDOpacity, 0.35, 1.0);
            _navRadarWindow.DockAtBottomLeft(client, NavMiniOverlayWindow.BottomReservedDip(_hud),
                options.RadarXRatio, options.RadarYRatio);
            _navRadarWindow.UpdateState(navigating ? _latestNav : null, _navBaseMap,
                followPlayerZoom: navigating && minimap.ViewMode == MinimapViewMode.FollowPlayer);
            _navRadarWindow.ShowSmooth();
        }
        else
        {
            _navRadarWindow?.HideSmooth();
        }
    }

    private void SaveRadarPosition(double? x, double? y)
    {
        try
        {
            _config.Update(c => c with { General = c.General with { RadarXRatio = x, RadarYRatio = y } });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save radar position: {0}", error.Message);
        }
        SyncWindows();
    }

    private void EnsureAlignTimer()
    {
        if (_alignTimer is not null) return;
        _alignTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _alignTimer.Tick += OnAlignTick;
        _alignTimer.Start();
    }

    private void OnAlignTick(object? sender, EventArgs e) => SyncWindows();

    private void CloseWindows()
    {
        if (_alignTimer is not null)
        {
            _alignTimer.Stop();
            _alignTimer.Tick -= OnAlignTick;
            _alignTimer = null;
        }
        _automationWindow?.Close();
        _backpackWindow?.Close();
        if (_navRadarWindow is not null)
        {
            _navRadarWindow.PositionChanged -= SaveRadarPosition;
            _navRadarWindow.Close();
        }
        _automationWindow = null;
        _backpackWindow = null;
        _navRadarWindow = null;
        _projectedStatus = null;
        _hud = null;
        if (_disposed) ClearBaseMap();
    }

    private void ClearBaseMap()
    {
        if (_renderedGrid is not null || _renderedRevisionId is not null)
            _navRadarWindow?.UpdateState(null, null);
        _navBaseMap = null;
        _renderedGrid = null;
        _renderedRevisionId = null;
        _renderedAtlasPath = null;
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
        _text.Changed -= OnLocaleChanged;
        _host.StatusChanged -= OnModuleStatusChanged;
        if (_navigation is not null) _navigation.SnapshotUpdated -= OnNavigationSnapshotUpdated;
        if (_cache is not null) _cache.Changed -= OnCacheChanged;
        RunOnUi(() =>
        {
            CloseWindows();
            _activeModules.Clear();
            _latestNav = null;
            _backpackProgress = null;
        });
    }
}
