using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class MinimapLayerAndViewTest(ITestOutputHelper output)
{
    private static (INavGridProvider Grid, MinimapSnapshot Snapshot, Mat AtlasBgr) BuildSyntheticScene()
    {
        const int w = 128, h = 112, ppc = 8;
        var samples = ImmutableArray.CreateBuilder<IslandSample>();
        for (int r = 0; r < h; r++)
        for (int c = 0; c < w; c++)
        {
            bool sea = r < 14 || r >= h - 14 || c < 14 || c >= w - 14;
            var region = sea ? (Region.Water | Region.Ocean) : Region.OpenArea;
            samples.Add(new IslandSample(new CellId(c, r, 0), 0, 0, 1, 1, region));
        }

        var atlasMeta = new Atlas("synthetic-atlas", new string('a', 64), ppc, new GridPoint(0, 0), 0);
        var meta = Fixture.Metadata(w, h) with { Atlas = atlasMeta };
        var grid = IslandGridAdapter.Build(meta, samples.ToImmutable(), []);

        // Distinct bright warm-colored atlas so ScanAtlas vs Cache pixels are unmistakably different.
        var atlas = new Mat(h * ppc, w * ppc, MatType.CV_8UC3, new Scalar(185, 145, 70));
        Cv2.Rectangle(atlas, new OpenCvSharp.Rect(14 * ppc, 14 * ppc, (w - 28) * ppc, (h - 28) * ppc), new Scalar(110, 195, 155), -1);
        Cv2.Circle(atlas, new OpenCvSharp.Point(42 * ppc, 84 * ppc), 10 * ppc, new Scalar(70, 140, 235), -1);

        var pose = new TwinFrame(12, 1000, new TwinState(42.5, 84.2, 0, 0, 45.0, 45.0, 0, KeyMask.None, 0.25, 0),
            MotionPhase.Idle, true, true, true, true, 0);
        var trail = ImmutableArray.Create(
            new GridPoint(30, 76), new GridPoint(36, 80), new GridPoint(42.5, 84.2));
        var planned = ImmutableArray.Create(
            new GridPoint(42.5, 84.2), new GridPoint(58, 72), new GridPoint(76, 62));

        var snapshot = new MinimapSnapshot(
            meta.Key,
            meta.Spec,
            atlasMeta,
            Seq: 12,
            Pose: pose,
            DisplayLayer: 0,
            PlannedPath: planned,
            PredictedTrail: trail,
            ObservedFixes: [new ObservedFixMarker(10, new GridPoint(42.0, 84.0), new GridPoint(42.5, 84.2), 0, 0.4, FixReason.Start)],
            HardObstacles: ImmutableHashSet<CellId>.Empty,
            SoftObstacles: ImmutableDictionary<CellId, double>.Empty,
            StepCells: ImmutableArray<CellId>.Empty,
            NextAnchorReason: "None",
            MapOpens: 1,
            StatusText: "Running");

        return (grid, snapshot, atlas);
    }

    [Fact]
    public void RenderSnapshot_AllFourLayerAndViewCombinations_ProduceDistinctValidImages()
    {
        var (grid, snapshot, atlas) = BuildSyntheticScene();
        using (atlas)
        {
            var renderer = new MinimapRenderer();

            using var cacheFull = renderer.Render(snapshot, grid, atlas, 320, 320,
                new MinimapRenderOptions(MinimapBaseLayer.Cache, MinimapViewMode.FullIsland));
            using var cacheFollow = renderer.Render(snapshot, grid, atlas, 320, 320,
                new MinimapRenderOptions(MinimapBaseLayer.Cache, MinimapViewMode.FollowPlayer, FollowRadiusCells: 24));
            using var scanFull = renderer.Render(snapshot, grid, atlas, 320, 320,
                new MinimapRenderOptions(MinimapBaseLayer.ScanAtlas, MinimapViewMode.FullIsland));
            using var scanFollow = renderer.Render(snapshot, grid, atlas, 320, 320,
                new MinimapRenderOptions(MinimapBaseLayer.ScanAtlas, MinimapViewMode.FollowPlayer, FollowRadiusCells: 24, CompactHud: true));

            // ScanAtlas without an atlas image must automatically fall back to Cache without throwing.
            using var scanFallback = renderer.Render(snapshot, grid, atlasBgr: null, 320, 320,
                new MinimapRenderOptions(MinimapBaseLayer.ScanAtlas, MinimapViewMode.FullIsland));

            foreach (var img in new[] { cacheFull, cacheFollow, scanFull, scanFollow, scanFallback })
            {
                Assert.False(img.Empty());
                Assert.Equal(320, img.Width);
                Assert.Equal(320, img.Height);
            }

            Assert.True(Cv2.Norm(cacheFull, scanFull) > 500, "Cache and ScanAtlas layers must render different base maps.");
            Assert.True(Cv2.Norm(cacheFull, cacheFollow) > 500, "FullIsland and FollowPlayer must render different viewports.");
            Assert.True(Cv2.Norm(scanFull, scanFollow) > 500, "ScanAtlas FullIsland and FollowPlayer must differ.");
            Assert.Equal(0, Cv2.Norm(cacheFull, scanFallback));

            // Extreme/NaN poses in FollowPlayer mode must clamp safely without throwing.
            var nanPose = snapshot with { Pose = new TwinFrame(13, 1001, new TwinState(double.NaN, double.PositiveInfinity, 0, 0, 0, 0, 0, KeyMask.None, 0, 0), MotionPhase.Idle, true, true, true, true, 0) };
            var edgePose = snapshot with { Pose = new TwinFrame(14, 1002, new TwinState(-50, 9999, 0, 0, 0, 0, 0, KeyMask.None, 0, 0), MotionPhase.Idle, true, true, true, true, 0) };
            using var nanImg = renderer.Render(nanPose, grid, atlas, 224, 224,
                new MinimapRenderOptions(MinimapBaseLayer.ScanAtlas, MinimapViewMode.FollowPlayer, 30, CompactHud: true));
            using var edgeImg = renderer.Render(edgePose, grid, atlas, 224, 224,
                new MinimapRenderOptions(MinimapBaseLayer.Cache, MinimapViewMode.FollowPlayer, 30, CompactHud: true));
            Assert.False(nanImg.Empty());
            Assert.False(edgeImg.Empty());
        }
    }

    [Fact]
    public void RenderIsland_SupportsAllFourModes_AndAutoFallbacksWithoutAtlas()
    {
        var (grid, _, atlas) = BuildSyntheticScene();
        using (atlas)
        {
            var renderer = new MinimapRenderer();
            var map = new IslandMap(grid, DateTime.UnixEpoch, []);
            TrailPoint[] trail = [new(new GridPoint(30, 76), 0), new(new GridPoint(42.5, 84.2), 0)];

            using var cacheFull = renderer.RenderIsland(map, new IslandPreview(Size: 320, BaseLayer: MinimapBaseLayer.Cache, ViewMode: MinimapViewMode.FullIsland), trail, atlas);
            using var cacheFollow = renderer.RenderIsland(map, new IslandPreview(Size: 320, BaseLayer: MinimapBaseLayer.Cache, ViewMode: MinimapViewMode.FollowPlayer, FollowRadiusCells: 24), trail, atlas);
            using var scanFull = renderer.RenderIsland(map, new IslandPreview(Size: 320, BaseLayer: MinimapBaseLayer.ScanAtlas, ViewMode: MinimapViewMode.FullIsland), trail, atlas);
            using var scanFollow = renderer.RenderIsland(map, new IslandPreview(Size: 320, BaseLayer: MinimapBaseLayer.ScanAtlas, ViewMode: MinimapViewMode.FollowPlayer, FollowRadiusCells: 24), trail, atlas);
            using var scanNoAtlas = renderer.RenderIsland(map, new IslandPreview(Size: 320, BaseLayer: MinimapBaseLayer.ScanAtlas, ViewMode: MinimapViewMode.FullIsland), trail, atlasBgr: null);
            using var radarBaseCache = MinimapRenderer.RenderRadarBaseMap(map, MinimapBaseLayer.Cache, atlas, size: 320);
            using var radarBaseScan = MinimapRenderer.RenderRadarBaseMap(map, MinimapBaseLayer.ScanAtlas, atlas, size: 320);
            using var radarBaseFallback = MinimapRenderer.RenderRadarBaseMap(map, MinimapBaseLayer.ScanAtlas, previewAtlasBgr: null, size: 320);

            foreach (var img in new[] { cacheFull, cacheFollow, scanFull, scanFollow, scanNoAtlas, radarBaseCache, radarBaseScan, radarBaseFallback })
                Assert.False(img.Empty());

            Assert.True(Cv2.Norm(cacheFull, scanFull) > 500);
            Assert.Equal(0, Cv2.Norm(cacheFull, scanNoAtlas));
            Assert.True(Cv2.Norm(radarBaseCache, radarBaseScan) > 500);
            Assert.Equal(0, Cv2.Norm(radarBaseCache, radarBaseFallback));
            Assert.Equal(cacheFollow.Width, scanFollow.Width);
            Assert.Equal(cacheFollow.Height, scanFollow.Height);
            Assert.True(Cv2.Norm(cacheFollow, scanFollow) > 500);
        }
    }

    [Fact]
    public async Task ViewModelAndService_PersistOptions_ShowFallbackHint_AndComputeBottomLeftBounds()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bpp_minimap_cfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string? prevRoot = Environment.GetEnvironmentVariable("BPP_INSTALL_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("BPP_INSTALL_ROOT", tempRoot);
            var configService = new ConfigService();

            // Start with cache-only map (no aligned scan atlas).
            var noAtlasMap = new IslandMap(Fixture.Terrace().Island, DateTime.UnixEpoch, []);
            var cache = new IslandCacheSessionService(_ => noAtlasMap, new MinimapRenderer());
            await cache.ReadAsync(confirm: true);

            var coordinator = new NavRunCoordinator(
                noAtlasMap,
                options: new NavRunCoordinatorOptions { DiagnosticsRoot = tempRoot, UseCrossProcessMutex = false });
            var service = new LiveMinimapNavigationService(coordinator, new MinimapRenderer(), cache, configService);
            var vm = new MinimapNavigationPageViewModel(cache, service);

            // Compact labels (2-6 chars) with zero truncation or debug jargon.
            foreach (var label in vm.BaseLayerOptions.Concat(vm.ViewModeOptions))
                Assert.InRange(label.Length, 2, 6);

            Assert.Equal("未对齐", vm.AtlasStatusText);
            Assert.False(vm.HasLayerFallbackHint);

            // Switch to ScanAtlas without aligned scan -> shows short fallback hint and still renders cache safely.
            vm.SelectedBaseLayerIndex = 1;
            vm.SelectedViewModeIndex = 1;
            vm.ShowFloatingHud = true;

            Assert.Equal(MinimapBaseLayer.ScanAtlas, service.BaseLayer);
            Assert.Equal(MinimapViewMode.FollowPlayer, service.ViewMode);
            Assert.True(service.ShowFloatingHud);
            Assert.True(vm.HasLayerFallbackHint);
            Assert.Contains("回退缓存层", vm.LayerFallbackHint);

            using var fallbackBmp = service.RenderLatestBitmap(224, MinimapBaseLayer.ScanAtlas, MinimapViewMode.FollowPlayer, compactHud: true);
            Assert.NotNull(fallbackBmp);
            Assert.False(fallbackBmp!.Empty());

            // Persist and reload from disk to verify config round-trip.
            await configService.SaveAsync();
            var reloaded = new ConfigService();
            Assert.True(reloaded.Config.Minimap.ShowFloatingHud);
            Assert.Equal(MinimapBaseLayer.ScanAtlas, reloaded.Config.Minimap.BaseLayer);
            Assert.Equal(MinimapViewMode.FollowPlayer, reloaded.Config.Minimap.ViewMode);

            // Verify bottom-left floating HUD bounds stay inside client window and above game's bottom-left action bar.
            var rect1080 = MinimapOverlayCoordinator.ComputeBottomLeftBounds(new System.Windows.Rect(100, 50, 1920, 1080), dpi: 96, hudSizeDip: 248);
            Assert.Equal(116, rect1080.X);
            Assert.Equal(50 + 1080 - (248 + 40) - 86, rect1080.Y);
            Assert.Equal(248, rect1080.Width);
            Assert.Equal(288, rect1080.Height);

            var rectSmall = MinimapOverlayCoordinator.ComputeBottomLeftBounds(new System.Windows.Rect(0, 0, 640, 480), dpi: 96, hudSizeDip: 300);
            Assert.True(rectSmall.Width <= 480 * 0.34 + 1.0);
            Assert.True(rectSmall.Left >= 0 && rectSmall.Bottom <= 480);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BPP_INSTALL_ROOT", prevRoot);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OfflineRealScanAndCache_RendersAllFourLayerAndViewModes()
    {
        string? scanDir = Environment.GetEnvironmentVariable("BPP_OFFLINE_SCAN_DIR");
        string? cacheDir = Environment.GetEnvironmentVariable("BPP_OFFLINE_CACHE_DIR");
        if (string.IsNullOrWhiteSpace(scanDir) || string.IsNullOrWhiteSpace(cacheDir) ||
            !Directory.Exists(scanDir) || !Directory.Exists(cacheDir))
            return;

        string squarePath = Path.Combine(scanDir, IslandAtlasBinding.StitchedSquareFileName);
        if (!File.Exists(squarePath))
            return;

        var source = new IslandCacheNavMapSource(snapshotRoot: cacheDir, atlasOutputDir: scanDir);
        var (grid, _) = source.LoadWithEvidence("2_10000030", default);
        Assert.NotNull(grid.Metadata.Atlas);

        var map = new IslandMap(grid, DateTime.UtcNow, []);
        using var fullAtlas = Cv2.ImRead(squarePath, ImreadModes.Color);
        Assert.False(fullAtlas.Empty());

        // Downsample to 1024px preview just like IslandCacheSessionService does.
        double factor = 1024.0 / Math.Max(fullAtlas.Width, fullAtlas.Height);
        using var previewAtlas = new Mat();
        Cv2.Resize(fullAtlas, previewAtlas, new OpenCvSharp.Size((int)Math.Round(fullAtlas.Width * factor), (int)Math.Round(fullAtlas.Height * factor)), 0, 0, InterpolationFlags.Area);
        var scaledMeta = grid.Metadata.Atlas! with { PixelsPerCell = grid.Metadata.Atlas.PixelsPerCell * (previewAtlas.Width / (double)fullAtlas.Width) };

        var renderer = new MinimapRenderer();
        TrailPoint[] trail = [new(new GridPoint(55, 150), 0), new(new GridPoint(62, 145), 0)];
        using var cacheFull = renderer.RenderIsland(map, new IslandPreview(Size: 420, BaseLayer: MinimapBaseLayer.Cache, ViewMode: MinimapViewMode.FullIsland), trail, previewAtlas, scaledMeta);
        using var cacheFollow = renderer.RenderIsland(map, new IslandPreview(Size: 420, BaseLayer: MinimapBaseLayer.Cache, ViewMode: MinimapViewMode.FollowPlayer, FollowRadiusCells: 30), trail, previewAtlas, scaledMeta);
        using var scanFull = renderer.RenderIsland(map, new IslandPreview(Size: 420, BaseLayer: MinimapBaseLayer.ScanAtlas, ViewMode: MinimapViewMode.FullIsland), trail, previewAtlas, scaledMeta);
        using var scanFollow = renderer.RenderIsland(map, new IslandPreview(Size: 420, BaseLayer: MinimapBaseLayer.ScanAtlas, ViewMode: MinimapViewMode.FollowPlayer, FollowRadiusCells: 30), trail, previewAtlas, scaledMeta);

        foreach (var img in new[] { cacheFull, cacheFollow, scanFull, scanFollow })
            Assert.False(img.Empty());

        double diffLayer = Cv2.Norm(cacheFull, scanFull);
        double diffFollow = Cv2.Norm(cacheFollow, scanFollow);
        Assert.True(diffLayer > 1000);
        Assert.True(diffFollow > 1000);
        output.WriteLine($"[REAL MINIMAP] cacheFull={cacheFull.Width}x{cacheFull.Height} scanFull={scanFull.Width}x{scanFull.Height} cacheFollow={cacheFollow.Width}x{cacheFollow.Height} scanFollow={scanFollow.Width}x{scanFollow.Height} layerDiff={diffLayer:F0} followDiff={diffFollow:F0}");
    }
}
