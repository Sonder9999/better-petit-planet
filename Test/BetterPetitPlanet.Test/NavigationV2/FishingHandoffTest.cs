using System.Text.Json;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.NavigationV2;

public class FishingHandoffTest
{
    [Fact]
    public void PatrolEquipsFromAxeOnlyWhenIdleAndClicksDetectedRod()
    {
        var engine = new FishingReelAssistEngine(new() { AutoEquipRodEnabled = true, AutoCastEnabled = true });
        var axe = new FishingFrameObservation(0, 2560, 1440, new(FishingToolType.Axe, 1, true), new(), new(), new());
        Assert.Empty(engine.Step(axe with { IsManualMoveHeld = true }));
        Assert.Contains(engine.Step(axe), c => c is FishingKeyTapCommand { KeyName: "Tab" });
        var wheel = new ToolWheelResult(true, Slots: [new(1, default, FishingToolType.FishingRod, 1, new(.4f, .3f))]);
        var commands = engine.Step(axe with { TimestampMs = 300, ToolWheel = wheel });
        Assert.Contains(commands, c => c is FishingMouseMoveNormalizedCommand);
        Assert.Contains(commands, c => c is FishingMouseClickCommand);
    }

    private static readonly CastSector Sector = CastSector.DefaultPreliminary;
    private static PatrolStop Stop(int col, double yaw = 0) =>
        new(new(new(col, 10, 0), 1.15, false, null), yaw, 1, [], ViewYawDeg: yaw);

    private sealed class Lake(params PatrolStop[] stops) : ILakeCoveragePlanner
    {
        public CoveragePlan Solve(INavGridProvider grid, ObstacleView obstacles, CellId start,
            CastSector sector, CancellationToken ct)
        {
            Assert.Equal(grid.Metadata.Key, obstacles.Map);
            Assert.Equal(Sector, sector);
            return new([.. stops], [], false, 1, .75, 4, [1]);
        }
    }

    private sealed class Fish(CoastSession session, params StopResult[] results) : IFishingStopRunner
    {
        public int Calls { get; private set; }
        public Action? OnFish { get; init; }
        public bool KeepNorthView { get; init; }

