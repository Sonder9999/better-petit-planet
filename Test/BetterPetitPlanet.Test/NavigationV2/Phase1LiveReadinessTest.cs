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
using Xunit.Abstractions;

using static BetterPetitPlanet.Test.NavigationV2.NavigationTestData;

namespace BetterPetitPlanet.Test.NavigationV2;

[CollectionDefinition("Navigation input globals", DisableParallelization = true)]
public sealed class NavigationInputGlobalsCollection { }

[Collection("Navigation input globals")]
public sealed partial class Phase1LiveReadinessTest(ITestOutputHelper output)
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

    [IslandFact(requireAtlas: true)]
    public async Task IslandCacheNavMapSource_DiscoversLiveCache_BindsAtlasAndEntrance_AndPlansRoutes()
    {
        var composite = new CompositeNavMapSource();
        var grid = await composite.LoadAsync("auto");

        output.WriteLine($"Loaded island mapId={grid.Metadata.Key.Id}, spec={grid.Metadata.Spec.Width}x{grid.Metadata.Spec.Height}, atlas={grid.Metadata.Atlas?.AssetId}, entrance={grid.Metadata.Entrance?.Point}");
        Assert.StartsWith("2_", grid.Metadata.Key.Id);
        Assert.True(grid.Metadata.SupportsMapUi);
        Assert.True(grid.Metadata.SupportsRescue);
        Assert.NotNull(grid.Metadata.Atlas);
        Assert.NotNull(grid.Metadata.Entrance);
        Assert.Equal(IslandFactAttribute.LatestMapId, grid.Metadata.Key.Id);
        Assert.True(composite.TryGetAtlasImagePath(grid.Metadata.Atlas!.AssetId, out string atlasPath));
        Assert.True(File.Exists(atlasPath), $"Atlas image missing: {atlasPath}");

        // Explicit mapId load also succeeds.
        var explicitGrid = await composite.LoadAsync(grid.Metadata.Key.Id);
        Assert.Equal(grid.Metadata.Key.Id, explicitGrid.Metadata.Key.Id);
        Assert.NotNull(explicitGrid.Metadata.Atlas);

        // Rehearse a real flat route from the discovered entrance.
        var planner = new RoutePreRehearsalPlanner(new MotionProfile());
        var overlay = new SessionObstacleOverlay(grid);
        var ent = grid.Metadata.Entrance!;
        Assert.True(grid.TryGet(new CellId((int)ent.Point.Col, (int)ent.Point.Row, ent.Layer), out var startCell));
        var startFrame = new TwinFrame(0, 0, new TwinState(startCell.Id.Col, startCell.Id.Row, startCell.Id.Layer, startCell.ElevationM!.Value, 0, 0, 0, KeyMask.None, 0.0, 0),
            MotionPhase.Idle, true, true, true, true, 0);
        var goal = grid.EdgesFrom(startCell.Id).First(e => e.To.Layer == startCell.Id.Layer).To;
        var policy = new RoutePolicy(true, TravelMode.Walk, ImmutableHashSet<CellId>.Empty, ImmutableDictionary<CellId, double>.Empty);
        var plan = planner.Rehearse(grid, overlay.Snapshot(0),
            new RouteRequest(startFrame, [new NavGoal(goal, 0.5, true, null)], policy, "CN-0.2"));
        Assert.NotEmpty(plan.Segments);

        // Also verify real island step-jump route planning across a genuine Step edge.
        var stepEdge = grid.Cells
            .SelectMany(c => grid.EdgesFrom(c.Id))
            .First(e => e.Kind == EdgeKind.Step &&
                        grid.TryGet(e.From, out var fromCell) && !fromCell.Narrow && fromCell.ClearanceM >= 0.25 &&
                        grid.TryGet(e.To, out var toCell) && !toCell.Narrow && toCell.ClearanceM >= 0.25);
        Assert.True(grid.TryGet(stepEdge.From, out var stepStart));
        var stepStartFrame = new TwinFrame(0, 0, new TwinState(stepStart.Id.Col, stepStart.Id.Row, stepStart.Id.Layer, stepStart.ElevationM!.Value, 0, 0, 0, KeyMask.None, 0.0, 0),
            MotionPhase.Idle, true, true, true, true, 0);
        var stepPlan = planner.Rehearse(grid, overlay.Snapshot(0),
            new RouteRequest(stepStartFrame, [new NavGoal(stepEdge.To, 0.5, true, null)], policy, "CN-0.2"));
        output.WriteLine($"Step plan {stepEdge.From}->{stepEdge.To}: {stepPlan.Segments.Length} segs [{string.Join(", ", stepPlan.Segments.Select(s => s.Kind))}]");
        Assert.NotEmpty(stepPlan.Segments);
        Assert.Contains(stepPlan.Segments, s => s.Kind is SegmentKind.SingleStep or SegmentKind.DoubleStep);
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

    [IslandFact]
    public async Task IslandEntranceRehearsesLongRoutesToLowerBanks()
    {
        var grid = await new CompositeNavMapSource().LoadAsync(IslandFactAttribute.LatestMapId);
        var frame = NavRunCoordinator.BuildInitialTwinFrame(grid, 0);
        var planner = new RoutePreRehearsalPlanner();
        var overlay = new SessionObstacleOverlay(grid).Snapshot(0);
        var banks = grid.Cells.Where(c => c.Id.Layer < frame.State.Layer && GridEdgeBuilder.Walkable(c) &&
            !c.Narrow && c.ClearanceM >= .6 && grid.EdgesFrom(c.Id).Length > 0)
            .GroupBy(c => c.Id.Col < frame.State.Col);
        int checkedRoutes = 0;
        foreach (var bank in banks)
        {
            var target = bank.OrderByDescending(c => c.ClearanceM).First().Id;
            var plan = planner.Rehearse(grid, overlay,
                new(frame, [new(target, .5, true, null)], Fixture.Policy(true), "CN-0.2"));
            var end = plan.Segments[^1].ExpectedEnd;
            Assert.Equal(target, NavMath.Round(new(end.Col, end.Row), end.Layer, grid.Metadata.Spec));
            Assert.Contains(plan.Segments, s => s.Kind is SegmentKind.SingleStep or SegmentKind.DoubleStep);
            foreach (var fix in plan.Anchors.Where(a => a.Reason == FixReason.LongDistance))
            {
                Assert.True(plan.Segments[fix.Segment].CanAnchorAfter);
                Assert.True(plan.Segments[fix.Segment + 1].DriftAfterCells < plan.Segments[fix.Segment].DriftAfterCells);
            }
            checkedRoutes++;
        }
        Assert.True(checkedRoutes > 0);
    }

    [ReplayFact(nameof(Phase01Dir), nameof(Phase02Dir))]
    public void ShippedNavigationV2Templates_MatchPhase0Frames_At2KAndResampled1080p()
    {
        using var templates = RescueDialogTemplates.LoadFromAssetDirectory();
        Assert.NotNull(templates);
        Assert.Equal(2560, templates!.ReferenceWidth);
        Assert.Equal(1440, templates.ReferenceHeight);
        Assert.NotNull(templates.HudTemplate);
        Assert.NotNull(templates.PhoneBarTemplate);
        Assert.NotNull(templates.UnstuckIconTemplate);

        var reader = new RescueDialogReader(templates);
        using var initial2K = Cv2.ImRead(Path.Combine(Phase01Dir, "initial.png"), ImreadModes.Color);
        using var oneHud2K = Cv2.ImRead(Path.Combine(Phase01Dir, "one_hud.png"), ImreadModes.Color);
        using var phone2K = Cv2.ImRead(Path.Combine(Phase01Dir, "phone.png"), ImreadModes.Color);
        using var bottom2K = Cv2.ImRead(Path.Combine(Phase01Dir, "bottom.png"), ImreadModes.Color);
        using var east2K = Cv2.ImRead(Path.Combine(Phase02Dir, "east.png"), ImreadModes.Color);

        Assert.True(reader.IsHudVisible(initial2K, out double sHud2K), $"initial 2K hud={sHud2K:F3}");
        Assert.True(reader.IsHudVisible(oneHud2K, out double sHud2), $"one_hud 2K hud={sHud2:F3}");
        Assert.True(reader.IsPhoneVisible(phone2K, out double sPhone2K), $"phone 2K={sPhone2K:F3}");
        Assert.True(reader.TryFindUnstuckIcon(bottom2K, out var icon2K, out double sIcon2K), $"icon 2K={sIcon2K:F3}");
        Assert.InRange(icon2K.X, 0.18, 0.23);

        // Verify resolution-independent resampling at 1920x1080 (non-2K client size).
        static Mat Scale1080p(Mat src) { var dst = new Mat(); Cv2.Resize(src, dst, new Size(1920, 1080), 0, 0, InterpolationFlags.Area); return dst; }
        using var initial1080 = Scale1080p(initial2K);
        using var phone1080 = Scale1080p(phone2K);
        using var bottom1080 = Scale1080p(bottom2K);
        using var east1080 = Scale1080p(east2K);

        Assert.True(reader.IsHudVisible(initial1080, out double sHud1080), $"initial 1080p hud={sHud1080:F3}");
        Assert.True(reader.IsPhoneVisible(phone1080, out double sPhone1080), $"phone 1080p={sPhone1080:F3}");
        Assert.True(reader.TryFindUnstuckIcon(bottom1080, out _, out double sIcon1080), $"icon 1080p={sIcon1080:F3}");

        string? spacePath = LiveNavigationRuntimeFactory.ResolveSpacePromptTemplatePath();
        Assert.NotNull(spacePath);
        Assert.True(File.Exists(spacePath!));
        using var spaceDetector = SpacePromptDetector.FromAssetFile(spacePath!);
        double space2K = spaceDetector.MatchScore(east2K, out _);
        double space1080 = spaceDetector.MatchScore(east1080, out _);
        double noPrompt = spaceDetector.MatchScore(initial2K, out _);
        output.WriteLine($"Scores: hud2K={sHud2K:F3}, hud1080={sHud1080:F3}, phone1080={sPhone1080:F3}, icon1080={sIcon1080:F3}, space2K={space2K:F3}, space1080={space1080:F3}, noPrompt={noPrompt:F3}");
        Assert.True(space2K > 0.79, $"space2K={space2K:F3}");
        Assert.True(space1080 > 0.79, $"space1080={space1080:F3}");
        Assert.True(noPrompt < 0.45, $"noPrompt={noPrompt:F3}");
    }

    [ReplayFact(nameof(Phase01Dir))]
    public void DirectMlOcrEngine_RecognizesChineseRescueDialogues_OnPhase0Screenshots()
    {
        using var ocr = new DirectMlOcrEngine();
        using var det = LiveNavigationRuntimeFactory.TryCreateDetEngine();
        Assert.NotNull(det);
        Assert.True(det!.IsAvailable, "DirectMlDetEngine must load Assets/Models/Ocr/ch_PP-OCRv3_det_infer.onnx in headless mode.");

        using var templates = RescueDialogTemplates.LoadFromAssetDirectory();
        var reader = new RescueDialogReader(templates, mat => LiveNavigationRuntimeFactory.RecognizeRegionText(det, ocr, mat));

        void LogObs(string file, RescueDialogObservation obs) =>
            output.WriteLine($"{file} => Text={obs.Text}, Confirm={obs.HasConfirmOption}({obs.ConfirmOptionText}), Cancel={obs.HasCancelOption}({obs.CancelOptionText}), Body={obs.BodyText}");

        using (var img = Cv2.ImRead(Path.Combine(Phase01Dir, "question.png"), ImreadModes.Color))
        {
            var obs = reader.Read(img);
            LogObs("question.png", obs);
            Assert.Equal(RescueText.Nearby, obs.Text);
        }
        using (var img = Cv2.ImRead(Path.Combine(Phase01Dir, "choose1.png"), ImreadModes.Color))
        {
            var obs = reader.Read(img);
            LogObs("choose1.png", obs);
            Assert.Equal(RescueText.Nearby, obs.Text);
            Assert.True(obs.HasConfirmOption);
            Assert.True(obs.HasCancelOption);
        }
        using (var img = Cv2.ImRead(Path.Combine(Phase01Dir, "two_question.png"), ImreadModes.Color))
        {
            var obs = reader.Read(img);
            LogObs("two_question.png", obs);
            Assert.Equal(RescueText.Entrance, obs.Text);
        }
        using (var img = Cv2.ImRead(Path.Combine(Phase01Dir, "two_choose.png"), ImreadModes.Color))
        {
            var obs = reader.Read(img);
            LogObs("two_choose.png", obs);
            Assert.Equal(RescueText.Entrance, obs.Text);
            Assert.True(obs.HasConfirmOption);
            Assert.True(obs.HasCancelOption);
        }
        using (var img = Cv2.ImRead(Path.Combine(Phase01Dir, "cd0_question.png"), ImreadModes.Color))
        {
            var obs = reader.Read(img);
            LogObs("cd0_question.png", obs);
            Assert.Equal(RescueText.Cooling, obs.Text);
        }

        // Verify "正在赶来救援" and "成功抵达安全地点" on real Phase 0.1 rescue animation frames if present.
        string oneDir = Path.Combine(Phase01Dir, "one");
        if (Directory.Exists(oneDir))
        {
            bool sawArriving = false, sawSuccess = false;
            foreach (string framePath in Directory.GetFiles(oneDir, "*.jpg").OrderBy(p => p))
            {
                using var frame = Cv2.ImRead(framePath, ImreadModes.Color);
                if (reader.IsArrivingOrSuccessDialogue(frame, out bool isSuccess))
                {
                    if (isSuccess) sawSuccess = true;
                    else sawArriving = true;
                    if (sawArriving && sawSuccess) break;
                }
            }
            output.WriteLine($"Phase 0.1 rescue dialogue sequence: sawArriving={sawArriving}, sawSuccess={sawSuccess}");
            Assert.True(sawArriving || sawSuccess, "OCR should detect arriving/success rescue dialogue on Phase 0.1 frames.");
        }
    }

    [ReplayFact(nameof(Phase01Dir), nameof(AtlasPath))]
    public async Task AtlasRegistrationAndLocalizer_AutoCalibrateViaLoadGridWhenProjectionUnset_AndSupport1080p()
    {
        string? atlasPath = AtlasPath;
        Assert.NotNull(atlasPath);
        using var atlas = Cv2.ImRead(atlasPath!, ImreadModes.Color);
        using var originMax = Cv2.ImRead(Path.Combine(Phase01Dir, "origin_max.png"), ImreadModes.Color);
        using var originGrid = Cv2.ImRead(Path.Combine(Phase01Dir, "origin_grid.png"), ImreadModes.Color);

        var mapKey = new MapKey("test_island_01", "v1");
        var atlasMeta = new Atlas("square-test", "sha", 32.0, new GridPoint(0, 0), 0);

        // 1. Green-line diff self-calibration produces valid projection and registers the recorded origin.
        Assert.True(AtlasRegistration.TryCalibrateProjectionFromGridDiff(originMax, originGrid, mapKey, atlasMeta, out var calibrated));
        Assert.NotNull(calibrated);
        var reg = new AtlasRegistration();
        using var plateTpl = RescueDialogReader.CropGrayTemplate(originMax, new UvRect(0.486, 0.384, 0.549, 0.404));
        var det = new CnNameplateDetector().Detect(originMax, isMaxZoom: true, knownPlateTemplate: plateTpl);
        var resCal = reg.Register(originMax, atlas, atlasMeta, calibrated!, det.Anchor, det.LabelBox);
        AssertRecordedFix(resCal.Point);

        // 2. Resolution-independent default projection works at 1920x1080 without hardcoding 2560x1440.
        using var originMax1080 = new Mat();
        Cv2.Resize(originMax, originMax1080, new Size(1920, 1080), 0, 0, InterpolationFlags.Area);
        var vp1080 = new NormalizedViewport(0, 0, 1920, 1080, 96, 1);
        var proj1080 = AtlasRegistration.BuildAspectNormalizedDefaultProjection(mapKey, vp1080, atlasMeta);
        var res1080 = reg.Register(originMax1080, atlas, atlasMeta, proj1080, det.Anchor, det.LabelBox);
        AssertRecordedFix(res1080.Point);

        // 3. TwoStageMapLocalizer auto-toggles load grid when projectionResolver returns null.
        string pInitial = Path.Combine(Phase01Dir, "initial.png");
        string pMin = Path.Combine(Phase01Dir, "origin_min.png");
        string pCenter = Path.Combine(Phase01Dir, "origin_center.png");
        string pMax = Path.Combine(Phase01Dir, "origin_max.png");
        string pGrid = Path.Combine(Phase01Dir, "origin_grid.png");

        using var templates = RescueDialogTemplates.LoadFromAssetDirectory();
        var dialogReader = new RescueDialogReader(templates);
        var clicks = new List<Uv>();
        var input = new StubMapInput(clicks);
        var frames = new QueueFrameSource(pInitial, pInitial, pMin, pMin, pMin, pCenter, pMax, pMax, pMax, pGrid, pInitial, pInitial);
        var grid = new MinimalIslandGrid(mapKey, atlasMeta);

        using var localizer = new TwoStageMapLocalizer(
            input, frames, new MapZoomReader(), new CnNameplateDetector(), reg,
            _ => Cv2.ImRead(atlasPath!, ImreadModes.Color),
            projectionResolver: (_, _) => null,
            hudCheck: f => dialogReader.IsHudVisible(f, out _),
            options: new TwoStageMapLocalizerOptions
            {
                KeyTap = TimeSpan.Zero, PanSettle = TimeSpan.Zero, PollInterval = TimeSpan.Zero,
                ScrollSpacing = TimeSpan.Zero, LoadGridWait = TimeSpan.Zero,
                MinSafeBox = new UvRect(0.35, 0.25, 0.65, 0.65)
            },
            delayAsync: (_, _) => Task.CompletedTask);

        var fix = await localizer.LocateAsync(grid, FixReason.Start, null, CancellationToken.None);
        AssertRecordedFix(fix.Point);
        Assert.Equal(2, clicks.Count(c => c == MapZoomReader.LoadGridTogglePoint));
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
    [InlineData("Nearby,Entrance", "NorthOnly,Wait,ReturnToEntrance,PitchLock", null)]
    [InlineData("Entrance", "NorthOnly,PitchLock", null)]
    [InlineData("Entrance?,Entrance", "NorthOnly,ReturnToEntrance,PitchLock", null)]
    [InlineData("Nearby,Nearby?,Entrance", "NorthOnly,Wait,ReturnToEntrance,Wait,ReturnToEntrance,PitchLock", null)]
    [InlineData("Nearby,Nearby?,Nearby?", "NorthOnly,Wait,ReturnToEntrance,Wait,ReturnToEntrance", "RescueFailed:Nearby:test")]
    [InlineData("Nearby,Cooling", "NorthOnly,Wait,ReturnToEntrance", "RescueCooling:test")]
    [InlineData("Cooling", "NorthOnly", "RescueCooling:test")]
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
