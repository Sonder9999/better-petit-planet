using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class NavigationTopologyTest : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "navigation-test-data", Guid.NewGuid().ToString("N"));

    internal static (TerrainModel Model, NavGrid Nav, NavigationScope Scope) Flat(int cols = 7, int rows = 5)
    {
        var terrain = new int[rows, cols];
        var elev = new int[rows, cols];
        var cliff = new int[rows, cols];
        var walk = new int[rows, cols];
        var height = new float[rows, cols];
        var cov = new float[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++) { terrain[r, c] = 3; elev[r, c] = 1; walk[r, c] = 1; cov[r, c] = 1; }
        var model = new TerrainModel(32, rows, cols, new Dictionary<int, string>(), terrain, elev, cliff, walk, new Dictionary<string, object>());
        var nav = new NavGrid(height, new ushort[rows, cols], cov);
        var scope = new NavigationScope("test-uid", 2, 31, new WorldGrid(0, 0, cols, rows));
        return (model, nav, scope);
    }

    private static (TerrainModel Model, NavGrid Nav, NavigationScope Scope, NavigationBuildOptions Options) WithStair(StairDirection direction = StairDirection.Both)
    {
        var (model, nav, scope) = Flat();
        for (int r = 0; r < model.Rows; r++)
        {
            model.TerrainGrid[r, 3] = 5;
            model.CliffMaskGrid[r, 3] = 1;
            model.WalkableGrid[r, 3] = 0;
            nav.Height[r, 3] = 0.3f;
            for (int c = 4; c < model.Cols; c++) nav.Height[r, c] = 0.6f;
        }
        var stair = new StairConnection("test-stair", new[] { new GridCell(2, 2), new GridCell(3, 2), new GridCell(4, 2) }, direction, "synthetic:test");
        return (model, nav, scope, new NavigationBuildOptions { Stairs = new[] { stair } });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void SingleRowTerraceNeedsDryApronAndLateralSupport(bool waterBehind, bool reachable)
    {
        var (model, nav, scope) = Flat(7, 3);
        nav = nav with { Surface1Coverage = (float[,])nav.Coverage.Clone() };
        var mask = new RichCachePerception(new bool[3, 7], new bool[3, 7], new bool[3, 7],
            new bool[3, 7], new bool[3, 7], new float[3, 7]);
        for (int r = 0; r < 3; r++)
        {
            nav.Coverage[r, 1] = nav.Coverage[r, 3] = .5f;
            nav.Surface1Coverage[r, 1] = .3f;
            mask.InlandWater[r, 1] = waterBehind;
            for (int c = 4; c < 7; c++) nav.Height[r, c] = .6f;
        }
        var t = NavigationTopology.Build(model, nav, scope, perception: mask, enableStepJumps: true);
        Assert.Equal(reachable, t.GetEdges(new(2, 1)).Any(e => e.Kind == NavigationEdgeKind.Jump));
        Assert.Equal(reachable, t.GetEdges(new(4, 1)).Any(e => e.Kind == NavigationEdgeKind.Jump));
        Assert.DoesNotContain(t.GetEdges(new(2, 0)), e => e.Kind == NavigationEdgeKind.Jump);
    }

    [Fact]
    public void WaterBodiesIncludeDiagonalFragmentsAndOrderReachableSafeBanksByPathCost()
    {
        var (model, nav, scope) = Flat(13, 9);
        var perception = new RichCachePerception(new bool[9, 13], new bool[9, 13], new bool[9, 13],
            new bool[9, 13], new bool[9, 13], new float[9, 13]);
        foreach (var wet in new GridCell[] { new(3, 3), new(4, 4), new(9, 5) })
        {
            perception.InlandWater[wet.Row, wet.Col] = true;
            model.TerrainGrid[wet.Row, wet.Col] = 1;
        }
        perception.FurniturePriors[2, 3] = true;
        perception.SoftCosts[2, 3] = 6;
        perception.HardColliders[5, 5] = true;
        model.WalkableGrid[5, 5] = 0;
        var t = NavigationTopology.Build(model, nav, scope, perception: perception);
        var bodies = PondPlanner.Cluster(new(t, Array.Empty<string>()) { Perception = perception });
        Assert.Equal(new[] { 2, 1 }, bodies.Select(b => b.Water.Count));
        Assert.DoesNotContain(bodies[0].Stands, s => s.Cell == new GridCell(3, 2) || s.Cell == new GridCell(4, 5));
        foreach (var stand in bodies.SelectMany(b => b.Stands))
        {
            Assert.True(t.IsWalkable(stand.Cell));
            Assert.Equal(1, stand.Cell.ManhattanDistance(stand.Water));
            Assert.Equal(stand.Water, new GridCell(stand.Cell.Col + stand.Facing.Col, stand.Cell.Row + stand.Facing.Row));
        }
        var tour = PondPlanner.Tour(new NavigationPlanner(t), new(11, 5), bodies, 2);
        Assert.Equal(new[] { 2, 1 }, tour.Select(l => l.BodyId));
        Assert.Equal(new GridCell(10, 5), tour[0].Stand.Cell);
        Assert.Equal(new GridCell(-1, 0), tour[0].Stand.Facing);
        Assert.Equal(tour[0].Stand.Cell, tour[1].Path.Cells.First());
        Assert.Empty(PondPlanner.Tour(new NavigationPlanner(t), new(9, 5), bodies, 2));
    }

    [Theory]
    [InlineData(.6f, 1f, false, true)]
    [InlineData(.63f, 1f, false, false)]
    [InlineData(.6f, 0f, false, false)]
    [InlineData(.6f, 1f, true, false)]
    public void StepRequiresOptInDualSurfaceSupportAndNoCliff(float height, float coverage, bool cliff, bool reachable)
    {
        var (model, nav, scope) = Flat(6, 1);
        nav = nav with { Surface1Coverage = (float[,])nav.Coverage.Clone() };
        for (int x = 3; x < 6; x++) nav.Height[0, x] = height;
        nav.Surface1Coverage[0, 3] = coverage;
        model.CliffMaskGrid[0, 3] = cliff ? 1 : 0;
        var start = new GridCell(0, 0);
        var goal = new GridCell(5, 0);
        Assert.False(new NavigationPlanner(NavigationTopology.Build(model, nav, scope)).FindPath(start, goal).Success);
        var planner = new NavigationPlanner(NavigationTopology.Build(model, nav, scope, enableStepJumps: true));
        var path = planner.FindPath(start, goal);
        Assert.Equal(reachable, path.Success);
        if (!reachable) return;
        var step = Assert.Single(path.Edges.Where(e => e.Kind == NavigationEdgeKind.Jump));
        Assert.Equal(new GridCell(2, 0), step.From);
        Assert.Equal(new GridCell(3, 0), step.To);
        Assert.Equal(5 + NavigationTopology.JumpPenalty, path.Cost);
        Assert.Equal(path.Cost, planner.FindPath(goal, start).Cost);
        nav.Coverage[0, 4] = 0;
        var unsupported = NavigationTopology.Build(model, nav, scope, enableStepJumps: true);
        Assert.DoesNotContain(unsupported.GetEdges(step.From), e => e.Kind == NavigationEdgeKind.Jump);
    }

    [Theory]
    [InlineData(.6f, .50f, false, false, false, false, true)]
    [InlineData(.6f, .10f, false, false, false, false, false)]
    [InlineData(.6f, .50f, true, false, false, false, false)]
    [InlineData(.6f, .50f, false, true, false, false, false)]
    [InlineData(.6f, .50f, false, false, true, false, false)]
    [InlineData(1.2f, .50f, false, false, false, false, false)]
    [InlineData(.6f, .50f, false, false, false, true, true)]
    public void SeamStepJumpBridgesOneCellPartialCoverageSeamAndRejectsCliffsVoidsAndTwoTierDrops(
        float upperHeight, float seamCoverage, bool seamCliff, bool seamWater, bool seamHard, bool pavedLanding, bool reachable)
    {
        var (model, nav, scope) = Flat(7, 3);
        nav = nav with { Surface1Coverage = (float[,])nav.Coverage.Clone() };
        var perception = new RichCachePerception(
            new bool[3, 7], new bool[3, 7], new bool[3, 7],
            new bool[3, 7], new bool[3, 7], new float[3, 7])
        {
            Surface1Clearance = new bool[3, 7],
        };

        for (int r = 0; r < 3; r++)
        {
            nav.Coverage[r, 3] = seamCoverage;
            nav.Surface1Coverage[r, 3] = Math.Max(0f, seamCoverage - 0.15f);
            nav.Height[r, 3] = upperHeight * 0.5f;
            model.CliffMaskGrid[r, 3] = seamCliff ? 1 : 0;
            perception.InlandWater[r, 3] = seamWater;
            perception.HardColliders[r, 3] = seamHard;
            for (int c = 4; c < 7; c++) nav.Height[r, c] = upperHeight;
            if (pavedLanding)
            {
                perception.FurniturePriors[r, 4] = true;
                perception.SoftCosts[r, 4] = 6f;
                perception.FurniturePriors[r, 5] = true;
                perception.SoftCosts[r, 5] = 6f;
            }
        }

        var start = new GridCell(0, 1);
        var goal = new GridCell(6, 1);
        Assert.False(new NavigationPlanner(NavigationTopology.Build(model, nav, scope, perception: perception)).FindPath(start, goal).Success);

        var topology = NavigationTopology.Build(model, nav, scope, perception: perception, enableStepJumps: true);
        var planner = new NavigationPlanner(topology);
        var ascent = planner.FindPath(start, goal);
        Assert.Equal(reachable, ascent.Success);
        if (!reachable) return;

        var jump = Assert.Single(ascent.Edges.Where(e => e.Kind == NavigationEdgeKind.Jump));
        Assert.Equal(new GridCell(2, 1), jump.From);
        Assert.Equal(new GridCell(4, 1), jump.To);
        Assert.True(planner.FindPath(goal, start).Success);

        // Pink Surface_1 prop clearance on the landing itself must veto the jump.
        if (pavedLanding)
        {
            perception.Surface1Clearance![1, 4] = true;
            var blocked = NavigationTopology.Build(model, nav, scope, perception: perception, enableStepJumps: true);
            Assert.DoesNotContain(blocked.GetEdges(new(2, 1)), e => e.Kind == NavigationEdgeKind.Jump);
        }
    }

    [Fact]
    public void ReconnectPanelCannotPassAsPlayableWorld()
    {
        using var frame = new OpenCvSharp.Mat(540, 960, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.Green);
        Assert.False(FeasibilityEvidence.HasBlockingDialog(frame));
        OpenCvSharp.Cv2.Rectangle(frame, new OpenCvSharp.Rect(280, 165, 400, 210), new OpenCvSharp.Scalar(210, 234, 238), -1);
        OpenCvSharp.Cv2.Rectangle(frame, new OpenCvSharp.Rect(320, 322, 320, 36), new OpenCvSharp.Scalar(40, 45, 50), -1);
        Assert.True(FeasibilityEvidence.HasBlockingDialog(frame));
    }

    [Fact]
    public void FusedWalkabilityNeverFillsUnknownOrLowCoverageNavigation()
    {
        var (model, nav, scope) = Flat();
        nav.Height[1, 1] = float.NaN;
        nav.Height[1, 2] = float.PositiveInfinity;
        nav.Coverage[1, 3] = 0.35f;
        nav.Coverage[1, 4] = float.NaN;
        nav.Coverage[1, 5] = float.PositiveInfinity;
        var topology = NavigationTopology.Build(model, nav, scope);
        for (int c = 1; c <= 5; c++) Assert.False(topology.IsWalkable(new(c, 1)));
        Assert.True(float.IsNaN(topology.GetRawEvidence(new(1, 1)).HeightMeters));
        Assert.Equal(0.35f, topology.GetRawEvidence(new(3, 1)).Coverage);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public void WaterCliffsObstaclesUnknownNeverBecomeGround(int terrainClass)
    {
        var (model, nav, scope) = Flat();
        model.TerrainGrid[2, 2] = terrainClass;
        Assert.False(NavigationTopology.Build(model, nav, scope).IsWalkable(new(2, 2)));
    }

    [Fact]
    public void RawEvidenceIsImmutableAndRetainsHighestLayerAndFlags()
    {
        var (model, nav, scope) = Flat();
        nav.Height[2, 2] = 1.7f;
        nav.Height[2, 3] = 2.425f;
        nav.Flags[2, 2] = 123;
        var topology = NavigationTopology.Build(model, nav, scope);
        nav.Height[2, 2] = float.NaN;
        nav.Flags[2, 2] = 0;
        Assert.Equal(3, topology.GetCell(new(2, 2))!.Layer);
        Assert.Equal(4, topology.GetCell(new(3, 2))!.Layer);
        Assert.Equal((ushort)123, topology.GetRawEvidence(new(2, 2)).Flags);
    }

    [Fact]
    public void NoStairsAreGuessedFromNeighboringLevels()
    {
        var (model, nav, scope) = Flat(2, 1);
        nav.Height[0, 1] = 0.6f;
        var topology = NavigationTopology.Build(model, nav, scope);
        Assert.Equal(NavigationPathStatus.NoPath, new NavigationPlanner(topology).FindPath(new(0, 0), new(1, 0)).Status);
        Assert.Equal(0, topology.ProtectedCellCount);
    }

    [Theory]
    [InlineData(StairDirection.Both, true, true)]
    [InlineData(StairDirection.BottomToTop, true, false)]
    [InlineData(StairDirection.TopToBottom, false, true)]
    public void DirectedStairUsesOnlyEvidencedPath(StairDirection direction, bool canAscend, bool canDescend)
    {
        var (model, nav, scope, options) = WithStair(direction);
        var topology = NavigationTopology.Build(model, nav, scope, options);
        var planner = new NavigationPlanner(topology);
        var ascent = planner.FindPath(new(0, 2), new(6, 2));
        Assert.Equal("synthetic:test", topology.Stairs.Single().Source);
        Assert.Equal(canAscend, ascent.Success);
        Assert.Equal(canDescend, planner.FindPath(new(6, 2), new(0, 2)).Success);
        if (canAscend)
        {
            Assert.Equal(6, ascent.Cost);
            Assert.Equal(2, ascent.Edges.Count(e => e.Kind == NavigationEdgeKind.Stair));
            Assert.Contains(new GridCell(3, 2), ascent.Cells);
        }
        Assert.All(topology.GetEdges(new(3, 2)), e => Assert.Equal(NavigationEdgeKind.Stair, e.Kind));
        Assert.True(topology.IsStairProtected(new(1, 1)));
        Assert.False(topology.IsStairProtected(new(0, 1)));
    }

    [Fact]
    public void ExplicitBuildingsBlockEvenFullyCoveredNavmesh()
    {
        var (model, nav, scope) = Flat();
        var topology = NavigationTopology.Build(model, nav, scope, new NavigationBuildOptions
        {
            Obstacles = new[] { new StaticObstacleFootprint("house", new[] { new GridCell(3, 2) }, "synthetic:building") },
        });
        var path = new NavigationPlanner(topology).FindPath(new(0, 2), new(6, 2));
        Assert.True(path.Success);
        Assert.Equal(8, path.Cost);
        Assert.DoesNotContain(new GridCell(3, 2), path.Cells);
        Assert.Equal("synthetic:building", topology.Obstacles.Single().Source);
    }

    [Fact]
    public void AStarCannotCutDiagonallyBetweenBlockedCells()
    {
        var (model, nav, scope) = Flat(2, 2);
        model.TerrainGrid[0, 1] = 6;
        model.TerrainGrid[1, 0] = 6;
        var path = new NavigationPlanner(NavigationTopology.Build(model, nav, scope)).FindPath(new(0, 0), new(1, 1));
        Assert.Equal(NavigationPathStatus.NoPath, path.Status);
    }

    [Fact]
    public void StairRequiresProvenanceKnownPathAndValidLandings()
    {
        var (model, nav, scope, options) = WithStair();
        var stair = options.Stairs.Single();
        Assert.Throws<ArgumentException>(() => NavigationTopology.Build(model, nav, scope,
            options with { Stairs = new[] { stair with { Source = "" } } }));
        nav.Height[2, 3] = float.NaN;
        Assert.Throws<ArgumentException>(() => NavigationTopology.Build(model, nav, scope, options));
    }

    [Fact]
    public void DynamicObstaclesPersistAndReplanWithoutInflatingOntoConfirmedStart()
    {
        var (model, nav, scope) = Flat();
        var topology = NavigationTopology.Build(model, nav, scope);
        var store = new DynamicObstacleStore(_root, scope);
        var planner = new NavigationPlanner(topology, store);
        Assert.Equal(6, planner.FindPath(new(0, 2), new(6, 2)).Cost);
        var result = planner.ReplanAfterObstacle(new(2, 2), new(6, 2), new(3, 2));
        Assert.True(result.Path.Success);
        Assert.True(result.Path.Cost > 4);
        Assert.Equal(8, result.ObstacleUpdate.AddedCells);
        Assert.DoesNotContain(new GridCell(2, 2), store.GetBlockedCells(topology));
        Assert.DoesNotContain(new GridCell(3, 2), result.Path.Cells);
        var secondInstance = new DynamicObstacleStore(_root, scope);
        Assert.Equal(8, secondInstance.ReadAll().Count);
        Assert.Equal(result.Path.Cells, new NavigationPlanner(topology, secondInstance).FindPath(new(2, 2), new(6, 2)).Cells);
        Assert.EndsWith("dynamic_obstacles.json", secondInstance.FilePath);
    }

    [Fact]
    public void ProtectedLandingsAndInflationNeverCloseStairs()
    {
        var (model, nav, scope, options) = WithStair();
        var topology = NavigationTopology.Build(model, nav, scope, options);
        var store = new DynamicObstacleStore(_root, scope);
        var rejected = store.RecordObstacle(topology, new(2, 2), 1);
        Assert.Equal(0, rejected.AddedCells);
        Assert.True(rejected.ProtectedCellsSkipped > 0);
        Assert.Empty(store.ReadAll());
        var inflated = store.RecordObstacle(topology, new(0, 0), 1);
        Assert.True(inflated.ProtectedCellsSkipped > 0);
        Assert.DoesNotContain(new GridCell(1, 1), store.GetBlockedCells(topology));
        Assert.True(new NavigationPlanner(topology, store).FindPath(new(0, 2), new(6, 2)).Success);
    }

    [Fact]
    public void NewlyVerifiedStairProtectionOverridesOldPersistedObstacles()
    {
        var (model, nav, scope, options) = WithStair();
        var withoutStair = NavigationTopology.Build(model, nav, scope);
        var store = new DynamicObstacleStore(_root, scope);
        store.RecordObstacle(withoutStair, new(2, 2), 0);
        Assert.Contains(new GridCell(2, 2), store.GetBlockedCells(withoutStair));
        var withStair = NavigationTopology.Build(model, nav, scope, options);
        Assert.DoesNotContain(new GridCell(2, 2), store.GetBlockedCells(withStair));
        Assert.True(new NavigationPlanner(withStair, store).FindPath(new(0, 2), new(6, 2)).Success);
    }

    [Fact]
    public void StoreIsolationIncludesUidMapSceneAndFullCoordinateTransform()
    {
        var (model, nav, scope) = Flat();
        var topology = NavigationTopology.Build(model, nav, scope);
        var store = new DynamicObstacleStore(_root, scope);
        store.RecordObstacle(topology, new(3, 2), 0);
        NavigationScope[] otherScopes =
        {
            scope with { Uid = "another-test-uid" }, scope with { MapId = 32 }, scope with { Scene = 3 },
            scope with { Grid = scope.Grid with { GxMin = 1 } },
            scope with { Grid = scope.Grid with { OriginGz = 209 } },
            scope with { Grid = scope.Grid with { MetersPerCell = 0.7 } },
        };
        foreach (var other in otherScopes)
        {
            var otherStore = new DynamicObstacleStore(_root, other);
            Assert.NotEqual(store.FilePath, otherStore.FilePath);
            Assert.Empty(otherStore.ReadAll());
            Assert.Throws<ArgumentException>(() => new NavigationPlanner(topology, otherStore));
        }
        var mismatch = new DynamicObstacleStore(_root, otherScopes[0]);
        Directory.CreateDirectory(Path.GetDirectoryName(mismatch.FilePath)!);
        File.Copy(store.FilePath, mismatch.FilePath);
        Assert.Throws<InvalidDataException>(() => mismatch.ReadAll());
    }

    [Fact]
    public void MalformedPersistentDataSurfacesInsteadOfSilentlyRemovingObstacles()
    {
        var (_, _, scope) = Flat();
        var store = new DynamicObstacleStore(_root, scope);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, "{malformed");
        Assert.Throws<InvalidDataException>(() => store.ReadAll());
    }

    [Fact]
    public void MultipleStoreInstancesDoNotLoseObservationsAndCanRemoveKnownClearedCells()
    {
        var (model, nav, scope) = Flat();
        var topology = NavigationTopology.Build(model, nav, scope);
        var first = new DynamicObstacleStore(_root, scope);
        var second = new DynamicObstacleStore(_root, scope);
        first.RecordObstacle(topology, new(1, 1), 0);
        second.RecordObstacle(topology, new(2, 1), 0);
        first.RecordObstacle(topology, new(2, 1), 0);
        Assert.Equal(2, second.ReadAll().Count);
        Assert.Equal(2, second.ReadAll().Single(o => o.Cell == new GridCell(2, 1)).Observations);
        Assert.True(second.Remove(new(1, 1)));
        Assert.Single(first.ReadAll());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(first.FilePath)!, "*.tmp"));
    }

    [Fact]
    public void FailedPathsAreExplicitAndCancellationIsHonored()
    {
        var (model, nav, scope) = Flat();
        var planner = new NavigationPlanner(NavigationTopology.Build(model, nav, scope));
        Assert.Equal(NavigationPathStatus.StartBlocked, planner.FindPath(new(-1, 0), new(0, 0)).Status);
        Assert.Equal(NavigationPathStatus.GoalBlocked, planner.FindPath(new(0, 0), new(100, 100)).Status);
        var stationary = planner.FindPath(new(1, 1), new(1, 1));
        Assert.True(stationary.Success);
        Assert.Single(stationary.Cells);
        Assert.Empty(stationary.Edges);
        Assert.Equal(0, stationary.Cost);
        Assert.Throws<OperationCanceledException>(() => planner.FindPath(new(0, 0), new(6, 4), new CancellationToken(true)));
    }

    [Fact]
    public void WorldConversionUsesExplicitGridTransformAndRowDirection()
    {
        var grid = new WorldGrid(410, 200, 20, 20, 0.6, 416, 208);
        var scope = new NavigationScope("test-uid", 2, 31, grid);
        Assert.Equal(new GridCell(6, 11), scope.FromWorld(0, 0));
        Assert.Equal(new GridCell(7, 10), scope.FromWorld(0.6, 0.6));
        Assert.Throws<ArgumentOutOfRangeException>(() => scope.FromWorld(double.NaN, 0));
    }

    [Fact]
    public void StaticFootprintsRemainBlockedInsideStairProtection()
    {
        var (model, nav, scope, options) = WithStair();
        var blocked = new GridCell(1, 1);
        var topology = NavigationTopology.Build(model, nav, scope, options with
        {
            Obstacles = new[] { new StaticObstacleFootprint("building", new[] { blocked }, "synthetic:test") },
        });
        Assert.True(topology.IsStairProtected(blocked));
        Assert.False(topology.IsWalkable(blocked));
    }

    [Fact]
    public void MismatchedRastersFailBeforeConstructingTopology()
    {
        var (model, nav, scope) = Flat();
        Assert.Throws<ArgumentException>(() => NavigationTopology.Build(model, nav,
            scope with { Grid = scope.Grid with { Width = scope.Grid.Width + 1 } }));
        Assert.Throws<ArgumentException>(() => NavigationTopology.Build(model,
            nav with { Flags = new ushort[1, 1] }, scope));
        Assert.Throws<ArgumentOutOfRangeException>(() => NavigationTopology.Build(model, nav, scope,
            new NavigationBuildOptions { MinimumCoverage = float.NaN }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PerceptionWaterAndHardCollidersOverrideStaleWalkability(bool water)
    {
        var (model, nav, scope) = Flat(6, 1);
        nav = nav with { Surface1Coverage = (float[,])nav.Coverage.Clone() };
        for (int x = 3; x < 6; x++) nav.Height[0, x] = .6f;
        var p = new RichCachePerception(new bool[1, 6], new bool[1, 6], new bool[1, 6],
            new bool[1, 6], new bool[1, 6], new float[1, 6]);
        (water ? p.InlandWater : p.HardColliders)[0, 3] = true;
        var t = NavigationTopology.Build(model, nav, scope, perception: p, enableStepJumps: true);
        Assert.False(t.IsWalkable(new(3, 0)));
        Assert.DoesNotContain(t.GetEdges(new(2, 0)), e => e.Kind == NavigationEdgeKind.Jump);
        Assert.False(new NavigationPlanner(t).FindPath(new(0, 0), new(5, 0)).Success);
        // A ground edge cannot bypass the perception veto either.
        nav.Height[0, 3] = 0;
        t = NavigationTopology.Build(model, nav, scope, perception: p);
        Assert.False(FeasibilityEvidence.HasGroundStep(t, new(2, 0), new(3, 0)));
    }

    [Fact]
    public void ExplicitStairCannotOverridePerceptionWaterOrCollider()
    {
        var (model, nav, scope, options) = WithStair();
        var p = new RichCachePerception(new bool[5, 7], new bool[5, 7], new bool[5, 7],
            new bool[5, 7], new bool[5, 7], new float[5, 7]);
        p.InlandWater[2, 3] = true;
        Assert.Throws<ArgumentException>(() => NavigationTopology.Build(model, nav, scope, options, p));
        p.InlandWater[2, 3] = false;
        p.HardColliders[2, 3] = true;
        Assert.Throws<ArgumentException>(() => NavigationTopology.Build(model, nav, scope, options, p));
    }

    [Fact]
    public void AuxiliaryRasterMismatchIsRejectedBeforeStepConstruction()
    {
        var (model, nav, scope) = Flat();
        Assert.Throws<ArgumentException>(() => NavigationTopology.Build(model,
            nav with { Surface1Coverage = new float[1, 1] }, scope, enableStepJumps: true));
        var p = new RichCachePerception(new bool[1, 1], new bool[5, 7], new bool[5, 7],
            new bool[5, 7], new bool[5, 7], new float[5, 7]);
        Assert.Throws<ArgumentException>(() => NavigationTopology.Build(model, nav, scope, perception: p));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
