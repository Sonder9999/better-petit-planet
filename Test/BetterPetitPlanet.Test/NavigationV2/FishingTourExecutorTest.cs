using System.Collections.Immutable;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Execution;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Planning;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Sites;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;

namespace BetterPetitPlanet.Test.NavigationV2;

public class FishingTourExecutorTest
{
    private readonly MotionProfile _profile = new();
    private readonly FishingConfig _settings = new() { PatrolPlanner = PatrolPlanner.SpotTour };
    private static CellId Bank(int col) => new(col, 4, 0);
    private static NavGoal Goal(CellId cell) => new(cell, 1.15, false, null);
    private static FishingSpot Point(int col) => new($"p{col}", SpotKind.Point, Bank(col), [], 0, 0, [1], 0, 1, 0);
    private static INavGridProvider Grid(bool coast = false) => GridEdgeBuilder.Build(Fixture.Metadata(22, 32),
        Fixture.Rectangle(22, 32).Select(c => c.Id.Row == 3 && c.Id.Col > 0 ? c with
        {
            Surface = Surface.Blocked, Tags = coast ? Region.Ocean : Region.Water, WaterBodyId = 1,
            BankLayer = 0, WaterSurfaceM = 0
        } : c), []);

    private NavRunRequest Request(bool coast = false, int loops = 1) => new(Guid.NewGuid(),
        coast ? NavCase.FishCoast : NavCase.FishInland, RunMode.Replay, "test", _profile.Id,
        [], loops, TimeSpan.FromSeconds(10), null, null);

    private FishingTour Tour(INavGridProvider grid, params FishingSpot[] spots)
    {
        var policy = FishingPatrolRunner.InlandPolicy;
        var graph = new FishingTravelGraph(grid, Fixture.Empty(grid), policy, _profile, default);
        var matrix = new TourCostMatrix(graph, [.. spots], _settings, _profile, .6, default,
            grid.Cells.Any(c => (c.Tags & Region.Ocean) != 0));
        var plan = new RoutePlan(grid.Metadata.Key, 0, 0, _profile.Id, [], [], 0);
        return new([.. spots], plan, [], [], 0, 0, matrix,
            [.. spots.Select(n => new FishingLeg([Goal(n.Stand)], policy, [.. n.Path.Skip(1).Select(Goal)]))],
            policy, null, [.. spots.Select(n => new PatrolStop(Goal(n.Stand), n.BodyYawDeg, 1, [], 0, n.ViewYawDeg))]);
    }

    [Fact]
    public void CoastCorrectionRejoinsTheLocalForwardSegmentOnBothShores()
    {
        var planner = new FishingTourPlanner(_settings, _profile, new RoutePreRehearsalPlanner());
        var west = Point(18) with { Kind = SpotKind.Sweep, Stand = new(18, 159, 0),
            Path = [new(18, 159, 0), new(17, 96, 0), new(13, 94, 0), new(10, 91, 0)] };
        var east = Point(184) with { Kind = SpotKind.Sweep, Stand = new(184, 25, 0),
            Path = [new(184, 25, 0), new(189, 65, 0), new(189, 69, 0), new(189, 73, 0)] };
        Assert.Equal(2, planner.ResumeIndex(west, new(16, 93, 0)));
        Assert.Equal(2, planner.ResumeIndex(east, new(184, 69, 0)));
    }

