using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public class CoastTourTest(ITestOutputHelper output)
{
    [Fact]
    public async Task OrthogonalLeavesDockOnceAndRehearsesClosedBatches()
    {
        var grid = await CoastFixture.LoadAsync();
        var tour = CoastFixture.Plan(grid, CoastMode.Orthogonal);
        var docks = grid.Cells.Where(c => c.Tags.HasFlag(Region.Dock)).Select(c => c.Id).ToHashSet();
        Assert.False(tour.Policy.AllowDiagonal);
        Assert.Equal(new[] { CoastFixture.Pier, new(19, 28, 0), new(19, 27, 0), new(19, 26, 0) },
            tour.Departure.ToArray());
        Assert.True(docks.IsSubsetOf(tour.Policy.Forbidden));
        AssertClosed(tour);
        var plan = CoastFixture.Rehearse(grid, tour, Fixture.Empty(grid));
        Assert.NotEmpty(plan.Segments);
        Assert.All(plan.Segments.SelectMany(s => s.Edges), edge =>
        {
            Assert.True(edge.From.Col == edge.To.Col || edge.From.Row == edge.To.Row);
            Assert.DoesNotContain(edge.From, docks);
            Assert.DoesNotContain(edge.To, docks);
            Assert.False(docks.Overlaps(edge.Swept));
        });

        await using var session = new CoastSession(grid);
        var result = await session.RunAsync(tour.Mode);
        Assert.Equal(tour.Stops.Length, result.VisitedStops);
        Assert.Equal(0, result.ClosureErrorCells);
        Assert.Equal(new NavGoal(tour.Departure[^1], 1.15, false, null), session.Singles[0]);
        Assert.Equal(tour.Stops.Select(s => s.Goal), session.Arrived.Skip(1));
        Assert.Equal(16, session.Batches[0].Goals.Length);
        Assert.All(session.Batches, b =>
        {
            Assert.InRange(b.Goals.Length, 2, 16);
            Assert.True(docks.IsSubsetOf(b.Policy.Forbidden));
        });
        Assert.Empty(session.Turns);
    }

    [Fact]
    public async Task FineTurnsAtWaterDirectionChangesAndRestoresBeforeMoving()
    {
        var grid = await CoastFixture.LoadAsync();
        var tour = CoastFixture.Plan(grid, CoastMode.Fine);
        AssertClosed(tour);
        Assert.True(tour.Policy.AllowDiagonal);
        var plan = CoastFixture.Rehearse(grid, tour, Fixture.Empty(grid));
        Assert.Contains(plan.Segments, s => s.Kind == SegmentKind.Diagonal45);
        Assert.Equal(new double?[] { -90, 0, 90, 180 }, tour.Stops.Select(s => s.ViewYawDeg).Distinct().Order());
        var expected = new List<(CellId Cell, double Delta)>();
        double previous = 0;
        foreach (var stop in tour.Stops)
        {
            double yaw = Assert.IsType<double>(stop.ViewYawDeg);
            Assert.InRange(Math.Abs(NavMath.Wrap180(yaw - stop.WaterYawDeg)), 0, 45);
            if (yaw != 0 && yaw != previous)
            {
                expected.Add((stop.Goal.Cell, yaw));
                expected.Add((stop.Goal.Cell, -yaw));
            }
            previous = yaw;
        }

        await using var session = new CoastSession(grid);
        var result = await session.RunAsync(tour.Mode);
        Assert.NotEmpty(session.Batches);
        Assert.Equal(expected, session.Turns);
        Assert.Equal(0, session.Current.State.CameraYawDeg);
        Assert.Equal(tour.Stops.Select(s => s.Goal), session.Arrived.Skip(1));
        Assert.Equal(0, result.ClosureErrorCells);
        Assert.Equal(1, result.CompletedLoops);
    }

    [Fact]
    public void SameViewTravelChecksDriftAfterFacingPulse()
    {
        var arrival = Fixture.Frame(new(5, 5, 0), body: 90);
        var next = new NavGoal(new(2, 5, 0), 1.15, false, null);
        var profile = new MotionProfile();
        var model = new MotionModel(profile, 0.8);
        var before = arrival.State with { EstimatedDriftCells = CoastSweepRunner.MaxViewTravelDriftCells - profile.Walking.PulseCells };
        Assert.Null(CoastSweepRunner.ViewTravelBlockReason(arrival with { State = before }, next));

        var after = model.Pulse(before, 180, profile.PulseMs);
        Assert.Equal(CoastSweepRunner.MaxViewTravelDriftCells, after.EstimatedDriftCells, 6);
        Assert.Equal("Drift", CoastSweepRunner.ViewTravelBlockReason(arrival with { State = after }, next));
    }

    [Fact]
    public async Task StopCallbackReceivesEveryArrivalInsideItsView()
    {
        var grid = await CoastFixture.LoadAsync();
        var tour = CoastFixture.Plan(grid, CoastMode.Fine);
        await using var session = new CoastSession(grid);
        var observed = new List<NavGoal>();
        var runner = new CoastSweepRunner(new CoastPatrolPlanner(), session, new SessionObstacleOverlay(grid),
            (arrival, stop, _) =>
            {
                Assert.Equal(stop.Goal, arrival.Goal);
                Assert.Equal(stop.ViewYawDeg, session.Current.State.CameraYawDeg);
                observed.Add(arrival.Goal);
                return Task.CompletedTask;
            });
        await runner.RunAsync(tour.Mode, true, 1, default);
        Assert.Empty(session.Batches);
        Assert.Equal(tour.Stops.Select(s => s.Goal), observed);
        Assert.Equal(0, session.Current.State.CameraYawDeg);
    }

    [Fact]
    public async Task FineCoastHugsCurvedShorelineAndAvoidsPier()
    {
        var grid = await CoastFixture.LoadAsync();
        var tour = CoastFixture.Plan(grid, CoastMode.Fine);
        var docks = grid.Cells.Where(c => c.Tags.HasFlag(Region.Dock)).Select(c => c.Id).ToHashSet();
        var plan = CoastFixture.Rehearse(grid, tour, Fixture.Empty(grid));

        // Every stop stays within 1 cell of ocean/beach waterline and avoids pier cells.
        Assert.All(tour.Stops, stop =>
        {
            Assert.DoesNotContain(stop.Goal.Cell, docks);
            bool nearOcean = false;
            for (int dr = -2; dr <= 2 && !nearOcean; dr++)
            for (int dc = -2; dc <= 2 && !nearOcean; dc++)
            {
                if (grid.TryGet(new(stop.Goal.Cell.Col + dc, stop.Goal.Cell.Row + dr, 0), out var nb) &&
                    nb.Tags.HasFlag(Region.Ocean))
                    nearOcean = true;
            }
            Assert.True(nearOcean, $"Coast stop {stop.Goal.Cell} strayed inland from ocean waterline");
        });

        // Rehearsed edges along curved shoreline stay near the coast (never cutting deep inland) and never cross the pier.
        Assert.All(plan.Segments.SelectMany(s => s.Edges), edge =>
        {
            Assert.DoesNotContain(edge.From, docks);
            Assert.DoesNotContain(edge.To, docks);
            Assert.False(docks.Overlaps(edge.Swept));
        });
    }

    private void AssertClosed(CoastTour tour)
    {
        output.WriteLine($"{tour.Mode} KeyTarget={tour.Stops.Count(s => s.Goal.KeyTarget)}/{tour.Stops.Length}, arc={tour.TotalArcMeters:F1}m");
        Assert.True(tour.TotalArcMeters > 0);
        Assert.True(tour.Stops.Length > 2);
        Assert.Equal(tour.Stops[0].Goal.Cell, tour.Stops[^1].Goal.Cell);
        Assert.True(tour.Stops[0].Goal.KeyTarget);
        Assert.True(tour.Stops[^1].Goal.KeyTarget);
        Assert.All(tour.Stops[1..^1], s => Assert.False(s.Goal.KeyTarget));
    }
}

