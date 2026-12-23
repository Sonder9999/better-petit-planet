using System.Diagnostics;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.AutoFishing;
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
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class FishingWatchdogTest(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory();
    private readonly FishingConfig _config = new() { PatrolPlanner = PatrolPlanner.SpotTour };
    private readonly MotionProfile _profile = new();
    private static readonly MapKey Map = new("island", "1");
    private string Blacklist => Path.Combine(_data.FullName, "fishing_spot_blacklist.json");
    public void Dispose() => _data.Delete(true);

    [Fact]
    public async Task StalledBatchReleasesBeforeFixThenNorthOnlyThenTerminates()
    {
        Assert.Equal(25, _config.NoProgressSec);
        _config.NoProgressSec = .05;
        var events = new List<string>();
        var watch = new FishingWatchdog(_config, Map,
            locate: _ => { events.Add("fix"); return Task.FromResult(true); },
            unstuck: _ => { events.Add("north"); return Task.FromResult(true); });
        await watch.GuardAsync(async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { events.Add("released"); }
        }, _ => events.Add("replan"), default);
        Assert.Equal(new[] { "released", "fix", "replan", "released", "north", "replan", "released" }, events);
        Assert.Equal("NoProgress", watch.Failure);
    }

    private sealed class PatrolClock : TimeProvider, ITimer
    {
        private TimeSpan _remaining;
        private Action? _expire;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _expire = () => callback(state);
            Change(dueTime, period);
            return this;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _remaining = dueTime;
            return true;
        }
        internal void Advance(int seconds, CancellationToken ct)
        {
            _remaining -= TimeSpan.FromSeconds(seconds);
            if (_remaining <= TimeSpan.Zero) _expire?.Invoke();
            ct.ThrowIfCancellationRequested();
        }
        public void Dispose() => _expire = null;
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }

    [Theory]
    [InlineData(24, StopResult.Caught)]
    [InlineData(24, StopResult.NoFish)]
    [InlineData(24, StopResult.Rejected)]
    [InlineData(30, StopResult.Caught)]
    public async Task ActiveFishingAndFollowingTravelDoNotShareADeadline(int seconds, StopResult outcome)
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(24, 32), Fixture.Rectangle(24, 32), []);
        await using var session = new CoastSession(grid);
        var clock = new PatrolClock();
        var watch = new FishingWatchdog(_config, grid.Metadata.Key, locate: _ => throw new Exception("Unexpected fix"),
            timeProvider: clock);
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner());
        var live = new LiveFishingStopRunner(fishRound: async ct =>
        {
            if (seconds > _config.NoProgressSec)
            {
                clock.Advance(10, ct);
                await using var controls = new LiveFishingStopRunner.FishingInputs(new ViewReplay(), watch.Progress);
                await controls.SendAsync(new FishingMouseButtonCommand(true, ReelOnly: true), ct);
                await controls.SendAsync(new FishingMouseButtonCommand(false, ReelOnly: true), ct);
                seconds -= 10;
            }
            clock.Advance(seconds, ct);
            return outcome;
        }, maxRoundsPerStop: 1) { OnFishingProgress = watch.Progress };
        var patrol = new FishingTourExecutor(planner, Request(1), session, live, Tour(grid, 1), null, watchdog: watch);
        live.OnActivity = patrol.OnActivity;
        await watch.GuardAsync(async ct =>
        {
            var goal = new NavGoal(new(2, 4, 0), 1, false, null);
            var result = await live.FishAsync(new(goal, Fixture.Frame(goal.Cell), null, 0, true),
                new(goal, 0, 1, [], 0, 0), ct);
            Assert.Equal(outcome, result);
            clock.Advance(3, ct);
        }, _ => Assert.Fail("Unexpected replan"), default);
        Assert.Null(watch.Failure);
    }

    [Fact]
    public async Task ExternalCancellationNeverRecovers()
    {
        using var cts = new CancellationTokenSource();
        var watch = new FishingWatchdog(_config, Map, locate: _ => throw new Exception("Unexpected fix"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.GuardAsync(token =>
        {
            cts.Cancel();
            return Task.Delay(Timeout.Infinite, token);
        }, _ => Assert.Fail("Unexpected replan"), cts.Token));
        Assert.Null(watch.Failure);
    }

    [Fact]
    public async Task EvidenceAndStrictDriftThresholdCoalesceAndReset()
    {
        int opens = 0;
        var watch = new FishingWatchdog(_config, Map, locate: _ => { opens++; return Task.FromResult(true); });
        Assert.True(await watch.BeforeReplanAsync(3, default));
        Assert.Equal(0, opens);
        Assert.True(await watch.BeforeReplanAsync(3.01, default));
        Assert.Equal(1, opens);
        watch.RequestFix();
        Assert.False(watch.Observe("spot", StopResult.BankTooFar));
        Assert.True(await watch.BeforeReplanAsync(0, default));
        Assert.False(watch.FixRequired);
        Assert.Equal(2, opens);
    }

    [Fact]
    public void RevisionOrRegionalNoPathStopsWithRescanHint()
    {
        var key = Map;
        var watch = new FishingWatchdog(_config, Map, currentMap: () => key);
        Assert.True(watch.CheckMap());
        key = key with { Revision = "2" };
        Assert.False(watch.CheckMap());
        Assert.Equal(FishingWatchdog.IslandChanged, watch.Failure);
        watch = new FishingWatchdog(_config, Map);
        watch.NoPath(new(1, 2, 0));
        watch.NoPath(new(2, 2, 0));
        watch.NoPath(new(3, 2, 1));
        watch.NoPath(new(60, 2, 0));
        Assert.Null(watch.Failure);
        watch.NoPath(new(4, 2, 0));
        Assert.Equal(FishingWatchdog.IslandChanged, watch.Failure);
    }

    [Fact]
    public void BlacklistPersistsPerMapAndFiltersBeforeSelection()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(18, 16), Fixture.Rectangle(18, 16).Select(c =>
            c.Id.Col is >= 5 and <= 9 && c.Id.Row is >= 6 and <= 9
                ? c with { Surface = Surface.Blocked, Tags = Region.Water, WaterBodyId = 1, WaterSurfaceM = 0, BankLayer = 0 }
                : c), []);
        var key = grid.Metadata.Key;
        var store = new SpotBlacklistStore(Blacklist);
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner(), store);
        FishingTour Plan() => planner.Plan(grid, Fixture.Empty(grid), Fixture.Frame(Fixture.Start), false, _profile.Id, default);
        var id = Plan().Nodes.First().Id;
        var watch = new FishingWatchdog(_config, key, store);
        Assert.False(watch.Observe(id, StopResult.Rejected));
        Assert.True(watch.Observe(id, StopResult.Rejected, "AimFailed"));
        store.Record(Map, "other", "Rejected", 2);
        var entry = new SpotBlacklistStore(Blacklist).Load(key)[id];
        Assert.Equal(id, entry.SpotId);
        Assert.Equal(2, entry.Count);
        Assert.Equal("AimFailed", entry.Reason);
        Assert.NotEqual(default, entry.LastTime);
        Assert.Empty(store.Load(key with { Revision = "2" }));
        Assert.False(store.Load(Map).ContainsKey(id));
        var filtered = Plan();
        Assert.DoesNotContain(filtered.Nodes, s => s.Id == id);
        Assert.Equal(id, Assert.Single(filtered.Blacklisted).Id);
    }

    [Fact]
    public void LearnedObstaclesRetainDirectedStepsAndOnlyConfirmedCentersForMatchingRevision()
    {
        CellId start = new(1, 0, 0), end = new(2, 0, 1);
        INavGridProvider Grid(MapKey key) => GridEdgeBuilder.Build(Fixture.Metadata(4, 1) with { Key = key },
            [Fixture.Cell(default), Fixture.Cell(start), Fixture.Cell(end), Fixture.Cell(new(3, 0, 1))],
            [new(start, end, EdgeKind.Step, "up")]);
        var grid = Grid(Map);
        var path = Path.Combine(_data.FullName, "learned_obstacles.json");
        ObstacleView Load(MapKey key) => new SessionObstacleOverlay(Grid(key), persistencePath: path).Snapshot(0);
        var overlay = new SessionObstacleOverlay(grid, persistencePath: path);
        overlay.BlockStep(grid.EdgesFrom(start).Single(x => x.To == end));
        Assert.Contains((start, end), Load(Map).BlockedSteps);
        overlay.Record(new(start, 1, BlockScope.Session, long.MaxValue, "first"), [], 0);
        Assert.Empty(Load(Map).Blocked);
        overlay.Record(new(start, 1, BlockScope.Session, long.MaxValue, "second"), [], 0);
        Assert.Equal(start, Assert.Single(Load(Map).Blocked));
        Assert.Equal((start, end), Assert.Single(Load(Map).BlockedSteps));
        foreach (var other in new[] { Map with { Revision = "2" }, Map with { Id = "other" } })
        {
            Assert.Empty(Load(other).BlockedSteps);
            Assert.Empty(Load(other).Blocked);
        }
    }

    private sealed class Stops : IFishingStopRunner
    {
        internal List<int> Visits { get; } = [];
        public Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct)
        {
            Visits.Add(stop.Goal.Cell.Col);
            return Task.FromResult(stop.Goal.Cell.Col == 2 ? StopResult.Rejected : StopResult.Caught);
        }
    }

    private FishingTour Tour(INavGridProvider grid, int size)
    {
        var nodes = Enumerable.Range(2, size).Select(x => new FishingSpot($"p{x}", SpotKind.Point,
            new(x, 4, 0), [], 0, 0, [1], 0, 1, 0)).ToArray();
        var policy = FishingPatrolRunner.InlandPolicy;
        var graph = new FishingTravelGraph(grid, Fixture.Empty(grid), policy, _profile, default);
        var matrix = new TourCostMatrix(graph, [.. nodes], _config, _profile, .6, default);
        NavGoal Goal(FishingSpot n) => new(n.Stand, 1.15, false, null);
        return new([.. nodes], new(grid.Metadata.Key, 0, 0, _profile.Id, [], [], 0), [], [], 0, 0, matrix,
            [.. nodes.Select(n => new FishingLeg([Goal(n)], policy, []))], policy, null,
            [.. nodes.Select(n => new PatrolStop(Goal(n), 0, 1, [], 0, 0))]);
    }

    private NavRunRequest Request(int loops) => new(Guid.NewGuid(), NavCase.FishInland, RunMode.Replay,
        "test", _profile.Id, [], loops, TimeSpan.FromSeconds(10), null, null);

    [Fact]
    public async Task TwoFailuresBlacklistAcrossLapsAndReplanWithinBudget()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(44, 12), Fixture.Rectangle(44, 12), []);
        var tour = Tour(grid, 35);
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner(), new(Blacklist));
        var telemetry = new FishingRunTelemetry(dataDirectory: _data.FullName);
        var stops = new Stops();
        await using var session = new CoastSession(grid);
        var timer = new Stopwatch();
        telemetry.Updated = () =>
        {
            var progress = telemetry.Progress;
            if (progress.Loop != 2 || progress.States[0] != TourNodeState.Blacklisted) return;
            if (!timer.IsRunning && timer.ElapsedTicks == 0) timer.Start();
            if (progress.States.Contains(TourNodeState.Current)) timer.Stop();
        };
        var summary = await new FishingTourExecutor(planner, Request(3), session, stops, tour, telemetry).RunAsync(default);
        Assert.Null(summary.FailureCode);
        Assert.Equal(2, stops.Visits.Count(x => x == 2));
        Assert.Equal(104, summary.VisitedStops);
        Assert.Equal(4, session.Batches.Count);
        Assert.Equal(2, new SpotBlacklistStore(Blacklist).Load(grid.Metadata.Key)["p2"].Count);
        Assert.Equal(TourNodeState.Blacklisted, telemetry.Progress.States[0]);
        Assert.False(timer.IsRunning);
        output.WriteLine($"Reordered 34 remaining nodes in {timer.Elapsed.TotalMilliseconds:F3} ms");
        Assert.InRange(timer.Elapsed.TotalMilliseconds, double.Epsilon, 199.999);
    }

    [Fact]
    public void PreviewRetainsExcludedNodesAcrossTelemetryChanges()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(22, 32), Fixture.Rectangle(22, 32), []);
        var tour = Tour(grid, 4);
        var preview = tour with
        {
            Nodes = tour.Nodes[..2], Stops = tour.Stops[..2],
            Blacklisted = [tour.Nodes[2]], Unreachable = [new(tour.Nodes[3], "NoPath", tour.Nodes[3].Stand)]
        };
        var telemetry = new FishingRunTelemetry(dataDirectory: _data.FullName);
        var pose = Fixture.Frame(Fixture.Start);
        var map = new FishingTourMap(pose, _profile.Walk, telemetry);
        map.Compile(preview);
        var snapshot = MinimapRenderer.FromPlan(grid, null, pose, null, [], [], 0, "", "");
        Assert.Equal(4, map.Apply(snapshot).TourNodes.Length);
        telemetry.Prepare("Inland", preview.Stops);
        using var lap = telemetry.BeginLoop(1);
        telemetry.BeginNode(0, preview.Stops[0]);
        telemetry.Skip(false);
        telemetry.BeginNode(1, preview.Stops[1]);
        telemetry.Record(new(preview.Stops[1].Goal, pose, null, 0, true), StopResult.Caught, 1);
        var frame = map.Apply(snapshot);
        Assert.Equal(new[] { TourNodeState.Skipped, TourNodeState.Visited, TourNodeState.Unreachable,
            TourNodeState.Blacklisted }, frame.NodeStates);
        Assert.Equal(1, frame.Telemetry?.Loop);
    }

    private sealed class ResultStop(StopResult result, Action? retry = null) : IFishingStopRunner
    {
        public Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct)
        {
            retry?.Invoke();
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task FailedAimAndRejectedRetryCountOnceEachInOneStop()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(22, 32), Fixture.Rectangle(22, 32), []);
        await using var session = new CoastSession(grid);
        var store = new SpotBlacklistStore(Blacklist);
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner(), store);
        FishingTourExecutor? patrol = null;
        var stop = new ResultStop(StopResult.Rejected, () => patrol!.RecordRetry("AimFailed"));
        patrol = new FishingTourExecutor(planner, Request(1), session, stop, Tour(grid, 1), null);
        var summary = await patrol.RunAsync(default);
        Assert.Equal(1, summary.VisitedStops);
        Assert.Equal(2, store.Load(grid.Metadata.Key)["p2"].Count);
    }

    [Theory]
    [InlineData(StopResult.BankTooFar, 1, null)]
    [InlineData(StopResult.OutOfFood, 0, "OutOfFood")]
    [InlineData(StopResult.Interrupted, 0, "Interrupted")]
    public async Task FinalStopHandlesEvidenceAndPrioritizesTerminalResults(StopResult result, int expected, string? failure)
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(22, 32), Fixture.Rectangle(22, 32), []);
        int fixes = 0;
        await using var session = new CoastSession(grid);
        var watch = new FishingWatchdog(_config, grid.Metadata.Key, locate: _ => { fixes++; return Task.FromResult(true); });
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner());
        var summary = await new FishingTourExecutor(planner, Request(1), session, new ResultStop(result),
            Tour(grid, 1), null, watchdog: watch).RunAsync(default);
        Assert.Equal(expected, fixes);
        Assert.Equal(failure, summary.FailureCode);
        Assert.Equal(result == StopResult.OutOfFood, summary.StoppedOutOfFood);
    }

    [Fact]
    public async Task FifthSkipForcesFixAndReorderThenNextFailureStops()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(22, 32), Fixture.Rectangle(22, 32), []);
        int attempts = 0, fixes = 0;
        await using var session = new CoastSession(grid)
        {
            BeforeArrival = goal => { attempts++; throw new NavPlanException("UnsafeEndpoint", goal.Cell, "test"); }
        };
        var watch = new FishingWatchdog(_config, grid.Metadata.Key, locate: _ =>
        {
            Assert.Equal(5, attempts);
            fixes++;
            return Task.FromResult(true);
        });
        var planner = new FishingTourPlanner(_config, _profile, new RoutePreRehearsalPlanner());
        var result = await new FishingTourExecutor(planner, Request(1), session, new Stops(), Tour(grid, 8),
            null, watchdog: watch).RunAsync(default);
        Assert.Equal(1, fixes);
        Assert.Equal(6, attempts);
        Assert.Equal("ConsecutiveSkips", result.FailureCode);
    }

    [Fact]
    public async Task PausedForFocusDefersNoProgressTimeoutUntilResumed()
    {
        _config.NoProgressSec = .05;
        int pauseChecks = 0;
        int runs = 0;
        var watch = new FishingWatchdog(_config, Map,
            locate: _ => throw new Exception("Unexpected locate while paused"),
            unstuck: _ => throw new Exception("Unexpected unstuck while paused"),
            isPaused: () => ++pauseChecks <= 2);
        await watch.GuardAsync(async ct =>
        {
            if (++runs == 1)
                await Task.Delay(Timeout.Infinite, ct);
        }, _ => throw new Exception("Unexpected replan while paused"), default);
        Assert.Null(watch.Failure);
        Assert.Equal(2, runs);
        Assert.True(pauseChecks >= 2);
    }
}
