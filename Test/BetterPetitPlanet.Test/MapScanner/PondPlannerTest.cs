using System;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class PondPlannerTest
{
    [Theory]
    [InlineData(5, 4, 0, 1)]
    [InlineData(6, 5, -1, 0)]
    [InlineData(5, 6, 0, -1)]
    [InlineData(4, 5, 1, 0)]
    public void ClusteredStandFacesCardinallyFromDryGroundIntoWater(int col, int row, int dx, int dy)
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(11, 11);
        var perception = Perception(11, 11);
        perception.InlandWater[5, 5] = true;
        model.TerrainGrid[5, 5] = 1;
        model.WalkableGrid[5, 5] = 0;
        var topology = NavigationTopology.Build(model, nav, scope, perception: perception);
        var body = Assert.Single(PondPlanner.Cluster(new(topology, []) { Perception = perception }));
        Assert.Equal(4, body.Stands.Count);
        var stand = Assert.Single(body.Stands.Where(s => s.Cell == new GridCell(col, row)));
        Assert.True(topology.IsWalkable(stand.Cell));
        Assert.False(topology.IsWalkable(stand.Water));
        Assert.Equal(new GridCell(dx, dy), stand.Facing);
        Assert.Equal(new GridCell(5, 5), new(stand.Cell.Col + dx, stand.Cell.Row + dy));
    }

    [Fact]
    public void SlopedRiverBankRimAndPavedApronFallbackYieldUnitCardinalStandsAndRejectHardColliders()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(11, 11);
        nav = nav with { Surface1Coverage = (float[,])nav.Coverage.Clone() };
        var perception = Perception(11, 11);

        // Single water cell at (5,5) surrounded by a 1-cell sloped RiverBank rim (partial coverage, non-walkable)
        perception.InlandWater[5, 5] = true;
        model.TerrainGrid[5, 5] = 1;
        model.WalkableGrid[5, 5] = 0;
        foreach (var rim in new GridCell[] { new(5, 4), new(6, 5), new(5, 6), new(4, 5) })
        {
            nav.Coverage[rim.Row, rim.Col] = 0.45f;
            nav.Surface1Coverage[rim.Row, rim.Col] = 0.25f;
        }

        // Surround the outer stands with paved ~OpenArea (cost=6) and place a hard collider next to the north stand (5,3)
        for (int r = 2; r <= 8; r++)
            for (int c = 2; c <= 8; c++)
            {
                if (r == 5 && c == 5) continue;
                perception.FurniturePriors[r, c] = true;
                perception.SoftCosts[r, c] = 6f;
            }
        perception.HardColliders[2, 5] = true;

        var topology = NavigationTopology.Build(model, nav, scope, perception: perception);
        var map = new OfflineNavigationMap(topology, []) { Terrain = model, Nav = nav, Perception = perception };
        var body = Assert.Single(PondPlanner.Cluster(map));

        // North stand (5,3) is rejected due to adjacent hard collider at (5,2); E/S/W stands (7,5),(5,7),(3,5) survive.
        Assert.Equal(3, body.Stands.Count);
        Assert.DoesNotContain(body.Stands, s => s.Cell == new GridCell(5, 3));
        var east = Assert.Single(body.Stands.Where(s => s.Cell == new GridCell(7, 5)));
        Assert.Equal(new GridCell(-1, 0), east.Facing);
        Assert.Equal(2, east.Cell.ManhattanDistance(east.Water));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShoreRankingUsesActualCostRatherThanNearestManhattanDistance(bool softPenalty)
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(10, 10);
        var perception = Perception(10, 10);
        var start = new GridCell(2, 2);
        var near = new GridCell(5, 2);
        var far = new GridCell(2, 7);
        if (softPenalty)
            perception.SoftCosts[near.Row, near.Col] = 20;
        else
            for (int row = 0; row <= 6; row++) model.WalkableGrid[row, 4] = 0;
        var planner = new NavigationPlanner(NavigationTopology.Build(model, nav, scope, perception: perception));
        Assert.True(start.ManhattanDistance(near) < start.ManhattanDistance(far));
        Assert.True(planner.FindPath(start, near).Cost > planner.FindPath(start, far).Cost);
        WaterBody[] bodies = [new(1, [new(6, 2), new(2, 8)], [new(near, new(6, 2)), new(far, new(2, 8))])];
        var leg = Assert.Single(PondPlanner.Tour(planner, start, bodies, 1));
        Assert.Equal(far, leg.Stand.Cell);
        Assert.Equal(planner.FindPath(start, far).Cost, leg.Path.Cost);
        Assert.Equal(new GridCell(0, 1), leg.Stand.Facing);
    }

    [Fact]
    public void UnreachableNearShoreDoesNotHideAReachableFartherStand()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(10, 10);
        for (int row = 0; row < 10; row++) model.WalkableGrid[row, 4] = 0;
        var planner = new NavigationPlanner(NavigationTopology.Build(model, nav, scope));
        var start = new GridCell(2, 2);
        var near = new GridCell(5, 2);
        var far = new GridCell(2, 7);
        Assert.Equal(NavigationPathStatus.NoPath, planner.FindPath(start, near).Status);
        WaterBody[] bodies = [new(1, [new(6, 2)], [new(near, new(6, 2))]),
            new(2, [new(2, 8)], [new(far, new(2, 8))])];
        var leg = Assert.Single(PondPlanner.Tour(planner, start, bodies, 2));
        Assert.Equal(2, leg.BodyId);
        Assert.Equal(far, leg.Stand.Cell);
    }

    [Fact]
    public void StartingOnShoreRoundTripDefersHomeBodyUntilReturnLeg()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(14, 8);
        var topology = NavigationTopology.Build(model, nav, scope);
        var a = new GridCell(2, 1);
        var b = new GridCell(11, 1);
        WaterBody[] bodies = [new(1, [new(2, 0)], [new(a, new(2, 0))]),
            new(2, [new(11, 0)], [new(b, new(11, 0))])];
        var legs = PondPlanner.RoundTrip(new(topology), a, bodies);
        Assert.Equal(new[] { 2, 1 }, legs.Select(l => l.BodyId));
        Assert.Equal(a, legs[^1].Stand.Cell);
    }

    [Fact]
    public void NavigationDiagnosticsRendererProducesOverlayWithObstaclesStandsAndJumpEdges()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(16, 16);
        nav = nav with { Surface1Coverage = (float[,])nav.Coverage.Clone() };
        for (int r = 0; r < 6; r++)
            for (int c = 0; c < 16; c++)
                nav.Height[r, c] = 0.6f;

        var s1Clear = new bool[16, 16];
        s1Clear[10, 4] = true;
        var perception = new RichCachePerception(
            new bool[16, 16], new bool[16, 16], new bool[16, 16],
            new bool[16, 16], new bool[16, 16], new float[16, 16])
        {
            Surface1Clearance = s1Clear,
        };
        perception.InlandWater[12, 10] = true;
        perception.HardColliders[10, 3] = true;
        perception.Flowers[9, 9] = true;
        perception.FurniturePriors[8, 8] = true;
        perception.SoftCosts[8, 8] = 6f;
        perception.SoftCosts[10, 4] = 1.5f;

        var topology = NavigationTopology.Build(model, nav, scope, perception: perception, enableStepJumps: true);
        var map = new OfflineNavigationMap(topology, []) { Terrain = model, Nav = nav, Perception = perception };
        var bodies = PondPlanner.Cluster(map);
        var (image, summary) = NavigationDiagnosticsRenderer.Render(map, bodies, scale: 6);
        using (image)
        {
            Assert.False(image.Empty());
            Assert.Equal(1, summary.WaterBodyCount);
            Assert.True(summary.ReachableStandCount >= 1);
            Assert.True(summary.JumpEdgePairCount >= 1);
            Assert.Equal(1, summary.HardColliderCells);
            Assert.Equal(1, summary.Surface1ClearanceCells);
            Assert.Equal(0, summary.FalseHardOnFlowerCells);
            Assert.Equal(0, summary.FalseHardOnBufferCells);
        }
    }

    private static RichCachePerception Perception(int cols, int rows) => new(new bool[rows, cols],
        new bool[rows, cols], new bool[rows, cols], new bool[rows, cols], new bool[rows, cols], new float[rows, cols]);
}
