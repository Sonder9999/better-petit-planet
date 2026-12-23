using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using OpenCvSharp;
using Scan = BetterPetitPlanet.GameTask.AutoFishing.AutoFishingService.QuickScanResult;

namespace BetterPetitPlanet.Test.NavigationV2;

public class FishingCoastApproachTest
{
    private static readonly CellId Bank = new(10, 10, 0);
    private static readonly PatrolStop Stop = new(new(Bank, 1.15, false, null), 0, 1, [], ViewYawDeg: 0);
    private static readonly Scan Far = new(false, false, 1, 0, .5, .01, .53, .8f);
    private static readonly Scan Near = new(true, true, 1, 1, .5, .38, .16, .8f);

    [Theory]
    [InlineData(135, 98, 55, true)]
    [InlineData(210, 206, 80, true)]
    [InlineData(113, 183, 112, true)]
    [InlineData(93, 166, 104, true)]
    [InlineData(53, 93, 45, true)]
    [InlineData(122, 217, 250, false)]
    [InlineData(55, 105, 152, false)]
    [InlineData(40, 120, 90, false)]
    [InlineData(80, 160, 80, false)]
    [InlineData(130, 174, 120, false)]
    public void WaterlineAndEvidenceAgree(int b, int g, int r, bool water)
    {
        using var image = new Mat(200, 200, MatType.CV_8UC4, new Scalar(b, g, r, 255));
        var (edge, ratio) = LiveFishingStopRunner.MeasureCoastWaterline(image);
        Assert.Equal(water, edge > .4 && ratio > .9);
        Assert.Equal(!water, LiveFishingStopRunner.MissingWater(image, 0, 0, new()));
    }

