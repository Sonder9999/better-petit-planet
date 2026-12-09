using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.View.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Coordinates the optional transparent screen-space detection-box overlay.
/// Completely idle (zero timer, zero window, zero redraws) when disabled in config.
/// </summary>
public sealed class VisionOverlayCoordinator : IDisposable
{
    private readonly IConfigService _configService;
    private readonly GameWindowTracker _windowTracker;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<VisionOverlayCoordinator>? _logger;

    private IReadOnlyList<IBetaModuleService>? _modules;
    private DispatcherTimer? _timer;
    private VisionOverlayWindow? _window;
    private IReadOnlyList<VisionOverlayBox>? _lastBoxesRef;
    private bool _isEnabled;
    private bool _disposed;

    public VisionOverlayCoordinator(
        IConfigService configService,
        GameProcessDetector processDetector,
        IServiceProvider serviceProvider,
        ILogger<VisionOverlayCoordinator>? logger = null)
    {
        _configService = configService;
        _windowTracker = new GameWindowTracker(processDetector);
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public void Initialize()
    {
        SetEnabled(_configService.Config.General.EnableScreenVisionOverlay);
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
            _logger?.LogInformation("[VisionOverlay] 屏幕检测框 Overlay 已关闭（零渲染开销）");
            return;
        }

        StartOverlay();
        _logger?.LogInformation("[VisionOverlay] 屏幕检测框 Overlay 已开启 (10 FPS 节流)");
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
        _lastBoxesRef = null;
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

        var activeProvider = FindActiveVisionProvider();
        if (activeProvider is null)
        {
            HideWindowIfVisible();
            return;
        }

        var state = _windowTracker.Sample();
        if (!state.Exists || !state.Foreground)
        {
            HideWindowIfVisible();
            return;
        }

        var snapshot = activeProvider.GetPreviewSnapshot();
        var boxes = snapshot.Boxes;
        if (boxes.Count == 0)
        {
            HideWindowIfVisible();
            return;
        }

        EnsureWindow();
        if (_window is null) return;

        try
        {
            GameWindowTracker.Position(_window, state);
            if (!_window.IsVisible)
            {
                _window.Show();
            }
            if (!ReferenceEquals(_lastBoxesRef, boxes))
            {
                _lastBoxesRef = boxes;
                _window.UpdateBoxes(boxes);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[VisionOverlay] 更新 Overlay 位置或绘制失败");
        }
    }

    private IVisionPreviewProvider? FindActiveVisionProvider()
    {
        _modules ??= new IBetaModuleService?[]
        {
            _serviceProvider.GetService<IAutoFishingService>(),
            _serviceProvider.GetService<IBeachcombingService>(),
            _serviceProvider.GetService<IBugCatchingService>(),
            _serviceProvider.GetService<IAutoTreeService>(),
            _serviceProvider.GetService<IAutoFlowerService>(),
            _serviceProvider.GetService<ITreeFlowerFarmService>(),
            _serviceProvider.GetService<IVisionLabService>(),
        }.OfType<IBetaModuleService>().ToList();

        string? activeTriggerId = _serviceProvider.GetService<AutomationSceneCoordinator>()?.ActiveTriggerSceneId;
        if (!string.IsNullOrWhiteSpace(activeTriggerId))
        {
            foreach (var module in _modules)
            {
                if (module.IsRunning &&
                    module is IVisionPreviewProvider activeProvider &&
                    string.Equals(module.Descriptor.ModuleId, activeTriggerId, StringComparison.OrdinalIgnoreCase))
                {
                    return activeProvider;
                }
            }
        }

        foreach (var module in _modules)
        {
            if (module.IsRunning && module is IVisionPreviewProvider provider)
                return provider;
        }
        return null;
    }

    private void EnsureWindow()
    {
        if (_window is not null) return;
        _window = new VisionOverlayWindow();
    }

    private void HideWindowIfVisible()
    {
        _lastBoxesRef = null;
        if (_window is not null && _window.IsVisible)
        {
            _window.Hide();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