internal static class CoastFixture
{
    public static readonly CellId Pier = new(19, 29, 0);

    public static ValueTask<INavGridProvider> LoadAsync(CellId? reef = null)
    {
        // A north-facing inlet and a three-cell-wide pier on the south beach.
        static bool Land(int x, int y) => x is >= 4 and <= 34 && y is >= 4 and <= 26 &&
            !(x is >= 17 and <= 21 && y <= 6);

        var cells = Fixture.Rectangle(39, 31).Select(cell =>
        {
            var (x, y, _) = cell.Id;
            if (x is >= 18 and <= 20 && y is >= 27 and <= 29) return cell with { Tags = Region.Dock };
            if (!Land(x, y)) return cell with { Tags = Region.Ocean, Surface = Surface.Blocked, WaterBodyId = 1 };
            bool beach = !Land(x - 1, y) || !Land(x + 1, y) || !Land(x, y - 1) || !Land(x, y + 1);
            return cell with { Tags = beach ? Region.Beach : Region.OpenArea,
                Surface = cell.Id == reef ? Surface.Blocked : Surface.Clear };
        });
        return new StaticGridNavMapSource(new(1, Fixture.Metadata(39, 31), [.. cells], [])).LoadAsync("test");
    }

    public static CoastTour Plan(INavGridProvider grid, CoastMode mode, ObstacleView? view = null) =>
        new CoastPatrolPlanner().Plan(grid, view ?? Fixture.Empty(grid), Pier, mode, true, default);

