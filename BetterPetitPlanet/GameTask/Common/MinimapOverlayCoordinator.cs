using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.View.Windows;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Coordinates the optional bottom-left floating minimap HUD over the game client window.
/// Renders the selected base map (Cache or aligned ScanAtlas) underneath the 60fps vector
/// NavLiveRadarControl with animated A* routes, smooth exponential follow tracking, and live status.
/// Completely idle (zero timer, zero window, zero redraws) when disabled in config.
/// </summary>
public sealed class MinimapOverlayCoordinator : IDisposable
{
    private readonly IConfigService _configService;
    private readonly GameWindowTracker _windowTracker;
    private readonly IMinimapNavigationService _minimapService;
    private readonly IIslandCacheSessionService _cache;
    private readonly NavRunCoordinator _navCoordinator;
    private readonly ILogger<MinimapOverlayCoordinator>? _logger;

    private DispatcherTimer? _timer;
    private MinimapOverlayWindow? _window;
    private volatile MinimapSnapshot? _latestMinimap;
    private volatile NavRunSnapshot? _latestRun;
    private volatile BitmapSource? _baseMap;
    private volatile string _baseMapLabel = "缓存层";
    private GameWindowState _lastGameState;
    private Rect _lastHudBounds;
    private int _baseMapVersion;
    private bool _isEnabled;
    private bool _disposed;

    public MinimapOverlayCoordinator(
        IConfigService configService,
        GameProcessDetector processDetector,
        IMinimapNavigationService minimapService,
        IIslandCacheSessionService cache,
        NavRunCoordinator navCoordinator,
        ILogger<MinimapOverlayCoordinator>? logger = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _windowTracker = new GameWindowTracker(processDetector ?? throw new ArgumentNullException(nameof(processDetector)));
        _minimapService = minimapService ?? throw new ArgumentNullException(nameof(minimapService));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _navCoordinator = navCoordinator ?? throw new ArgumentNullException(nameof(navCoordinator));
        _logger = logger;

        _latestRun = _navCoordinator.CurrentSnapshot;
        _latestMinimap = _navCoordinator.LatestMinimap;

        _minimapService.OptionsChanged += OnMinimapOptionsChanged;
        _cache.Changed += OnCacheChanged;
        _navCoordinator.SnapshotChanged += OnNavSnapshotChanged;
        _navCoordinator.MinimapUpdated += OnNavMinimapUpdated;
    }

    public bool IsEnabled => _isEnabled;

    public void Initialize()
    {
        SetEnabled(_configService.Config.Minimap.ShowFloatingHud);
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

        if (_isEnabled == enabled) return;
        _isEnabled = enabled;

        if (!enabled)
        {
            StopOverlay();
            _logger?.LogInformation("[MinimapOverlay] 左下角小地图已关闭");
            return;
        }

        RefreshBaseMapAsync();
        StartOverlay();
        _logger?.LogInformation("[MinimapOverlay] 左下角小地图已开启");
    }

    internal static Rect ComputeBottomLeftBounds(
        Rect gamePhysicalBounds,
        double dpi,
        int hudSizeDip,
        double? posXRatio = null,
        double? posYRatio = null)
    {
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        double leftMarginPx = Math.Round(16.0 * scale);
        // Reserve clear room above the bottom-left quick-action bar and OCR/item prompt area (~22% height).
        double bottomMarginPx = Math.Round(Math.Max(180.0 * scale, gamePhysicalBounds.Height * 0.22));
        double minDim = Math.Min(gamePhysicalBounds.Width, gamePhysicalBounds.Height);
        double maxAllowedW = Math.Max(120.0, minDim * 0.34);
        double targetW = Math.Round(Math.Clamp(hudSizeDip, 160, 420) * scale);
        double widthPx = Math.Clamp(targetW, Math.Min(160.0, maxAllowedW), maxAllowedW);
        double footerPx = Math.Round(40.0 * scale);
        double heightPx = Math.Min(widthPx + footerPx, Math.Max(120.0, gamePhysicalBounds.Height - leftMarginPx * 2));

        double availW = Math.Max(0.0, gamePhysicalBounds.Width - widthPx);
        double availH = Math.Max(0.0, gamePhysicalBounds.Height - heightPx);

        if (posXRatio is { } rx && posYRatio is { } ry && double.IsFinite(rx) && double.IsFinite(ry))
        {
            double customX = gamePhysicalBounds.X + Math.Clamp(rx, 0.0, 1.0) * availW;
            double customY = gamePhysicalBounds.Y + Math.Clamp(ry, 0.0, 1.0) * availH;
            return new Rect(Math.Round(customX), Math.Round(customY), widthPx, heightPx);
        }

        double x = gamePhysicalBounds.X + leftMarginPx;
        double y = gamePhysicalBounds.Y + Math.Clamp(gamePhysicalBounds.Height - heightPx - bottomMarginPx, leftMarginPx, Math.Max(leftMarginPx, availH));
        return new Rect(Math.Round(x), Math.Round(y), widthPx, heightPx);
    }

    private void OnMinimapOptionsChanged()
    {
        if (_isEnabled)
            RefreshBaseMapAsync();
        SetEnabled(_minimapService.ShowFloatingHud);
    }

