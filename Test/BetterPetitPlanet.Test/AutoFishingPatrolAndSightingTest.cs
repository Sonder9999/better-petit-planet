using System;
using System.Linq;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class AutoFishingPatrolAndSightingTest
{
    [Fact]
    public void SightingWindow_LowFpsConfirmation_ConfirmsWhenSpanHitRateAndSpreadMeetThresholds()
    {
        var window = new FishingSightingWindow(
            windowMs: 1000,
            minSpanMs: 400,
            minHitSamples: 2,
            minHitRate: 0.50,
            maxSpread1080p: 150.0,
            patrolPauseWindowMs: 500);

        // First hit at t=100ms: only 1 sample -> not confirmed
        window.Record(100, new FishingPoint2f(0.50f, 0.45f));
        Assert.False(window.IsConfirmed(100));

        // Second hit at t=300ms (span=200ms < 400ms): not confirmed yet
        window.Record(300, new FishingPoint2f(0.51f, 0.46f));
        Assert.False(window.IsConfirmed(300));

        // One missed frame at t=450ms (hit rate still 2/3 = 66.7%)
        window.Record(450, null);
        Assert.False(window.IsConfirmed(450));

        // Third hit at t=550ms (low-FPS stream: 3 hits / 4 samples = 75%, span = 450ms >= 400ms, spread < 40px)
        window.Record(550, new FishingPoint2f(0.52f, 0.46f));
        var eval = window.Evaluate(550);
        Assert.True(eval.IsConfirmed);
        Assert.True(eval.HitSpanMs >= 400);
        Assert.True(eval.HitRate >= 0.50);
        Assert.NotNull(eval.ConsensusNorm);
    }

    [Fact]
    public void SightingWindow_HighSpatialSpread_RejectsJumpingNoise()
    {
        var window = new FishingSightingWindow(
            windowMs: 1000,
            minSpanMs: 400,
            minHitSamples: 2,
            minHitRate: 0.50,
            maxSpread1080p: 150.0);

        // Two hits 500ms apart, but separated by 0.20 * 1920 = 384px (> 150px spread limit)
        window.Record(100, new FishingPoint2f(0.30f, 0.45f));
        window.Record(600, new FishingPoint2f(0.50f, 0.45f));

        var eval = window.Evaluate(600);
        Assert.False(eval.IsConfirmed);
        Assert.False(eval.ShouldPausePatrol);
        Assert.True(eval.SpreadX1080p > 150.0);
    }

    [Fact]
    public void SightingWindow_PatrolPauseAndAutoResume_PausesInShortWindowAndResumesAfterSlideOut()
    {
        var window = new FishingSightingWindow(
            windowMs: 1000,
            minSpanMs: 400,
            minHitSamples: 2,
            minHitRate: 0.50,
            maxSpread1080p: 150.0,
            patrolPauseWindowMs: 500);

        // Two hits 100ms apart: not yet confirmed (<400ms span), but pauses patrol immediately
        window.Record(100, new FishingPoint2f(0.50f, 0.45f));
        window.Record(200, new FishingPoint2f(0.505f, 0.455f));
        var mid = window.Evaluate(200);
        Assert.False(mid.IsConfirmed);
        Assert.True(mid.ShouldPausePatrol);

        // Target disappears and slides out of the 500ms patrol pause window -> patrol resumes
        window.Record(550, null);
        window.Record(750, null);
        var after = window.Evaluate(750);
        Assert.False(after.IsConfirmed);
        Assert.False(after.ShouldPausePatrol);
    }

    [Fact]
    public void ReelAssistEngine_TimeBasedSighting_PausesPatrolThenEntersAimingAfter400ms()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            UseTimeBasedSighting = true,
            SightingWindowMs = 1000,
            SightingMinSpanMs = 400,
            SightingMinHitSamples = 2,
            SightingMinHitRate = 0.50,
            SightingMaxSpread1080p = 150.0,
            PatrolPauseWindowMs = 500
        });

        var shadow = new ShadowResult(
            ShadowType.SingleShadow,
            new FishingPoint2f(960f, 500f),
            Candidates: [new ShadowCandidate(ShadowType.SingleShadow, new FishingPoint2f(960f, 500f), 20_000, 350)]);

        var baseObs = new FishingFrameObservation(
            TimestampMs: 100,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.FishingRod, 0.94, TabVisible: true, HasFishingActionUi: true),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(),
            Tension: new TensionResult(),
            Shadow: shadow);

        engine.Step(baseObs with { TimestampMs = 100 });
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);

        engine.Step(baseObs with { TimestampMs = 220 });
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.True(engine.ShouldPausePatrol);

        var enterAimCmds = engine.Step(baseObs with { TimestampMs = 520 });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.True(engine.IsHoldingAim);
        Assert.Contains(enterAimCmds.OfType<FishingMouseButtonCommand>(), c => c.Pressed);
    }

    [Fact]
    public void ReelAssistEngine_DragShadowLoss_WithinGraceResumesAndWithin1Point5xReleasesToCast()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            ShadowConfirmFrames = 1,
            DragShadowLossGraceMs = 1500,
            ArrivalDistanceThresholdNorm = 0.045, // 1.5x = 0.0675
            OutOfRangeTimeoutMs = 4000,
            AimingTimeoutMs = 6000,
            CastFlightGraceMs = 250
        });

        var targetShadow = new ShadowResult(
            ShadowType.SingleShadow,
            new FishingPoint2f(960f, 540f), // norm (0.50, 0.50)
            Candidates: [new ShadowCandidate(ShadowType.SingleShadow, new FishingPoint2f(960f, 540f), 20_000, 350)]);

        var rodIdle = new FishingFrameObservation(
            TimestampMs: 100,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.FishingRod, 0.94, TabVisible: true, HasFishingActionUi: true),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(),
            Tension: new TensionResult(),
            Shadow: targetShadow);

        // Enter Aiming
        engine.Step(rodIdle);
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Bobber dashed ring approaches within 0.05 norm distance (<= 1.5 * 0.045 = 0.0675) while shadow disappears
        var lostCloseObs = rodIdle with
        {
            CurrentTool = new CurrentToolResult(FishingToolType.FishingRod, 0.90, TabVisible: false, HasFishingActionUi: true),
            Shadow = new ShadowResult(),
            AimRing = new AimRingResult(AimRingState.DashedNotLocked, 0, 14, new Rect(920, 500, 120, 80), new FishingPoint2f(0.53f, 0.52f))
        };

        // At +0ms and +900ms (< 1500ms grace): stays in Aiming holding LMB
        engine.Step(lostCloseObs with { TimestampMs = 200 });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.True(engine.IsHoldingAim);

        engine.Step(lostCloseObs with { TimestampMs = 1100 });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.True(engine.IsHoldingAim);

        // Shadow briefly reappears at +1200ms -> resets grace timer
        engine.Step(lostCloseObs with { TimestampMs = 1200, Shadow = targetShadow });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Shadow disappears again at 1400ms and stays lost past 1500ms grace (at 2950ms) ->
        // since dist(0.53,0.52 vs 0.50,0.50) = 0.036 <= 0.0675, releases LMB and enters Casting
        engine.Step(lostCloseObs with { TimestampMs = 1400 });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        var releaseCmds = engine.Step(lostCloseObs with { TimestampMs = 2950 });
        Assert.Equal(FishingAssistStage.Casting, engine.Stage);
        Assert.False(engine.IsHoldingAim);
        Assert.Contains(releaseCmds.OfType<FishingMouseButtonCommand>(), c => !c.Pressed);
    }

    [Fact]
    public void ReelAssistEngine_DragShadowLoss_FarFromLastShadowAbortsCleanlyOnTimeout()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            ShadowConfirmFrames = 1,
            DragShadowLossGraceMs = 1500,
            ArrivalDistanceThresholdNorm = 0.045, // 1.5x = 0.0675
            OutOfRangeTimeoutMs = 4000,
            AimingTimeoutMs = 6000
        });

        var targetShadow = new ShadowResult(
            ShadowType.SingleShadow,
            new FishingPoint2f(960f, 540f), // norm (0.50, 0.50)
            Candidates: [new ShadowCandidate(ShadowType.SingleShadow, new FishingPoint2f(960f, 540f), 20_000, 350)]);

        var rodIdle = new FishingFrameObservation(
            TimestampMs: 100,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.FishingRod, 0.94, TabVisible: true, HasFishingActionUi: true),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(),
            Tension: new TensionResult(),
            Shadow: targetShadow);

        engine.Step(rodIdle);
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Bobber is far away at (0.72, 0.50), dist = 0.22 >> 0.0675
        var lostFarObs = rodIdle with
        {
            CurrentTool = new CurrentToolResult(FishingToolType.FishingRod, 0.90, TabVisible: false, HasFishingActionUi: true),
            Shadow = new ShadowResult(),
            AimRing = new AimRingResult(AimRingState.DashedNotLocked, 0, 14, new Rect(1320, 500, 120, 80), new FishingPoint2f(0.72f, 0.50f))
        };

        engine.Step(lostFarObs with { TimestampMs = 200 });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Past 1500ms grace -> aborts to Cancelling instead of casting
        engine.Step(lostFarObs with { TimestampMs = 1750 });
        Assert.Equal(FishingAssistStage.Cancelling, engine.Stage);
    }

    [Fact]
    public void CoastlinePatrol_SyntheticSeaBeachMask_FitsSlopeDistanceAndSteersPurePursuit()
    {
        // Synthetic 640x360 semantic mask (scaled 3x to 1920x1080):
        // Sea (1) on left, Beach (2) on right, with linear boundary x1080 = 0.25 * y1080 + 550
        using var mask = new Mat(360, 640, MatType.CV_8UC1, Scalar.All(CoastlinePatrolController.MaskOther));
        for (int y = 0; y < 360; y++)
        {
            double y1080 = y * 3.0;
            double boundaryX1080 = 0.25 * y1080 + 550.0;
            int bx = (int)Math.Round(boundaryX1080 / 3.0);
            for (int x = 0; x < 640; x++)
            {
                mask.Set(y, x, x < bx ? CoastlinePatrolController.MaskSea : CoastlinePatrolController.MaskBeach);
            }
        }

        using var patrol = new CoastlinePatrolController(FishingPatrolDirection.Auto);
        var decision = patrol.Step(bgrFrame: null, nowMs: 100, externalMask: mask);

        Assert.True(decision.Analysis.HasCoastline);
        Assert.Equal(-1, decision.Analysis.DetectedOceanSide);
        Assert.Equal(-1, decision.OceanSide);
        Assert.InRange(decision.Analysis.SlopeDxDy, 0.20, 0.30);
        // At feet y=760: boundaryX1080 = 0.25*760 + 550 = 740 -> signed shore distance = 960 - 740 = 220px
        Assert.InRange(decision.Analysis.SignedShoreDistance1080p, 200.0, 240.0);
        Assert.Contains("W", decision.MoveKeys);
        // Positive slope + slightly inland (220 > 180) with sea on left -> steers left (negative yaw)
        Assert.True(decision.YawDeltaPx < 0);
    }

    [Fact]
    public void CoastlinePatrol_DockObstacleAhead_Triggers180TurnaroundAndFlipsOceanSide()
    {
        using var mask = new Mat(360, 640, MatType.CV_8UC1, Scalar.All(CoastlinePatrolController.MaskBeach));
        // Sea on left
        mask[new Rect(0, 0, 260, 360)].SetTo(Scalar.All(CoastlinePatrolController.MaskSea));

        using var patrol = new CoastlinePatrolController(FishingPatrolDirection.Left);
        var normal = patrol.Step(bgrFrame: null, nowMs: 100, externalMask: mask);
        Assert.Equal(-1, normal.OceanSide);
        Assert.Equal(0, patrol.TurnaroundCount);

        // Place a dock obstacle (label=4) in forward corridor
        mask[new Rect(230, 120, 180, 120)].SetTo(Scalar.All(CoastlinePatrolController.MaskDock));
        var turn = patrol.Step(bgrFrame: null, nowMs: 250, externalMask: mask);

        Assert.Equal(PatrolMoveAction.TurnAround180, turn.Action);
        Assert.True(turn.DidFlipOceanSide);
        Assert.Equal(1, turn.OceanSide); // Flipped from Left (-1) to Right (+1)
        Assert.Equal(1, patrol.TurnaroundCount);
        Assert.Empty(turn.MoveKeys);
        Assert.NotEqual(0, turn.YawDeltaPx);
    }

    [Fact]
    public void WhiteLinePatrol_FollowsWhiteArcAndMapsAngleToWasdKeys()
    {
        // Synthetic 640x360 white mask; character center at (320, 259)
        using var mask = new Mat(360, 640, MatType.CV_8UC1, Scalar.All(0));
        // Draw a white decal patch ahead-right (~40 deg clockwise from straight up)
        Cv2.Circle(mask, new Point(385, 180), 14, Scalar.All(255), -1);

        var patrol = new WhiteLinePatrolController();
        var decision = patrol.Step(bgrFrame: null, nowMs: 100, externalWhiteMask: mask);

        Assert.True(decision.Analysis.HasLine);
        Assert.InRange(decision.Analysis.HeadingAngleDeg, 25.0, 55.0);
        Assert.Equal(new[] { "W", "D" }, decision.MoveKeys);
        Assert.True(decision.YawDeltaPx > 0);
    }

    [Fact]
    public void WhiteLinePatrol_LostLineExpandsRadiusAndSafeStopsAt7Seconds()
    {
        using var emptyMask = new Mat(360, 640, MatType.CV_8UC1, Scalar.All(0));
        var patrol = new WhiteLinePatrolController(
            baseOuterRadius1080p: 500.0,
            maxOuterRadius1080p: 740.0,
            expandStep1080p: 60.0,
            lostLineTimeoutMs: 7000);

        var d1 = patrol.Step(bgrFrame: null, nowMs: 1000, externalWhiteMask: emptyMask);
        Assert.Equal(PatrolMoveAction.SearchSpin, d1.Action);
        Assert.Equal(560.0, d1.CurrentOuterRadius1080p);
        Assert.Empty(d1.MoveKeys);
        Assert.NotEqual(0, d1.YawDeltaPx);

        var d2 = patrol.Step(bgrFrame: null, nowMs: 3000, externalWhiteMask: emptyMask);
        Assert.Equal(PatrolMoveAction.SearchSpin, d2.Action);
        Assert.Equal(620.0, d2.CurrentOuterRadius1080p);

        // At 7000ms elapsed (nowMs = 8000): safe stop timeout with zero movement and zero yaw
        var dTimeout = patrol.Step(bgrFrame: null, nowMs: 8000, externalWhiteMask: emptyMask);
        Assert.Equal(PatrolMoveAction.SafeStopTimeout, dTimeout.Action);
        Assert.Empty(dTimeout.MoveKeys);
        Assert.Equal(0, dTimeout.YawDeltaPx);
        Assert.True(dTimeout.LostElapsedMs >= 7000);
    }

    [Fact]
    public void CatchSessionTracker_DetectsCelebrationBubbleAndClassifiesRarityVisually()
    {
        // Verify visual rarity classification on synthetic BGR badge patches (zero hardcoded wordlists)
        using var goldPatch = new Mat(40, 40, MatType.CV_8UC3, new Scalar(20, 200, 245)); // Gold BGR
        using var purplePatch = new Mat(40, 40, MatType.CV_8UC3, new Scalar(220, 60, 175)); // Purple BGR
        using var radiantPatch = new Mat(40, 40, MatType.CV_8UC3, new Scalar(20, 200, 245));
        radiantPatch[new Rect(0, 0, 20, 20)].SetTo(new Scalar(235, 220, 30)); // Cyan
        radiantPatch[new Rect(20, 0, 20, 20)].SetTo(new Scalar(180, 60, 240)); // Pink/Magenta
        radiantPatch[new Rect(0, 20, 20, 20)].SetTo(new Scalar(220, 60, 175)); // Purple

        Assert.Equal(FishingCatchRarity.Gold, FishingCatchSessionTracker.ClassifyRarityFromPatch(goldPatch));
        Assert.Equal(FishingCatchRarity.Purple, FishingCatchSessionTracker.ClassifyRarityFromPatch(purplePatch));
        Assert.Equal(FishingCatchRarity.Radiant, FishingCatchSessionTracker.ClassifyRarityFromPatch(radiantPatch));

        // Verify celebration bubble skip only triggers during Settling when HUD is hidden
        using var frame = new Mat(360, 640, MatType.CV_8UC3, new Scalar(40, 60, 80));
        var bubbleRect = FishingCatchSessionTracker.CelebrationBubbleRoi.ToPixelRect(640, 360).ToCvRect();
        frame[bubbleRect].SetTo(new Scalar(235, 245, 250)); // Bright cream dialogue card
        Cv2.Rectangle(frame, new Rect(bubbleRect.X + 20, bubbleRect.Y + 14, 160, 10), new Scalar(30, 30, 30), -1);

        var tracker = new FishingCatchSessionTracker();
        var hiddenHud = new CurrentToolResult(FishingToolType.Unknown, 0.0, TabVisible: false, HasFishingActionUi: false);
        var noTension = new TensionResult();

        Assert.False(tracker.ShouldSkipCelebrationBubble(frame, FishingAssistStage.WaitingBite, hiddenHud, noTension, 1000));
        Assert.True(tracker.ShouldSkipCelebrationBubble(frame, FishingAssistStage.Settling, hiddenHud, noTension, 1000));
        Assert.Equal(1, tracker.Snapshot.SkippedBubbles);
    }
}
