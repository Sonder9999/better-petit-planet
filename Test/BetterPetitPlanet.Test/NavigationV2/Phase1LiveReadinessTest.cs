using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Navigation.V2;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.NavigationV2;

[CollectionDefinition("Navigation input globals", DisableParallelization = true)]
public sealed class NavigationInputGlobalsCollection { }

[Collection("Navigation input globals")]
public sealed partial class Phase1LiveReadinessTest
{
    [Fact]
    public async Task GlobalF12Hook_RegistersSignalsAndUnregistersCleanly_AndDefaultHotkeyServiceAvoids1409()
    {
        // Pure filter verification.
        Assert.True(GlobalF12Hook.ShouldTrigger(0x0100, GlobalF12Hook.VkF12, 0));
        Assert.True(GlobalF12Hook.ShouldTrigger(0x0104, GlobalF12Hook.VkF12, 0));
        Assert.False(GlobalF12Hook.ShouldTrigger(0x0100, GlobalF12Hook.VkF12, GlobalF12Hook.LlkhfInjected));
        Assert.False(GlobalF12Hook.ShouldTrigger(0x0101, GlobalF12Hook.VkF12, 0));
        Assert.False(GlobalF12Hook.ShouldTrigger(0x0100, 0x7A, 0));

        var stop = new EmergencyStop();
        int signaled = 0;
        stop.Stopped += () => Interlocked.Increment(ref signaled);

        using (var hook = new GlobalF12Hook(stop))
        {
            Assert.True(hook.Start(), $"GlobalF12Hook failed to start, Win32Error={hook.LastWin32Error}");
            Assert.True(hook.IsRegistered);
            Assert.True(stop.IsReady);
            stop.Signal();
            Assert.Equal(1, Volatile.Read(ref signaled));
        }
        Assert.False(stop.IsReady);

        // Production HotkeyService with EmergencyStop and default hook factory uses GlobalF12Hook (no RegisterHotKey 1409).
        var stop2 = new EmergencyStop();
        using (var hotkeys = new HotkeyService(new StubConfigService(), emergencyStop: stop2))
        {
            hotkeys.Initialize();
            Assert.True(stop2.IsReady, "Production HotkeyService must activate GlobalF12Hook without Win32Error 1409.");
            hotkeys.RequestStop(Environment.TickCount64 + 1500);
            await hotkeys.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.False(stop2.IsReady);
    }

    [Fact]
    public void NativeDownUsesSessionObserverWithoutGlobalObservers()
    {
        Assert.Null(HardwareInputSimulator.ObservationProvider);
        Assert.Null(HardwareInputSimulator.PhysicalKeyGuard);
        var key = new OwnedKeyCommand(0x32, 0x4D, true);
        var result = HardwareInputSimulator.SendNativeBatch([key], (scan, vk, extended, epoch) =>
        {
            Assert.Equal((key.Scancode, key.Vk, key.Extended, 0L), (scan, vk, extended, epoch));
            return new(1, true, InputPhysicalState.NoDownSeen);
        }, sendInput: inputs => (uint)inputs.Length);
        Assert.Equal(new OwnedKeySubmission(1, 0), result);
    }

    [Fact]
    public void NavigationObservesPhysicalInputWithoutMusicSessionCoordinator()
    {
        using var monitor = new PlayerInputActivityMonitor();
        Assert.True(monitor.WaitForHooks(CancellationToken.None));
        var key = new OwnedKeyCommand(0x11, 0x57, true);
        var local = monitor.ObserveKey(key.Scancode, key.Vk, key.Extended, 0);
        Assert.True(local.Available);
        var transport = new MouseButtonTransport(monitor);
        var observed = transport.Observe(key, 0);
        Assert.True(observed.Available);
        Assert.Equal(local.Epoch, observed.Epoch);
        Assert.True(transport.Observe(key with { IsDown = false }, observed.Epoch).Available);
        Assert.True(transport.Observe(new(0, 1, true, Device: "mouse"), 0).Available);
        Assert.False(transport.Observe(key, observed.Epoch + 1).Available);
    }

    [Fact]
    public void DoubleStepFromOffsetBankKeepsNarrowTerraceUnanchored()
    {
        var (grid, _) = Fixture.Terrace();
        var frame = Fixture.Frame(Fixture.Start, body: 315);
        frame = frame with { State = frame.State with { Col = Fixture.Start.Col - .35, Row = Fixture.Start.Row + .15 } };
        var target = Fixture.End;
        var plan = new RoutePreRehearsalPlanner().Rehearse(grid, new SessionObstacleOverlay(grid).Snapshot(0),
            new(frame, [new(target, 1.5, true, null)], Fixture.Policy(true), "CN-0.2"));
        var end = plan.Segments[^1].ExpectedEnd;
        Assert.Equal(target, NavMath.Round(new(end.Col, end.Row), end.Layer, grid.Metadata.Spec));
        var jump = Assert.Single(plan.Segments.Where(s => s.Kind == SegmentKind.DoubleStep));
        Assert.True(grid.TryGet(jump.Edges[0].To, out var mid) && mid.Narrow);
        var terrace = plan.Trajectory.Where(p => p.Segment == plan.Segments.IndexOf(jump) && p.Pose.Layer == 1);
        Assert.NotEmpty(terrace);
        Assert.All(terrace, p => Assert.False(p.CanAnchorAfter));
    }

    [Fact]
    public async Task NavRunCoordinator_LiveLocateSkipsPitchLock_AndCoolingReportsClearCode()
    {
        var mapKey = new MapKey("test_island_01", "v1");
        var atlasMeta = new Atlas("square-test", "sha", 32.0, new GridPoint(0, 0), 0);
        var grid = new MinimalIslandGrid(mapKey, atlasMeta);
        var mapSource = new CompositeNavMapSource();
        mapSource.Register("test_island_01", new FixedGridSource(grid));

        var stop = new EmergencyStop();
        stop.SetRegistered(true);
        int moveRelativeCount = 0;
        var stubInput = new CountingNavInput(() => Interlocked.Increment(ref moveRelativeCount));
        var stubLoc = new FixedLocalizer(new PositionFix(mapKey, new GridPoint(8, 7), 0, 0, 0, 0.35, 0.92, 1000, "fix-1"));
        var stubUnstuck = new FixedUnstuck(new RescueResult(RescueText.Cooling, false, true, false, null, 60_000, "cd0"));

        string diagDir = Path.Combine(Path.GetTempPath(), "bpp_nav_coord_test_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var coordinator = new NavRunCoordinator(
                mapSource,
                emergencyStop: stop,
                liveFactory: new StubLiveFactory(stubInput, stubLoc, stubUnstuck),
                options: new NavRunCoordinatorOptions { DiagnosticsRoot = diagDir, UseCrossProcessMutex = false });

            var locateReq = new NavRunRequest(Guid.NewGuid(), NavCase.Locate, RunMode.Live, "test_island_01", "CN-0.2",
                ImmutableArray<NavGoal>.Empty, 1, TimeSpan.FromSeconds(10), null, null);
            var locRes = await coordinator.RunAsync(locateReq);
            Assert.Equal("Completed", locRes.Outcome);
            Assert.Equal(0, Volatile.Read(ref moveRelativeCount)); // No PitchLock mouse moves during standalone Locate!
            Assert.Equal(1, locRes.MapOpens);

            var rescueReq = new NavRunRequest(Guid.NewGuid(), NavCase.NorthReset, RunMode.Live, "test_island_01", "CN-0.2",
                ImmutableArray<NavGoal>.Empty, 1, TimeSpan.FromSeconds(10), null, null);
            var resResult = await coordinator.RunAsync(rescueReq);
            Assert.Equal("Failed", resResult.Outcome);
            Assert.StartsWith("RescueCooling:", resResult.FailureCode);
        }
        finally
        {
            try { if (Directory.Exists(diagDir)) Directory.Delete(diagDir, true); } catch { }
        }
    }

