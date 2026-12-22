using System;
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
    private BitmapSource? _lastFrame;
    private bool _isEnabled;
    private volatile bool _dirty = true;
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

        _minimapService.OptionsChanged += OnMinimapOptionsChanged;
        _cache.Changed += MarkDirty;
        _cache.TrailChanged += MarkDirty;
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

        _dirty = true;
        StartOverlay();
        _logger?.LogInformation("[MinimapOverlay] 左下角小地图已开启");
    }

    internal static Rect ComputeBottomLeftBounds(Rect gamePhysicalBounds, double dpi, int hudSizeDip)
    {
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        double leftMarginPx = Math.Round(16.0 * scale);
        // Reserve space above the game's bottom-left Q/C/Enter quick-action bar (~78 DIP on 16:9).
        double bottomMarginPx = Math.Round(Math.Min(86.0 * scale, gamePhysicalBounds.Height * 0.11));
        double minDim = Math.Min(gamePhysicalBounds.Width, gamePhysicalBounds.Height);
        double maxAllowedPx = Math.Max(96.0, minDim * 0.34);
        double targetPx = Math.Round(Math.Clamp(hudSizeDip, 140, 420) * scale);
        double sidePx = Math.Clamp(targetPx, Math.Min(120.0, maxAllowedPx), maxAllowedPx);

        double x = gamePhysicalBounds.X + leftMarginPx;
        double y = gamePhysicalBounds.Y + Math.Max(leftMarginPx, gamePhysicalBounds.Height - sidePx - bottomMarginPx);
        return new Rect(x, y, sidePx, sidePx);
    }

    private void OnMinimapOptionsChanged()
    {
        _dirty = true;
        SetEnabled(_minimapService.ShowFloatingHud);
    }

    private void OnNavMinimapUpdated(MinimapSnapshot _) => _dirty = true;

    private void MarkDirty() => _dirty = true;

    private void StartOverlay()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _timer.Tick += OnTick;
        }
        _timer.Start();
    }

    private void StopOverlay()
    {
        _timer?.Stop();
        _lastFrame = null;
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

        var cfg = _configService.Config.Minimap;
        var hudBounds = ComputeBottomLeftBounds(state.PhysicalBounds, state.Dpi, cfg.HudSizePx);
        int renderSize = Math.Clamp((int)Math.Round(Math.Max(hudBounds.Width, hudBounds.Height)), 192, 512);

        if (_dirty || _lastFrame is null)
        {
            _dirty = false;
            try
            {
                using var mat = _minimapService.RenderLatestBitmap(
                    sizePx: renderSize,
                    baseLayer: null,
                    viewMode: null,
                    compactHud: true);
                _lastFrame = mat is not null && !mat.Empty()
                    ? AutomationFrameHelper.ToPreviewBitmapSource(mat)
                    : null;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[MinimapOverlay] 渲染小地图失败");
                _lastFrame = null;
            }
        }

        if (_lastFrame is null)
        {
            HideWindowIfVisible();
            return;
        }

        EnsureWindow();
        if (_window is null) return;

        try
        {
            var hudState = new GameWindowState(state.Handle, state.Foreground, hudBounds, state.Dpi);
            GameWindowTracker.Position(_window, hudState);
            if (!_window.IsVisible)
            {
                _window.Show();
            }

            string modeBadge = _minimapService.ViewMode == MinimapViewMode.FollowPlayer ? "追踪" : "全图";
            bool effectiveScan = _minimapService.BaseLayer == MinimapBaseLayer.ScanAtlas && _minimapService.HasAlignedScanAtlas;
            string layerBadge = effectiveScan ? "扫图" : "缓存";
            _window.UpdateFrame(_lastFrame, modeBadge, layerBadge, cfg.HudOpacity);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[MinimapOverlay] 更新小地图窗口位置或内容失败");
        }
    }

    private void EnsureWindow()
    {
        _window ??= new MinimapOverlayWindow();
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
        _cache.Changed -= MarkDirty;
        _cache.TrailChanged -= MarkDirty;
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
