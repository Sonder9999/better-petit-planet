using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Planning;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Sites;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class FishingTourPlannerTest(ITestOutputHelper output)
{
    private readonly FishingConfig _config = new() { PatrolPlanner = PatrolPlanner.SpotTour };
    private readonly MotionProfile _profile = new();
    private static readonly CellId Origin = new(1, 1, 0);

    private static INavGridProvider Grid(Func<int, int, bool> wet, double height = 0, bool terrace = false)
    {
        var cells = Fixture.Rectangle(44, 34).Select(c =>
        {
            var (x, y, _) = c.Id;
            int layer = terrace && x >= 22 ? 1 : 0;
            var cell = Fixture.Cell(new(x, y, layer));
            return wet(x, y) ? cell with
            {
                Surface = Surface.Blocked, Tags = Region.Water, WaterSurfaceM = .6 * layer,
                BankLayer = layer, WaterBodyId = x < 10 ? 1 : 2
            } : cell with { ElevationM = layer * .6 + height };
        });
        CellId a = new(21, 8, 0), b = new(22, 8, 1);
        GridLink[] links = terrace ? [new(a, b, EdgeKind.Stair, "up"), new(b, a, EdgeKind.Stair, "down")] : [];
        return GridEdgeBuilder.Build(Fixture.Metadata(44, 34), cells, links);
    }

    private FishingSites Generate(INavGridProvider grid) =>
        new FishingSiteGenerator(_config, _profile).Generate(grid, Fixture.Empty(grid), Origin, default);

    [Fact]
    public void FishingSiteGenerator_DikeSharesTwoPondsAndUsesExtendedReach()
    {
        var grid = Grid((x, y) => (x is >= 6 and <= 9 or >= 11 and <= 14) && y is >= 5 and <= 10);
        var sites = Generate(grid);
        Assert.Equal(2, sites.Bodies.Length);
        Assert.Equal(0, sites.Bodies[0].Mask & sites.Bodies[1].Mask);
        var shared = Assert.Single(sites.Candidates, s => s.Stand == new CellId(10, 11, 0) && s.BodyYawDeg == 0);
        Assert.Equal(2, shared.WaterBodyIds.Length);
        Assert.Equal(0, shared.PenaltySec);
        Assert.All(sites.Bodies, body => Assert.False((body.Mask & shared.Covered).IsZero));
        _config.SidestepReachCells = 0;
        var reduced = Assert.Single(Generate(grid).Candidates, s => s.Id == shared.Id);
        Assert.True(BigInteger.PopCount(shared.Covered) > BigInteger.PopCount(reduced.Covered));
    }

    [Theory]
    [InlineData(.45, true)]
    [InlineData(.46, false)]
    public void FishingSiteGenerator_UsesInclusiveConfiguredDrop(double height, bool allowed)
    {
        var grid = Grid((x, y) => x is >= 5 and <= 8 && y is >= 5 and <= 8, height);
        var sites = Generate(grid);
        Assert.Equal(allowed, sites.Candidates.Any());
        if (!allowed) Assert.Equal(sites.Bodies[0].Mask, sites.Bodies[0].Height);
        _config.MaxCastDropM = .65;
        Assert.NotEmpty(Generate(grid).Candidates);
    }

    [Fact]
    public void FishingSiteGenerator_OnlyConnectedBanksOfLongWaterProduceSweeps()
    {
        var grid = Grid((x, y) => x is >= 6 and <= 25 && y is >= 5 and <= 7);
        var sites = Generate(grid);
        var sweep = sites.Candidates.First(s => s.Kind == SpotKind.Sweep);
        Assert.True(sweep.Path.Length >= _config.SweepMinLengthCells);
        Assert.All(sweep.Path, p => Assert.Equal(sweep.Stand.Layer, p.Layer));
        foreach (var (a, b) in sweep.Path.Zip(sweep.Path.Skip(1))) Assert.Contains(grid.EdgesFrom(a), e => e.To == b);
        var bits = sites.Candidates.Where(p => p.Kind == SpotKind.Point && sweep.Path.Contains(p.Stand) &&
            p.BodyYawDeg == sweep.BodyYawDeg).Aggregate(BigInteger.Zero, (v, p) => v | p.Covered);
        Assert.Equal(bits, sweep.Covered);
        Assert.Contains(new SpotSelector(_config, _profile, .6).Select(sites, default).Spots, s => s.Kind == SpotKind.Sweep);
        _config.SweepMinLengthCells = 21;
        Assert.DoesNotContain(Generate(grid).Candidates, s => s.Kind == SpotKind.Sweep);
    }

    private static FishingSpot Point(int x, double yaw, int bits) => new($"{x}_{yaw}", SpotKind.Point,
        new(x, 3, 0), [], yaw, yaw, [1], bits, 1, 0);

    [Fact]
    public void SpotSelector_ExtraStopCostsLessThanTwoTurns()
    {
        var sites = new FishingSites([Point(2, 90, 15), Point(3, 0, 3), Point(4, 0, 12)],
            [new(1, 15, 4, 0, 0, 0, 0)], []);
        var selector = new SpotSelector(_config, _profile, .6);
        var result = selector.Select(sites, default);
        Assert.Equal(2, result.Spots.Length);
        Assert.True(result.Spots.Sum(selector.Seconds) < selector.Seconds(sites.Candidates[0]));
        Assert.Equal(1, Assert.Single(result.Coverage).Ratio);
        _config.SideCastAllowed = true;
        var views = new ViewCostTable(_config, _profile);
        Assert.Equal(0, views.View(90));
        Assert.Equal(0, views.View(-90));
        Assert.Equal(180, views.View(180));
        Assert.Equal(90, views.View(0, 90));
    }

    [Fact]
    public void SpotSelector_SmallPondRequiresOneSpotOrFullQuota()
    {
        var selector = new SpotSelector(_config, _profile, .6);
        var sites = new FishingSites([Point(1, 0, 127), Point(2, 90, 896)], [new(1, 1023, 10, 0, 0, 0, 0)], []);
        var single = selector.Select(sites, default);
        Assert.Single(single.Spots);
        Assert.Contains("SmallPondSingleSpot", single.Coverage[0].Reasons);
        var combined = selector.Select(sites with { Candidates = [Point(1, 0, 63), Point(2, 0, 192), Point(3, 90, 768)] }, default);
        Assert.True(combined.Coverage[0].Ratio >= .85);
        _config.SelectorTimeLimitMs = 0;
        Assert.Contains("SelectorTimeout", selector.Select(sites, default).Coverage[0].Reasons);
    }

    [Fact]
    public void ReplanRemaining_ClustersViewsAndReportsDisconnectedNodes()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(20, 8), Fixture.Rectangle(20, 8).Where(c => c.Id.Col != 15), []);
        var graph = new FishingTravelGraph(grid, Fixture.Empty(grid), FishingPatrolRunner.InlandPolicy, _profile, default);
        var matrix = new TourCostMatrix(graph, [Point(2, 90, 1), Point(3, 0, 2), Point(4, 90, 4),
            Point(5, 0, 8), Point(18, 0, 16)], _config, _profile, .6, default);
        Assert.True(double.IsPositiveInfinity(matrix[0, 4]));
        Assert.Equal("NoPath", matrix.Reason(0, 4));
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner());
        var result = planner.ReplanRemaining(matrix, matrix.Nodes, Origin, 0, default);
        Assert.Equal("NoPath", Assert.Single(result.Unreachable).Code);
        Assert.Equal(new double[] { 0, 0, 90, 90 }, result.Nodes.Select(s => s.ViewYawDeg));
        AssertFastReplan(planner, matrix, result.Nodes);
    }

    private void AssertFastReplan(FishingTourPlanner planner, TourCostMatrix matrix, ImmutableArray<FishingSpot> nodes)
    {
        var timer = Stopwatch.StartNew();
        var result = planner.ReplanRemaining(matrix, nodes.Skip(1), nodes[0].End, nodes[0].ViewYawDeg, default);
        timer.Stop();
        output.WriteLine($"Replan remaining={result.Nodes.Length} {timer.Elapsed.TotalMilliseconds:F2} ms");
        Assert.True(timer.ElapsedMilliseconds < 200);
        Assert.Equal(nodes.Length - 1, result.Nodes.Length + result.Unreachable.Length);
        Assert.DoesNotContain(nodes[0], result.Nodes);
    }

    [Fact]
    public async Task CoastSiteGenerator_OnlySpacedFallbacksAtSweepBoundaries()
    {
        var grid = await CoastFixture.LoadAsync();
        var sites = new CoastSiteGenerator(_config, _profile).Generate(grid, Fixture.Empty(grid), CoastFixture.Pier, default);
        var points = sites.Spots.Where(s => s.Kind == SpotKind.Point).ToArray();
        var sweeps = sites.Spots.Where(s => s.Kind == SpotKind.Sweep).ToArray();
        Assert.NotEmpty(sweeps);
        Assert.True(points.Length >= 2);
        Assert.All(points, p => Assert.Contains(sweeps, s => s.Stand == p.Stand || s.End == p.Stand));
        foreach (var p in points)
        foreach (var q in points.Where(q => q != p))
            Assert.True(FishingSpot.Distance(p.Stand, q.Stand) >= _config.CoastMinStopSpacingCells);
        var tour = Rehearse(grid, Fixture.Frame(CoastFixture.Pier), true);
        Assert.NotNull(tour.Departure);
        Assert.True(tour.Matrix.IsCoast);
        Assert.NotEmpty(sites.Policy.ExtraSeconds);
        Assert.All(tour.Legs, leg =>
        {
            Assert.True(sites.Policy.Forbidden.SetEquals(leg.Policy.Forbidden));
            Assert.Equal(sites.Policy.ExtraSeconds, leg.Policy.ExtraSeconds);
        });
        int first = sites.Spots.IndexOf(sites.Spots.MinBy(s => FishingSpot.Distance(sites.Departure.Exit, s.Stand))!);
        Assert.Equal(sites.Spots.Skip(first).Concat(sites.Spots.Take(first)).Select(s => s.Id), tour.Nodes.Select(s => s.Id));
        var remaining = tour.Nodes.Skip(1).ToArray();
        var reordered = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner())
            .ReplanRemaining(tour.Matrix, remaining, remaining[^1].Stand, 180, default);
        Assert.Equal(remaining, reordered.Nodes.ToArray());
        Assert.Contains(tour.Legs.SelectMany(l => l.Sweep), g => g.TravelPolicy?.Mode == TravelMode.Sprint);
        Assert.Empty(tour.Unreachable);
    }

    [Fact]
    public void CoastCorridorAvoidsReefAndKeepsTwoFreeRows()
    {
        var cells = Fixture.Rectangle(32, 9).Select(c => c.Id.Row switch
        {
            0 => c with { Surface = Surface.Blocked, Tags = Region.Ocean },
            1 when c.Id.Col == 0 => c with { Surface = Surface.Blocked, Tags = Region.Cliff },
            _ => c with { Tags = Region.Beach, ClearanceM = c.Id.Row == 1 ? .3 : .9 }
        });
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(32, 9), cells, []);
        var sites = new CoastSiteGenerator(_config, _profile).Generate(grid, Fixture.Empty(grid), new(12, 2, 0), default);
        var policy = sites.Policy;
        Assert.Equal(.45, policy.TurnPenaltySeconds);
        Assert.Equal(.30, policy.ExtraSeconds[new(1, 1, 0)]);
        Assert.Equal(new[] { 0, 0, .25, .9, 2.6 }, Enumerable.Range(1, 5)
            .Select(row => policy.ExtraSeconds.GetValueOrDefault(new CellId(12, row, 0))));
        Assert.Equal(new CellId(2, 2, 0), sites.Spots[0].Stand);
        Assert.Equal(sites.Spots[0].Stand, sites.Spots.First(s => s.Kind == SpotKind.Sweep).Path[0]);
        var plan = new RoutePreRehearsalPlanner().Rehearse(grid, Fixture.Empty(grid),
            new(Fixture.Frame(new(3, 2, 0)), [new(new(30, 2, 0), 1, false, null)], policy, _profile.Id));
        Assert.All(Assert.Single(plan.Segments).Edges, e => Assert.Equal(2, e.To.Row));
    }

    [Fact]
    public void RasterStaircaseDoesNotForcePixelWaypoints()
    {
        var cells = Fixture.Rectangle(48, 56).Select(c => c.Id.Row <= c.Id.Col
            ? c with { Surface = Surface.Blocked, Tags = Region.Ocean } : c with { Tags = Region.Beach });
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(48, 56), cells, []);
        var sites = new CoastSiteGenerator(_config, _profile).Generate(grid, Fixture.Empty(grid), new(1, 4, 0), default);
        var sweep = Assert.Single(sites.Spots, s => s.Kind == SpotKind.Sweep);
        Assert.InRange(sweep.Path.Length, 2, 8);
        Assert.All(sweep.Path.Zip(sweep.Path.Skip(1)), p => Assert.True(FishingSpot.Distance(p.First, p.Second) >= 6));
    }

    [Fact]
    public void UntaggedSeaEdgeAdmitsOnlyDirectSafeLowLand()
    {
        var cells = Fixture.Rectangle(9, 4).Select(c => c.Id.Row switch
        {
            0 => c with { Surface = Surface.Blocked, Tags = Region.Ocean },
            1 => c.Id.Col switch
            {
                1 => c with { NoLanding = true }, 2 => c with { Narrow = true },
                3 => c with { StepSeam = true, Surface = Surface.Blocked }, 4 => c with { Tags = Region.Crop },
                5 => c with { Tags = Region.Dock }, 6 => Fixture.Cell(new(6, 1, 1)),
                7 => c with { Tags = Region.Cliff, Surface = Surface.Blocked },
                8 => c with { Tags = Region.Waterfall, Surface = Surface.Blocked },
                _ => c
            },
            _ => c
        });
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(9, 4), cells, []);
        var points = new CoastContour(grid, default).Trace(grid, Fixture.Empty(grid), true, default, true);
        Assert.Equal(new CellId(0, 1, 0), Assert.Single(points).Cell);
    }

    [Fact]
    public void TravelGraphRejectsCheapInlandChordWhenShoreCostsApply()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(9, 5), Fixture.Rectangle(9, 5), []);
        var policy = Fixture.Policy() with { ExtraSeconds = grid.Cells.Where(c => c.Id.Row > 0 && c.Id.Col is > 0 and < 8)
            .ToImmutableDictionary(c => c.Id, _ => 3d) };
        var row = new FishingTravelGraph(grid, Fixture.Empty(grid), policy, _profile, default).Travel(new(0, 4, 0), default);
        var via = row.Via(new(8, 4, 0), 1).ToArray();
        Assert.Contains(new CellId(4, 0, 0), via);
        Assert.DoesNotContain(via, policy.ExtraSeconds.ContainsKey);
    }

    [Theory]
    [InlineData("moat")]
    [InlineData("grid")]
    [InlineData("terraces")]
    public void ComplexLayoutsRehearse(string layout)
    {
        var grid = Grid((x, y) => layout switch
        {
            "moat" => x is >= 6 and <= 36 && y is >= 5 and <= 28 && !(x is >= 9 and <= 33 && y is >= 8 and <= 25),
            "grid" => x is >= 5 and <= 34 && y is >= 5 and <= 26 && x % 8 < 5 && y % 8 < 5,
            _ => x is >= 6 and <= 8 && y is >= 4 and <= 28 || x is >= 26 and <= 39 && y is >= 5 and <= 25 && y % 8 < 4
        }, terrace: layout == "terraces");
        var tour = Rehearse(grid, Fixture.Frame(Origin), false);
        Assert.NotEmpty(tour.Coverage);
        if (layout == "terraces") Assert.Contains(tour.FullPlan.Segments, s => s.Kind == SegmentKind.Stair);
        if (layout == "moat") Assert.Contains(tour.Nodes, s => s.Kind == SpotKind.Sweep);
    }

    [Fact]
    public void FailedLegDoesNotLeakSegmentsAndReordersSuffix()
    {
        var grid = Grid((x, y) => (x is >= 5 and <= 9 or >= 18 and <= 22 or >= 31 and <= 35) && y is >= 5 and <= 9);
        var routes = new FailSecondLeg();
        var tour = new FishingTourPlanner(_config, _profile, routes)
            .Plan(grid, Fixture.Empty(grid), Fixture.Frame(Origin), false, _profile.Id, default);
        Assert.Equal(3, routes.Starts.Count);
        Assert.Equal(routes.Starts[1], routes.Starts[2]);
        Assert.Equal(2, tour.Nodes.Length);
        var failure = Assert.Single(tour.Unreachable);
        Assert.Equal("UnsafeEndpoint", failure.Code);
        Assert.DoesNotContain(failure.Spot, tour.Nodes);
        Assert.Contains(tour.Coverage, b => b.Ratio == 0 && b.Reasons.Contains("Unreachable"));
        Assert.Equal(tour.FullPlan.GoalEndIndices.Length, tour.Legs.Sum(l => l.Transfer.Length + l.Sweep.Length));
        Assert.Single(tour.FullPlan.Anchors.Where(a => a.Reason == FixReason.Start));
        Assert.Equal(tour.FullPlan.TotalSeconds, tour.FullPlan.Segments[^1].ElapsedSeconds, 6);
        Assert.Throws<OperationCanceledException>(() => new FishingTourPlanner(_config, _profile, routes)
            .Plan(grid, Fixture.Empty(grid), Fixture.Frame(Origin), false, _profile.Id, new(true)));
    }

    private sealed class FailSecondLeg : IRoutePlanner
    {
        internal List<TwinFrame> Starts { get; } = [];
        public RoutePlan Rehearse(INavGridProvider grid, ObstacleView overlay, RouteRequest request, CancellationToken ct)
        {
            Starts.Add(request.Start);
            if (Starts.Count == 2) throw new NavPlanException("UnsafeEndpoint", request.Goals[^1].Cell, "test");
            return new RoutePreRehearsalPlanner().Rehearse(grid, overlay, request, ct);
        }
    }

    [Fact]
    public void MissingCoverageReportsTerrainEvidence()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(22, 8), Fixture.Rectangle(22, 8).Select(c =>
        {
            var (x, y, _) = c.Id;
            if (x == 16) return c with { Surface = Surface.Blocked };
            if (y != 4 || x % 5 != 0 || x == 0) return c;
            return c with { Tags = Region.Water, Surface = x == 5 ? Surface.Unknown : Surface.Blocked,
                WaterSurfaceM = x == 5 ? null : x == 10 ? -.6 : 0 };
        }), []);
        var obs = Fixture.Empty(grid) with { Blocked = [new(15, 4, 0)] };
        var sites = new FishingSiteGenerator(_config, _profile).Generate(grid, obs, Origin, default);
        var selection = new SpotSelector(_config, _profile, .6).Select(sites, default);
        Assert.Equal(new[] { "UnknownWater", "HeightDifference", "Occluded", "Unreachable" },
            selection.Coverage.SelectMany(b => b.Reasons));
    }

    [Fact]
    public async Task CoordinatorUsesConfiguredPlannerAndPreviewsCompiledSweeps()
    {
        var grid = await CoastFixture.LoadAsync();
        var map = grid.Metadata with { Entrance = new("pier", new(19, 29), 0, 0, 0, 0) };
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            var coordinator = new NavRunCoordinator(new StaticGridNavMapSource(new(1, map, [.. grid.Cells], [])),
                options: new() { UseCrossProcessMutex = false, DiagnosticsRoot = tmp.FullName, Fishing = () => _config });
            var snapshots = new List<MinimapSnapshot>();
            coordinator.MinimapUpdated += snapshots.Add;
            var run = await coordinator.RunAsync(new(Guid.NewGuid(), NavCase.FishCoast, RunMode.Rehearse,
                "test", _profile.Id, [], 1, TimeSpan.FromSeconds(3), null, null));
            Assert.Equal("Completed", run.Outcome);
            var preview = snapshots.First();
            Assert.Contains(preview.TourNodes, n => n.SweepEnd.HasValue);
            Assert.Equal(preview.TourNodes.Length, run.CompletedGoals);
            Assert.True(preview.TourPath.Length > preview.TourNodes.Length);
            Assert.Equal(preview.Telemetry?.EstimatedSeconds, snapshots.Last().Telemetry?.EstimatedSeconds);
        }
        finally { tmp.Delete(recursive: true); }
    }

    [Fact]
    public async Task SkippedLegReplansFromCurrentPoseWithoutRevisitingCompletedNodes()
    {
        var grid = Grid((x, y) => (x is >= 5 and <= 9 or >= 18 and <= 22 or >= 31 and <= 35) && y is >= 5 and <= 9);
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner());
        var expected = planner.Plan(grid, Fixture.Empty(grid), Fixture.Frame(CoastFixture.Pier), false, _profile.Id, default);
        var blocked = expected.Nodes[1].Stand;
        await using var session = new CoastSession(grid)
        {
            BeforeArrival = goal =>
            {
                if (goal.Cell == blocked) throw new NavPlanException("NoPath", blocked, "test");
            }
        };
        var request = new NavRunRequest(Guid.NewGuid(), NavCase.LakeCover, RunMode.Rehearse,
            "test", _profile.Id, [], 1, TimeSpan.FromSeconds(3), null, null);
        var summary = await FishingRunHelper.RunTourAsync(planner, request, session, null,
            new SessionObstacleOverlay(grid), null, null, default);
        Assert.Null(summary.FailureCode);
        Assert.Equal(1, summary.SkippedStops);
        Assert.Equal(2, summary.VisitedStops);
        Assert.Equal(expected.Nodes[2].Stand, Assert.Single(session.Batches[^1].Goals).Cell);
        Assert.True(planner.Drifted(session.Current.State, CoastFixture.Pier));
        Assert.False(planner.Drifted(session.Current.State, expected.Nodes[2].Stand));
    }

    private FishingTour Rehearse(INavGridProvider grid, TwinFrame frame, bool coast)
    {
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner(_profile));
        var timer = Stopwatch.StartNew();
        var tour = planner.Plan(grid, Fixture.Empty(grid), frame, coast, _profile.Id, default);
        timer.Stop();
        output.WriteLine($"coast={coast} nodes={tour.Nodes.Length} sweeps={tour.Nodes.Count(s => s.Kind == SpotKind.Sweep)} " +
            $"turns={tour.EstimatedTurns} elapsed={timer.Elapsed.TotalMilliseconds:F2} ms unreachable={tour.Unreachable.Length} " +
            $"estimated={tour.EstimatedLoopSec:F1}s bodies={tour.Coverage.Length}");
        foreach (var b in tour.Coverage) output.WriteLine($"body={b.BodyId} {b.Covered}/{b.Total} {b.Ratio:P1} {string.Join(',', b.Reasons)}");
        foreach (var u in tour.Unreachable) output.WriteLine($"{u.Target} {u.Code}");
        Assert.NotEmpty(tour.Nodes);
        Assert.NotEmpty(tour.FullPlan.Segments);
        Assert.All(tour.Unreachable, f => Assert.False(string.IsNullOrEmpty(f.Code)));
        Assert.All(tour.Coverage, b => Assert.True(b.Ratio >= _config.BodyCoverageTarget || b.Reasons.Length > 0));
        Assert.True(tour.FullPlan.Trajectory.Zip(tour.FullPlan.Trajectory.Skip(1)).All(p => p.First.Seconds <= p.Second.Seconds));
        Assert.Equal(tour.FullPlan.Segments.Length - 1, tour.FullPlan.GoalEndIndices[^1]);
        Assert.True(timer.Elapsed.TotalSeconds <= 3);
        AssertFastReplan(planner, tour.Matrix, tour.Nodes);
        return tour;
    }

    [Fact]
    public async Task IslandSnapshotRehearseWhenAvailable()
    {
        string? root = Environment.GetEnvironmentVariable("BPP_FISHING_SNAPSHOT");
        if (root is null)
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "release", "data", "navigation", "cache_snapshot");
                if (Directory.Exists(candidate)) { root = candidate; break; }
            }
        var direct = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.nav", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc).Select(f => new FileInfo(f).Directory?.Parent?.Parent?.FullName)
            .FirstOrDefault(p => p != null && Directory.Exists(Path.Combine(p, "BlockTerrainInfo")) &&
                Directory.Exists(Path.Combine(p, "Navmesh"))) : null;
        if (direct is null) { output.WriteLine("No local island snapshot. Skipping optional regression."); return; }
        var grid = await new IslandCacheNavMapSource(snapshotRoot: direct).LoadAsync("island");
        var initial = NavRunCoordinator.BuildInitialTwinFrame(grid, 0);
        output.WriteLine($"snapshot={Path.GetFileName(direct)} start={initial.State.Col},{initial.State.Row},{initial.State.Layer}");
        var inland = Rehearse(grid, initial, false);
        var sea = Rehearse(grid, initial, true);
        var segments = sea.FullPlan.Segments;
        int shortCount = segments.Count(s => s.Edges.Sum(e => e.LengthM) <= 2);
        var origin = CoastSweepRunner.StartCell(grid, initial.State);
        var shore = CoastPatrolPlanner.Survey(grid, Fixture.Empty(grid), origin, CoastMode.Fine, true, default).Points;
        int goal = sea.Departure?.Goals.Length ?? 0;
        var sweepCells = new List<CellId>();
        foreach (var leg in sea.Legs)
        {
            goal += leg.Transfer.Length;
            int first = sea.FullPlan.GoalEndIndices[goal - 1] + 1;
            goal += leg.Sweep.Length;
            int end = sea.FullPlan.GoalEndIndices[goal - 1] + 1;
            sweepCells.AddRange(segments[first..end].SelectMany(s => s.Edges).Select(e => e.To));
        }
        var distances = sweepCells.Select(c => shore.Where(p => p.Cell.Layer == c.Layer)
            .Min(p => Math.Max(Math.Abs(c.Col - p.Cell.Col), Math.Abs(c.Row - p.Cell.Row)))).ToArray();
        int run = 0, longest = 0;
        foreach (var segment in segments)
        {
            run = segment.Edges.Length == 1 ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        output.WriteLine($"coast segments={segments.Length} short={shortCount} ({(double)shortCount / segments.Length:P2}) " +
            $"waypoints={sea.Legs.Sum(l => l.Sweep.Length)} sprint={segments.Count(s => s.Keys.HasFlag(KeyMask.Shift))} " +
            $"sweepCells={distances.Length} withinOne={distances.Count(d => d <= 1)} maxDistance={distances.Max()} " +
            $"longestSingleEdgeRun={longest}");
        Assert.Empty(sea.Unreachable);
        Assert.Contains(segments, s => s.Keys.HasFlag(KeyMask.Shift));
        Assert.True(distances.Max() <= 3);
        Assert.True(shortCount < segments.Length * .65);
        Assert.True(inland.Nodes.Length <= 35);
        Assert.True(inland.EstimatedTurns <= 25);
        Assert.True(sea.Nodes.Length <= 40);
    }

    [Fact]
    public void SpotSelector_ConsolidatesGreedyThreeStopSplitIntoOptimalPair()
    {
        // Pond has 10 cells (quota = 9): greedy picks center (0b0011111100 = 6 cells) first,
        // then left (0b1111100000 = +2) and right (0b0000011111 = +2) = 3 stops, whereas left + right alone covers all 10 in 2 stops!
        var center = new FishingSpot("center", SpotKind.Point, new(5, 3, 0), [], 0, 0, [1], 0b0011111100, 1, 0);
        var left = new FishingSpot("left", SpotKind.Point, new(3, 3, 0), [], 0, 0, [1], 0b1111100000, 1, 0);
        var right = new FishingSpot("right", SpotKind.Point, new(7, 3, 0), [], 0, 0, [1], 0b0000011111, 1, 0);
        var sites = new FishingSites([center, left, right], [new(1, 0b1111111111, 10, 0, 0, 0, 0)], []);
        var result = new SpotSelector(_config, _profile, .6).Select(sites, default);
        Assert.Equal(2, result.Spots.Length);
        Assert.Equal(1.0, Assert.Single(result.Coverage).Ratio);
    }
}
