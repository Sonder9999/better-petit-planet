using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.NavigationV2;

public class RouteRecoveryTest
{
    [Fact]
    public void OutOfBoundsStartRaisesRecoverablePlanningErrors()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 3), Fixture.Rectangle(3, 3), []);
        var view = Fixture.Empty(grid);
        var start = Fixture.Frame(new(-1, 1, 0));
        var goal = new NavGoal(new(1, 1, 0), .2, false, null);
        var profile = new MotionProfile();
        var request = new RouteRequest(start, [goal], Fixture.Policy(), profile.Id);
        var planner = new RoutePreRehearsalPlanner(profile);
        Assert.Equal("UnsupportedStart", Assert.Throws<NavPlanException>(() => planner.Rehearse(grid, view, request)).Code);
        var search = new TimeCostSearch(grid, view, request.Policy, new(profile, .6));
        Assert.Equal("UnsafeEndpoint", Assert.Throws<NavPlanException>(() => search.Find(start.State, goal, default)).Code);
    }

    [Fact]
    public async Task ShoreDriftSnapsOnlyTheRehearsalAndDoesNotWalkAgain()
    {
        var bank = new CellId(4, 5, 0);
        var water = Fixture.Cell(new(4, 4, 0)) with
            { Tags = Region.Water, Surface = Surface.Blocked, ElevationM = -.56, ClearanceM = 0 };
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(100, 100), [Fixture.Cell(bank), water], []);
        var profile = new MotionProfile();
        var start = Fixture.Frame(bank);
        // Start on dry ground and integrate a real W receipt across the rounding boundary.
        double travel = new MotionModel(profile, .6).Hold(start.State, KeyMask.W, .2).Row - bank.Row;
        start = start with { State = start.State with { Col = bank.Col + .32, Row = bank.Row - .52 - travel } };
        var twin = new NavigationDigitalTwin(grid, profile, start);
        twin.Apply(new(1, 0, MotionEventKind.Down, KeyMask.W, 0, 0, 0, true));
        var drifted = twin.Apply(new(2, 200, MotionEventKind.Up, KeyMask.W, 0, 0, 0, true));
        Assert.Equal(bank.Row - .52, drifted.State.Row, 6);
        var view = Fixture.Empty(grid);
        var snapped = PositionFixSupport.SnapStartFrameToSupported(grid, view, drifted);
        Assert.Equal(bank.Col, snapped.State.Col);
        Assert.Equal(bank.Row, snapped.State.Row);
        Assert.Equal(drifted.State.EstimatedDriftCells + NavMath.Distance(.32, .52), snapped.State.EstimatedDriftCells, 6);
        Assert.Equal(drifted, PositionFixSupport.SnapStartFrameToSupported(grid, view with { Blocked = [bank] }, drifted));
        Assert.Equal(start, PositionFixSupport.SnapStartFrameToSupported(grid, view, start));

        using var input = new Replay(twin);
        var planner = new RoutePreRehearsalPlanner(profile);
        var request = new RouteRequest(drifted, [new(bank, 1.15, false, null)], Fixture.Policy(), profile.Id);
        Assert.Equal("UnsupportedStart", Assert.Throws<NavPlanException>(() => planner.Rehearse(grid, view, request)).Code);
        var executor = new RouteExecutor(grid, planner, new SessionObstacleOverlay(grid), twin,
            new(input, twin), new(input, twin), new(true, anchored: true));
        var result = await executor.ExecuteAsync(request, null, default);
        Assert.True(result.Succeeded, result.FailureCode);
        Assert.Equal(NavMath.Distance(.32, .52), Assert.Single(result.Arrivals).ErrorCells, 6);
        Assert.Equal(drifted, twin.Current);
        Assert.Empty(input.Presses);
    }

    [Fact]
    public async Task AdjacentDryStandWithinToleranceNeedsNoMovement()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 3), Fixture.Rectangle(3, 3), []);
        var start = Fixture.Frame(new(1, 1, 0));
        var twin = new NavigationDigitalTwin(grid, new(), start);
        using var input = new Replay(twin);
        var executor = new RouteExecutor(grid, new RoutePreRehearsalPlanner(), new SessionObstacleOverlay(grid),
            twin, new(input, twin), new(input, twin), new(true, anchored: true));
        var result = await executor.ExecuteAsync(new(start, [new(new(1, 2, 0), 1.15, false, null)],
            Fixture.Policy(), new MotionProfile().Id), null, default);
        Assert.True(result.Succeeded, result.FailureCode);
        Assert.Equal(1, Assert.Single(result.Arrivals).ErrorCells);
        Assert.Empty(input.Presses);
    }

    [Fact]
    public void NarrowStartCellSnapsToStoppableNeighbor()
    {
        var narrow = Fixture.Cell(new(4, 4, 0)) with { Narrow = true };
        var safe = Fixture.Cell(new(4, 5, 0));
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(10, 10), [narrow, safe], []);
        var start = Fixture.Frame(narrow.Id);
        var snapped = PositionFixSupport.SnapStartFrameToSupported(grid, Fixture.Empty(grid), start);
        Assert.Equal(safe.Id.Col, snapped.State.Col);
        Assert.Equal(safe.Id.Row, snapped.State.Row);
        Assert.True(snapped.State.EstimatedDriftCells >= 1.0);
    }

    [Fact]
    public void SnapToSupportedCellPrefersConnectedPreferredLayerOverIsolatedLedge()
    {
        var ledge = Fixture.Cell(new(4, 4, 1)) with { ElevationM = 1.2, Narrow = true };
        var groundA = Fixture.Cell(new(4, 5, 0));
        var groundB = Fixture.Cell(new(4, 6, 0));
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(10, 10), [ledge, groundA, groundB], []);
        var fix = new PositionFix(grid.Metadata.Key, new(4.1, 4.1), null, null, null, 0.6, 0.85, 0, "f");
        var snapped = PositionFixSupport.SnapToSupportedCell(grid, fix, preferredLayer: 0);
        Assert.Equal(0, snapped.Layer);
        Assert.Equal(4, snapped.Point.Col);
        Assert.Equal(5, snapped.Point.Row);
    }

    [Fact]
    public void SnapToSupportedCellKeepsBlockedDockFixOnWalkableDockDeck()
    {
        var cells = Fixture.Rectangle(12, 12).Select(c =>
        {
            var (x, y, _) = c.Id;
            if (y <= 3) return c with { Tags = Region.Beach, Surface = Surface.Clear, ElevationM = -0.35 };
            if (x == 5 && y == 6) return c with { Tags = Region.Dock, Surface = Surface.Blocked, ElevationM = 0.18, ClearanceM = 0 };
            if (x is >= 4 and <= 7 && y is >= 7 and <= 9) return c with { Tags = Region.Dock, Surface = Surface.Clear, ElevationM = 0.18 };
            return c with { Tags = Region.Ocean | Region.Water, Surface = Surface.Blocked, ElevationM = -0.4, ClearanceM = 0 };
        });
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(12, 12), cells, []);
        var fix = new PositionFix(grid.Metadata.Key, new(5.0, 5.8), 0, null, null, 0.5, 0.87, 0, "dock-booth");
        var snapped = PositionFixSupport.SnapToSupportedCell(grid, fix, preferredLayer: 0);
        Assert.Equal(5, snapped.Point.Col);
        Assert.Equal(7, snapped.Point.Row);
        Assert.True(grid.TryGet(new(5, 7, 0), out var snappedCell) && snappedCell.Tags.HasFlag(Region.Dock));
    }

    [Theory]
    [InlineData(true, LocalizationFailure.NameplateNotFound)]
    [InlineData(false, LocalizationFailure.HudNotRestored)]
    public async Task MissingMinNameplateResamplesOnceAndRequiresClosedMap(bool hudRestored, LocalizationFailure expected)
    {
        var meta = Fixture.Metadata(3, 3) with { Atlas = new("test", new string('0', 64), 32, default, 0) };
        var grid = GridEdgeBuilder.Build(meta, Fixture.Rectangle(3, 3), []);
        var twin = new NavigationDigitalTwin(grid, new(), Fixture.Frame(new(1, 1, 0)));
        using var map = new Mat(360, 640, MatType.CV_8UC3, Scalar.White);
        Cv2.Rectangle(map, new Rect(16, 188, 12, 5), new Scalar(0, 220, 255), -1);
        using var input = new Replay(twin) { Map = map };
        int checks = 0, retries = 0;
        using var locator = new TwoStageMapLocalizer(input, input, new(), new(), new(), _ => map.Clone(),
            (_, _) => null, hudCheck: _ => ++checks <= 2 || hudRestored,
            options: new() { MaxMinPanSteps = 0 }, delayAsync: (delay, _) =>
            {
                if (delay == TimeSpan.FromMilliseconds(250)) retries++;
                return Task.CompletedTask;
            });
        var ex = await Assert.ThrowsAsync<LocalizationException>(() =>
            locator.LocateAsync(grid, FixReason.LongDistance, null, default));
        Assert.Equal(expected, ex.Failure);
        Assert.Equal(1, retries);
        Assert.Equal(7, input.FramesAtClose); // 2 HUD, 1 open, 2 zoom, 2 nameplate
        Assert.Equal(InputMode.World, input.Mode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongDistanceRetriesAtNextSafeStopAcrossLegs(bool failTwice)
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 8), Fixture.Rectangle(3, 8), []);
        var start = Fixture.Frame(new(1, 1, 0), 180);
        var profile = new MotionProfile();
        var twin = new NavigationDigitalTwin(grid, profile, start);
        using var input = new Replay(twin);
        var locator = new IntermittentLocator(twin, failTwice);
        var ground = new GroundMotion(input, twin, clockMs: () => input.Now, delayAsync: input.Delay);
        var executor = new RouteExecutor(grid, new RoutePreRehearsalPlanner(), new SessionObstacleOverlay(grid),
            twin, ground, new(input, twin), new(true, thresholdMeters: 1, anchored: true), localizer: locator);
        Task<RouteExecutionResult> Walk(int row) => executor.ExecuteAsync(new(twin.Current,
            [new(new(1, row, 0), .2, false, null)], Fixture.Policy(), profile.Id), null, default);

        var first = await Walk(3);
        Assert.True(first.Succeeded, first.FailureCode);
        Assert.Null(first.LastFix);
        Assert.Equal(1, first.MapOpens);
        if (failTwice)
        {
            var ex = await Assert.ThrowsAsync<LocalizationException>(() => Walk(4));
            Assert.Equal(LocalizationFailure.WeakTexture, ex.Failure);
            Assert.Equal(2, executor.MapOpens);
        }
        else
        {
            var second = await Walk(4); // 0.6 m, below the threshold without a pending retry.
            Assert.True(second.Succeeded, second.FailureCode);
            Assert.NotNull(second.LastFix);
            Assert.Equal(2, second.MapOpens);
            var third = await Walk(6);
            Assert.True(third.Succeeded, third.FailureCode);
            Assert.Null(third.LastFix);
            Assert.Equal(3, third.MapOpens);
        }
        Assert.False(input.Held);
    }

    private sealed class IntermittentLocator(INavigationDigitalTwin twin, bool failTwice) : IPositionFixProvider
    {
        private int _calls;

        public Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct)
        {
            Assert.Equal(FixReason.LongDistance, reason);
            if (++_calls == 2 && !failTwice)
                return Task.FromResult(new PositionFix(grid.Metadata.Key, new(1, 4), 0, 0, 180, .1, .95,
                    twin.Current.MonoMs, "retry"));
            throw new LocalizationException(_calls == 1 ? LocalizationFailure.NameplateNotFound :
                LocalizationFailure.WeakTexture, "replay");
        }
    }

    [Fact]
    public void FirstContactAlsoPenalizesDiagonalSweep()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 3), Fixture.Rectangle(3, 3), []);
        var hit = new CellId(1, 2, 0);
        var snap = new SessionObstacleOverlay(grid).Record(new(hit, 0, BlockScope.Sweep, 500, "wall", 6), [], 0);
        var start = Fixture.Frame(new(1, 1, 0), 180) with { OverlayVersion = snap.Version };
        var plan = new RoutePreRehearsalPlanner().Rehearse(grid, snap,
            new(start, [new(new(0, 2, 0), .1, false, null)], Fixture.Policy(true), new MotionProfile().Id));
        Assert.DoesNotContain(plan.Segments.SelectMany(s => s.Edges), e => e.To == hit || e.Swept.Contains(hit));
    }

    [Theory]
    [InlineData(0, MotionPhase.Blocked)]
    [InlineData(.2, MotionPhase.Sliding)]
    public void SettlingRequiresReleaseAndPreservesAnchoredState(double lateral, MotionPhase phase)
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 3), Fixture.Rectangle(3, 3), []);
        var twin = new NavigationDigitalTwin(grid, new(), Fixture.Frame(new(1, 1, 0)));
        TwinFrame Send(MotionEventKind kind, KeyMask keys = KeyMask.None, double offset = 0) =>
            twin.Apply(new(twin.Current.Seq + 1, twin.Current.MonoMs + 150, kind, keys, 0, 0, offset, true));
        Send(MotionEventKind.Down, KeyMask.W);
        Send(MotionEventKind.Contact, offset: lateral);
        Assert.Throws<InvalidOperationException>(() => Send(MotionEventKind.Settled));
        Send(MotionEventKind.Up, KeyMask.W);
        var contact = Send(MotionEventKind.Contact, offset: lateral);
        Assert.Equal(phase, contact.Phase);
        var idle = Send(MotionEventKind.Settled);
        Assert.Equal(contact with { Phase = MotionPhase.Idle, Seq = contact.Seq + 1, MonoMs = contact.MonoMs + 150 }, idle);
    }

    [Theory]
    [InlineData(30, false, false)]
    [InlineData(70, false, true)]
    [InlineData(180, true, true)]
    public async Task WallStopSettlesAndRehearsesAroundContact(int pollMs, bool needsFix, bool retreats)
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(7, 10), Fixture.Rectangle(7, 10), []);
        var start = Fixture.Frame(new(3, 1, 0), 180);
        var profile = new MotionProfile();
        var goal = new NavGoal(new(3, 8, 0), .3, false, null);
        var twin = new NavigationDigitalTwin(grid, profile, start);
        var overlay = new SessionObstacleOverlay(grid);
        var policy = new RecoveryPolicy();
        using var input = new Replay(twin);
        var ground = new GroundMotion(input, twin, input,
            classifier: new(new() { StartupGraceSeconds = 0 }),
            options: new() { FlowPollInterval = TimeSpan.FromMilliseconds(pollMs) },
            clockMs: () => input.Now, delayAsync: input.Delay);
        var planner = new CheckedPlanner(input, twin);
        var executor = new RouteExecutor(grid, planner, overlay, twin, ground, new(input, twin),
            new(true, anchored: true), localizer: input, recoveryPolicy: policy, clockMs: () => input.Now);
        var result = await executor.ExecuteAsync(new(start, [goal], Fixture.Policy(), profile.Id),
            null, CancellationToken.None);

        Assert.NotEqual("InvalidStart", result.FailureCode);
        Assert.True(result.Succeeded, result.FailureCode);
        Assert.True(input.SawBlocked);
        Assert.Equal(1, policy.LegRecoveries);
        Assert.Equal(needsFix ? 1 : 0, result.MapOpens);
        if (retreats)
        {
            Assert.Equal(KeyMask.W, input.Presses[1]);
            Assert.Equal(KeyMask.W, input.Presses[2]);
        }
        var hit = new CellId(3, retreats ? 3 : 2, 0);
        Assert.Contains(hit, overlay.Snapshot(input.Now).RiskSeconds.Keys);
        var detour = planner.Plans.Last();
        Assert.Equal(1, detour.OverlayVersion);
        Assert.Equal(new CellId(3, 1, 0), detour.Segments[0].Edges[0].From);
        Assert.DoesNotContain(detour.Segments.SelectMany(s => s.Edges), e => e.To == hit);
        Assert.Equal(1, result.CompletedGoals);
        Assert.InRange(Assert.Single(result.Arrivals).ErrorCells, 0, goal.ToleranceCells);
        Assert.False(input.Held);
    }

    private sealed class CheckedPlanner(Replay input, INavigationDigitalTwin twin) : IRoutePlanner
    {
        public List<RoutePlan> Plans { get; } = [];
        public RoutePlan Rehearse(INavGridProvider grid, ObstacleView overlay, RouteRequest request, CancellationToken ct)
        {
            var plan = new RoutePreRehearsalPlanner().Rehearse(grid, overlay, request, ct);
            Assert.False(input.Held);
            Assert.Equal(twin.Current with { OverlayVersion = overlay.Version }, request.Start);
            Plans.Add(plan);
            return plan;
        }
    }

    private sealed class Replay(INavigationDigitalTwin twin) : INavInput, ICaptureFrameSource,
        IPositionFixProvider, IAsyncDisposable, IDisposable
    {
        private readonly Mat _scene = Ground();
        private int _frames;
        public Mat? Map { get; init; }
        public int? FramesAtClose { get; private set; }
        public long Now { get; private set; }
        public bool Held { get; private set; }
        public bool SawBlocked { get; private set; }
        public List<KeyMask> Presses { get; } = [];
        public InputMode Mode { get; set; }
        public NormalizedViewport Viewport => new(0, 0, 640, 360, 96, 1);
        public ScreenMetricProfile Profile => throw new NotSupportedException();

        private static Mat Ground()
        {
            var scene = new Mat(360, 640, MatType.CV_8UC3);
            Cv2.Randu(scene, Scalar.All(40), Scalar.All(200));
            return scene;
        }

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            _frames++;
            if (Map is not null)
                return ValueTask.FromResult<CapturedFrame?>(new(Map.Clone(), Viewport, Now, Now, $"map-{_frames}"));
            if (_frames > 5) return ValueTask.FromResult<CapturedFrame?>(null);
            var image = _scene.Clone();
            Cv2.Circle(image, new Point(320, 190), _frames * 3, Scalar.White, -1);
            return ValueTask.FromResult<CapturedFrame?>(new(image, Viewport, Now, Now, $"frame-{_frames}"));
        }

        public Task Delay(TimeSpan delay, CancellationToken ct)
        {
            if (twin.Current.Phase == MotionPhase.Blocked)
            {
                Assert.False(Held);
                SawBlocked = true;
            }
            Now += (long)delay.TotalMilliseconds;
            return Task.CompletedTask;
        }

        public Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct)
        {
            Assert.False(Held);
            Assert.Equal(MotionPhase.Idle, twin.Current.Phase);
            Assert.Equal(FixReason.Recovery, reason);
            return Task.FromResult(new PositionFix(grid.Metadata.Key, new(3, 2), 0, 0, 180, .1, .95, Now, "recovery"));
        }

        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct)
        {
            Assert.False(Held);
            Assert.Equal(MotionPhase.Idle, twin.Current.Phase);
            Held = true;
            Presses.Add(keys);
            return ValueTask.FromResult<IAsyncDisposable>(this);
        }
        public ValueTask DisposeAsync() { Held = false; return ValueTask.CompletedTask; }
        public void Dispose() => _scene.Dispose();
        public Task ReleaseAsync() => throw new NotSupportedException();
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
        {
            Assert.NotNull(Map);
            Assert.Equal(KeyMask.M, keys);
            if (_frames > 2) FramesAtClose ??= _frames;
            return Task.CompletedTask;
        }
        public Task ClickAsync(Uv target, CancellationToken ct) => throw new NotSupportedException();
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => throw new NotSupportedException();
    }
}
