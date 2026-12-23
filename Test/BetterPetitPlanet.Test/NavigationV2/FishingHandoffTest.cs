using System.Text.Json;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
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

    [Theory]
    [InlineData(0, 10, 7)]
    [InlineData(90, 13, 10)]
    [InlineData(180, 10, 13)]
    [InlineData(270, 7, 10)]
    public void InlandSelectionKeepsOnlyShadowsOnCurrentBank(int yaw, int col, int row)
    {
        var stop = Stop(10, yaw) with { Covered = [new(col, row, 0)] };
        var pose = default(TwinState) with { Col = 10, Row = 10, CameraYawDeg = yaw };
        var engine = new FishingReelAssistEngine(new() { BankPatrol = true })
        {
            StopTargetFilter = (x, y) => LiveFishingStopRunner.InCastWindow(stop, pose, x, y)
        };
        var wrongPool = new ShadowCandidate(ShadowType.SingleShadow, new(424, 231), 1, 100);
        var offBank = wrongPool with { Center = new(650, 375) };
        var near = wrongPool with { Center = new(500, 375) };
        var frame = new FishingFrameObservation(0, 1000, 1000, new(), new(), new(), new(),
            new(Candidates: [wrongPool, offBank, near]));
        Assert.Equal(near.Center, engine.SelectTargetShadow(frame, 0));
        Assert.Null(engine.SelectTargetShadow(frame with { Shadow = new(Candidates: [wrongPool, offBank]) }, 1));
        Assert.Null(engine.SelectTargetShadow(frame with { Shadow = new(Center: wrongPool.Center) }, 2));
    }

    private sealed class Lake(params PatrolStop[] stops) : ILakeCoveragePlanner
    {
        public CoveragePlan Solve(INavGridProvider grid, ObstacleView obstacles, CellId start,
            CastSector sector, CancellationToken ct)
        {
            Assert.Equal(grid.Metadata.Key, obstacles.Map);
            Assert.Equal(Sector, sector with { IsCalibrated = false });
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinuousFishingReachesThirdLapThenStopsOnFood(bool coast)
    {
        var grid = await CoastFixture.LoadAsync();
        await using var session = new CoastSession(grid);
        int count = coast ? CoastFixture.Plan(grid, CoastMode.Fine).Stops.Length : 2;
        var fish = new Fish(session, [.. Enumerable.Repeat(StopResult.NoFish, count * 2), StopResult.OutOfFood]);
        var runner = Runner(session, fish, Stop(8), Stop(9));
        var summary = coast ? await runner.RunCoastAsync(CoastMode.Fine, true, 0, default)
            : await runner.RunInlandAsync(Sector, 0, default);
        Assert.Equal(2, summary.CompletedLoops);
        Assert.True(summary.StoppedOutOfFood);
        Assert.Equal(2 * count + 1, fish.Calls);
    }

    [Fact]
    public async Task ContinuousViewRechecksDistantBankOnceAndContinuesNextLap()
    {
        await using var session = new CoastSession(await CoastFixture.LoadAsync()) { SupportsViewTravel = true };
        var fish = new Fish(session, StopResult.BankTooFar, StopResult.BankTooFar,
            StopResult.Caught, StopResult.OutOfFood);
        var summary = await Runner(session, fish, Stop(8), Stop(9))
            .RunInlandAsync(Sector with { IsCalibrated = true }, 0, default);
        Assert.Equal(new[] { 8, 8, 9, 8 }, session.Singles.Select(g => g.Cell.Col));
        Assert.Equal(1, summary.CompletedLoops);
        Assert.Equal(1, summary.RejectedCount);
        Assert.Equal(1, summary.CaughtCount);
        Assert.True(summary.StoppedOutOfFood);
    }

    [Theory]
    [InlineData(1080)]
    [InlineData(1440)]
    public void DistinguishesDistantAndCloseBankWithoutRejectingBlankFrame(int height)
    {
        using var frame = new Mat(height, height * 16 / 9, MatType.CV_8UC3, new Scalar(95, 82, 17));
        Assert.False(LiveFishingStopRunner.DistantBank(frame));
        void Pond(double edge) => Cv2.Rectangle(frame, new Rect(frame.Width / 3, 0,
            frame.Width / 3, (int)(edge * height)), new Scalar(84, 79, 35), -1);
        Pond(.31);
        Assert.True(LiveFishingStopRunner.DistantBank(frame));
        Pond(.47);
        Assert.False(LiveFishingStopRunner.DistantBank(frame));
        Pond(.56);
        Assert.False(LiveFishingStopRunner.DistantBank(frame));
    }

    [Fact]
    public void MeasureCoastWaterlineSeparatesFarShoreFlushShoreAndSnowLand()
    {
        // Far shore: ocean blue only in top 12% of frame, green shoal grass below.
        using var far = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(130, 174, 120));
        Cv2.Rectangle(far, new Rect(0, 0, 1920, 130), new Scalar(135, 98, 55), -1);
        var (farEdge, farTop) = LiveFishingStopRunner.MeasureCoastWaterline(far);
        Assert.True(farEdge < 0.20, $"Expected far shore edge < 0.20, got {farEdge:F2}");
        Assert.True(farTop >= 0.15, $"Expected top ocean visible >= 0.15, got {farTop:F2}");

        // Flush shore: ocean fills top 46% of frame.
        using var flush = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(130, 174, 120));
        Cv2.Rectangle(flush, new Rect(0, 0, 1920, 500), new Scalar(125, 89, 50), -1);
        var (flushEdge, _) = LiveFishingStopRunner.MeasureCoastWaterline(flush);
        Assert.True(flushEdge >= 0.42, $"Expected flush shore edge >= 0.42, got {flushEdge:F2}");

        // Pure snow land: pale blue-white snow must not false-trigger as ocean.
        using var snow = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(235, 225, 210));
        var (snowEdge, snowTop) = LiveFishingStopRunner.MeasureCoastWaterline(snow);
        Assert.Equal(0, snowEdge);
        Assert.True(snowTop < 0.05);
    }

    [Fact]
    public void GridInCastWindowAllowsWideSamePondAndBlocksCrossDikePond()
    {
        var spec = new GridSpec(30, 30, 0.6, 0.6, 0);
        var meta = new MapMetadata(new("test", "1"), spec, null, null, [], false, false);
        var cells = new List<NavCell>();
        for (int r = 0; r < 30; r++)
        for (int c = 0; c < 30; c++)
        {
            // Pond 1: rows 8..13, cols 6..12; dry dike at rows 14..15; Pond 2: rows 16..20, cols 6..12
            if (c is >= 6 and <= 12 && r is >= 8 and <= 13)
                cells.Add(new(new(c, r, 0), 0, Region.Water, Surface.Blocked, 0, 0, 1, 0, 0));
            else if (c is >= 6 and <= 12 && r is >= 16 and <= 20)
                cells.Add(new(new(c, r, 0), 0, Region.Water, Surface.Blocked, 0, 0, 2, 0, 0));
            else
                cells.Add(new(new(c, r, 0), 0, Region.OpenArea, Surface.Clear, 1, 0, null, null, null));
        }
        var grid = GridEdgeBuilder.Build(meta, cells, []);
        var stop = new PatrolStop(new(new(9, 14, 0), 0.7, false, null), 0, 1, [new(9, 11, 0)], ViewYawDeg: 0);
        var pose = default(TwinState) with { Col = 9, Row = 14, Layer = 0, CameraYawDeg = 0 };

        // Same-pond shadows (near edge and off-center) are accepted.
        Assert.True(LiveFishingStopRunner.InCastWindow(stop, pose, 0.50, 0.38, grid));
        Assert.True(LiveFishingStopRunner.InCastWindow(stop, pose, 0.70, 0.44, grid));
        Assert.True(LiveFishingStopRunner.InCastWindow(stop, pose, 0.45, 0.52, grid));

        // Shadow across dry dike in Pond 2 when standing at row 16 facing north across dike rows 14..15.
        var farPose = default(TwinState) with { Col = 9, Row = 16, Layer = 0, CameraYawDeg = 0 };
        Assert.False(LiveFishingStopRunner.InCastWindow(stop, farPose, 0.50, 0.25, grid));
    }

    [Fact]
    public void GridInCastWindowStrictlyIsolatesAdjacentSideBySidePonds()
    {
        var spec = new GridSpec(30, 30, 0.6, 0.6, 0);
        var meta = new MapMetadata(new("test", "1"), spec, null, null, [], false, false);
        var cells = new List<NavCell>();
        for (int r = 0; r < 30; r++)
        for (int c = 0; c < 30; c++)
        {
            // Left Pond 1: cols 5..10, rows 8..13; 1-cell vertical dike at col 11; Right Pond 2: cols 12..17, rows 8..13
            if (c is >= 5 and <= 10 && r is >= 8 and <= 13)
                cells.Add(new(new(c, r, 0), 0, Region.Water, Surface.Blocked, 0, 0, 1, 0, 0));
            else if (c is >= 12 and <= 17 && r is >= 8 and <= 13)
                cells.Add(new(new(c, r, 0), 0, Region.Water, Surface.Blocked, 0, 0, 2, 0, 0));
            else
                cells.Add(new(new(c, r, 0), 0, Region.OpenArea, Surface.Clear, 1, 0, null, null, null));
        }
        var grid = GridEdgeBuilder.Build(meta, cells, []);
        // Standing on south bank of Left Pond 1 near its eastern edge (col 10, row 14) facing north.
        var stop = new PatrolStop(new(new(10, 14, 0), 0.7, false, null), 0, 1, [new(9, 11, 0)], ViewYawDeg: 0);
        var pose = default(TwinState) with { Col = 10, Row = 14, Layer = 0, CameraYawDeg = 0 };

        // Fish directly ahead / slightly left inside Pond 1 is accepted.
        Assert.True(LiveFishingStopRunner.InCastWindow(stop, pose, 0.45, 0.38, grid));
        // Fish to the right across the 1-cell dike inside Pond 2 is strictly rejected.
        Assert.False(LiveFishingStopRunner.InCastWindow(stop, pose, 0.72, 0.38, grid));
        Assert.False(LiveFishingStopRunner.InCastWindow(stop, pose, 0.80, 0.40, grid));
    }

    [Fact]
    public void GridInCastWindowAllowsDiagonalSamePondCastWhenOtherPondIsBehindAngler()
    {
        var spec = new GridSpec(30, 30, 0.6, 0.6, 0);
        var meta = new MapMetadata(new("test", "1"), spec, null, null, [], false, false);
        var cells = new List<NavCell>();
        for (int r = 0; r < 30; r++)
        for (int c = 0; c < 30; c++)
        {
            // Target Pond 13: cols 10..14, rows 8..12; 1-cell rim at row 13; standing bank at row 14;
            // Behind-back Pond 17: cols 10..14, rows 16..20 (2 cells behind angler).
            if (c is >= 10 and <= 14 && r is >= 8 and <= 12)
                cells.Add(new(new(c, r, 0), 0, Region.Water, Surface.Blocked, 0, 0, 13, 0, 0));
            else if (c is >= 10 and <= 14 && r is >= 16 and <= 20)
                cells.Add(new(new(c, r, 0), 0, Region.Water, Surface.Blocked, 0, 0, 17, 0, 0));
            else if (c is >= 10 and <= 14 && r == 13)
                cells.Add(new(new(c, r, 0), 0, Region.OpenArea, Surface.Blocked, 0, 0, null, null, null));
            else
                cells.Add(new(new(c, r, 0), 0, Region.OpenArea, Surface.Clear, 1, 0, null, null, null));
        }
        var grid = GridEdgeBuilder.Build(meta, cells, []);
        var stop = new PatrolStop(new(new(12, 14, 0), 0.7, false, null), 0, 13, [new(12, 11, 0)], ViewYawDeg: 0);
        var pose = default(TwinState) with { Col = 11.90, Row = 13.95, Layer = 0, CameraYawDeg = 0 };

        // Diagonal corner shadow (0.63, 0.46) lands squarely inside Pond 13 and must not be rejected by Pond 17 behind the angler.
        Assert.True(LiveFishingStopRunner.InCastWindow(stop, pose, 0.60, 0.47, grid));
        Assert.True(LiveFishingStopRunner.InCastWindow(stop, pose, 0.63, 0.46, grid));
    }

    [Fact]
    public void ElevationParallaxCompensatesLayer2WithoutShiftingLayer0()
    {
        var spec = new GridSpec(20, 20, 0.6, 0.6, 0);
        var meta = new MapMetadata(new("test", "1"), spec, null, null, [], true, false);
        var cells = new List<NavCell>();
        for (int r = 0; r < 20; r++)
        for (int c = 0; c < 20; c++)
        {
            int layer = r <= 12 ? 2 : 0;
            cells.Add(new(new(c, r, layer), layer * 0.6, Region.OpenArea, Surface.Clear, 1, 0, null, null, null));
        }
        var grid = GridEdgeBuilder.Build(meta, cells, []);
        using var localizer = new TwoStageMapLocalizer(new Input(), new EmptyFrames(), new(), new(), new(),
            _ => null, (_, _) => null);

        var (pt0, layer0, _) = localizer.ResolveWithElevationParallax(grid, new(10.0, 16.0), false, null);
        Assert.Equal(0, layer0);
        Assert.Equal(16.0, pt0.Row, 3);

        var (pt2, layer2, _) = localizer.ResolveWithElevationParallax(grid, new(10.0, 8.47), false, new(10.0, 10.0));
        Assert.Equal(2, layer2);
        Assert.Equal(8.47 + 2 * TwoStageMapLocalizer.ElevationParallaxCellsPerLayer, pt2.Row, 3);
    }

    [Fact]
    public void SymmetricAtlasPrefersPriorNearPeakOverDistantTwin()
    {
        // Build a synthetic atlas with two identical textured squares separated by 40 cells horizontally.
        int ppc = 16;
        using var atlas = new Mat(40 * ppc, 100 * ppc, MatType.CV_8UC3, new Scalar(40, 80, 40));
        var rng = new Random(42);
        using var patch = new Mat(18 * ppc, 18 * ppc, MatType.CV_8UC3);
        for (int y = 0; y < patch.Rows; y += 8)
        for (int x = 0; x < patch.Cols; x += 8)
            Cv2.Rectangle(patch, new Rect(x, y, 8, 8), new Scalar(rng.Next(20, 220), rng.Next(20, 220), rng.Next(20, 220)), -1);

        patch.CopyTo(new Mat(atlas, new Rect(10 * ppc, 10 * ppc, patch.Cols, patch.Rows)));
        patch.CopyTo(new Mat(atlas, new Rect(60 * ppc, 10 * ppc, patch.Cols, patch.Rows)));

        // Build a live viewport frame cropped around the left twin (centered at col=19, row=19).
        int vw = 640, vh = 360;
        var roi = AtlasRegistration.RegistrationViewRoi;
        var atlasMeta = new Atlas("mem", "mem", ppc, new(0, 0), 0);
        double roiW = (roi.Right - roi.Left) * vw;
        double roiH = (roi.Bottom - roi.Top) * vh;
        // Map the 16x10 cell patch inside the left twin directly into RegistrationViewRoi.
        using var frame = new Mat(vh, vw, MatType.CV_8UC3, new Scalar(40, 80, 40));
        using var crop = new Mat(atlas, new Rect(11 * ppc, 12 * ppc, 16 * ppc, 10 * ppc));
        var dstRect = new Rect((int)(roi.Left * vw), (int)(roi.Top * vh), (int)roiW, (int)roiH);
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(dstRect.Width, dstRect.Height));
        resized.CopyTo(new Mat(frame, dstRect));

        var proj = new MaxZoomProjection(new("test", "1"), vw, vh, "test-sym",
            16 * ppc / (roi.Right - roi.Left), 10 * ppc / (roi.Bottom - roi.Top));
        var anchor = new Uv(0.5, (roi.Top + roi.Bottom) * 0.5);
        var reg = new AtlasRegistration().Register(frame, atlas, atlasMeta, proj, anchor, priorCell: new(19.5, 17.5));
        Assert.InRange(reg.Point.Col, 17.0, 21.0);
        Assert.InRange(reg.Point.Row, 15.0, 19.0);

        // Even when a distant symmetric twin 50 cells away scores MUCH higher than the local twin
        // (e.g. a moving NPC / drifting cloud partially occludes the live viewport over white snow),
        // LongDistance bounded local-window registration (maxPriorRadiusCells=14) must stay locked
        // onto the true local pond near the Digital Twin's prior instead of jumping 50 cells away.
        using var noisyAtlas = atlas.Clone();
        // Partially perturb the left twin in the atlas so the distant right twin scores ~0.15 higher globally
        Cv2.Rectangle(noisyAtlas, new Rect(13 * ppc, 14 * ppc, 5 * ppc, 4 * ppc), new Scalar(235, 240, 238), -1);
        var boundedReg = new AtlasRegistration().Register(
            frame, noisyAtlas, atlasMeta, proj, anchor,
            priorCell: new(20.5, 18.0),
            maxPriorRadiusCells: 14.0);
        Assert.InRange(boundedReg.Point.Col, 17.0, 21.0);
        Assert.InRange(boundedReg.Point.Row, 15.0, 19.0);

        // When the prior is genuinely far from any real match (> 14 cells away in flat snow),
        // bounded local-window registration must reject with WeakTexture so Recovery can run globally.
        Assert.Throws<LocalizationException>(() => new AtlasRegistration().Register(
            frame, noisyAtlas, atlasMeta, proj, anchor,
            priorCell: new(40.0, 20.0),
            maxPriorRadiusCells: 14.0));
    }

    private sealed class EmptyFrames : ICaptureFrameSource
    {
        public ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct) => ValueTask.FromResult<CapturedFrame?>(null);
    }

    [Fact]
    public void OnlyBoundedCatchCardMayOverrideMenuDuringSettlement()
    {
        using var frame = new Mat(540, 960, MatType.CV_8UC3, Scalar.All(10));
        var cream = new Scalar(204, 229, 236);
        frame.SetTo(cream);
        var scene = new SceneStateResult(GameSceneState.MenuOrConfig, .98, false);
        Assert.False(SceneStateDetector.IsCatchCard(frame, scene));
        frame.SetTo(Scalar.All(10));
        Cv2.Rectangle(frame, new Rect(245, 377, 470, 150), cream, -1);
        Cv2.Rectangle(frame, new Rect(366, 431, 200, 10), Scalar.All(10), -1);
        Assert.True(SceneStateDetector.IsCatchCard(frame, scene));
        Assert.False(SceneStateDetector.IsCatchCard(frame, scene with { State = GameSceneState.WorldMap }));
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
    public async Task EmptyFoodToastOverridesZeroAndDoesNotCast()
    {
        var frames = new GuardFrames();
        var guard = new StaminaGuardController(new GameProcessDetector(frames), frames, NullLogger.Instance, null,
            _ => throw new InvalidOperationException("unexpected tap"));
        var live = new LiveFishingStopRunner(stamina: guard, frames: frames,
            readText: _ => "目前 暂无食物", fishRound: _ => Task.FromResult(StopResult.NoFish));
        var stop = Stop(8);
        var arrival = new Arrival(stop.Goal, Fixture.Frame(stop.Goal.Cell), null, 0, true);
        Assert.Equal(StopResult.OutOfFood, await live.FishAsync(arrival, stop, default));
        Assert.Equal(1, frames.Captures);
    }

    [Fact]
    public async Task PersistentZeroBorrowsPatrolLeaseAndStopsAfterOneOwnedTap()
    {
        var frames = new GuardFrames();
        frames.Config.General.AutoEatDelayMs = 30000;
        frames.Config.General.StaminaGuardEnabled = true;
        var process = new GameProcessDetector(frames);
        using var tasks = new GameTaskManager(frames, process, new TaskTriggerDispatcher());
        using var scenes = new AutomationSceneCoordinator(tasks);
        var guard = new StaminaGuardController(process, frames, NullLogger.Instance, scenes,
            _ => throw new InvalidOperationException("unexpected unowned tap"), () => frames.Captures * 750);
        var (session, transport, _, _) = OwnedInputSessionTest.CreateSession();
        await using var input = session;
        var live = new LiveFishingStopRunner(stamina: guard, frames: frames, input: input,
            readText: _ => "没有力气", fishRound: _ => Task.FromResult(StopResult.NoFish));
        var stop = Stop(8);
        var arrival = new Arrival(stop.Goal, Fixture.Frame(stop.Goal.Cell), null, 0, true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        await new AutomationPriorityGate(scenes, "auto-fishing").RunAsync(async token =>
        {
            Assert.Equal(StopResult.OutOfFood, await live.FishAsync(arrival, stop, token));
            Assert.Equal(2, transport.KeyBatches.Count);
            var press = Assert.Single(transport.KeyBatches[0]);
            Assert.Equal(0x2C, press.Scancode); // Z
            Assert.True(press.IsDown);
            Assert.False(Assert.Single(transport.KeyBatches[1]).IsDown);
            Assert.Equal((0, 0, 0), (input.OwnedKeysCount, input.OwnedButtonsCount, input.InFlightCount));
            Assert.False(input.ReleaseFault);
            Assert.InRange(frames.Captures, 9, 12);
            Assert.Equal("auto-fishing", scenes.ActiveTriggerSceneId);
        }, timeout.Token);
        Assert.Null(scenes.ActiveTriggerSceneId);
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
