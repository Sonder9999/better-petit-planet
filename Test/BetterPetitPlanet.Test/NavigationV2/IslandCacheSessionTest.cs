using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common.Yolo;
using Microsoft.Extensions.Logging.Abstractions;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.NavigationV2;

public class IslandCacheSessionTest
{
    internal static IslandCacheSessionService Session() => new(_ => Map(), new());

    internal static IslandMap Map()
    {
        var metadata = Fixture.Metadata(6, 4) with { Atlas = new("test", new string('a', 64), 1, new(0, 0), 0) };
        var grid = IslandGridAdapter.Build(metadata, [
            new(new(0, 1, 0), 0, 0, 1, 1, Region.Water | Region.Ocean),
            new(new(1, 1, 0), 0, 0, 1, 1, Region.Beach),
            new(new(2, 1, 1), .6, 0, 1, 1, Region.OpenArea),
            new(new(3, 1, 2), 1.2, 0, 1, 1, Region.OpenArea)
        ], []);
        return new(grid, DateTime.UnixEpoch, [new("tree", new(2, 1), 1, [], 1, "stub")]);
    }

    [Fact]
    public async Task TreePreviewNeedsNoMapButHarvestDoes()
    {
        var cache = Session();
        using var models = new YoloModelManager();
        using var tree = new LiveAutoTreeService(new GameProcessDetector(new ConfigService()), models,
            NullLogger<LiveAutoTreeService>.Instance, cache: cache);
        var page = new AutoTreePageViewModel(tree, cache);
        Assert.True(page.CanStart);
        page.AutoHarvest = true;
        Assert.False(page.CanStart);
        Assert.Contains("读取岛屿缓存", await tree.StartAsync());
        Assert.False(tree.IsRunning);
        await cache.ReadAsync(true);
        Assert.True(page.CanStart);
    }

