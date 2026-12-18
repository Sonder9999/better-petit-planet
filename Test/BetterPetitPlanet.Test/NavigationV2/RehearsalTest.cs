using System.Collections.Immutable;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.Test.NavigationV2;

public class RehearsalTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothDirectionsCompilePairedCameraAndContinuousMacro(bool reverse)
    {
        var (grid, _) = Fixture.Terrace();
        var plan = Fixture.Plan(grid, reverse: reverse);
        var jump = Assert.Single(plan.Segments.Where(s => s.Kind == SegmentKind.DoubleStep));
        var turn = Assert.Single(plan.Segments.Where(s => s.Kind == SegmentKind.Turn));
        var restore = Assert.Single(plan.Segments.Where(s => s.Kind == SegmentKind.Restore));
        Assert.Equal(turn.TurnPairId, restore.TurnPairId);
        Assert.Equal(reverse ? -90 : 90, turn.TurnDeg);
        Assert.Equal(-turn.TurnDeg, restore.TurnDeg);
        Assert.Equal(0, restore.ExpectedEnd.CameraYawDeg);
        Assert.False(turn.CanAnchorAfter);
        Assert.False(jump.CanAnchorAfter);
        Assert.Equal(2, jump.Edges.Length);
        Assert.Equal(.68 + (reverse ? 1.017 : 1.117) + .95, jump.ExpectedSeconds - jump.PreTurnMs / 1000, 8);
        Assert.Contains(plan.Trajectory, p => p.Pose.Layer == 1);
        Assert.All(plan.Trajectory.Where(p => p.Pose.Layer == 1), p => Assert.False(p.CanAnchorAfter));
        Assert.All(plan.Anchors, a => Assert.True(a.Segment < 0 || plan.Segments[a.Segment].CanAnchorAfter));
        Assert.Equal(plan.TotalSeconds, plan.Segments.Sum(s => s.ExpectedSeconds), 9);
        Assert.Equal(plan.CostSeconds, plan.Segments.Sum(s => s.CostSeconds), 9);
        Assert.Equal(reverse ? 0 : 2, plan.Trajectory[^1].Pose.Layer);
    }

    [Fact]
    public void RehearsalReplacesBlockedPathAndNeverExemptsTargetOrSweptSupports()
    {
        var (grid, _) = Fixture.Terrace();
        var overlay = new SessionObstacleOverlay(grid);
        var first = Fixture.Plan(grid);
        var blocked = new CellId(7, 2, 2);
        Assert.Contains(first.Segments.SelectMany(s => s.Edges), e => e.To == blocked);
        var view = overlay.Record(new(blocked, 0, BlockScope.Sweep, 50, "wall"), [], 0);
        Assert.Throws<NavPlanException>(() => Fixture.Plan(grid, view));
        overlay.EndSweep();
        var atGoal = overlay.Record(new(Fixture.End, 0, BlockScope.Sweep, 50, "goal"), [], 1);
        Assert.Throws<NavPlanException>(() => Fixture.Plan(grid, atGoal));
        overlay.EndSweep();
        var support = overlay.Record(new(new(4, 1, 1), 0, BlockScope.Session, 50, "side"), [], 2);
        Assert.Throws<NavPlanException>(() => Fixture.Plan(grid, support));

        var flat = GridEdgeBuilder.Build(Fixture.Metadata(5, 4), Fixture.Rectangle(5, 4), []);
        var obstacles = new SessionObstacleOverlay(flat);
        var wall = new CellId(2, 2, 0);
        var goal = new CellId(4, 2, 0);
        var original = Plan(flat, new(0, 2, 0), goal);
        var updated = obstacles.Record(new(wall, 0, BlockScope.Session, 500, "wall"), [], 0);
        var rerouted = Plan(flat, new(0, 2, 0), goal, updated);
        Assert.True(rerouted.TotalSeconds > original.TotalSeconds);
        Assert.DoesNotContain(rerouted.Segments.SelectMany(s => s.Edges), e => e.To == wall || e.Swept.Contains(wall));
        Assert.Equal(updated.Version, rerouted.OverlayVersion);
    }

    [Fact]
    public void NoCutAcrossMissingSideOrBlockedSideOrCliff()
    {
        var start = new CellId(0, 1, 0);
        var end = new CellId(1, 0, 0);
        var g = GridEdgeBuilder.Build(Fixture.Metadata(2, 2), Fixture.Rectangle(2, 2), []);
        Assert.Equal(SegmentKind.Diagonal45, Assert.Single(Plan(g, start, end).Segments).Kind);
        var wall = Fixture.Empty(g) with { Blocked = [default] };
        Assert.Equal(2, Plan(g, start, end, wall).Segments.Length);
        var sparse = GridEdgeBuilder.Build(g.Metadata, [Fixture.Cell(start), Fixture.Cell(end)], []);
        Assert.Empty(sparse.EdgesFrom(start));
        Assert.Throws<NavPlanException>(() => Plan(sparse, start, end));
        var cliff = new CellId(1, 1, 2);
        foreach (var kind in new[] { EdgeKind.Step, EdgeKind.Stair, EdgeKind.Ramp })
            Assert.Throws<InvalidDataException>(() => GridEdgeBuilder.Build(g.Metadata,
                [Fixture.Cell(start), Fixture.Cell(cliff)], [new(start, cliff, kind, "vertical")]));
    }

    [Fact]
    public void StairIsDirectionalAndSingleStepRequiresDryRearAndOneLevel()
    {
        var low = new CellId(1, 0, 0);
        var high = new CellId(2, 0, 1);
        NavCell[] cells = [Fixture.Cell(default), Fixture.Cell(low), Fixture.Cell(high), Fixture.Cell(new(3, 0, 1))];
        var spec = Fixture.Metadata(4, 1);
        var stair = GridEdgeBuilder.Build(spec, cells, [new(low, high, EdgeKind.Stair, "survey")]);
        var segment = Assert.Single(Plan(stair, low, high).Segments);
        Assert.Equal(SegmentKind.Stair, segment.Kind);
        Assert.False(segment.Keys.HasFlag(KeyMask.Space));
        Assert.Throws<NavPlanException>(() => Plan(stair, high, low));
        GridLink[] steps = [new(low, high, EdgeKind.Step, "step")];
        var step = GridEdgeBuilder.Build(spec, cells, steps);
        Assert.Contains(Plan(step, low, high).Segments, s => s.Kind == SegmentKind.SingleStep);
        cells[3] = cells[3] with { Surface = Surface.Blocked, Tags = Region.Water };
        Assert.Throws<InvalidDataException>(() => GridEdgeBuilder.Build(spec, cells, steps));
    }

    [Fact]
    public void LongStraightMergesAndSchedulesOnlyAtThresholdAndKeyGoal()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(55, 1), Fixture.Rectangle(55, 1), []);
        var plan = Plan(grid, default, new(54, 0, 0));
        Assert.Equal(2, plan.Segments.Length);
        Assert.Equal(42, plan.Segments[0].Edges.Length);
        Assert.Equal(new[] { FixReason.Start, FixReason.LongDistance, FixReason.KeyTarget }, plan.Anchors.Select(a => a.Reason));
        Assert.Equal(54 * .6 / 2.9924 + 2 * .0697 + .07, plan.TotalSeconds, 8);
    }

    [Fact]
    public void CostMatchesIndependentDijkstraOnSmallWeightedGrids()
    {
        var random = new Random(171);
        for (int i = 0; i < 20; i++)
        {
            var cells = Fixture.Rectangle(5, 4).Select(c => c with { RiskSeconds = random.Next(4) * .1 });
            var grid = GridEdgeBuilder.Build(Fixture.Metadata(5, 4), cells, []);
            var start = new CellId(0, 3, 0);
            var end = new CellId(4, 0, 0);
            var wall = new CellId(random.Next(1, 4), random.Next(4), 0);
            var view = Fixture.Empty(grid) with { Blocked = [wall] };
            var plan = Plan(grid, start, end, view);
            Assert.Equal(BruteForce(grid, start, end, wall), plan.CostSeconds, 9);
        }
    }

    private static double BruteForce(INavGridProvider grid, CellId start, CellId goal, CellId wall)
    {
        var queue = new PriorityQueue<(CellId At, double Heading, bool Moving), double>();
        var done = new HashSet<(CellId, double, bool)>();
        queue.Enqueue((start, 0, false), 0);
        while (queue.TryDequeue(out var state, out double time))
        {
            if (state.At == goal) return time;
            if (!done.Add(state)) continue;
            foreach (var edge in grid.EdgesFrom(state.At))
            {
                if (wall == edge.To || edge.Swept.Contains(wall)) continue;
                grid.TryGet(edge.To, out var dest);
                bool turn = edge.BearingDeg != state.Heading;
                double launch = turn || !state.Moving ? edge.BearingDeg switch { 90 => .0697, 180 => .0736, _ => .07 } : 0;
                double cost = edge.LengthM / 2.9924 + launch + (turn ? .07 : 0) + dest.RiskSeconds
                    + (edge.BearingDeg % 90 == 0 ? 0 : .01);
                queue.Enqueue((edge.To, edge.BearingDeg, true), time + cost);
            }
        }
        throw new InvalidOperationException();
    }

    private static RoutePlan Plan(INavGridProvider grid, CellId start, CellId end, ObstacleView? overlay = null)
    {
        var view = overlay ?? Fixture.Empty(grid);
        return new RoutePreRehearsalPlanner().Rehearse(grid, view,
            new(Fixture.Frame(start) with { OverlayVersion = view.Version }, [new(end, 0, true, null)],
                Fixture.Policy(true), new MotionProfile().Id));
    }
}
