using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.View.Windows;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Coordinates the optional in-game bottom-left mini radar overlay for Navigation V2.
/// Renders the real aligned scanned Atlas or Island Cache terrain map underneath the live route &amp; pose.
/// Completely idle when disabled or when no live navigation run is active.
/// </summary>
public sealed class NavLiveOverlayCoordinator : IDisposable
{
    private readonly NavRunCoordinator _coordinator;
    private readonly GameWindowTracker _windowTracker;
    private readonly IIslandCacheSessionService? _cache;
    private DispatcherTimer? _timer;
    private NavMiniOverlayWindow? _window;
    private volatile MinimapSnapshot? _latestMinimap;
    private volatile NavRunSnapshot? _latestRun;
    private volatile BitmapSource? _baseMap;
    private volatile string _baseMapLabel = string.Empty;
    private bool _enabled = true;
    private bool _followPlayerZoom = true;
    private bool _disposed;

    public bool IsEnabled
    {
        get => _enabled;
        set => SetEnabled(value);
    }

    public bool FollowPlayerZoom
    {
        get => _followPlayerZoom;
        set => SetFollowPlayerZoom(value);
    }

    public void SetFollowPlayerZoom(bool follow)
    {
        _followPlayerZoom = follow;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => _window?.UpdateState(_latestMinimap, _latestRun, _baseMap, _baseMapLabel, _followPlayerZoom));
            return;
        }
        _window?.UpdateState(_latestMinimap, _latestRun, _baseMap, _baseMapLabel, _followPlayerZoom);
    }

    public NavLiveOverlayCoordinator(NavRunCoordinator coordinator, GameProcessDetector processDetector,
        IIslandCacheSessionService? cache = null)
    {
        _coordinator = coordinator;
        _windowTracker = new GameWindowTracker(processDetector);
        _cache = cache;
        _latestRun = coordinator.CurrentSnapshot;
        _latestMinimap = coordinator.LatestMinimap;

        _coordinator.SnapshotChanged += OnSnapshotChanged;
        _coordinator.MinimapUpdated += OnMinimapUpdated;
        if (_cache is not null)
        {
            _cache.Changed += RefreshBaseMap;
            RefreshBaseMap();
        }
    }

    private void RefreshBaseMap()
    {
        var map = _cache?.State.Map;
        if (map is null)
        {
            _baseMap = null;
            _baseMapLabel = string.Empty;
            return;
        }
        bool hasAtlas = !string.IsNullOrWhiteSpace(map.AtlasPath) && File.Exists(map.AtlasPath) &&
            map.Grid.Metadata.Atlas is { PixelsPerCell: > 0 };
        _baseMapLabel = hasAtlas ? "已对齐扫描底图" : "岛屿缓存地形图";
        _ = Task.Run(() =>
        {
            try
            {
                using var mat = MinimapRenderer.RenderRadarBaseMap(map, 640);
                _baseMap = AutomationFrameHelper.ToPreviewBitmapSource(mat);
            }
            catch { }
        });
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => SetEnabled(enabled));
            return;
        }

        _enabled = enabled;
        if (!enabled)
        {
            StopOverlay();
        }
        else if (IsRunActive(_latestRun))
        {
            EnsureTimerRunning();
        }
    }

    private void OnSnapshotChanged(NavRunSnapshot snap)
    {
        _latestRun = snap;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || _disposed) return;
        dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_enabled) return;
            if (IsRunActive(snap))
                EnsureTimerRunning();
            else
                HideOverlay();
        });
    }

    private void OnMinimapUpdated(MinimapSnapshot map)
    {
        _latestMinimap = map;
    }

    private static bool IsRunActive(NavRunSnapshot? snap)
    {
        if (snap is null || snap.Mode != RunMode.Live) return false;
        return snap.State is not (NavCoordinatorState.Idle or NavCoordinatorState.Completed
            or NavCoordinatorState.Cancelled or NavCoordinatorState.Failed or NavCoordinatorState.ReleaseFault);
    }

    private void EnsureTimerRunning()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _timer.Tick += OnTick;
        }
        if (!_timer.IsEnabled) _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || !_enabled || !IsRunActive(_latestRun))
        {
            HideOverlay();
            _timer?.Stop();
            return;
        }

        var state = _windowTracker.Sample();
        var dip = state.DipBounds;
        if (!state.Exists || !state.Foreground || dip.Width < 320 || dip.Height < 240)
        {
            HideOverlay();
            return;
        }

        if (_window is null)
            _window = new NavMiniOverlayWindow();

        double radarW = Math.Clamp(dip.Width * 0.17, 210, 290);
        double radarH = radarW + 40;
        double margin = Math.Clamp(dip.Height * 0.022, 12, 28);

        _window.Width = radarW;
        _window.Height = radarH;
        _window.Left = dip.Left + margin;
        _window.Top = dip.Top + dip.Height - radarH - margin;
        _window.UpdateState(_latestMinimap, _latestRun, _baseMap, _baseMapLabel, _followPlayerZoom);

        if (!_window.IsVisible)
            _window.Show();
    }

    private void HideOverlay()
    {
        if (_window is not null && _window.IsVisible)
        {
            try { _window.Hide(); } catch { }
        }
    }

    private void StopOverlay()
    {
        _timer?.Stop();
        if (_window is not null)
        {
            try { _window.Hide(); } catch { }
            try { _window.Close(); } catch { }
            _window = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _coordinator.SnapshotChanged -= OnSnapshotChanged;
        _coordinator.MinimapUpdated -= OnMinimapUpdated;
        if (_cache is not null) _cache.Changed -= RefreshBaseMap;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(StopOverlay);
        else
            StopOverlay();
    }
}
