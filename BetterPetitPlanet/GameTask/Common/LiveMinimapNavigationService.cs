using System;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public sealed class LiveMinimapNavigationService : IMinimapNavigationService
{
    private readonly NavRunCoordinator _coordinator;
    private readonly MinimapRenderer _renderer;
    private readonly IIslandCacheSessionService? _cache;
    private readonly IConfigService? _configService;
    private readonly MinimapConfig _fallbackConfig = new();

    public LiveMinimapNavigationService(
        NavRunCoordinator coordinator,
        MinimapRenderer renderer,
        IIslandCacheSessionService? cache = null,
        IConfigService? configService = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _cache = cache;
        _configService = configService;
    }

    private MinimapConfig Settings => _configService?.Config.Minimap ?? _fallbackConfig;

    public MinimapSnapshot? LatestSnapshot => _coordinator.LatestMinimap;

    public event Action? OptionsChanged;

    public MinimapBaseLayer BaseLayer
    {
        get => Settings.BaseLayer;
        set
        {
            if (Settings.BaseLayer == value) return;
            Settings.BaseLayer = value;
            _configService?.Save();
            OptionsChanged?.Invoke();
        }
    }

    public MinimapViewMode ViewMode
    {
        get => Settings.ViewMode;
        set
        {
            if (Settings.ViewMode == value) return;
            Settings.ViewMode = value;
            _configService?.Save();
            OptionsChanged?.Invoke();
        }
    }

    public bool ShowFloatingHud
    {
        get => Settings.ShowFloatingHud;
        set
        {
            if (Settings.ShowFloatingHud == value) return;
            Settings.ShowFloatingHud = value;
            _configService?.Save();
            OptionsChanged?.Invoke();
        }
    }

    public double FollowRadiusCells
    {
        get => Settings.FollowRadiusCells;
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, 8.0, 160.0) : 30.0;
            if (Math.Abs(Settings.FollowRadiusCells - clamped) < 1e-3) return;
            Settings.FollowRadiusCells = clamped;
            _configService?.Save();
            OptionsChanged?.Invoke();
        }
    }

    public bool HasAlignedScanAtlas
    {
        get
        {
            if (_cache?.State.Map is { } map &&
                map.Grid.Metadata.Atlas is { PixelsPerCell: > 0 } &&
                !string.IsNullOrWhiteSpace(map.AtlasPath) &&
                System.IO.File.Exists(map.AtlasPath))
                return true;

            return _cache?.State.HasAtlas == true || LatestSnapshot?.Atlas is { PixelsPerCell: > 0 };
        }
    }

    public Mat? RenderLatestBitmap(int? sizePx = null) =>
        RenderLatestBitmap(sizePx, baseLayer: null, viewMode: null, compactHud: false);

    public Mat? RenderLatestBitmap(
        int? sizePx,
        MinimapBaseLayer? baseLayer,
        MinimapViewMode? viewMode,
        bool compactHud = false)
    {
        int size = Math.Clamp(sizePx ?? 512, 128, 1024);
        var effectiveLayer = baseLayer ?? BaseLayer;
        var effectiveView = viewMode ?? ViewMode;
        double radius = FollowRadiusCells;

        if (LatestSnapshot is { } snapshot)
        {
            var islandMap = _cache?.State.Map;
            bool sameIsland = islandMap is not null && islandMap.Summary.Key == snapshot.Map;
            Mat? previewAtlas = null;
            Atlas? scaledMeta = null;
            if (effectiveLayer == MinimapBaseLayer.ScanAtlas &&
                sameIsland &&
                _cache is IslandCacheSessionService session)
            {
                session.TryClonePreviewAtlas(islandMap!, out previewAtlas, out scaledMeta);
            }

            using (previewAtlas)
            {
                var effectiveSnapshot = scaledMeta is not null ? snapshot with { Atlas = scaledMeta } : snapshot;
                var grid = sameIsland ? islandMap!.Grid : null;
                return _renderer.Render(
                    effectiveSnapshot,
                    grid: grid,
                    atlasBgr: previewAtlas,
                    width: size,
                    height: size,
                    renderOptions: new MinimapRenderOptions(effectiveLayer, effectiveView, radius, compactHud));
            }
        }

        if (_cache is not null && _cache.State.CacheLoaded)
        {
            return _cache.Render(new IslandPreview(
                Size: size,
                BaseLayer: effectiveLayer,
                ViewMode: effectiveView,
                FocusPoint: _cache.LatestTrailPoint,
                FollowRadiusCells: radius));
        }

        return null;
    }
}
