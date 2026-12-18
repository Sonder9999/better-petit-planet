using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class NavigationOfflineReplayTest(ITestOutputHelper output)
{
    public sealed class ReplayFactAttribute : FactAttribute
    {
        public ReplayFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BPP_NAV_CACHE_SNAPSHOT")) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BPP_NAV_MAP_SCREENSHOT")))
                Skip = "Set BPP_NAV_CACHE_SNAPSHOT and BPP_NAV_MAP_SCREENSHOT for read-only cache/screenshot replay.";
        }
    }

    [ReplayFact]
    public async Task RealScreenshotLocatorAndRealCacheClosedLoopUseNoLiveDependencies()
    {
        string screenshot = Environment.GetEnvironmentVariable("BPP_NAV_MAP_SCREENSHOT")!;
        using var image = Cv2.ImRead(screenshot);
        Assert.False(image.Empty());
        var player = MapPlayerLocator.Locate(image);
        Assert.NotNull(player.Primary);
        Assert.Equal(MapPlayerLocateState.InView, player.State);
        Assert.NotNull(player.Primary.OrangeArrow);
        output.WriteLine($"Offline image {image.Width}x{image.Height}: marker={player.Primary.PlayerPos}, source={player.Primary.Source}");
        Assert.InRange(player.Primary.PlayerPos.X, 0, image.Width - 1);
        Assert.InRange(player.Primary.PlayerPos.Y, 0, image.Height - 1);
        Assert.NotNull(player.Primary.NameplateBBox);

        string root = Environment.GetEnvironmentVariable("BPP_NAV_CACHE_SNAPSHOT")!;
        string uidDir = Assert.Single(Directory.GetDirectories(Path.Combine(root, "Navmesh"), "Uid_*"));
        string uid = Path.GetFileName(uidDir)["Uid_".Length..];
        string navPath = Assert.Single(Directory.GetFiles(uidDir, "navmesh_*.nav"));
        string[] parts = Path.GetFileNameWithoutExtension(navPath).Split('_');
        var scope = new NavigationScope(uid, int.Parse(parts[1]), int.Parse(parts[2]), new WorldGrid());
        var map = OfflineNavigationMap.Load(root, scope);
        Assert.True(map.EvidencePaths.Count >= 7);
        var topology = map.Topology;
        GridCell? start = null;
        GridCell goal = default;
        for (int r = 2; r < topology.Rows - 2 && start is null; r++)
            for (int c = 2; c < topology.Cols - 5 && start is null; c++)
            {
                var candidate = new GridCell(c, r);
                if (Enumerable.Range(-1, 6).All(i => topology.IsWalkable(new(c + i, r))) &&
                    Enumerable.Range(0, 4).All(i => topology.GetEdges(new(c + i, r)).Any(e => e.To == new GridCell(c + i + 1, r))))
                {
                    start = candidate; goal = new(c + 4, r);
                }
            }
        Assert.NotNull(start);
        string outRoot = Path.Combine(AppContext.BaseDirectory, "output", "real-nav-replay-" + Guid.NewGuid().ToString("N"));
        try
        {
            var obstacles = new DynamicObstacleStore(outRoot, scope);
            var runtime = new CacheReplayRuntime(scope, start.Value);
            var result = await new LiveCacheNavExecutor(topology, obstacles, runtime).NavigateAsync(start.Value, goal);
            Assert.True(result.Success, result.Detail);
            Assert.Equal(4, result.Steps);
            output.WriteLine($"Real-cache offline executor: {start} -> {goal}, steps={result.Steps}, walkable={topology.WalkableCellCount}.");
            Assert.Empty(topology.Stairs);
        }
        finally { if (Directory.Exists(outRoot)) Directory.Delete(outRoot, true); }
    }

    private sealed class CacheReplayRuntime(NavigationScope scope, GridCell start) : ILiveCacheNavigationIo
    {
        private GridCell _cell = start;
        public Task<NavigationPosition?> LocateAsync(CancellationToken ct) => Task.FromResult<NavigationPosition?>(new(scope, _cell, "offline simulated start"));
        public Task<NavigationMoveResult> MoveAsync(NavigationEdge edge, string key, int holdMilliseconds, CancellationToken ct)
        {
            _cell = edge.To;
            return Task.FromResult(new NavigationMoveResult(true, scope, _cell, [], "offline simulated endpoint"));
        }
    }
}