    private sealed class DisplacedSession(INavGridProvider grid) : INavigationSession
    {
        public INavGridProvider Grid => grid;
        public TwinFrame Current { get; private set; } = Fixture.Frame(Bank(1));
        public List<RouteRequest> Routes { get; } = [];
        public List<double> Views { get; } = [];
        public Task<Arrival> NavigateAsync(NavGoal goal, RoutePolicy policy, CancellationToken ct) => throw new NotSupportedException();
        public Task WithViewAsync(double yaw, Func<CancellationToken, Task> action, CancellationToken ct) => throw new NotSupportedException();
        public Task WithContinuousViewAsync(Func<Func<double, CancellationToken, Task>, CancellationToken, Task> action, CancellationToken ct) =>
            action((yaw, _) => { Views.Add(yaw); return Task.CompletedTask; }, ct);
        public async Task ExecuteAsync(RouteRequest route, Func<Arrival, CancellationToken, Task> onArrival, CancellationToken ct)
        {
            Routes.Add(route);
            foreach (var goal in route.Goals)
            {
                if (Routes.Count == 1 && goal.Cell != Bank(2))
                {
                    Current = Fixture.Frame(Bank(11));
                    throw new RouteDisplacedException();
                }
                Current = Fixture.Frame(goal.Cell);
                await onArrival(new(goal, Current, null, 0, true), ct);
            }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task DisplacedCoastSweepResumesForwardAndFacesWaterBeforeContinuing()
    {
        var grid = Grid(true);
        await using var session = new DisplacedSession(grid);
        var sweep = Point(2) with { Kind = SpotKind.Sweep, ViewYawDeg = 90,
            Path = [Bank(2), Bank(6), Bank(10), Bank(14), new(16, 5, 0), Bank(19)] };
        var tour = Tour(grid, sweep, Point(19));
        var planner = new FishingTourPlanner(_settings, _profile, new RoutePreRehearsalPlanner());
        Assert.Equal(0, planner.ResumeIndex(sweep, new(11, 15, 0)));
        Assert.Equal(0, planner.ResumeIndex(sweep, new(11, 4, 1)));
        var result = await new FishingTourExecutor(planner, Request(true), session, new Stops(), tour, null).RunAsync(default);
        Assert.Null(result.FailureCode);
        Assert.Equal(2, result.VisitedStops);
        Assert.Equal(new[] { Bank(14), new(16, 5, 0), Bank(19) }, session.Routes[1].Goals.Select(g => g.Cell));
        Assert.Equal(new double[] { 90, 90 }, session.Views);
        Assert.Equal(TravelMode.Sprint, session.Routes[0].Goals[1].TravelPolicy!.Mode);
        Assert.All(session.Routes.Skip(1).SelectMany(r => r.Goals), goal => Assert.Equal(TravelMode.Walk, goal.TravelPolicy!.Mode));
    }

    [Fact]
    public void SouthCoastCorrectionPreservesPendingSuffixAcrossMatrixOrigin()
    {
        var cells = Fixture.Rectangle(90, 30).Select(c => Fixture.Cell(new(c.Id.Col, c.Id.Row + 156, 0)));
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(90, 186), cells, []);
        var graph = new FishingTravelGraph(grid, Fixture.Empty(grid), Fixture.Policy(), _profile, default);
        var pending = Enumerable.Range(7, 18).Select(id => Point(id) with { Stand = id switch
        {
            7 => new(28, 161, 0), 23 => new(85, 184, 0), _ => new(id, 160, 0)
        }}).ToArray();
        var matrix = new TourCostMatrix(graph, [.. pending.Skip(10), .. pending.Take(10)], _settings, _profile, .6, default, true);
        var planner = new FishingTourPlanner(_settings, _profile, new RoutePreRehearsalPlanner());
        var result = planner.ReplanRemaining(matrix, pending, new(67, 160, 0), 180, default);
        Assert.Empty(result.Unreachable);
        Assert.Equal(pending, result.Nodes.ToArray());
        var passed = planner.ReplanRemaining(matrix, pending, pending[1].Stand, 180, default);
        Assert.Equal(pending.Skip(1), passed.Nodes);
    }

    [Fact]
    public async Task CoastTransferAndStraightSweepSprintAtThresholdAndWalkAroundBends()
    {
        var grid = Grid(true);
        var sweep = Point(2) with { Kind = SpotKind.Sweep, Path = [Bank(2), Bank(10), new(12, 5, 0)] };
        var tour = Tour(grid, sweep, Point(1));
        Assert.True(tour.Matrix.Sprint(Bank(1), Bank(11)));
        Assert.False(tour.Matrix.Sprint(Bank(1), Bank(10)));
        await using var session = new CoastSession(grid);
        var planner = new FishingTourPlanner(_settings, _profile, new RoutePreRehearsalPlanner());
        var result = await new FishingTourExecutor(planner, Request(true), session, new Stops(), tour, null).RunAsync(default);
        Assert.Null(result.FailureCode);
        Assert.Equal(new[] { TravelMode.Sprint, TravelMode.Sprint, TravelMode.Walk, TravelMode.Sprint },
            Assert.Single(session.Batches).Goals.Select(g => g.TravelPolicy!.Mode));
    }

