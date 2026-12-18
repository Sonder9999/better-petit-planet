using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public class CoastRecoveryTest(ITestOutputHelper output)
{
    [Fact]
    public void QuantizedWestCameraCompilesAxisAndDiagonalKeys()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 3), Fixture.Rectangle(3, 3), []);
        var start = Fixture.Frame(new(1, 1, 0), body: 270);
        start = start with { State = start.State with { CameraYawDeg = 269.975378, CameraOffsetFromNorthDeg = -90.024622 } };
        var profile = new MotionProfile();
        profile = profile with { Walking = profile.Walking with { Calibrated = true } };
        var planner = new RoutePreRehearsalPlanner(profile);
        var view = Fixture.Empty(grid);

        var axis = planner.Rehearse(grid, view, new(start,
            [new(new(0, 1, 0), .01, false, 0)], Fixture.Policy(), profile.Id));
        Assert.Equal(KeyMask.W, axis.Segments[0].Keys);
        Assert.Equal(KeyMask.D, axis.Segments[1].Keys);
        Assert.True(axis.Calibrated);

        var diagonal = planner.Rehearse(grid, view, new(start,
            [new(new(0, 0, 0), .01, false, null)], Fixture.Policy(diagonal: true), profile.Id));
        var segment = Assert.Single(diagonal.Segments);
        Assert.Equal(SegmentKind.Diagonal45, segment.Kind);
        Assert.Equal(KeyMask.W | KeyMask.D, segment.Keys);
    }

    [Fact]
    public async Task FailedSingleStepRestoresWestTurnBeforeReturning()
    {
        var high = new CellId(2, 0, 1);
        var low = new CellId(1, 0, 0);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(4, 1),
            [Fixture.Cell(default), Fixture.Cell(low), Fixture.Cell(high), Fixture.Cell(new(3, 0, 1))],
            [new(high, low, EdgeKind.Step, "west")]);
        var start = Fixture.Frame(high, body: 270);
        var profile = new MotionProfile();
        var twin = new NavigationDigitalTwin(grid, profile, start);
        var input = new InterruptedStepInput();
        var camera = new ReversibleCamera(input, twin, TimeSpan.Zero, delayAsync: (_, _) => Task.CompletedTask);
        using var detector = new SpacePromptDetector();
        var steps = new StepSequenceExecutor(input, input, detector, twin);
        var executor = new RouteExecutor(grid, new RoutePreRehearsalPlanner(profile), new SessionObstacleOverlay(grid),
            twin, new GroundMotion(input, twin), camera, new AnchorPolicy(true, anchored: true), steps);

        var result = await executor.ExecuteAsync(new(start, [new(low, .01, false, null)], Fixture.Policy(), profile.Id),
            null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("CaptureEnded", result.FailureCode);
        Assert.Equal(-1679, input.DxAtCapture);
        Assert.Equal(0, camera.PendingDepth);
        Assert.Equal(0, camera.CumulativeNetDx);
        Assert.Equal(0, input.NetDx);
        Assert.Equal(0, twin.Current.State.CameraOffsetFromNorthDeg, 6);
    }

    [Fact]
    public async Task MissingPromptBlocksOnlyDirectedStepAndReplansAfterRestore()
    {
        var high = new CellId(2, 0, 1);
        var low = new CellId(1, 0, 0);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(4, 1),
            [Fixture.Cell(default), Fixture.Cell(low), Fixture.Cell(high), Fixture.Cell(new(3, 0, 1))],
            [new(high, low, EdgeKind.Step, "west")]);
        var start = Fixture.Frame(high, body: 270);
        var profile = new MotionProfile();
        var twin = new NavigationDigitalTwin(grid, profile, start);
        var input = new InterruptedStepInput { DarkPrompt = true };
        var camera = new ReversibleCamera(input, twin, TimeSpan.Zero, delayAsync: (_, _) => Task.CompletedTask);
        using var detector = new SpacePromptDetector();
        var steps = new StepSequenceExecutor(input, input, detector, twin, options: new() { ApproachTimeoutSeconds = 0 });
        var overlay = new SessionObstacleOverlay(grid);
        var executor = new RouteExecutor(grid, new RoutePreRehearsalPlanner(profile), overlay,
            twin, new GroundMotion(input, twin), camera, new AnchorPolicy(true, anchored: true), steps);

        var result = await executor.ExecuteAsync(new(start, [new(low, .01, false, null)], Fixture.Policy(), profile.Id),
            null, CancellationToken.None);

        Assert.Equal("NoPath", result.FailureCode); // second rehearsal has no other crossing
        Assert.Equal((high, low), Assert.Single(overlay.Snapshot(0).BlockedSteps));
        Assert.Empty(overlay.Snapshot(0).Blocked);
        Assert.Equal(0, camera.PendingDepth);
        Assert.Equal(0, input.NetDx);
    }

    private sealed class InterruptedStepInput : INavInput, ICaptureFrameSource, IAsyncDisposable
    {
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport => new(0, 0, 2560, 1440, 144, 1);
        public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
        public int NetDx { get; private set; }
        public bool DarkPrompt { get; init; }
        public int DxAtCapture { get; private set; }

        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct)
        {
            int dx = (int)Math.Round(dxWidths * Viewport.Width);
            NetDx += dx;
            return Task.FromResult(dx);
        }

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            DxAtCapture = NetDx;
            if (DarkPrompt)
                return ValueTask.FromResult<CapturedFrame?>(new(
                    new OpenCvSharp.Mat(90, 160, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.Black),
                    Viewport, Environment.TickCount64, Environment.TickCount64 + 10, "dark"));
            return ValueTask.FromResult<CapturedFrame?>(null);
        }

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) =>
            ValueTask.FromResult<IAsyncDisposable>(this);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task ReleaseAsync() => throw new NotSupportedException();
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) => throw new NotSupportedException();
        public Task ClickAsync(Uv target, CancellationToken ct) => throw new NotSupportedException();
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task NearbyBlockedFixSnapsButDistantFixRemainsInvalid()
    {
        var blocked = Fixture.Cell(new(5, 5, 1)) with { Surface = Surface.Blocked };
        var clear = Fixture.Cell(new(6, 5, 1));
        var grid = await new StaticGridNavMapSource(new(1, Fixture.Metadata(10, 10), [blocked, clear], []))
            .LoadAsync("test");
        var fix = new PositionFix(grid.Metadata.Key, new(5.46, 4.62), 1, .6, null, .5, 1, 0, "static");
        var error = Assert.Throws<InvalidOperationException>(() => CreateTwin(grid, fix));
        Assert.Equal("Unsupported position.", error.Message);

        var snapped = PositionFixSupport.SnapToSupportedCell(grid, fix);
        Assert.Equal(new GridPoint(6, 5), snapped.Point);
        Assert.Equal(1, snapped.Layer);
        Assert.True(snapped.ErrorCells > fix.ErrorCells);
        var twin = CreateTwin(grid, snapped);
        twin.Correct(snapped);

        var far = fix with { Point = new(-20, -20) };
        Assert.Same(far, PositionFixSupport.SnapToSupportedCell(grid, far));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateTwin(grid, far));
    }

    [IslandFact]
    public async Task UnsupportedIslandFixSnapsToClosedCoastRoute()
    {
        var grid = await new IslandCacheNavMapSource().LoadAsync(IslandFactAttribute.LatestMapId);
        var entrance = grid.Metadata.Entrance!;
        var blocked = grid.Cells.Where(c => !GridEdgeBuilder.Walkable(c))
            .OrderBy(c => NavMath.Distance(c.Id.Col - entrance.Point.Col, c.Id.Row - entrance.Point.Row))
            .First(c => grid.Cells.Any(s => GridEdgeBuilder.Walkable(s) && s.Id.Layer == entrance.Layer &&
                NavMath.Distance(c.Id.Col - s.Id.Col, c.Id.Row - s.Id.Row) <= 2));
        var fix = new PositionFix(grid.Metadata.Key, new(blocked.Id.Col, blocked.Id.Row),
            blocked.Id.Layer, null, null, .5, 1, 0, "island");
        var snapped = PositionFixSupport.SnapToSupportedCell(grid, fix);
        Assert.NotEqual(fix.Point, snapped.Point);
        var start = NavMath.Round(snapped.Point, snapped.Layer!.Value, grid.Metadata.Spec);
        Assert.True(grid.TryGet(start, out var cell));
        Assert.True(cell.Surface is Surface.Clear or Surface.Buffer);
        Assert.Equal(cell.ElevationM, snapped.ElevationM);
        _ = CreateTwin(grid, snapped);
        var tour = new CoastPatrolPlanner().Plan(grid, Fixture.Empty(grid), start, CoastMode.Orthogonal, true, default);
        Assert.True(tour.Stops.Length > 2);
        Assert.Equal(tour.Stops[0].Goal.Cell, tour.Stops[^1].Goal.Cell);
        output.WriteLine($"{start} {cell.Surface}, elevation={cell.ElevationM}, stops={tour.Stops.Length}");
    }

    [IslandFact]
    public async Task IslandEntranceRehearsesFirstCoastBatchInBothModes()
    {
        var grid = await new IslandCacheNavMapSource().LoadAsync(IslandFactAttribute.LatestMapId);
        var entrance = grid.Metadata.Entrance!;
        var start = NavMath.Round(entrance.Point, entrance.Layer, grid.Metadata.Spec);
        Assert.True(grid.TryGet(start, out var cell));
        var frame = Fixture.Frame(start, body: 90);
        frame = frame with { State = frame.State with { ElevationM = cell.ElevationM!.Value, EstimatedDriftCells = 1.26 } };
        var view = Fixture.Empty(grid);
        foreach (var mode in new[] { CoastMode.Orthogonal, CoastMode.Fine })
        {
            var tour = new CoastPatrolPlanner().Plan(grid, view, start, mode, true, default);
            var goals = tour.Stops.Take(16).Select(s => s.Goal).ToArray();
            Assert.Equal(16, goals.Length);
            var plan = new RoutePreRehearsalPlanner().Rehearse(grid, view,
                new(frame, [.. goals], tour.Policy, new MotionProfile().Id));
            Assert.NotEmpty(plan.Segments);
            Assert.Equal(goals.Length, plan.GoalEndIndices.Length);
            Assert.Contains(plan.Segments.SelectMany(s => s.Edges), e => e.From.Layer == 1 && e.To.Layer == 0);
            Assert.Contains(goals, g => g.Cell.Layer == 0);
            for (int i = 0; i < goals.Length; i++)
            {
                var end = plan.Segments[plan.GoalEndIndices[i]].ExpectedEnd;
                Assert.Equal(goals[i].Cell, NavMath.Round(new(end.Col, end.Row), end.Layer, grid.Metadata.Spec));
            }
            output.WriteLine($"{mode}: first={goals[0].Cell}, goals={goals.Length}, segments={plan.Segments.Length}");
        }
    }

    [Fact]
    public void DriftPrefersWideDetourButAllowsNarrowPassageAboveHardMinimum()
    {
        var narrow = new CellId(1, 0, 0);
        var cells = Fixture.Rectangle(3, 2).Select(c => c.Id == narrow ? c with { ClearanceM = .6 } : c);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 2), cells, []);
        var frame = Fixture.Frame(default, body: 90);
        frame = frame with { State = frame.State with { EstimatedDriftCells = 1.2 } };
        var request = new RouteRequest(frame, [new(new(2, 0, 0), 0, true, null)], Fixture.Policy(), new MotionProfile().Id);
        var planner = new RoutePreRehearsalPlanner();
        var view = Fixture.Empty(grid);
        var wide = planner.Rehearse(grid, view, request);
        Assert.All(wide.Segments.SelectMany(s => s.Edges), e => Assert.Equal(2, e.ClearanceM));

        var blocked = view with { Blocked = [new(1, 1, 0)] };
        var direct = planner.Rehearse(grid, blocked, request);
        Assert.Contains(direct.Segments.SelectMany(s => s.Edges), e => e.To == narrow);
        Assert.True(direct.CostSeconds > direct.TotalSeconds);

        var largerBody = new RoutePreRehearsalPlanner(new MotionProfile { RadiusM = .55, StopMarginM = .1 });
        Assert.Equal("NoPath", Assert.Throws<NavPlanException>(() => largerBody.Rehearse(grid, blocked, request)).Code);
    }

    [Fact]
    public void ContourUsesSecondBeachRowWithSingleRowAndBlockedFallbacks()
    {
        var cells = Fixture.Rectangle(5, 3).Select(c => c.Id.Row switch
        {
            0 => c with { Tags = Region.Ocean, Surface = Surface.Blocked },
            2 when c.Id.Col == 0 => c,
            _ => c with { Tags = Region.Beach }
        });
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(5, 3), cells, []);
        var view = Fixture.Empty(grid) with { Blocked = [new(4, 2, 0)] };
        var contour = new CoastContour(grid, default);
        var points = contour.Trace(grid, view, true, default);
        CellId[] expected = [new(0, 1, 0), new(1, 2, 0), new(2, 2, 0), new(3, 2, 0), new(4, 1, 0)];
        Assert.Equal(expected, points.Select(p => p.Cell).OrderBy(id => id.Col));
        Assert.Equal(points.AsEnumerable().Reverse(), contour.Trace(grid, view, false, default));
    }

    private static NavigationDigitalTwin CreateTwin(INavGridProvider grid, PositionFix fix) =>
        new(grid, new MotionProfile(), new TwinFrame(0, fix.CapturedMs,
            new(fix.Point.Col, fix.Point.Row, fix.Layer!.Value, fix.ElevationM!.Value,
                0, 0, 0, KeyMask.None, fix.ErrorCells, 0), MotionPhase.Idle, true, true, true, true, 0));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WestBeachDetourReturnsToTheCoastAndCloses(bool furniture)
    {
        var blocked = new CellId(4, 16, 0);
        var grid = await CoastFixture.LoadAsync(furniture ? null : blocked);
        var view = furniture
            ? new SessionObstacleOverlay(grid).Record(new(blocked, 0, BlockScope.Sweep, 100, "furniture"), [], 0)
            : Fixture.Empty(grid);
        var tour = CoastFixture.Plan(grid, CoastMode.Orthogonal, view);
        Assert.Empty(tour.Uncovered);
        Assert.Equal(tour.Stops[0].Goal.Cell, tour.Stops[^1].Goal.Cell);
        Assert.DoesNotContain(tour.Stops, s => s.Goal.Cell == blocked || s.Covered.Contains(blocked));

        var plan = CoastFixture.Rehearse(grid, tour, view);
        var path = plan.Segments.SelectMany(s => s.Edges).Select(e => e.To).ToList();
        Assert.DoesNotContain(blocked, path);
        int before = path.IndexOf(new(4, 20, 0));
        int inland = path.IndexOf(new(5, 16, 0));
        int after = path.IndexOf(new(4, 12, 0));
        Assert.True(before >= 0 && before < inland && inland < after);
        Assert.Equal(tour.Stops[0].Goal.Cell, path[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedBatchRetriesOnlyUnconfirmedStopsThenResumesBatches(bool planFailure)
    {
        var grid = await CoastFixture.LoadAsync();
        var tour = CoastFixture.Plan(grid, CoastMode.Orthogonal);
        var goals = tour.Stops.Select(s => s.Goal).ToArray();
        var blocked = goals[4];
        await using var session = new CoastSession(grid)
        {
            BeforeArrival = goal =>
            {
                if (goal != blocked) return;
                if (planFailure) throw new NavPlanException("NoPath", goal.Cell, "reef");
                throw new InvalidOperationException("RouteExecutionFailed:Blocked");
            }
        };

        var result = await new CoastSweepRunner(new CoastPatrolPlanner(), session, new SessionObstacleOverlay(grid))
            .RunAsync(tour.Mode, true, 2, default);
        Assert.Equal(2, result.CompletedLoops);
        Assert.Equal(2, result.SkippedStops);
        Assert.Equal((goals.Length - 1) * 2, result.VisitedStops);
        Assert.Equal(0, result.ClosureErrorCells);
        var expectedLoop = goals.Where((_, i) => i != 4);
        Assert.Equal(expectedLoop.Concat(expectedLoop), session.Arrived.Skip(1));
        Assert.True(session.Batches.Count >= 2);
        Assert.Equal(goals[4..16], session.Singles.Skip(1).Take(12));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task SixthConsecutiveFailurePropagatesOriginalError(int count)
    {
        var grid = await CoastFixture.LoadAsync();
        var tour = CoastFixture.Plan(grid, CoastMode.Orthogonal);
        var blocked = tour.Stops.Skip(1).Take(count).Select(s => s.Goal).ToArray();
        var error = new InvalidOperationException("RouteExecutionFailed:Blocked");
        await using var session = new CoastSession(grid)
        {
            BeforeArrival = goal =>
            {
                if (blocked.Contains(goal)) throw error;
            }
        };

        if (count == 6)
        {
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(tour.Mode)));
            Assert.Equal(blocked, session.Singles.Skip(1));
            return;
        }
        var result = await session.RunAsync(tour.Mode);
        Assert.Equal(count, result.SkippedStops);
        Assert.Equal(tour.Stops.Length - count, result.VisitedStops);
        Assert.Equal(0, result.ClosureErrorCells);
    }

    [Fact]
    public void CoastContourFacesOpenSeaOnIrregularEastCoastCorner()
    {
        // East coast shoal edge at col=2, rows 1..5, with a 1-cell indentation at (2, 1)
        // so (2, 2) has ocean both to the north (2, 1) and across the entire east (col 3..5).
        var cells = Fixture.Rectangle(6, 7).Select(c =>
        {
            bool isOcean = c.Id.Col >= 3 || (c.Id.Col == 2 && c.Id.Row <= 1);
            if (isOcean) return c with { Surface = Surface.Blocked, Tags = Region.Ocean | Region.Water };
            return c with { Tags = Region.Shoal };
        });
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(6, 7), cells, []);
        var contour = new CoastContour(grid, default);
        var points = contour.Trace(grid, Fixture.Empty(grid), true, default, hugWaterline: true);
        var corner = Assert.Single(points, p => p.Cell == new CellId(2, 2, 0));
        // Outward sea normal must quantize to East (90 deg), not North (0 deg).
        double quantized = NavMath.Wrap180(90 * Math.Round(corner.WaterYawDeg / 90));
        Assert.Equal(90, quantized);
    }

    [Fact]
    public void CoastGeometryAdmitsExteriorNonSeaCatchingShallowWaterOnly()
    {
        const int h = 7, w = 7;
        var tg = new int[h, w];
        var elev = new int[h, w];
        var cliff = new int[h, w];
        var walk = new int[h, w];
        var navH = new float[h, w];
        var cov0 = new float[h, w];
        var cov1 = new float[h, w];
        var flags = new ushort[h, w];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            navH[y, x] = float.NaN;
        }
        // Beach ring around interior (x=2..5, y=2..5), with an interior tg==0 pocket at (3,3)
        // and an exterior tg==0 shallow-water wading cell at (1,3).
        for (int y = 2; y <= 5; y++)
        for (int x = 2; x <= 5; x++)
        {
            tg[y, x] = 2;
            walk[y, x] = 1;
            navH[y, x] = -0.15f;
            cov0[y, x] = 1.0f;
            cov1[y, x] = 1.0f;
            flags[y, x] = 1;
        }
        // Interior tg==0 cell with navmesh (must NOT be classified as coastal ShallowShoal)
        tg[3, 3] = 0;
        navH[3, 3] = -0.20f;
        // Exterior tg==0 shallow water adjacent to west beach (MUST be classified as ShallowShoal, not Ocean)
        tg[3, 1] = 0;
        navH[3, 1] = -0.45f;
        cov0[3, 1] = 0.95f;
        cov1[3, 1] = 0.90f;
        flags[3, 1] = 1;

        var model = new BetterPetitPlanet.GameTask.MapScanner.TerrainModel(
            1, h, w, new Dictionary<int, string>(), tg, elev, cliff, walk, new Dictionary<string, object>());
        var nav = new BetterPetitPlanet.GameTask.MapScanner.Reconstruct.NavGrid(navH, flags, cov0, cov1);
        var perception = new BetterPetitPlanet.GameTask.MapScanner.Reconstruct.RichCachePerception(
            new bool[h, w], new bool[h, w], new bool[h, w], new bool[h, w], new bool[h, w], new float[h, w]);

        var coast = BetterPetitPlanet.GameTask.MapScanner.Reconstruct.CoastGeometry.Extract(model, nav, perception, 0.6);
        Assert.True(coast.IsShallowShoal(new(1, 3)));
        Assert.False(coast.Ocean[3, 1]);
        Assert.False(coast.IsShallowShoal(new(3, 3)));
        Assert.True(coast.Ocean[3, 0]);
    }
}
