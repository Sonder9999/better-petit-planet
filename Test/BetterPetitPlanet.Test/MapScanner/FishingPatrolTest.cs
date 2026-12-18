using System.IO;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.GameTask.Navigation;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class FishingPatrolTest
{
    [Fact]
    public void AtlasEdgeCropPreservesAbsoluteOriginAndClipsOnlyUsableViews()
    {
        var view = new Rect(100, 50, 800, 400);
        Rect Crop(int col, int row) => IslandNavigationContext.AtlasEdgeCrop(view, new Point2d(500, 250),
            new GridCell(col, row), 10, 8, 120, 100);
        Assert.Equal(view, Crop(60, 50));
        Assert.Equal(new Rect(350, 170, 550, 280), Crop(20, 15));
        Assert.Equal(new Rect(100, 50, 550, 280), Crop(100, 85));
        Assert.Equal(view, Crop(1, 50));
        Assert.Equal(view, Crop(60, 99));
    }

    [Theory]
    [InlineData(10, 10, true)]
    [InlineData(12, 11, true)]
    [InlineData(13, 10, false)]
    [InlineData(double.NaN, 10, false)]
    public void ClosureRequiresMeasuredArrival(double col, double row, bool expected) =>
        Assert.Equal(expected, CoastalPatrolExecutor.IsLoopClosureConfirmed(col, row, new(10, 10)));

    [Fact]
    public void LongOrthogonalConnectorRespectsReprobeDistanceBound()
    {
        var (terrain, nav, scope) = NavigationTopologyTest.Flat(80, 30);
        var map = new OfflineNavigationMap(NavigationTopology.Build(terrain, nav, scope), []);
        using var atlas = new Mat(30 * 8, 80 * 8, MatType.CV_8UC3, Scalar.Black);
        using var context = new IslandNavigationContext(map, atlas);
        var cells = Enumerable.Range(2, 70).Select(c => new GridCell(c, 15)).ToArray();
        var points = context.SimplifyCacheLineOfSight(cells, 12);
        Assert.Equal(cells[0], points[0]);
        Assert.Equal(cells[^1], points[^1]);
        Assert.All(points.Zip(points.Skip(1)), pair =>
            Assert.InRange(double.Hypot(pair.Second.Col - pair.First.Col, pair.Second.Row - pair.First.Row), 1, 12));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void ExteriorWaterExcludesPondAndRaisedDeckBlocksEveryLeg(int shift)
    {
        const int w = 60, h = 50;
        var (model, nav, scope) = NavigationTopologyTest.Flat(w, h);
        var perception = new RichCachePerception(new bool[h,w], new bool[h,w], new bool[h,w],
            new bool[h,w], new bool[h,w], new float[h,w]);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                bool sea = y < 8 || y >= h - 8 || x < 8 || x >= w - 8;
                model.TerrainGrid[y,x] = sea ? 0 : 2;
                model.WalkableGrid[y,x] = sea ? 0 : 1;
                nav.Height[y,x] = sea ? -.5f : -.1f;
                if (x >= 20 + shift && x < 24 + shift && y >= h - 10)
                    nav.Height[y,x] = .18f;
            }
        perception.InlandWater[25,30] = true;
        model.TerrainGrid[25,30] = 1;
        var coast = CoastGeometry.Extract(model, nav, perception, scope.Grid.MetersPerCell);
        Assert.False(coast.Ocean[25,30]);
        Assert.Contains(new GridCell(22 + shift, 39), coast.DockMask);
        var topology = NavigationTopology.Build(model, nav, scope,
            new() { Obstacles = [new("deck", coast.DockMask.ToArray(), "test")] }, perception);
        var map = new OfflineNavigationMap(topology, []) { Terrain = model, Perception = perception, Coast = coast };
        var origin = new GridCell(20, 25);
        var plan = WaterlinePatrolPlanner.Plan(map, origin, 12);
        Assert.True(plan.ClosedLoop);
        Assert.Equal(origin, plan.Legs[^1].Cells[^1]);
        Assert.Equal(4, plan.Inland.Count);
        Assert.Equal(new[] { 0d, 90, 180, 270 }, plan.Inland.Select(s => s.WaterFacingYawDeg).Order());
        Assert.InRange(plan.Coast.Count, 8, 12);
        Assert.Equal(plan.Coast.Count, plan.Coast.DistinctBy(s => s.Cell).Count());
        Assert.All(plan.Legs.SelectMany(l => l.Cells), c => Assert.DoesNotContain(c, coast.DockMask));
        Assert.All(plan.Coast, s =>
        {
            Assert.InRange(s.WaterlineMeters, .85, 1.65);
            Assert.Equal(s.WaterlineMeters, WaterlinePatrolPlanner.DistanceToOceanMeters(map, s.Cell), 5);
            var angle = s.SeaFacingYawDeg!.Value * Math.PI / 180;
            Assert.True(coast.Ocean[s.Cell.Row - (int)Math.Round(5 * Math.Cos(angle)),
                                    s.Cell.Col + (int)Math.Round(5 * Math.Sin(angle))]);
        });
    }

    [Fact]
    public void BankExitOnlyUsesUnblockedDryNeighbor()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(7, 7);
        var perception = new RichCachePerception(new bool[7,7], new bool[7,7], new bool[7,7],
            new bool[7,7], new bool[7,7], new float[7,7]);
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope), []) { Perception = perception };
        var start = new GridCell(3, 3);
        var blocked = new HashSet<GridCell> { start, new(2, 3), new(4, 3) };
        perception.InlandWater[4,3] = true;
        Assert.Equal(new GridCell(3, 2), InlandPatrolExecutor.FindBankExit(map, start, blocked, 0));
        blocked.Remove(new(2, 3));
        perception.InlandWater[4,2] = true;
        Assert.Equal(new GridCell(3, 2), InlandPatrolExecutor.FindBankExit(map, start, blocked, 0));
        double Step() => InlandPatrolExecutor.BankExitDistance(map, blocked, 0, start, new(3, 2), 2.8, 2.6);
        Assert.Equal(.8, Step(), 5);
        blocked.Add(new(3, 1));
        Assert.Equal(.6 * scope.Grid.MetersPerCell, Step(), 5);
        blocked.Add(new(2, 3));
        perception.HardColliders[2,3] = true;
        Assert.Null(InlandPatrolExecutor.FindBankExit(map, start, blocked, 0));
    }

    [Fact]
    public void BankApproachRequiresKnownDryCorridorAndBoundedStep()
    {
        Assert.True(WaterlinePatrolPlanner.WithinCoastalArrivalWindow(1.16, 1.06));
        Assert.False(WaterlinePatrolPlanner.WithinCoastalArrivalWindow(1.16, 1.45));
        Assert.False(WaterlinePatrolPlanner.WithinCoastalArrivalWindow(1.26, 1.06));
        Assert.False(WaterlinePatrolPlanner.WithinCoastalArrivalWindow(.5, .84));
        Assert.False(WaterlinePatrolPlanner.WithinCoastalArrivalWindow(.5, 1.66));
        Assert.False(WaterlinePatrolPlanner.WithinCoastalArrivalWindow(.5, double.NaN));
        const int n = 30;
        var (model, nav, scope) = NavigationTopologyTest.Flat(n, n);
        var perception = new RichCachePerception(new bool[n,n], new bool[n,n], new bool[n,n],
            new bool[n,n], new bool[n,n], new float[n,n]);
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < n; x++)
            {
                model.TerrainGrid[y,x] = model.WalkableGrid[y,x] = 0;
                nav.Height[y,x] = -.5f;
            }
        var coast = CoastGeometry.Extract(model, nav, perception, scope.Grid.MetersPerCell);
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope), [])
            { Terrain = model, Perception = perception, Coast = coast };
        bool Approach(int row, double meters) => CoastalPatrolExecutor.CanApproachBank(map, null, 15, row, 0, meters);
        Assert.True(Approach(7, .55));
        Assert.False(Approach(7, .56));
        Assert.False(Approach(5, .3));
        Assert.False(Approach(18, .5));
        perception.HardColliders[6,15] = true;
        Assert.False(Approach(7, .55));
    }

    [Fact]
    public void WaterMarginUsesFractionalPoseAndDryRimWidth()
    {
        Assert.Equal(.30, WaterlinePatrolPlanner.DistanceToWaterCell(1, 3, new(2, 3), .6), 5);
        Assert.Equal(.90, WaterlinePatrolPlanner.DistanceToWaterCell(0, 3, new(2, 3), .6), 5);
        Assert.Equal(.75, WaterlinePatrolPlanner.DistanceToWaterCell(.25, 3, new(2, 3), .6), 5);
        Assert.Equal(0, WaterlinePatrolPlanner.DistanceToWaterCell(1.75, 3, new(2, 3), .6));
    }

    [Fact]
    public void CoastOnlyPlanSupportsOneWayDockDepartureAndNeverReentersDockMask()
    {
        const int w = 60, h = 50;
        var (model, nav, scope) = NavigationTopologyTest.Flat(w, h);
        var perception = new RichCachePerception(new bool[h, w], new bool[h, w], new bool[h, w],
            new bool[h, w], new bool[h, w], new float[h, w]);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                bool sea = y < 8 || y >= h - 8 || x < 8 || x >= w - 8;
                model.TerrainGrid[y, x] = sea ? 0 : 2;
                model.WalkableGrid[y, x] = sea ? 0 : 1;
                nav.Height[y, x] = sea ? -.5f : -.1f;
                if (x >= 24 && x < 28 && y >= h - 10)
                    nav.Height[y, x] = .18f;
            }

        var coast = CoastGeometry.Extract(model, nav, perception, scope.Grid.MetersPerCell);
        var dockOrigin = new GridCell(26, h - 7); // directly on the raised wooden pier over water
        Assert.Contains(dockOrigin, coast.DockMask);

        var topology = NavigationTopology.Build(model, nav, scope,
            new() { Obstacles = [new("dock_mask", coast.DockMask.ToArray(), "test")] }, perception);
        var map = new OfflineNavigationMap(topology, []) { Terrain = model, Nav = nav, Perception = perception, Coast = coast };

        var plan = WaterlinePatrolPlanner.PlanCoastOnly(map, dockOrigin, samples: 12);
        Assert.True(plan.StartedOnDock);
        Assert.True(plan.DockExitPath.Count >= 2);
        Assert.DoesNotContain(plan.LoopEntryCell, coast.DockMask);
        Assert.True(plan.ClosedLoop);
        Assert.InRange(plan.Stops.Count, 8, 12);
        Assert.All(plan.Legs.SelectMany(l => l.Cells), c => Assert.DoesNotContain(c, coast.DockMask));
        Assert.Equal(plan.LoopEntryCell, plan.Legs[^1].Cells[^1]);
    }

    [Fact]
    public void RenderRealIslandCoastalPatrolPreviewWhenRequested()
    {
        string? outDir = Environment.GetEnvironmentVariable("BPP_COAST_PREVIEW_OUT");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        Directory.CreateDirectory(outDir);
        using var ctx = new IslandNavigationContext(NullLogger.Instance);
        Assert.True(ctx.EnsureLoaded());
        var map = Assert.IsType<OfflineNavigationMap>(ctx.Map);
        var plan = ctx.PlanCoastalPatrol(origin: null, totalStops: 28, clockwise: false);
        Assert.NotNull(plan);
        Assert.NotEmpty(plan!.Stops);
        Assert.True(plan.ClosedLoop);
        Assert.All(plan.Legs.SelectMany(l => l.Cells), c => Assert.DoesNotContain(c, map.Coast!.DockMask));

        int rawCells = plan.Legs.Sum(l => l.Edges.Count);
        int losSegments = plan.Legs.Sum(l => Math.Max(0, ctx.SimplifyCacheLineOfSight(l.Cells).Count - 1));

        // Also validate start_on_dock departure on the real island's dock!
        bool dockDepartureOk = true;
        int dockExitSteps = 0;
        if (map.Coast!.DockMask.Count > 0)
        {
            var dockDeckCell = map.Coast.DockMask
                .Where(c => map.Coast.Ocean[c.Row, c.Col] && map.Nav!.Coverage[c.Row, c.Col] >= 0.5f)
                .OrderByDescending(c => c.Row)
                .FirstOrDefault();
            if (dockDeckCell != default)
            {
                var dockPlan = ctx.PlanCoastalPatrol(origin: dockDeckCell, totalStops: 28, clockwise: false);
                dockDepartureOk = dockPlan is { StartedOnDock: true, ClosedLoop: true } &&
                                  dockPlan.DockExitPath.Count >= 2 &&
                                  !map.Coast.DockMask.Contains(dockPlan.LoopEntryCell) &&
                                  dockPlan.Legs.SelectMany(l => l.Cells).All(c => !map.Coast.DockMask.Contains(c));
                dockExitSteps = dockPlan?.DockExitPath.Count ?? 0;
            }
        }
        Assert.True(dockDepartureOk);

        string pngPath = Path.Combine(outDir, "coastal_patrol_preview.png");
        using (var img = CoastalPatrolRenderer.Render(map, plan, ctx.DynamicObstacles, plan.LoopEntryCell))
        {
            Cv2.ImEncode(".png", img, out byte[] bytes);
            File.WriteAllBytes(pngPath, bytes);
        }

        string summaryPath = Path.Combine(outDir, "coastal_patrol_preview_summary.json");
        File.WriteAllText(summaryPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            Map = $"{map.Topology.Scope.Scene}_{map.Topology.Scope.MapId}",
            Grid = $"{map.Topology.Cols}x{map.Topology.Rows}",
            Origin = plan.LoopEntryCell,
            StopCount = plan.Stops.Count,
            ClosedLoop = plan.ClosedLoop,
            RawLoopEdges = rawCells,
            SmoothedLosChords = losSegments,
            JumpEdgesInLoop = plan.Legs.Sum(l => l.Edges.Count(e => e.Kind == NavigationEdgeKind.Jump)),
            DockMaskCells = map.Coast.DockMask.Count,
            DockOverlapCells = plan.Legs.SelectMany(l => l.Cells).Count(c => map.Coast.DockMask.Contains(c)),
            DockDepartureVerified = dockDepartureOk,
            DockExitSteps = dockExitSteps,
            MinWaterlineM = Math.Round(plan.Stops.Min(s => s.WaterlineMeters), 2),
            MaxWaterlineM = Math.Round(plan.Stops.Max(s => s.WaterlineMeters), 2)
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    [Fact]
    public void VerifySavedMapFramesRegistrationWhenRequested()
    {
        string? pathsEnv = Environment.GetEnvironmentVariable("BPP_VERIFY_MMAP_FRAMES");
        if (string.IsNullOrWhiteSpace(pathsEnv)) return;

        using var ctx = new IslandNavigationContext(NullLogger.Instance);
        Assert.True(ctx.EnsureLoaded());
        Assert.True(ctx.HasAtlas);

        var lines = new List<string>();
        foreach (string path in pathsEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var img = Cv2.ImRead(path, ImreadModes.Color);
            var loc = BetterPetitPlanet.GameTask.MapScanner.MapPlayerLocator.Locate(
                img, targetName: null, ocrEngine: null, applyHudMask: true,
                requireBlueLocalNameplate: false, allowNameplateOnlyFallback: true);
            var px = loc.Primary?.PlayerPos ?? new Point2d(img.Width * 0.5, img.Height * 0.5);
            var excl = BetterPetitPlanet.GameTask.MapScanner.MapPlayerLocator.GetViewportExclusions(loc);
            double? zf = IslandNavigationContext.EstimateMapZoomFraction(img);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var fix = ctx.TryLocalizeOnGrid(img, px, excl);
            sw.Stop();
            lines.Add($"{Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileName(path)} | State={loc.State} Px=({px.X:F0},{px.Y:F0}) Zoom={zf:F2} | Fix={(fix is null ? "NULL" : $"({fix.Col:F2},{fix.Row:F2}) Cell=({fix.NearestCell.Col},{fix.NearestCell.Row}) L{fix.Layer} {fix.ElevationM:F1}m Scale=({fix.PxPerCellX:F1},{fix.PxPerCellY:F1}) Corr={fix.Correlation:F3}")} | {sw.ElapsedMilliseconds}ms");
        }
        string? reportPath = Environment.GetEnvironmentVariable("BPP_VERIFY_MMAP_REPORT");
        if (!string.IsNullOrWhiteSpace(reportPath))
            File.WriteAllLines(reportPath, lines);
    }
}