    [Fact]
    public async Task TwoStageMapLocalizer_HudTimeoutPreservesOriginalZoomFailure()
    {
        var grid = new MinimalIslandGrid(new MapKey("test_island_01", "v1"), new Atlas("test", "sha", 32, new GridPoint(0, 0), 0));
        using var map = new Mat(360, 640, MatType.CV_8UC3, Scalar.White);
        Cv2.Rectangle(map, new Rect(16, 150, 12, 5), new Scalar(0, 220, 255), -1);
        using var black = new Mat(map.Size(), map.Type(), Scalar.Black);
        var frames = new GeneratedFrames(i => i == 2 ? map : black);
        var input = new StubMapInput([]);
        int hudChecks = 0;
        using var localizer = new TwoStageMapLocalizer(input, frames, new MapZoomReader(),
            new CnNameplateDetector(), new AtlasRegistration(), _ => map.Clone(), (_, _) => null,
            hudCheck: _ => ++hudChecks <= 2, delayAsync: (_, _) => Task.CompletedTask);

        var ex = await Assert.ThrowsAsync<LocalizationException>(() =>
            localizer.LocateAsync(grid, FixReason.Start, null, CancellationToken.None));
        Assert.Equal(LocalizationFailure.ZoomUnconfirmed, ex.Failure);
        Assert.Contains("stages=Quiescent>Open", ex.Message);
        Assert.Equal(45, hudChecks);
        Assert.Equal(2, input.MapTaps);
        Assert.Equal(InputMode.World, input.Mode);
    }