    private sealed class Recorder : IRoutePlanner
    {
        internal List<RouteRequest> Requests { get; } = [];
        public RoutePlan Rehearse(INavGridProvider grid, ObstacleView overlay, RouteRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return new RoutePreRehearsalPlanner().Rehearse(grid, overlay, request, ct);
        }
    }

    private sealed class Stops : IFishingStopRunner
    {
        internal List<int> Visits { get; } = [];
        public Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct)
        {
            Visits.Add(stop.Goal.Cell.Col);
            return Task.FromResult(StopResult.NoFish);
        }
    }

    [Fact]
    public async Task ClusterSharesOneRequestAndNormalLapsIgnoreCooldown()
    {
        var grid = Grid();
        var tour = Tour(grid, Point(3), Point(7), Point(12));
        var stops = new Stops();
        var planner = new FishingTourPlanner(_settings, _profile, new RoutePreRehearsalPlanner());
        await using var session = new CoastSession(grid);
        var tracker = new EmptyCooldownTracker(60, () => 0);
        var patrol = new FishingTourExecutor(planner, Request(loops: 2), session, stops, tour, null, tracker);
        var result = await patrol.RunAsync(default);
        Assert.Equal(2, result.CompletedLoops);
        Assert.Equal(6, result.NoFishCount);
        Assert.Equal(new[] { 3, 7, 12, 3, 7, 12 }, stops.Visits);
        Assert.Equal(2, session.Batches.Count);
        Assert.All(session.Batches, route =>
        {
            Assert.Equal(3, route.Goals.Length);
            Assert.True(route.Policy.AllowMapFixInView);
            Assert.All(route.Goals, goal => Assert.Equal(1.15, goal.ToleranceCells));
        });
        Assert.True(tracker.ShouldSkip("p7", true));
    }

    [Fact]
    public async Task ClusterChangesTurnAtArrivalWithoutNorthDetourOrRepeatedFishing()
    {
        var grid = Grid();
        var input = new ViewReplay();
        var twin = new NavigationDigitalTwin(grid, _profile, Fixture.Frame(Bank(1), 90));
        var camera = new ReversibleCamera(input, twin, TimeSpan.Zero, () => input.Now, input.Delay);
        var ground = new GroundMotion(input, twin, clockMs: () => input.Now, delayAsync: input.Delay);
        var recorder = new Recorder();
        var executor = new RouteExecutor(grid, recorder, new SessionObstacleOverlay(grid), twin, ground, camera,
            new(true, anchored: true), clockMs: () => input.Now);
        await using var session = new NavigationSession(grid, input, twin, executor, camera, _profile.Id);
        var tour = Tour(grid, Point(4) with { ViewYawDeg = 90, BodyYawDeg = 90 },
            Point(7) with { ViewYawDeg = 90, BodyYawDeg = 90 }, Point(9) with { ViewYawDeg = 180, BodyYawDeg = 180 });
        var stops = new Stops();
        var planner = new FishingTourPlanner(_settings, _profile, recorder);
        var patrol = new FishingTourExecutor(planner, Request(), session, stops, tour, null);
        var result = await patrol.RunAsync(default);
        Assert.Equal(3, result.VisitedStops);
        Assert.Equal(new[] { 4, 7, 9 }, stops.Visits);
        Assert.Equal(2, recorder.Requests[0].Goals.Length);
        Assert.All(input.Dx, dx => Assert.True(dx > 0));
        Assert.InRange(twin.Current.State.CameraYawDeg, 179, 181);
        Assert.Equal(0, camera.PendingDepth);
    }

