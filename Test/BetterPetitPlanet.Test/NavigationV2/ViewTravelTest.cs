using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.NavigationV2;

internal sealed class ViewReplay : INavInput, ICaptureFrameSource, IAsyncDisposable
{
    public NormalizedViewport Viewport => new(0, 0, 640, 360, 96, 1);
    public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
    public InputMode Mode { get; set; } = InputMode.World;
    internal long Now;
    internal int Captures, Jumps;
    internal List<KeyMask> Keys { get; } = [];
    internal List<int> Dx { get; } = [];
    internal Func<int, Mat>? Image;
    internal Task Delay(TimeSpan time, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Now += (long)time.TotalMilliseconds;
        return Task.CompletedTask;
    }
    public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var image = Image?.Invoke(++Captures) ?? new Mat(360, 640, MatType.CV_8UC3, Scalar.Black);
        return ValueTask.FromResult<CapturedFrame?>(new(image, Viewport, Now, Now, "test"));
    }
    public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct)
    {
        Keys.Add(keys);
        return ValueTask.FromResult<IAsyncDisposable>(this);
    }
    public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
    {
        Assert.Equal(KeyMask.Space, keys);
        Jumps++;
        return Delay(duration, ct);
    }
    public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct)
    {
        Dx.Add((int)Math.Round(dxWidths * Viewport.Width));
        return Task.FromResult(Dx[^1]);
    }
    public Task ClickAsync(Uv target, CancellationToken ct) => throw new NotSupportedException();
    public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => throw new NotSupportedException();
    public Task ReleaseAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class ViewTravelTest
{
    private readonly ViewReplay _input = new();
    private readonly MotionProfile _profile = new();

    private (NavigationSession Session, ReversibleCamera Camera) Create(INavGridProvider grid, TwinFrame start,
        SpacePromptDetector? detector = null, IPositionFixProvider? locator = null)
    {
        var twin = new NavigationDigitalTwin(grid, _profile, start);
        var camera = new ReversibleCamera(_input, twin, TimeSpan.Zero, () => _input.Now, _input.Delay);
        var ground = new GroundMotion(_input, twin, clockMs: () => _input.Now, delayAsync: _input.Delay);
        var steps = detector == null ? null : new StepSequenceExecutor(_input, _input, detector, twin,
            options: new() { PollInterval = TimeSpan.Zero }, clockMs: () => _input.Now, delayAsync: _input.Delay);
        var route = new RouteExecutor(grid, new RoutePreRehearsalPlanner(), new SessionObstacleOverlay(grid),
            twin, ground, camera, new(true, anchored: true), steps, locator, clockMs: () => _input.Now);
        return (new(grid, _input, twin, route, camera, _profile.Id), camera);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RotatedStepUsesSideKeyWithoutCameraRestore(bool twice)
    {
        CellId start = new(1, 0, 0), end = new(2, 0, 1);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(4, 1),
            [Fixture.Cell(default), Fixture.Cell(start), Fixture.Cell(end), Fixture.Cell(new(3, 0, 1))],
            [new(start, end, EdgeKind.Step, "up")]);
        if (twice)
        {
            grid = Fixture.Terrace().Island;
            start = new(2, 2, 0);
            end = new(6, 2, 2);
        }
        using var patch = new Mat(18, 18, MatType.CV_8UC3, Scalar.Black);
        Cv2.Circle(patch, new(9, 9), 6, Scalar.White, 2);
        using var detector = new SpacePromptDetector(patch,
            new() { RequireColorPreScreen = false, ReferenceWidth = 640, ReferenceHeight = 360 });
        _input.Image = i =>
        {
            _input.Now += i == 1 ? 850 : 500;
            var frame = new Mat(360, 640, MatType.CV_8UC3, Scalar.Black);
            using var dst = new Mat(frame, new Rect(600, 220, 18, 18));
            if (i % 2 == 1) patch.CopyTo(dst);
            return frame;
        };
        var (session, camera) = Create(grid, Fixture.Frame(start), detector);
        await using var lifetime = session;
        await camera.TurnAsync(180, default);
        int moves = _input.Dx.Count;
        var at = await session.NavigateAsync(new(end, .1, false, null), Fixture.Policy() with { AllowMapFixInView = true }, default);
        Assert.Equal(end.Layer, at.Pose.State.Layer);
        Assert.Equal(twice ? 2 : 1, _input.Jumps);
        Assert.Equal(new[] { KeyMask.A, KeyMask.A }, _input.Keys);
        Assert.Equal(moves, _input.Dx.Count);
        Assert.Equal(1, camera.PendingDepth);
        Assert.Equal(0, session.MapOpens);
    }

    private sealed class RecoveryLocator(ViewReplay input) : IPositionFixProvider
    {
        public Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct)
        {
            Assert.Equal(FixReason.Recovery, reason);
            return Task.FromResult(new PositionFix(grid.Metadata.Key, new(3, 2), 0, 0, 180, .1, .95, input.Now, "recovery"));
        }
    }

    [Fact]
    public async Task RotatedCollisionReanchorsAndRetreatsWithoutLeavingView()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(7, 10), Fixture.Rectangle(7, 10), []);
        var twin = new NavigationDigitalTwin(grid, _profile, Fixture.Frame(new(3, 1, 0), 180));
        var camera = new ReversibleCamera(_input, twin, TimeSpan.Zero, () => _input.Now, _input.Delay);
        await camera.TurnAsync(90, default);
        using var wall = new Mat(360, 640, MatType.CV_8UC3);
        Cv2.Randu(wall, Scalar.All(40), Scalar.All(200));
        _input.Image = i => i <= 5 ? wall.Clone() : new Mat(360, 640, MatType.CV_8UC3, Scalar.Black);
        var ground = new GroundMotion(_input, twin, _input, classifier: new(new() { StartupGraceSeconds = 0 }),
            options: new() { FlowPollInterval = TimeSpan.FromMilliseconds(180) },
            clockMs: () => _input.Now, delayAsync: _input.Delay);
        var route = new RouteExecutor(grid, new RoutePreRehearsalPlanner(), new SessionObstacleOverlay(grid),
            twin, ground, camera, new(true, anchored: true), localizer: new RecoveryLocator(_input), clockMs: () => _input.Now);
        var result = await route.ExecuteAsync(new(twin.Current, [new(new(3, 8, 0), .3, false, null)],
            Fixture.Policy() with { AllowMapFixInView = true }, _profile.Id), null, default);
        Assert.True(result.Succeeded, result.FailureCode);
        Assert.Equal(1, result.MapOpens);
        Assert.Equal(1, camera.PendingDepth);
        Assert.Equal(new[] { KeyMask.D, KeyMask.A, KeyMask.A }, _input.Keys.Take(3));
        Assert.InRange(twin.Current.State.CameraYawDeg, 89, 91);
    }

    private sealed class Locator(CellId cell) : IPositionFixProvider
    {
        public Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct)
        {
            Assert.Equal(FixReason.KeyTarget, reason);
            return Task.FromResult(new PositionFix(grid.Metadata.Key, new(cell.Col, cell.Row), cell.Layer,
                .6 * cell.Layer, null, 0, 1, 5000, "key"));
        }
    }

    [Fact]
    public async Task StairAndFaceInEastViewKeepViewDuringKeyTargetFix()
    {
        CellId low = new(1, 1, 0), high = new(1, 0, 1);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 3), [Fixture.Cell(low), Fixture.Cell(high)],
            [new(low, high, EdgeKind.Stair, "stair"), new(high, low, EdgeKind.Stair, "return")]);
        var (session, camera) = Create(grid, Fixture.Frame(low), locator: new Locator(high));
        await using var lifetime = session;
        await camera.TurnAsync(90, default);
        var at = await session.NavigateAsync(new(high, .1, true, 180), Fixture.Policy() with { AllowMapFixInView = true }, default);
        Assert.Equal(new[] { KeyMask.A, KeyMask.D }, _input.Keys);
        Assert.Equal(1, at.Pose.State.Layer);
        Assert.InRange(at.Pose.State.BodyYawDeg, 179, 181);
        Assert.InRange(at.Pose.State.CameraYawDeg, 89, 91);
        Assert.Equal(1, camera.PendingDepth);
        Assert.Equal(1, session.MapOpens);
    }

    [Fact]
    public async Task SequentialScopesTurnDirectlyAndPreserveDiagonalGait()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(5, 5), Fixture.Rectangle(5, 5), []);
        var (session, camera) = Create(grid, Fixture.Frame(new(1, 3, 0), 45));
        await using var lifetime = session;
        foreach (double yaw in new[] { 90, 90, 180 })
            await session.WithContinuousViewAsync((face, ct) => face(yaw, ct), default);
        Assert.InRange(session.Current.State.CameraYawDeg, 179, 181);
        Assert.All(_input.Dx, dx => Assert.True(dx > 0));
        Assert.Equal(0, camera.PendingDepth);
        await session.NavigateAsync(new(new(3, 1, 0), .1, false, null),
            Fixture.Policy(true) with { Mode = TravelMode.Sprint }, default);
        Assert.Equal(KeyMask.S | KeyMask.A | KeyMask.Shift, Assert.Single(_input.Keys));
    }

    [Fact]
    public async Task GrayDifferenceRequiresTwoQuietSamplesAndResetsAfterMovement()
    {
        _input.Image = i => new Mat(8, 8, MatType.CV_8UC3, Scalar.All(i < 3 ? 10 : 70));
        var probe = new FrameStabilityProbe(_input, new() { CameraSampleIntervalMs = 1 });
        var camera = new ReversibleCamera(_input, delayAsync: _input.Delay, stabilityProbe: probe);
        await camera.TurnAsync(1, default);
        Assert.Equal(5, _input.Captures);
        Assert.Equal(0, _input.Now);
    }

    [Fact]
    public async Task CancelDuringSettleDoesNotRestoreOrAcceptUntrustedHeading()
    {
        using var cts = new CancellationTokenSource();
        var probe = new NeverStable();
        var camera = new ReversibleCamera(_input, delayAsync: _input.Delay, stabilityProbe: probe);
        var turning = camera.TurnAsync(90, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turning);
        Assert.True(probe.Token.IsCancellationRequested);
        Assert.False(camera.NorthTrusted);
        Assert.Equal(0, camera.PendingDepth);
        Assert.All(_input.Dx, dx => Assert.True(dx > 0));
    }

    private sealed class NeverStable : IFrameStabilityProbe
    {
        internal CancellationToken Token;
        public Task WaitUntilStableAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, Token = ct);
    }

    [Fact]
    public async Task TimeoutStopsProbeAndMissingProbeUsesFixedDelay()
    {
        var probe = new NeverStable();
        var camera = new ReversibleCamera(_input, settleDelay: TimeSpan.FromMilliseconds(30),
            delayAsync: _input.Delay, stabilityProbe: probe);
        var receipt = await camera.TurnAsync(1, default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(receipt.Completed);
        Assert.True(probe.Token.IsCancellationRequested);
        Assert.Equal(0, _input.Now);
        await new ReversibleCamera(_input, delayAsync: _input.Delay).TurnAsync(1, default);
        Assert.Equal(500, _input.Now);
    }

    [Theory]
    [InlineData(0, 90, .701, 7, 4)]
    [InlineData(0, 270, .299, 1, 4)]
    [InlineData(90, 180, .701, 4, 7)]
    public void CastWindowRotatesOnlyWithSideOptIn(double view, double body, double nx, int col, int row)
    {
        var pose = Fixture.Frame(new(4, 4, 0), body).State with { CameraYawDeg = view };
        CellId water = new(col, row, 0);
        var stop = new PatrolStop(new(new(4, 4, 0), 1, false, null), body, 1, [water]);
        Assert.False(LiveFishingStopRunner.InCastWindow(stop, pose, nx, .63));
        Assert.True(LiveFishingStopRunner.InCastWindow(stop, pose, nx, .63, sideCastAllowed: true));
        Assert.False(LiveFishingStopRunner.InCastWindow(stop, pose, 1 - nx, .63, sideCastAllowed: true));
        Assert.False(LiveFishingStopRunner.CanViewWater(view + 180, view, true));
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(9, 9), Fixture.Rectangle(9, 9).Select(c =>
            c.Id == water || c.Id == new CellId((4 + col) / 2, (4 + row) / 2, 0) ||
            c.Id == new CellId((5 + col) / 2, (5 + row) / 2, 0)
                ? c with { Tags = Region.Water, Surface = Surface.Blocked, WaterBodyId = 1 } : c), []);
        Assert.False(LiveFishingStopRunner.InCastWindow(stop, pose, nx, .63, grid));
        Assert.True(LiveFishingStopRunner.InCastWindow(stop, pose, nx, .63, grid, sideCastAllowed: true));
        var forward = pose with { CameraYawDeg = body };
        foreach (double y in new[] { .17, .38, .54, .59 })
            Assert.Equal(LiveFishingStopRunner.InCastWindow(stop, forward, .5, y, grid),
                LiveFishingStopRunner.InCastWindow(stop, forward, .5, y, grid, sideCastAllowed: true));
    }
}