    [Fact]
    public async Task CancellationClearsLoadingAndAllowsRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var cache = new IslandCacheSessionService(ct =>
        {
            if (ct.CanBeCanceled) cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Map();
        }, new());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.ReadAsync(true, cancellation.Token));
        Assert.False(cache.State.Loading || cache.State.Ready);
        await cache.ReadAsync();
        Assert.True(cache.State.Ready);
    }

    [Fact]
    public async Task OnlyOneConfirmedReadWhileLoading()
    {
        int reads = 0;
        using var resume = new ManualResetEventSlim();
        var session = new IslandCacheSessionService(ct =>
        {
            Interlocked.Increment(ref reads);
            Assert.True(resume.Wait(TimeSpan.FromSeconds(5), ct));
            return Map();
        }, new());
        await session.ReadAsync();
        Assert.False(session.State.Consented);
        Assert.Equal(0, reads);
        var pending = session.ReadAsync(true);
        Assert.True(session.State.Loading);
        Assert.False(session.State.Ready);
        await session.ReadAsync();
        resume.Set();
        await pending;
        Assert.True(session.State.Ready);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task FailedRefreshLocksAllPatrolPagesAndKeepsConsent()
    {
        int count = 0;
        var cache = new IslandCacheSessionService(_ => ++count == 2 ? throw new IOException() : Map(), new());
        var fishing = new AutoFishingPageViewModel(new StubAutoFishingService(), cache);
        var beach = new BeachcombingPageViewModel(new StubBeachcombingService(), cache);
        Assert.True(fishing.CanStart && beach.CanStart);
        fishing.SelectedPatrolModeIndex = 2;
        beach.PatrolRoute = BeachcombingPatrolRoutes.CoastalLoopRouteLabel;
        Assert.False(fishing.CanStart || beach.CanStart);
        await beach.RequestCacheReadCommand.ExecuteAsync(null);
        await fishing.RequestCacheReadCommand.ExecuteAsync(null);
        await fishing.ConfirmCacheReadCommand.ExecuteAsync(null);
        Assert.False(beach.ShowReadNotice);
        Assert.True(fishing.CanStart && beach.CanStart);
        await cache.ReadAsync();
        Assert.False(fishing.CanStart || beach.CanStart);
        Assert.NotNull(cache.State.Error);
        Assert.Null(cache.Render(new()));
        await beach.RequestCacheReadCommand.ExecuteAsync(null);
        Assert.True(fishing.CanStart && beach.CanStart);
    }

    [Fact]
    public async Task AtlasMissingStillAllowsPreview()
    {
        var cache = new IslandCacheSessionService(_ => new(Fixture.Terrace().Island, DateTime.UtcNow, []), new());
        await cache.ReadAsync(true);
        Assert.False(cache.State.Ready);
        using var image = cache.Render(new());
        Assert.NotNull(image);
        Assert.NotNull(cache.State.Hint);
    }

    [Fact]
    public async Task AnchorsAndSummaryMatchPreparedRevision()
    {
        var cache = Session();
        await cache.ReadAsync(true);
        var map = cache.State.Map!;
        Assert.Equal(new[] { 0, 1, 2 }, map.Summary.Layers.ToArray());
        Assert.Equal(DateTime.UnixEpoch, map.Summary.UpdatedUtc);
        Assert.Equal(1, map.Summary.TreeAnchors);
        Assert.Equal(1, map.Summary.CoastalSpots);
        var run = map.CreateRun(NavCase.HarvestTrees);
        Assert.Same(map, run.PreparedSource);
        Assert.Single(map.FindCandidates(map.Summary.Key, default));
        Assert.Throws<InvalidDataException>(() => map.FindCandidates(new("test", "other"), default));
    }

    [Fact]
    public async Task LayerAndOverlaySelectionsChangeRenderedPixels()
    {
        var cache = Session();
        await cache.ReadAsync(true);
        using var all = cache.Render(new())!;
        using var level = cache.Render(new(0))!;
        using var dry = cache.Render(new(Fishing: false))!;
        using var bare = cache.Render(new(Trees: false))!;
        Assert.NotNull(all);
        foreach (var view in new[] { level, dry, bare })
        {
            Assert.NotNull(view);
            Assert.True(Cv2.Norm(all, view) > 0);
        }
    }

    [Fact]
    public async Task SparseLayersAndTrailUseActualGridIndices()
    {
        int[] layers = [0, 1, 3, 5, 8, 12];
        var grid = IslandGridAdapter.Build(Fixture.Metadata(8, 4), layers.Select((layer, col) =>
            new IslandSample(new(col, 1, layer), layer * .6, 0, 1, 1, Region.OpenArea)).ToArray(), []);
        var map = new IslandMap(grid, DateTime.UnixEpoch, []);
        var cache = new IslandCacheSessionService(_ => map, new());
        await cache.ReadAsync(true);
        var vm = new MinimapNavigationPageViewModel(cache) { LayerIndex = 5 };
        Assert.Equal(new[] { "全部", "L0", "L1", "L3", "L5", "L8", "L12" }, vm.Layers);
        Assert.Equal(8, vm.SelectedLayer);
        Assert.Contains("暂无轨迹", vm.TrailHint);
        var request = map.CreateRun(NavCase.HarvestTrees);
        cache.Observe(request, Fixture.Frame(new(1, 1, 8)));
        cache.Observe(request, Fixture.Frame(new(5, 1, 8)));
        cache.Observe(request, Fixture.Frame(new(6, 1, 12)));
        Assert.Contains("起点", vm.TrailHint);
        using var path = cache.Render(new(8, false, false, true, 320))!;
        using var hidden = cache.Render(new(8, false, false, false, 320))!;
        Assert.Equal(new Vec3b(80, 235, 55), path.At<Vec3b>(60, 60));
        Assert.Equal(new Vec3b(0, 235, 255), path.At<Vec3b>(60, 140));
        Assert.Equal(new Vec3b(80, 70, 255), path.At<Vec3b>(60, 220));
        Assert.NotEqual(path.At<Vec3b>(60, 140), hidden.At<Vec3b>(60, 140));
        vm.LayerIndex = 2;
        Assert.Contains("本层暂无轨迹", vm.TrailHint);
        vm.ShowTrail = false;
        Assert.Empty(vm.TrailHint);
    }

    [Fact]
    public async Task TrailBelongsOnlyToItsPreparedMap()
    {
        var cache = Session();
        await cache.ReadAsync(true);
        var request = cache.State.Map!.CreateRun(NavCase.CoastV2);
        cache.Observe(request, Fixture.Frame(new(1, 1, 0)));
        using var first = cache.Render(new())!;
        using var hidden = cache.Render(new(Trail: false))!;
        Assert.NotNull(first);
        Assert.NotNull(hidden);
        Assert.True(Cv2.Norm(first, hidden) > 0);
        await cache.ReadAsync();
        cache.Observe(request, Fixture.Frame(new(1, 1, 0)));
        using var fresh = cache.Render(new())!;
        Assert.NotNull(fresh);
        Assert.Equal(0, Cv2.Norm(fresh, hidden));
    }

    [Fact]
    public async Task CacheLoadedWithoutAtlas_DistinguishesNeedsMapScan_AndAutoAlignsOnRefresh()
    {
        var snap = new BetterPetitPlanet.GameTask.MapScanner.Reconstruct.GameCacheSnapshot(
            "fixture", "100022524", "navmesh_2_10000030_0.nav",
            new Dictionary<string, string>(), new BetterPetitPlanet.GameTask.MapScanner.Reconstruct.MapKey(2, 10000030));
        var noAtlas = new IslandMap(Fixture.Terrace().Island, DateTime.UnixEpoch, []);
        var aligned = Map();
        int realignCalls = 0;
        var cache = new IslandCacheSessionService(
            (_, _) => new(true, Map: noAtlas, Snapshot: snap),
            new(),
            (_, source, _, _, _) =>
            {
                realignCalls++;
                return new(true, Map: aligned, Snapshot: snap, Source: source);
            });

        var fishing = new AutoFishingPageViewModel(new StubAutoFishingService(), cache);
        Assert.True(fishing.CanStart); // Stationary needs no cache or scan.

        fishing.SelectedPatrolModeIndex = 1; // Coastal patrol
        Assert.False(fishing.CanStart);
        Assert.True(fishing.CacheMissing);
        Assert.False(fishing.NeedsMapScan);
        Assert.Equal("读取缓存", fishing.CacheActionLabel);

        // RefreshAtlas before consent must do nothing.
        await cache.RefreshAtlasAsync("unused");
        Assert.False(cache.State.Consented);
        Assert.Equal(0, realignCalls);

        // Read cache without any map scan.
        await cache.ReadAsync(confirm: true);
        Assert.True(cache.State.CacheLoaded);
        Assert.False(cache.State.HasAtlas);
        Assert.False(cache.State.Ready);
        Assert.False(fishing.CacheMissing);
        Assert.True(fishing.NeedsMapScan);
        Assert.Equal("刷新对齐", fishing.CacheActionLabel);
        Assert.Contains("地图扫描", fishing.IslandCacheStatus);
        Assert.False(fishing.CanStart);

        // Stationary remains completely decoupled even when HasAtlas is false.
        fishing.SelectedPatrolModeIndex = 0;
        Assert.True(fishing.CanStart);
        fishing.SelectedPatrolModeIndex = 1;

        // Post-scan atlas refresh promotes CacheLoaded -> Ready.
        await cache.RefreshAtlasAsync("scan_output");
        Assert.Equal(1, realignCalls);
        Assert.True(cache.State.Ready);
        Assert.True(cache.State.HasAtlas);
        Assert.False(fishing.NeedsMapScan);
        Assert.True(fishing.CanStart);
    }

    [Fact]
    public async Task ScanCompletionDuringRead_TriggersFollowUpAtlasRefresh()
    {
        var snap = new BetterPetitPlanet.GameTask.MapScanner.Reconstruct.GameCacheSnapshot(
            "fixture", "100022524", "navmesh_2_10000030_0.nav",
            new Dictionary<string, string>(), new BetterPetitPlanet.GameTask.MapScanner.Reconstruct.MapKey(2, 10000030));
        var noAtlas = new IslandMap(Fixture.Terrace().Island, DateTime.UnixEpoch, []);
        var aligned = Map();
        using var gate = new ManualResetEventSlim();
        string? observedAtlasDir = null;

        var cache = new IslandCacheSessionService(
            (_, ct) =>
            {
                Assert.True(gate.Wait(TimeSpan.FromSeconds(5), ct));
                return new(true, Map: noAtlas, Snapshot: snap);
            },
            new(),
            (_, source, _, dir, _) =>
            {
                observedAtlasDir = dir;
                return new(true, Map: aligned, Snapshot: snap, Source: source);
            });

        var readTask = cache.ReadAsync(confirm: true);
        Assert.True(cache.State.Loading);
        await cache.RefreshAtlasAsync("post_scan_dir");
        gate.Set();
        await readTask;

        Assert.Equal("post_scan_dir", observedAtlasDir);
        Assert.True(cache.State.Ready);
        Assert.True(cache.State.HasAtlas);
    }

    [Fact]
    public void ResolveAtlasDirectory_PrefersBppInstallRoot()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bpp_atlas_root_{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempRoot, "data", "map_scanner", "output");
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, IslandAtlasBinding.RegistrationFileName), "{}");
        File.WriteAllBytes(Path.Combine(outDir, IslandAtlasBinding.StitchedImageFileName), [1, 2, 3]);
        string? prev = Environment.GetEnvironmentVariable("BPP_INSTALL_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("BPP_INSTALL_ROOT", tempRoot);
            Assert.Equal(Path.GetFullPath(outDir), IslandAtlasBinding.ResolveAtlasDirectory(null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BPP_INSTALL_ROOT", prev);
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