    [Fact]
    public async Task OnlyLocalReorderSkipsRecentEmptyAndExpiresAtBoundary()
    {
        long now = 0;
        var tracker = new EmptyCooldownTracker(60, () => now);
        tracker.RecordEmpty("p7");
        now = 59999;
        Assert.False(tracker.ShouldSkip("p7", false));
        var grid = Grid();
        await using var session = new CoastSession(grid)
        {
            BeforeArrival = goal => { if (goal.Cell == Bank(3)) throw new NavPlanException("NoPath", goal.Cell, "test"); }
        };
        var stops = new Stops();
        var planner = new FishingTourPlanner(_settings, _profile, new RoutePreRehearsalPlanner());
        var patrol = new FishingTourExecutor(planner, Request(), session, stops,
            Tour(grid, Point(3), Point(7), Point(12)), null, tracker);
        var summary = await patrol.RunAsync(default);
        Assert.Equal(2, summary.SkippedStops);
        Assert.Equal(12, Assert.Single(stops.Visits));
        now++;
        Assert.False(tracker.ShouldSkip("p7", true));
    }

    [Theory]
    [InlineData(false, StopResult.Caught)]
    [InlineData(true, StopResult.Caught)]
    [InlineData(true, StopResult.OutOfFood)]
    public async Task SweepInterruptRehearsesOnlyRemainingGoalsFromLivePose(bool coast, StopResult result)
    {
        var grid = Grid(coast);
        var input = new ViewReplay();
        var twin = new NavigationDigitalTwin(grid, _profile, Fixture.Frame(Bank(1), 90));
        var camera = new ReversibleCamera(input, twin, TimeSpan.Zero, () => input.Now, input.Delay);
        var ground = new GroundMotion(input, twin, input, clockMs: () => input.Now, delayAsync: input.Delay);
        var recorder = new Recorder();
        var executor = new RouteExecutor(grid, recorder, new SessionObstacleOverlay(grid), twin, ground, camera,
            new(true, anchored: true), clockMs: () => input.Now);
        await using var session = new NavigationSession(grid, input, twin, executor, camera, _profile.Id);
        var sweep = Point(4) with { Kind = SpotKind.Sweep, Id = "sweep", Path = [Bank(4), Bank(8), Bank(12)] };
        var tour = Tour(grid, Point(4), sweep, Point(15));
        var planner = new FishingTourPlanner(_settings, _profile, recorder);
        var data = Directory.CreateTempSubdirectory();
        try
        {
            var telemetry = new FishingRunTelemetry(() => input.Now / 1000d, data.FullName);
            var map = new FishingTourMap(session.Current, _profile.Walk, telemetry);
            map.Compile(tour);
            int calls = 0;
            var live = new LiveFishingStopRunner(fishRound: _ => Task.FromResult(++calls == 2 ? result : StopResult.NoFish),
                maxRoundsPerStop: 1, grid: grid) { IsInland = !coast, Telemetry = telemetry };
            var patrol = new FishingTourExecutor(planner, Request(coast), session, live, tour, telemetry);
            live.OnOpportunisticStop = patrol.RecordOpportunity;
            bool hit = false;
            ground.MoveScanPredicate = _ =>
            {
                var pose = session.Current;
                if (hit || pose.State.Col < 5) return false;
                Assert.Null(patrol.VisibleStop(pose with { State = pose.State with { CameraYawDeg = 180 } }));
                live.MoveScanStop = patrol.VisibleStop(pose);
                Assert.NotNull(live.MoveScanStop);
                Assert.Equal(TourNodeState.Current, telemetry.Progress.States[1]);
                return hit = true;
            };
            executor.OnTargetInterrupt = patrol.InterruptAsync;
            var summary = await patrol.RunAsync(default);
            Assert.True(hit);
            Assert.Equal(new[] { 4, 4, 12, 15 }, recorder.Requests[0].Goals.Select(g => g.Cell.Col));
            Assert.Equal(coast ? TravelMode.Sprint : TravelMode.Walk, recorder.Requests[0].Goals[2].TravelPolicy!.Mode);
            Assert.Equal(KeyMask.None, twin.Current.State.ActiveKeys);
            if (result == StopResult.OutOfFood)
            {
                Assert.True(summary.StoppedOutOfFood);
                Assert.Single(recorder.Requests);
                Assert.Equal(2, calls);
                return;
            }
            Assert.Null(summary.FailureCode);
            Assert.Equal(1, summary.CaughtCount);
            Assert.Equal(3, summary.VisitedStops);
            Assert.Equal(2, recorder.Requests.Count);
            var resume = recorder.Requests[1];
            Assert.InRange(resume.Start.State.Col, 5, 11);
            Assert.Equal(new[] { 12, 15 }, resume.Goals.Select(g => g.Cell.Col));
            var snapshot = map.Apply(MinimapRenderer.FromPlan(grid, null, session.Current, null, [], [], 0, "", ""));
            Assert.Equal(3, snapshot.TourNodes.Length);
            Assert.All(snapshot.NodeStates, state => Assert.Equal(TourNodeState.Visited, state));
            Assert.Equal(1, snapshot.Telemetry?.Loop);
        }
        finally { data.Delete(true); }
    }