    private sealed class Replay : IFishingPatrolActions, INavInput
    {
        internal readonly ViewReplay Frames = new();
        internal readonly Queue<Scan> Scans = new();
        internal readonly List<(KeyMask Key, double Ms)> Holds = [];
        internal int Casts;
        public Task FishAtStopAsync(CancellationToken ct) { Casts++; return Task.CompletedTask; }
        public void ReleaseInputs() { }
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport => Frames.Viewport;
        public ScreenMetricProfile Profile => Frames.Profile;
        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) => Frames.PressAsync(keys, ct);
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
        {
            Frames.Keys.Add(keys);
            Holds.Add((keys, duration.TotalMilliseconds));
            return Frames.Delay(duration, ct);
        }
        public Task ClickAsync(Uv target, CancellationToken ct) => throw new NotSupportedException();
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> MoveRelativeAsync(double dx, double dy, CancellationToken ct) => throw new NotSupportedException();
        public Task ReleaseAsync() => Task.CompletedTask;
    }

    private readonly Replay _replay = new();
    private readonly NavigationDigitalTwin _twin;
    private readonly LiveFishingStopRunner _runner;

    public FishingCoastApproachTest()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(22, 22), Fixture.Rectangle(22, 22).Select(c =>
            c.Id.Col == 9 && c.Id.Row == 10 || c.Id.Row < 6
                ? c with { Surface = Surface.Blocked, Tags = Region.Ocean } : c with { Tags = Region.Beach }), []);
        var frames = _replay.Frames;
        _twin = new NavigationDigitalTwin(grid, new(), Fixture.Frame(Bank));
        _runner = new LiveFishingStopRunner(_replay, frames: frames, grid: grid, input: _replay)
        {
            AlignAfterScan = true, TourSettings = new FishingConfig(), MoveScanStop = Stop,
            QuickScan = (_, _, _) => _replay.Scans.Dequeue()
        };
        _runner.Bind(_twin, new GroundMotion(_replay, _twin, clockMs: () => frames.Now, delayAsync: frames.Delay));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyPointAlignsThenScansExactlyOnce(bool found)
    {
        _replay.Frames.Image = _ =>
        {
            var image = new Mat(200, 200, MatType.CV_8UC3, new Scalar(122, 217, 250));
            Cv2.Rectangle(image, new Rect(0, 0, 200, _replay.Frames.Keys.Count == 0 ? 40 : 90), new Scalar(113, 183, 112), -1);
            return image;
        };
        _replay.Scans.Enqueue(default);
        _replay.Scans.Enqueue(found ? Near : default);
        var result = await _runner.FishAsync(new(Stop.Goal, _twin.Current, null, 0, true), Stop, default);
        Assert.Equal(KeyMask.W, Assert.Single(_replay.Frames.Keys));
        Assert.Empty(_replay.Scans);
        Assert.Equal(found ? 1 : 0, _replay.Casts);
        if (!found) Assert.Equal(StopResult.NoFish, result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmedFarHintSurvivesBriefLossAndRequiresCastableRescan(bool found)
    {
        using var frame = new Mat(200, 200, MatType.CV_8UC3, Scalar.Black);
        foreach (var scan in new[] { Far, Far with { BestConf = .55f }, Far, Far, default, found ? Near : default })
            _replay.Scans.Enqueue(scan);
        for (int i = 0; i < 3; i++) Assert.False(_runner.TryMoveScan(frame));
        Assert.True(_runner.TryMoveScan(frame));
        await _runner.FishOpportunisticAsync(_twin.Current, default);
        Assert.Empty(_replay.Scans);
        Assert.Equal(KeyMask.W, Assert.Single(_replay.Frames.Keys));
        Assert.Equal(found ? 1 : 0, _replay.Casts);
        Assert.False(_runner.TryMoveScan(frame)); // cooldown
    }

    [Theory]
    [InlineData(380, 2.04, 2.1)]
    [InlineData(440, 2.1, 2.5)]
    public async Task LateralAndForwardPrecastKeepsSafeStandButRejectsExcessDriftAsPreflight(
        int forwardMs, double minDistance, double maxDistance)
    {
        _runner.TourSettings = new() { CoastApproach = new() { ForwardMs = forwardMs } };
        _replay.Scans.Enqueue(Near with { BestNormX = .73, BestNormY = .2, BestDist = .41 });
        var arrival = new Arrival(Stop.Goal, _twin.Current, null, 0, true);
        await _runner.FishAsync(arrival, Stop, default, "move_scan");
        var state = _twin.Current.State;
        Assert.InRange(NavMath.Distance(state.Col - Bank.Col, state.Row - Bank.Row), minDistance, maxDistance);
        Assert.Equal(1, _replay.Casts);
        Assert.Equal("None", _runner.LastRejectReason);
        var unsafeGoal = Stop.Goal with { Cell = new(2, 10, 0) };
        var reject = await _runner.FishAsync(arrival with { Goal = unsafeGoal }, Stop with { Goal = unsafeGoal }, default, "move_scan");
        Assert.Equal(StopResult.Rejected, reject);
        Assert.Equal("Preflight", _runner.ResolveRejectReason(reject, "AimFailed"));
    }

    [Fact]
    public async Task RejectionAfterApproachDoesNotReuseAnEarlierAimFailure()
    {
        _runner.TourSettings = new() { CoastApproach = new() { MaxOffsetCells = 2 } };
        _replay.Scans.Enqueue(Near with { BestNormX = .73, BestNormY = .2, BestDist = .41 });
        var result = await _runner.FishAsync(new(Stop.Goal, _twin.Current, null, 0, true), Stop, default, "move_scan");
        Assert.Equal(StopResult.Rejected, result);
        Assert.Equal(0, _replay.Casts);
        Assert.Equal("Preflight", _runner.ResolveRejectReason(result, "AimFailed"));
    }

    [Fact]
    public async Task WaterSidestepFacesSeaWithoutAdvancingTwin()
    {
        Assert.True(await _runner.RetryCoastAimAsync(Stop, Near with { BestNormX = .23 }, true, default));
        Assert.Equal((KeyMask.A, 400d), Assert.Single(_replay.Holds));
        Assert.Equal(10, _twin.Current.State.Col);
        Assert.Equal(0, _twin.Current.State.BodyYawDeg);
    }

    [Theory]
    [InlineData(Region.Ocean, true)]
    [InlineData(Region.Water, true)]
    [InlineData(Region.Ocean | Region.Dock, false)]
    [InlineData(Region.Water | Region.Cliff, false)]
    public async Task FarFishGetsTwoBoundedApproachesAndRequiresFreshCastableEvidence(Region side, bool lateral)
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(22, 22), Fixture.Rectangle(22, 22).Select(c =>
            c.Id.Row == 9 || c.Id == new CellId(11, 10, 0)
                ? c with { Surface = Surface.Blocked, Tags = c.Id.Row == 9 ? Region.Ocean : side }
                : c with { Tags = Region.Beach }), []);
        var twin = new NavigationDigitalTwin(grid, new(), Fixture.Frame(Bank));
        var frames = _replay.Frames;
        var runner = new LiveFishingStopRunner(_replay, frames: frames, grid: grid, input: _replay)
        {
            TourSettings = new(), QuickScan = (_, _, _) => _replay.Scans.Dequeue()
        };
        runner.Bind(twin, new GroundMotion(_replay, twin, clockMs: () => frames.Now, delayAsync: frames.Delay));
        _replay.Scans.Enqueue(Far with { BestNormX = .78, BestNormY = .10, BestDist = .52 });
        var edge = Far with { BestNormX = .76, BestNormY = .12, BestDist = .491 };
        _replay.Scans.Enqueue(edge);
        _replay.Scans.Enqueue(lateral ? Near : edge);
        await runner.FishAsync(new(Stop.Goal, twin.Current, null, 0, true), Stop, default, "move_scan");
        Assert.Empty(_replay.Scans);
        Assert.Equal(lateral ? 2 : 0, _replay.Holds.Count(h => h == (KeyMask.D, 340d)));
        Assert.Equal(2, _replay.Holds.Count(h => h == (KeyMask.W, 500d)));
        Assert.Equal(lateral ? 1 : 0, _replay.Casts);
        Assert.Equal((10d, 10d, 0d), (twin.Current.State.Col, twin.Current.State.Row, twin.Current.State.BodyYawDeg));
    }

    [Theory]
    [InlineData(.491, .55f)]
    [InlineData(.59, .85f)]
    public async Task WeakOrRecedingFishCannotTriggerSecondApproach(double distance, float confidence)
    {
        _replay.Scans.Enqueue(Far);
        _replay.Scans.Enqueue(Far with { BestDist = distance, BestConf = confidence });
        var result = await _runner.FishAsync(new(Stop.Goal, _twin.Current, null, 0, true), Stop, default, "move_scan");
        Assert.Equal(StopResult.NoFish, result);
        Assert.Equal(KeyMask.W, Assert.Single(_replay.Frames.Keys));
        Assert.Equal(0, _replay.Casts);
    }

    [Theory]
    [InlineData(4, 30, false, 0)]
    [InlineData(4, 16, false, 0)]
    [InlineData(4, 0, false, 1)]
    [InlineData(3, 0, false, 1)]
    [InlineData(1.3, 0, false, 0)]
    [InlineData(1.3, 0, true, 1)]
    public async Task PointWaterEvidenceRequiresDriftAndAbsentUpperOceanOnlyAtSea(double drift, int height, bool inland, int checks)
    {
        int requests = 0;
        var frames = _replay.Frames;
        frames.Image = _ =>
        {
            var image = new Mat(200, 200, MatType.CV_8UC3, new Scalar(122, 217, 250));
            if (height > 0) Cv2.Rectangle(image, new Rect(0, 0, 200, height), new Scalar(113, 183, 112), -1);
            return image;
        };
        var runner = new LiveFishingStopRunner(_replay, frames: frames)
        {
            IsInland = inland, TourSettings = new(), AlignAfterScan = true, RequestPositionCheck = () => requests++,
            QuickScan = (_, _, _) => { if (frames.Captures == 2) Assert.Equal(0, requests); return default; }
        };
        var pose = _twin.Current with { State = _twin.Current.State with { EstimatedDriftCells = drift } };
        await runner.FishAsync(new(Stop.Goal, pose, null, 0, true), Stop, default);
        Assert.Equal(3, frames.Captures);
        Assert.Equal(checks, requests);
    }
}