        public Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct)
        {
            Assert.True(stand.IsSafeStand);
            Assert.Equal(stop.Goal, stand.Goal);
            Assert.Equal(stop.Goal.Cell, session.Arrived[^1].Cell);
            Assert.Equal(KeepNorthView ? 0 : (stop.ViewYawDeg ?? 0), session.Current.State.CameraYawDeg);
            OnFish?.Invoke();
            return Task.FromResult(results[Calls++]);
        }
    }

    private static FishingPatrolRunner Runner(CoastSession session, Fish fish, params PatrolStop[] stops) =>
        new(new Lake(stops), new CoastPatrolPlanner(), session, new SessionObstacleOverlay(session.Grid), fish);

    [Fact]
    public async Task InlandSharesStandAndRestoresEachViewBeforeTravelling()
    {
        await using var session = new CoastSession(await CoastFixture.LoadAsync());
        var fish = new Fish(session, StopResult.Caught, StopResult.Rejected, StopResult.NoFish, StopResult.Caught);
        var runner = Runner(session, fish, Stop(8, -90), Stop(8, 90), Stop(8, 180), Stop(10));
        var summary = await runner.RunInlandAsync(Sector, 1, default);
        Assert.Equal(new FishingPatrolSummary(1, 4, 2, 1, 1, 0, false, .75, null), summary);
        Assert.Equal(new[] { 8, 10 }, session.Singles.Select(g => g.Cell.Col));
        Assert.Equal(new double[] { -90, 90, 90, -90, 180, -180 }, session.Turns.Select(t => t.Delta));
        Assert.Equal(0, session.Current.State.CameraYawDeg);
    }

    [Fact]
    public async Task FishingCentersDiagonalWaterAndRestoresBeforeTravel()
    {
        await using var session = new CoastSession(await CoastFixture.LoadAsync());
        var fish = new Fish(session, StopResult.NoFish, StopResult.NoFish);
        var runner = Runner(session, fish, Stop(8) with { WaterYawDeg = 315 }, Stop(10));
        await runner.RunInlandAsync(Sector, 1, default);
        Assert.Equal(new double[] { -45, 45 }, session.Turns.Select(t => t.Delta));
        Assert.Equal(2, fish.Calls);
    }

    [Fact]
    public async Task CoverOnlyVisitsAndRestoresWithoutCasting()
    {
        await using var session = new CoastSession(await CoastFixture.LoadAsync());
        var summary = await Runner(session, new Fish(session), Stop(9, 90), Stop(9, -90), Stop(10))
            .RunLakeCoverOnlyAsync(Sector, 2, default);
        Assert.Equal(6, summary.VisitedStops);
        Assert.Equal(2, summary.CompletedLoops);
        Assert.Equal(4, session.Singles.Count);
        Assert.Equal(8, session.Turns.Count);
        Assert.Equal(0, session.Current.State.CameraYawDeg);
    }

    [Theory]
    [InlineData(false, StopResult.OutOfFood)]
    [InlineData(false, StopResult.Interrupted)]
    [InlineData(true, StopResult.OutOfFood)]
    [InlineData(true, StopResult.Interrupted)]
    public async Task TerminalStopsEndPatrolImmediately(bool coast, StopResult terminal)
    {
        await using var session = new CoastSession(await CoastFixture.LoadAsync());
        var fish = new Fish(session, StopResult.Caught, terminal);
        var runner = Runner(session, fish, Stop(8), Stop(9, 90), Stop(10));
        var summary = coast ? await runner.RunCoastAsync(CoastMode.Fine, true, 2, default)
            : await runner.RunInlandAsync(Sector, 2, default);
        Assert.Equal(terminal.ToString(), summary.FailureCode);
        Assert.Equal(terminal == StopResult.OutOfFood, summary.StoppedOutOfFood);
        Assert.Equal(0, summary.CompletedLoops);
        Assert.Equal(1, summary.CaughtCount);
        Assert.Equal(2, summary.VisitedStops);
        Assert.Equal(2, fish.Calls);
        Assert.Equal(coast ? 3 : 2, session.Singles.Count); // departure from the pier
        Assert.Empty(session.Batches);
        if (!coast && terminal == StopResult.Interrupted) Assert.Single(session.Turns);
    }

    [Fact]
    public async Task AbortedCoastRetainsPreviousLapAndCurrentSkips()
    {
        var grid = await CoastFixture.LoadAsync();
        int count = CoastFixture.Plan(grid, CoastMode.Fine).Stops.Length;
        int attempts = 0;
        await using var session = new CoastSession(grid)
        {
            BeforeArrival = g =>
            {
                if (++attempts == count + 2) throw new NavPlanException("NoPath", g.Cell, "test");
            }
        };
        var fish = new Fish(session, [.. Enumerable.Repeat(StopResult.NoFish, count), StopResult.OutOfFood]);
        var summary = await Runner(session, fish).RunCoastAsync(CoastMode.Fine, true, 3, default);
        Assert.True(summary.StoppedOutOfFood);
        Assert.Equal(1, summary.CompletedLoops);
        Assert.Equal(1, summary.SkippedStops);
        Assert.Equal(count + 1, summary.VisitedStops);
    }

    [Fact]
    public async Task CancellationInViewDoesNotCounterRotateOrNavigate()
    {
        using var cts = new CancellationTokenSource();
        await using var session = new CoastSession(await CoastFixture.LoadAsync());
        var fish = new Fish(session, StopResult.Caught) { OnFish = cts.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Runner(session, fish, Stop(8, 90), Stop(9)).RunInlandAsync(Sector, 1, cts.Token));
        Assert.Single(session.Singles);
        Assert.Equal(90, Assert.Single(session.Turns).Delta);
    }

    [Fact]
    public async Task NavigationFailuresSkipAndSuccessResetsTheLimit()
    {
        await using var session = new CoastSession(await CoastFixture.LoadAsync())
        {
            BeforeArrival = g =>
            {
                if (g.Cell.Col == 8) throw new NavPlanException("NoPath", g.Cell, "test");
                if (g.Cell.Col != 10) throw new InvalidOperationException("RouteExecutionFailed:blocked");
            }
        };
        var fish = new Fish(session, StopResult.NoFish, StopResult.Caught);
        var summary = await Runner(session, fish, Stop(8), Stop(10), Stop(9), Stop(9), Stop(9), Stop(9),
            Stop(9), Stop(10)).RunInlandAsync(Sector, 1, default);
        Assert.Equal(6, summary.SkippedStops);
        Assert.Equal(2, fish.Calls);
        Assert.Null(summary.FailureCode);
    }

    [Fact]
    public async Task SixthConsecutiveFailurePropagates()
    {
        await using var session = new CoastSession(await CoastFixture.LoadAsync())
        {
            BeforeArrival = g => throw new NavPlanException("NoPath", g.Cell, "test")
        };
        var runner = Runner(session, new Fish(session), [.. Enumerable.Range(8, 7).Select(i => Stop(i))]);
        await Assert.ThrowsAsync<NavPlanException>(() => runner.RunInlandAsync(Sector, 1, default));
        Assert.Equal(6, session.Singles.Count);
    }

    private sealed class Actions : IFishingPatrolActions
    {
        public int Releases { get; private set; }
        public Task FishAtStopAsync(CancellationToken ct) => throw new InvalidOperationException("没有可用食物，无法恢复力气。");
        public void ReleaseInputs() => Releases++;
    }

    private sealed class GuardFrames : ICaptureFrameSource, IConfigService
    {
        public AppConfig Config { get; } = new();
        public int Captures { get; private set; }
        public void Save() { }
        public void Reload() { }

        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
        {
            Captures++;
            var image = new Mat(540, 960, MatType.CV_8UC3, Scalar.Black);
            return ValueTask.FromResult<CapturedFrame?>(new(image, new(0, 0, 960, 540, 96, 1), 0, 0, "offline"));
        }
    }

    [Theory]
    [InlineData(true, StopResult.NoFish)]
    [InlineData(false, StopResult.OutOfFood)]
    public async Task StaminaWarningGatesCastingAndOnlySubmitsOnce(bool enabled, StopResult expected)
    {
        var frames = new GuardFrames();
        frames.Config.General.AutoEatDelayMs = 0;
        frames.Config.General.StaminaGuardEnabled = enabled;
        int taps = 0, casts = 0;
        var cache = new GameWindowDiscoveryCache(() => GameWindowDiscoverySnapshot.Empty,
            _ => false, _ => { }, () => 0, 0);
        var process = new GameProcessDetector(cache, () => 0, hwnd => hwnd, _ => 0);
        var guard = new StaminaGuardController(process, frames, NullLogger.Instance, null,
            _ => { taps++; return true; }, () => frames.Captures * 500);
        var live = new LiveFishingStopRunner(stamina: guard, frames: frames,
            readText: _ => frames.Captures <= 2 ? "没有力气" : "",
            fishRound: _ =>
            {
                Assert.True(frames.Captures >= 4);
                casts++;
                return Task.FromResult(StopResult.NoFish);
            });
        var stop = Stop(8);
        var arrival = new Arrival(stop.Goal, Fixture.Frame(stop.Goal.Cell), null, 0, true);
        Assert.Equal(expected, await live.FishAsync(arrival, stop, default));
        Assert.Equal(enabled ? 1 : 0, taps);
        Assert.Equal(enabled ? 1 : 0, casts);
    }

    [Fact]
    public async Task StaminaWarningUsesOwnedNavInputWhenAvailable()
    {
        var frames = new GuardFrames();
        frames.Config.General.AutoEatDelayMs = 0;
        frames.Config.General.StaminaGuardEnabled = true;
        int defaultTaps = 0, casts = 0;
        var cache = new GameWindowDiscoveryCache(() => GameWindowDiscoverySnapshot.Empty,
            _ => false, _ => { }, () => 0, 0);
        var process = new GameProcessDetector(cache, () => 0, hwnd => hwnd, _ => 0);
        // Simulate default StaminaGuard tap failing under exclusive OwnedInputSession ownership.
        var guard = new StaminaGuardController(process, frames, NullLogger.Instance, null,
            _ => { defaultTaps++; return false; }, () => frames.Captures * 500);
        var navInput = new RecordingNavInput();
        var live = new LiveFishingStopRunner(stamina: guard, frames: frames, input: navInput,
            readText: _ => frames.Captures <= 2 ? "没有力气" : "",
            fishRound: _ =>
            {
                casts++;
                return Task.FromResult(StopResult.NoFish);
            });
        var stop = Stop(8);
        var arrival = new Arrival(stop.Goal, Fixture.Frame(stop.Goal.Cell), null, 0, true);
        Assert.Equal(StopResult.NoFish, await live.FishAsync(arrival, stop, default));
        Assert.Equal(0, defaultTaps);
        Assert.Contains(KeyMask.Z, navInput.HeldKeys);
        Assert.Equal(1, casts);
    }

    private sealed class RecordingNavInput : INavInput
    {
        public List<KeyMask> HeldKeys { get; } = [];
        public InputMode Mode { get; set; } = InputMode.World;
        public NormalizedViewport Viewport => new(1920, 1080, 96, 1, 0, 0);
        public ScreenMetricProfile Profile => ScreenMetricProfile.Cn2K;
        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct) =>
            ValueTask.FromResult<IAsyncDisposable>(new NoopDisposable());
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct)
        {
            HeldKeys.Add(keys);
            return Task.CompletedTask;
        }
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => Task.FromResult(0);
        public Task ClickAsync(Uv target, CancellationToken ct) => Task.CompletedTask;
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => Task.CompletedTask;
        public Task ReleaseAsync() => Task.CompletedTask;
        private sealed class NoopDisposable : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task ServiceAbortReleasesAndTypedRoundsAreBounded()
    {
        var stop = Stop(8);
        var arrival = new Arrival(stop.Goal, Fixture.Frame(stop.Goal.Cell), null, 0, true);
        var actions = new Actions();
        var live = new LiveFishingStopRunner(actions);
        Assert.Equal(StopResult.OutOfFood, await live.FishAsync(arrival, stop, default));
        Assert.Equal(1, actions.Releases);
        int calls = 0;
        live = new LiveFishingStopRunner(fishRound: _ =>
        {
            calls++;
            return Task.FromResult(StopResult.Caught);
        });
        Assert.Equal(StopResult.Caught, await live.FishAsync(arrival, stop, default));
        Assert.Equal(3, calls);
        Assert.Equal(StopResult.Rejected, await live.FishAsync(arrival with { IsSafeStand = false }, stop, default));
        Assert.Equal(3, calls);

        calls = 0;
        live = new LiveFishingStopRunner(fishRound: _ =>
            Task.FromResult(++calls == 1 ? StopResult.Caught : StopResult.NoFish));
        Assert.Equal(StopResult.Caught, await live.FishAsync(arrival, stop, default));
        Assert.Equal(2, calls);
    }

    private sealed class Input : INavInput, IAsyncDisposable
    {
        public InputMode Mode { get; set; }
        public NormalizedViewport Viewport => throw new NotSupportedException();
        public ScreenMetricProfile Profile => throw new NotSupportedException();
        public List<KeyMask> Presses { get; } = [];
        public int Releases { get; private set; }
        public ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct)
        {
            Presses.Add(keys);
            return ValueTask.FromResult<IAsyncDisposable>(this);
        }
        public ValueTask DisposeAsync() { Releases++; return ValueTask.CompletedTask; }
        public Task ReleaseAsync() => throw new NotSupportedException();
        public Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct) => throw new NotSupportedException();
        public Task ClickAsync(Uv target, CancellationToken ct) => throw new NotSupportedException();
        public Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> MoveRelativeAsync(double dxWidths, double dyHeights, CancellationToken ct) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(90, 135, 135, 0, 0)]
    [InlineData(0, 33, 45, .3, .9)]
    public async Task PulseIsRelativeToViewAndReleasesBeforeCasting(double camera, double water,
        double expectedHeading, double error, double drift)
    {
        var grid = await CoastFixture.LoadAsync();
        var stop = Stop(8, camera) with { WaterYawDeg = water };
        var frame = Fixture.Frame(stop.Goal.Cell);
        frame = frame with { State = frame.State with
        {
            CameraYawDeg = camera, CameraOffsetFromNorthDeg = camera,
            Col = frame.State.Col + error, EstimatedDriftCells = drift
        } };
        var twin = new NavigationDigitalTwin(grid, new MotionProfile(), frame);
        var input = new Input();
        long now = 0;
        var ground = new GroundMotion(input, twin, clockMs: () => now, delayAsync: (span, _) =>
        {
            now += (long)span.TotalMilliseconds;
            return Task.CompletedTask;
        });
        var live = new LiveFishingStopRunner(grid: grid, fishRound: _ =>
        {
            Assert.Equal(1, input.Releases);
            Assert.Equal(expectedHeading, twin.Current.State.BodyYawDeg);
            return Task.FromResult(StopResult.NoFish);
        });
        live.Bind(twin, ground);
        var arrival = new Arrival(stop.Goal, frame, null, error, true);
        Assert.Equal(StopResult.NoFish, await live.FishAsync(arrival, stop, default));
        Assert.Equal(StopResult.NoFish, await live.FishAsync(arrival, stop, default));
        Assert.Equal(KeyMask.W | KeyMask.D, Assert.Single(input.Presses));
    }

    [Theory]
    [InlineData(2.0, .9, StopResult.NoFish)]
    [InlineData(2.01, 0, StopResult.Rejected)]
    [InlineData(.3, 6.01, StopResult.Rejected)]
    public async Task StandErrorAndDriftHaveIndependentLimits(double error, double drift, StopResult expected)
    {
        var stop = Stop(8);
        var frame = Fixture.Frame(stop.Goal.Cell);
        frame = frame with { State = frame.State with { Col = 8 + error, EstimatedDriftCells = drift } };
        int calls = 0;
        var live = new LiveFishingStopRunner(fishRound: _ =>
        {
            calls++;
            return Task.FromResult(StopResult.NoFish);
        });
        var arrival = new Arrival(stop.Goal, frame, null, error, true);
        Assert.Equal(expected, await live.FishAsync(arrival, stop, default));
        Assert.Equal(expected == StopResult.NoFish ? 1 : 0, calls);
    }

    [Fact]
    public async Task StaticMapRehearsesAllCases()
    {
        var coast = await CoastFixture.LoadAsync();
        var map = coast.Metadata with { Entrance = new("pier", new(19, 29), 0, 0, 0, 0) };
        var cells = coast.Cells.Select(c => c.Id is { Col: >= 14 and <= 18, Row: >= 11 and <= 15 }
            ? c with { Tags = Region.Water, Surface = Surface.Blocked, BankLayer = 0, WaterSurfaceM = 0, ElevationM = -.56 }
            : c);
        await VerifyCases(new StaticGridNavMapSource(new(1, map, [.. cells], [])), "test");
    }

    [IslandFact]
    public Task CachedIslandRehearsesAllCases() => VerifyCases(new IslandCacheNavMapSource(), IslandFactAttribute.LatestMapId);

    private static async Task VerifyCases(INavMapSource source, string mapId)
    {
        var coordinator = new NavRunCoordinator(source, options: new()
        {
            UseCrossProcessMutex = false,
            DiagnosticsRoot = Path.Combine(AppContext.BaseDirectory, "diagnostics", "fishing")
        });
        foreach (var kind in new[] { NavCase.LakeCover, NavCase.FishInland, NavCase.FishCoast })
        {
            var result = await coordinator.RunAsync(new(Guid.NewGuid(), kind, RunMode.Rehearse, mapId,
                "CN-0.2", [], 1, TimeSpan.FromMinutes(3), null, null));
            Assert.True(result.Outcome == "Completed", $"{mapId}/{kind}: {result.FailureCode}");
            Assert.True(result.CompletedGoals > 0);
            Assert.Equal(0, result.MapOpens);
            Assert.NotNull(coordinator.LatestMinimap);
            using var plan = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.EvidenceDir, "plan.json")));
            int segments = plan.RootElement.GetProperty("segments").GetArrayLength();
            Assert.True(segments > 0);
            var events = File.ReadAllText(Path.Combine(result.EvidenceDir, "events.jsonl"));
            Assert.Equal(segments, events.Split("SegmentDone").Length - 1);
        }
    }
}