    [Fact]
    public void DockDepartureAvoidsInteriorBoothAndUsesBridgeCenterline()
    {
        // Beach at rows 0..3; 3-cell bridge at cols 9..11, rows 4..7; wide deck at cols 4..13, rows 8..10;
        // blocked booth at cols 5..7, rows 8..9 (mirroring the real dock booth layout).
        var cells = Fixture.Rectangle(18, 13).Select(c =>
        {
            var (x, y, _) = c.Id;
            if (y <= 3) return c with { Tags = Region.Beach, Surface = Surface.Clear, ElevationM = 0 };
            bool onBridge = x is >= 9 and <= 11 && y is >= 4 and <= 7;
            bool onDeck = x is >= 4 and <= 13 && y is >= 8 and <= 10;
            bool onBooth = x is >= 5 and <= 7 && y is >= 8 and <= 9;
            if (onBooth) return c with { Tags = Region.Dock, Surface = Surface.Blocked, ElevationM = 0.18, ClearanceM = 0 };
            if (onBridge || onDeck) return c with { Tags = Region.Dock, Surface = Surface.Clear, ElevationM = 0.18 };
            return c with { Tags = Region.Ocean | Region.Water, Surface = Surface.Blocked, ElevationM = -0.4, ClearanceM = 0 };
        });
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(18, 13), cells, []);

        // Raw fix inside the blocked booth must snap onto the walkable dock deck (not across water to row 3 beach).
        var rawFix = new PositionFix(grid.Metadata.Key, new(6.0, 8.2), 0, null, null, 0.5, 0.87, 0, "booth");
        var snapped = PositionFixSupport.SnapToSupportedCell(grid, rawFix, preferredLayer: 0);
        var snappedCell = new CellId((int)Math.Round(snapped.Point.Col), (int)Math.Round(snapped.Point.Row), snapped.Layer ?? 0);
        Assert.True(grid.TryGet(snappedCell, out var deckCell));
        Assert.True(deckCell.Tags.HasFlag(Region.Dock));
        Assert.True(GridEdgeBuilder.Walkable(deckCell));