    private void OnCacheChanged()
    {
        if (_isEnabled)
            RefreshBaseMapAsync();
    }

    private void OnNavSnapshotChanged(NavRunSnapshot snap) => _latestRun = snap;

    private void OnNavMinimapUpdated(MinimapSnapshot snap) => _latestMinimap = snap;

    private void RefreshBaseMapAsync()
    {
        int version = Interlocked.Increment(ref _baseMapVersion);
        var requestedLayer = _minimapService.BaseLayer;
        if (!_cache.State.CacheLoaded)
        {
            _baseMap = null;
            _baseMapLabel = requestedLayer == MinimapBaseLayer.ScanAtlas ? "扫图" : "缓存";
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                bool usedScan = false;
                OpenCvSharp.Mat? mat = _cache is IslandCacheSessionService session
                    ? session.RenderRadarBaseMap(requestedLayer, 640, out usedScan)
                    : _cache.Render(new IslandPreview(Size: 640, BaseLayer: requestedLayer, Trail: false));
                if (version != Volatile.Read(ref _baseMapVersion))
                {
                    mat?.Dispose();
                    return;
                }
                using (mat)
                {
                    _baseMap = mat is not null && !mat.Empty()
                        ? AutomationFrameHelper.ToPreviewBitmapSource(mat)
                        : null;
                    _baseMapLabel = requestedLayer == MinimapBaseLayer.ScanAtlas
                        ? (usedScan ? "扫描层" : "缓存层")
                        : "缓存层";
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[MinimapOverlay] 构建小地图底图失败");
            }
        });
    }

    private void StartOverlay()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _timer.Tick += OnTick;
        }
        _timer.Start();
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

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isEnabled) return;

        var state = _windowTracker.Sample();
        if (!state.Exists || !state.Foreground)
        {
            HideWindowIfVisible();
            return;
        }

        var minimap = _latestMinimap;
        var baseMap = _baseMap;
        if (minimap is null && baseMap is null)
        {
            HideWindowIfVisible();
            return;
        }

        var cfg = _configService.Config.Minimap;
        var hudBounds = ComputeBottomLeftBounds(
            state.PhysicalBounds,
            state.Dpi,
            cfg.HudSizePx,
            cfg.HudPosXRatio,
            cfg.HudPosYRatio);
        _lastGameState = state;
        _lastHudBounds = hudBounds;

        EnsureWindow();
        if (_window is null) return;

        try
        {
            if (!_window.IsDragging)
            {
                var hudState = new GameWindowState(state.Handle, state.Foreground, hudBounds, state.Dpi);
                GameWindowTracker.Position(_window, hudState);
            }
            if (!_window.IsVisible)
            {
                _window.Show();
            }

            bool followZoom = _minimapService.ViewMode == MinimapViewMode.FollowPlayer;
            _window.UpdateState(minimap, _latestRun, baseMap, _baseMapLabel, followZoom, cfg.HudOpacity);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[MinimapOverlay] 更新小地图窗口位置或状态失败");
        }
    }

    private void EnsureWindow()
    {
        if (_window is not null) return;
        _window = new MinimapOverlayWindow();
        _window.DragCompleted += OnHudDragCompleted;
        _window.ResetPositionRequested += OnHudResetPositionRequested;
    }

    private void OnHudDragCompleted(double leftDip, double topDip)
    {
        if (!_lastGameState.Exists || _lastGameState.PhysicalBounds.Width <= 0 || _lastGameState.PhysicalBounds.Height <= 0)
            return;

        double scale = _lastGameState.Dpi > 0 ? _lastGameState.Dpi / 96.0 : 1.0;
        double leftPx = leftDip * scale;
        double topPx = topDip * scale;
        double availW = Math.Max(1.0, _lastGameState.PhysicalBounds.Width - _lastHudBounds.Width);
        double availH = Math.Max(1.0, _lastGameState.PhysicalBounds.Height - _lastHudBounds.Height);

        double xRatio = Math.Clamp((leftPx - _lastGameState.PhysicalBounds.X) / availW, 0.0, 1.0);
        double yRatio = Math.Clamp((topPx - _lastGameState.PhysicalBounds.Y) / availH, 0.0, 1.0);

        _configService.Config.Minimap.HudPosXRatio = Math.Round(xRatio, 4);
        _configService.Config.Minimap.HudPosYRatio = Math.Round(yRatio, 4);
        _configService.Save();
    }

    private void OnHudResetPositionRequested()
    {
        _configService.Config.Minimap.HudPosXRatio = null;
        _configService.Config.Minimap.HudPosYRatio = null;
        _configService.Save();
    }

    private void HideWindowIfVisible()
    {
        if (_window is not null && _window.IsVisible)
        {
            _window.Hide();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _minimapService.OptionsChanged -= OnMinimapOptionsChanged;
        _cache.Changed -= OnCacheChanged;
        _navCoordinator.SnapshotChanged -= OnNavSnapshotChanged;
        _navCoordinator.MinimapUpdated -= OnNavMinimapUpdated;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(StopOverlay);
        }
        else
        {
            StopOverlay();
        }
    }
}