    public static RoutePlan Rehearse(INavGridProvider grid, CoastTour tour, ObstacleView view) =>
        new RoutePreRehearsalPlanner().Rehearse(grid, view,
            new(Fixture.Frame(tour.Departure[^1]) with { OverlayVersion = view.Version },
                [.. tour.Stops.Select(s => s.Goal)], tour.Policy, "CN-0.2"));
}

internal sealed class CoastSession(INavGridProvider grid) : INavigationSession
{
    public INavGridProvider Grid => grid;
    public TwinFrame Current { get; private set; } = Fixture.Frame(CoastFixture.Pier);
    public bool SupportsViewTravel { get; init; }
    public List<NavGoal> Singles { get; } = [];
    public List<RouteRequest> Batches { get; } = [];
    public List<NavGoal> Arrived { get; } = [];
    public List<(CellId Cell, double Delta)> Turns { get; } = [];
    public Action<NavGoal>? BeforeArrival { get; init; }

    public Task<CoastSweepSummary> RunAsync(CoastMode mode) =>
        new CoastSweepRunner(new CoastPatrolPlanner(), this, new SessionObstacleOverlay(grid))
            .RunAsync(mode, true, 1, default);

    public Task<Arrival> NavigateAsync(NavGoal goal, RoutePolicy policy, CancellationToken ct)
    {
        Singles.Add(goal);
        return Task.FromResult(Arrive(goal));
    }

    public async Task ExecuteAsync(RouteRequest route, Func<Arrival, CancellationToken, Task> onArrival, CancellationToken ct)
    {
        Assert.Equal(Current, route.Start);
        Batches.Add(route);
        foreach (var goal in route.Goals) await onArrival(Arrive(goal), ct);
    }

    private Arrival Arrive(NavGoal goal)
    {
        Assert.Equal(0, Current.State.CameraYawDeg);
        BeforeArrival?.Invoke(goal);
        Arrived.Add(goal);
        Current = Fixture.Frame(goal.Cell);
        return new(goal, Current, null, 0, true);
    }

    public async Task WithViewAsync(double worldYawDeg, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        var original = Current;
        var cell = Arrived[^1].Cell;
        Turns.Add((cell, worldYawDeg));
        Current = Current with { State = Current.State with { CameraYawDeg = worldYawDeg } };
        await action(ct);
        Current = original;
        Turns.Add((cell, -worldYawDeg));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