        // Departure must avoid every blocked booth cell, walk east across open deck, and exit up bridge centerline col=10.
        var departure = DockDeparture.Find(grid, Fixture.Empty(grid), new(6, 10, 0), default);
        Assert.Equal(new CellId(10, 3, 0), departure.Exit);
        Assert.All(departure.Path, id =>
        {
            Assert.True(grid.TryGet(id, out var cell));
            Assert.True(GridEdgeBuilder.Walkable(cell));
        });
        Assert.Contains(new CellId(10, 6, 0), departure.Path);
        Assert.DoesNotContain(new CellId(6, 8, 0), departure.Path);
        Assert.DoesNotContain(new CellId(6, 9, 0), departure.Path);
    }

    private sealed class DockTrapSession(INavigationSession inner, CellId trapCell, int displaceTimes, bool stayStuck = false) : INavigationSession
    {
        private int _displaced;
        public INavGridProvider Grid => inner.Grid;
        public TwinFrame Current { get; private set; } = Fixture.Frame(new(4, 3, 0));
        public List<NavGoal> Escapes { get; } = [];
        public Task<Arrival> NavigateAsync(NavGoal goal, RoutePolicy policy, CancellationToken ct)
        {
            Escapes.Add(goal);
            Current = Fixture.Frame(stayStuck ? trapCell : goal.Cell);
            return Task.FromResult(new Arrival(goal, Current, null, 0, true));
        }
        public Task WithViewAsync(double yaw, Func<CancellationToken, Task> action, CancellationToken ct) => action(ct);
        public Task WithContinuousViewAsync(Func<Func<double, CancellationToken, Task>, CancellationToken, Task> action, CancellationToken ct) =>
            action((_, _) => Task.CompletedTask, ct);
        public async Task ExecuteAsync(RouteRequest route, Func<Arrival, CancellationToken, Task> onArrival, CancellationToken ct)
        {
            if (_displaced < displaceTimes)
            {
                _displaced++;
                Current = Fixture.Frame(trapCell);
                throw new RouteDisplacedException();
            }
            foreach (var goal in route.Goals)
            {
                Current = Fixture.Frame(goal.Cell);
                await onArrival(new(goal, Current, null, 0, true), ct);
            }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Teleport(CellId target) => Current = Fixture.Frame(target);
    }

    [Fact]
    public async Task MidRunDockDisplacementEscapesViaBridgeAndResumesTour()
    {
        var cells = Fixture.Rectangle(16, 12).Select(c =>
        {
            var (x, y, _) = c.Id;
            if (y <= 3) return c with { Tags = Region.Beach, Surface = Surface.Clear };
            if (x is >= 7 and <= 9 && y is >= 4 and <= 8) return c with { Tags = Region.Dock, Surface = Surface.Clear };
            return c with { Tags = Region.Ocean | Region.Water, Surface = Surface.Blocked, ClearanceM = 0 };
        });
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(16, 12), cells, []);
        var spot = new FishingSpot("s1", SpotKind.Point, new(4, 3, 0), [], 180, 180, [1], 0, 1, 0);
        var tour = Tour(grid, spot);
        await using var baseSession = new CoastSession(grid);
        await using var session = new DockTrapSession(baseSession, new(8, 7, 0), displaceTimes: 1);
        var planner = new FishingTourPlanner(_settings, _profile, new RoutePreRehearsalPlanner());
        var result = await new FishingTourExecutor(planner, Request(coast: true), session, new Stops(), tour, null).RunAsync(default);
        Assert.Null(result.FailureCode);
        Assert.Equal(1, result.VisitedStops);
        Assert.Equal(new CellId(8, 3, 0), Assert.Single(session.Escapes).Cell);
    }

    [Fact]
    public async Task RepeatedSameAreaRecoveriesTriggerEntranceRescueAtLimit()
    {
        var grid = Grid(true);
        var spot = Point(10);
        var tour = Tour(grid, spot);
        await using var baseSession = new CoastSession(grid);
        await using var session = new DockTrapSession(baseSession, Bank(5), displaceTimes: 6);
        int rescueCalls = 0;
        bool? preferredEntrance = null;
        var watch = new FishingWatchdog(_settings, tour.FullPlan.Map,
            unstuckWithPreference: (preferEntrance, _) =>
            {
                rescueCalls++;
                preferredEntrance = preferEntrance;
                session.Teleport(Bank(2));
                return Task.FromResult(true);
            });
        var planner = new FishingTourPlanner(_settings, _profile, new RoutePreRehearsalPlanner());
        var result = await new FishingTourExecutor(planner, Request(coast: true), session, new Stops(), tour, null, watchdog: watch).RunAsync(default);
        Assert.Null(result.FailureCode);
        Assert.Equal(1, rescueCalls);
        Assert.True(preferredEntrance);
        Assert.Equal(1, result.VisitedStops);
    }
}