    [Theory]
    [InlineData("Entrance", "ChainToEntrance,PitchLock", null)]
    [InlineData("Nearby", "ChainToEntrance", "RescueFailed:Nearby:test")]
    [InlineData("Cooling", "ChainToEntrance", "RescueCooling:test")]
    public async Task EntranceReset_RequiresConfirmedEntranceBeforePitchLock(string script, string expected, string? failure)
    {
        var key = new MapKey("test_island_01", "v1");
        var grid = new MinimalIslandGrid(key, new Atlas("test", "sha", 32, new GridPoint(0, 0), 0));
        var stop = new EmergencyStop();
        stop.SetRegistered(true);
        var events = new List<string>();
        int moves = 0;
        var input = new CountingNavInput(() => { if (++moves == 1) events.Add("PitchLock"); });
        using var texture = new Mat(360, 640, MatType.CV_8UC3);
        Cv2.Randu(texture, Scalar.Black, Scalar.White);
        var factory = new StubLiveFactory(input, new FixedLocalizer(new PositionFix(key, new GridPoint(0, 0),
            0, 0, 0, 0, 1, 0, "unused")), new ScriptedUnstuck(script, events), new GeneratedFrames(_ => texture));
        string dir = Directory.CreateTempSubdirectory("bpp_entrance_").FullName;
        try
        {
            var coordinator = new NavRunCoordinator(new FixedGridSource(grid), emergencyStop: stop, liveFactory: factory,
                options: new NavRunCoordinatorOptions { DiagnosticsRoot = dir, UseCrossProcessMutex = false },
                delayAsync: (delay, _) =>
                {
                    if (delay == TimeSpan.FromSeconds(2)) events.Add("Wait");
                    return Task.CompletedTask;
                });
            var result = await coordinator.RunAsync(new NavRunRequest(Guid.NewGuid(), NavCase.EntranceReset,
                RunMode.Live, "test_island_01", "CN-0.2", [], 1, TimeSpan.FromSeconds(10), null, null));
            Assert.Equal(expected, string.Join(",", events));
            Assert.Equal(failure, result.FailureCode);
            Assert.Equal(failure is null ? "Completed" : "Failed", result.Outcome);
        }
        finally { Directory.Delete(dir, true); }
    }
}
