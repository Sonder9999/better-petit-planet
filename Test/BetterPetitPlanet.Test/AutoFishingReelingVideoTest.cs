using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common.Yolo;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class AutoFishingReelingVideoTest
{
    [Fact]
    public void DriftRequiresFourFreshDistantSamplesAndResetsForApproachingFish()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
            { AutoCastEnabled = true, ShadowConfirmFrames = 1, CastFlightGraceMs = 300, WaitBiteTimeoutMs = 16000 });
        var idle = new FishingFrameObservation(100, 1920, 1080,
            new CurrentToolResult(FishingToolType.FishingRod, .92, TabVisible: true), new ToolWheelResult(),
            new BiteResult(), new TensionResult(), new ShadowResult(ShadowType.SingleShadow, new FishingPoint2f(960, 500)));
        engine.Step(idle);
        var aim = idle with { TimestampMs = 200, CurrentTool = new CurrentToolResult(),
            AimRing = new AimRingResult(AimRingState.SolidLocked, 420, 0, default, new FishingPoint2f(.5f, .47f)) };
        engine.Step(aim);
        engine.Step(aim with { TimestampMs = 260 });
        var wait = aim with { TimestampMs = 570, AimRing = default,
            CurrentTool = new CurrentToolResult(FishingToolType.FishingRod, HasFishingActionUi: true) };
        engine.Step(wait);
        Assert.Equal(FishingAssistStage.WaitingBite, engine.Stage);
        void Sample(long now, float? x = 1400, long? sampled = null) => engine.Step(wait with
        {
            TimestampMs = now, Shadow = new ShadowResult(Center: x.HasValue ? new FishingPoint2f(x.Value, 500) : null)
                { SampledAtMs = sampled ?? now }
        });
        foreach (long ms in new[] { 6000, 6400, 6800, 7200 }) Sample(ms);
        Assert.Equal(FishingAssistStage.WaitingBite, engine.Stage);
        foreach (long ms in new[] { 9100, 9500, 9900, 10300 }) Sample(ms, 1190); // ~0.12 from landing
        Assert.Equal(FishingAssistStage.WaitingBite, engine.Stage);
        Sample(10700);
        Sample(11100);
        Sample(11500);
        Sample(11900, 1310); // still distant but approaching
        Assert.Equal(FishingAssistStage.WaitingBite, engine.Stage);
        Sample(12300);
        Sample(12700, null);
        Sample(13100);
        Sample(13200, sampled: 13100);
        Sample(13500);
        Sample(13900);
        Assert.Equal(FishingAssistStage.WaitingBite, engine.Stage);
        Sample(14300);
        Assert.Equal(FishingAssistStage.Settling, engine.Stage);
    }

    [Fact]
    public void ReelWheelAcceptsBrightBeachAndRejectsOverexposure()
    {
        using var detector = new FishingTensionDetector();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var button = FishingBiteDetector.BiteButtonRoi.CropView(frame, out _);
        Assert.Equal(129 * 128, button.Total());
        Cv2.Rectangle(button, new Rect(0, 0, 95, 10), Scalar.White, -1);
        Assert.False(detector.Detect(frame).IsReelIconPresent);
        Cv2.Rectangle(button, new Rect(0, 0, 100, 72), Scalar.White, -1);
        var result = detector.Detect(frame);
        Assert.Equal(7200, result.WheelWhitePx1080p);
        Assert.True(result.IsReelIconPresent);
        button.SetTo(Scalar.White);
        Assert.Equal(LineDetectionFailure.MissingWheel, detector.Detect(frame).Failure);
    }

    [Theory]
    [InlineData(4583, 1)]
    [InlineData(4570, 1)]
    [InlineData(9000, 0)]
    public void DirectHookRequiresTimelyTabRecoveryAndCountsOnlyOnce(int recoveryMs, int expected)
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions());
        var wait = new FishingFrameObservation(0, 1920, 1080,
            new CurrentToolResult(FishingToolType.FishingRod, HasFishingActionUi: true),
            new ToolWheelResult(), new BiteResult(), new TensionResult());
        engine.Step(wait);
        engine.Step(wait with { TimestampMs = 100, Bite = new BiteResult(IsBiting: true) });
        Assert.Equal(FishingAssistStage.Hooking, engine.Stage);
        engine.Step(wait with { TimestampMs = 1710 });
        Assert.Equal(FishingAssistStage.Settling, engine.Stage);
        engine.Step(wait with { TimestampMs = 4220 });
        Assert.Equal(0, engine.CompletedRounds);
        var recovered = wait with { TimestampMs = 100 + recoveryMs, CurrentTool = wait.CurrentTool with { TabVisible = true } };
        engine.Step(recovered);
        engine.Step(recovered with { TimestampMs = 200 + recoveryMs });
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.Equal(expected, engine.CompletedRounds);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void SettlingCannotDuplicateReelingOrCountInterruptedHook(bool reel, int expected)
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions());
        var wait = new FishingFrameObservation(0, 1920, 1080,
            new CurrentToolResult(FishingToolType.FishingRod, HasFishingActionUi: true),
            new ToolWheelResult(), new BiteResult(), new TensionResult());
        engine.Step(wait);
        engine.Step(wait with { TimestampMs = 100, Bite = new BiteResult(IsBiting: true) });
        Assert.Equal(FishingAssistStage.Hooking, engine.Stage);
        var idle = wait with { CurrentTool = new CurrentToolResult(FishingToolType.FishingRod, TabVisible: true) };
        if (reel)
        {
            engine.Step(wait with { TimestampMs = 200, Tension = new TensionResult(IsReelIconPresent: true, HasLineEvidence: true) });
            Assert.Equal(FishingAssistStage.Reeling, engine.Stage);
            engine.Step(idle with { TimestampMs = 1700 });
        }
        else engine.Step(wait with { TimestampMs = 1700 });
        Assert.Equal(FishingAssistStage.Settling, engine.Stage);
        engine.Step(idle with { TimestampMs = 1800, ToolWheel = new ToolWheelResult(IsOpen: !reel) });
        engine.Step(idle with { TimestampMs = 2000 });
        Assert.Equal(expected, engine.CompletedRounds);
    }

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 210, true)]
    [InlineData(true, 900, false)]
    [InlineData(false, 210, false)]
    public void BankRejectionLeavesStopOnlyAfterAutomaticCastReturnsEarly(bool bank, int delay, bool rejected)
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
            { BankPatrol = bank, AutoCastEnabled = true, ShadowConfirmFrames = 1, CastFlightGraceMs = 300 });
        var idle = new FishingFrameObservation(100, 1920, 1080,
            new CurrentToolResult(FishingToolType.FishingRod, .92, TabVisible: true), new ToolWheelResult(),
            new BiteResult(), new TensionResult(), new ShadowResult(ShadowType.SingleShadow, new FishingPoint2f(960, 500)));
        engine.Step(idle);
        var aim = idle with { TimestampMs = 200, CurrentTool = new CurrentToolResult(),
            AimRing = new AimRingResult(AimRingState.SolidLocked, 420, 0, default, new FishingPoint2f(.5f, .47f)) };
        engine.Step(aim);
        engine.Step(aim with { TimestampMs = 260 });
        Assert.Equal(FishingAssistStage.Casting, engine.Stage);
        if (delay > 0) engine.Step(aim with { TimestampMs = 570, AimRing = default });
        engine.Step(idle with { TimestampMs = 570 + delay });
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.Equal(rejected, engine.BankCastRejected);
        Assert.Equal(0, engine.CompletedRounds);
        Assert.Equal(rejected ? FishingPatrolStopDecision.NextStop : FishingPatrolStopDecision.Continue,
            FishingPatrolStopPolicy.Evaluate(engine.Stage, 0, 2, 8, 60, confirmingTarget: true, bankCastRejected: engine.BankCastRejected));
        engine.Reset();
        Assert.False(engine.BankCastRejected);
    }

    [Fact]
    public void EarlyRedGraceCannotRestartAfterAOneFrameDropout()
    {
        var controller = new FishingTensionController(new FishingControlOptions { StartupHoldMs = 900 });
        controller.Step(TensionLevel.WhiteSafe, 0);
        controller.Step(TensionLevel.RedDanger, 20);
        Assert.False(controller.InStartupHold(20));
        Assert.Equal(TensionPhase.RedPush, controller.Phase);
        controller.Step(TensionLevel.WhiteSafe, 50);
        Assert.False(controller.IsHolding);
        controller.Step(TensionLevel.RedDanger, 85);
        Assert.True(controller.InRedRecovery);
        controller.Step(TensionLevel.RedDanger, 145);
        Assert.True(controller.IsHolding);
        controller.Step(TensionLevel.None, 150);
        Assert.False(controller.IsHolding);
        Assert.True(controller.InRedRecovery);
        controller.Step(TensionLevel.WhiteSafe, 160);
        Assert.True(controller.InRedRecovery);
        controller.Step(TensionLevel.WhiteSafe, 180);
        Assert.False(controller.InRedRecovery);
    }

    [Fact]
    public void CaptureFailureReleasesWithoutCountingOrExitingTheRound()
    {
        var engine = new FishingReelAssistEngine();
        var reel = new FishingFrameObservation(0, 1920, 1080, new(), new(), new(),
            new TensionResult(TensionLevel.WhiteSafe, IsReelIconPresent: true, HasLineEvidence: true));
        engine.Step(reel);
        engine.Step(reel with { TimestampMs = 33 });
        Assert.True(engine.IsHoldingReel);
        engine.StepMissingFrame(45);
        var release = Assert.Single(engine.StepMissingFrame(95));
        Assert.Equal(new FishingMouseButtonCommand(false, true), release);
        Assert.Empty(engine.StepMissingFrame(600));
        Assert.False(engine.IsHoldingReel);
        Assert.Equal(FishingAssistStage.Reeling, engine.Stage);
        Assert.Equal(0, engine.CompletedRounds);
    }

    [Fact]
    public void MotionHistoryRejectsMissingShortOrJumpingEndpoints()
    {
        using var tracker = new FishingFishMotionTracker();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var line = new LineSegmentGeometry(600, 300, 1330, 610, 23, 793, 2, 2, .95);
        Cv2.Rectangle(frame, new Rect(1329, 609, 22, 22), Scalar.White, -1);
        foreach (var bad in new LineSegmentGeometry?[] { null, line with { Length1080p = 180 },
                     line with { X2 = 1600 }, line with { ContinuityRatio = .65 } })
        {
            for (int i = 0; i < 9; i++)
                tracker.Update(frame, i * 30, TensionLevel.WhiteSafe, line);
            Assert.True(tracker.HasMotionEvidence);
            var result = tracker.Update(frame, 270, TensionLevel.WhiteSafe, bad);
            Assert.False(result.IsStalled);
            Assert.False(tracker.HasMotionEvidence);
            tracker.Reset();
        }
    }

    [Fact]
    public void FadingRedAndAmberUsePreviousVerifiedColor()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var detector = new FishingTensionDetector();
        Cv2.Rectangle(frame, new Rect(1800, 970, 60, 60), Scalar.White, -1);
        TensionResult Sample(int ms, Scalar color)
        {
            Cv2.Line(frame, new Point(650, 310), new Point(1440, 640), color, 3);
            return detector.Detect(frame, ms);
        }

        Assert.Equal(TensionLevel.YellowCaution, Sample(0, Scalar.Yellow).Level);
        var orange = Sample(33, new Scalar(100, 165, 255));
        Assert.Equal(TensionLevel.YellowCaution, orange.RawLevel);
        Assert.Equal(TensionLevel.RedDanger, orange.Level);
        var pink = Sample(66, new Scalar(210, 195, 240));
        Assert.Equal(TensionLevel.WhiteSafe, pink.RawLevel);
        Assert.Equal(TensionLevel.RedDanger, pink.Level);
        Assert.Equal(TensionLevel.WhiteSafe, Sample(99, Scalar.White).Level);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void RidgeSearchWorksAtMultipleScalesAndResetsOnHudLoss(int width, int height)
    {
        using var detector = new FishingTensionDetector();
        using var frame = new Mat(height, width, MatType.CV_8UC3, Scalar.Black);
        var tracker = new RoundLineRegionTracker();
        double scale = height / 1080.0;
        Point At(int x, int y) => new((int)(x * scale), (int)(y * scale));
        Cv2.Rectangle(frame, new Rect(At(1800, 970), new Size((int)(60 * scale), (int)(60 * scale))), Scalar.White, -1);
        Cv2.Line(frame, At(620, 300), At(1460, 650), Scalar.White, (int)Math.Round(3 * scale));
        var result = detector.Detect(frame, 0, tracker);
        Assert.Equal(TensionLevel.WhiteSafe, result.Level);
        Assert.True(result.SupportStations >= 62);
        Assert.Equal(LineDetectionPath.Track, detector.Detect(frame, 33, tracker).DetectionPath);
        for (int i = 2; i <= 14; i++)
            detector.Detect(frame, 33 * i, tracker);
        Assert.Equal(LineDetectionPath.Search, detector.Detect(frame, 495, tracker).DetectionPath);
        frame.SetTo(Scalar.Black);
        Assert.Equal(TensionLevel.None, detector.Detect(frame, 528, tracker).Level);
        Assert.Null(tracker.LastReliableLine);
        Assert.Null(tracker.LockedRoi);
    }

    [Fact]
    public void VerticalFallbackAndStrictRedRemainAvailable()
    {
        using var detector = new FishingTensionDetector();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        Cv2.Rectangle(frame, new Rect(1800, 970, 60, 60), Scalar.White, -1);
        Cv2.Line(frame, new Point(900, 300), new Point(900, 650), Scalar.Yellow, 3);
        Assert.Equal(TensionLevel.YellowCaution, detector.Detect(frame).Level);
        // A short diagonal is below the Hough length limit but meets the old strict red geometry.
        Cv2.Rectangle(frame, new Rect(800, 200, 200, 540), Scalar.Black, -1);
        Cv2.Line(frame, new Point(730, 340), new Point(846, 397), Scalar.Red, 1);
        var red = detector.Detect(frame, 33);
        Assert.Equal(TensionLevel.RedDanger, red.Level);
        Assert.Equal(LineDetectionPath.StrictRed, red.DetectionPath);
        Assert.True(red.RedLinePx1080p >= 120);
    }

    [Fact]
    public void MissingWheelAndUnverifiedLineNeverPublishTension()
    {
        using var detector = new FishingTensionDetector();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var tracker = new RoundLineRegionTracker();
        Cv2.Line(frame, new Point(630, 310), new Point(1490, 660), Scalar.Red, 2);
        var blocked = detector.Detect(frame, 0, tracker);
        Assert.Equal(LineDetectionFailure.MissingWheel, blocked.Failure);
        Assert.Equal(TensionLevel.None, blocked.Level);
        Assert.False(blocked.HasLineEvidence);
        frame.SetTo(Scalar.Black);
        Cv2.Rectangle(frame, new Rect(1800, 970, 60, 60), Scalar.White, -1);
        var lost = detector.Detect(frame, 33, tracker);
        Assert.True(lost.IsReelIconPresent);
        Assert.False(lost.HasLineEvidence);
        Assert.Null(lost.PrimaryLine);
        Assert.Equal(TensionLevel.None, lost.Level);
    }

    [Fact]
    public void AllStrategiesGuardStartupLossAndInterruptedWhiteConfirmation()
    {
        foreach (var id in Enum.GetValues<FishingReelAlgorithm>())
        {
            var ctrl = new FishingTensionController(new FishingControlOptions { Algorithm = id, StartupHoldMs = 900 });
            ctrl.Step(TensionLevel.WhiteSafe, 0);
            ctrl.Step(TensionLevel.None, 10);
            ctrl.Step(TensionLevel.WhiteSafe, 20, hasLineEvidence: false);
            Assert.False(ctrl.IsHolding);
            Assert.Empty(ctrl.Step(TensionLevel.None, 30));
            ctrl.Reset();
            ctrl.Step(TensionLevel.WhiteSafe, 0);
            ctrl.Step(TensionLevel.None, 80);
            Assert.False(ctrl.IsHolding);
            ctrl.Reset();
            ctrl.Step(TensionLevel.WhiteSafe, 0);
            for (int ms = 10; ms <= 350; ms += 10)
                ctrl.Step(TensionLevel.RedDanger, ms);
            Assert.False(ctrl.InStartupHold(350));
            Assert.True(ctrl.InRedRecovery);
            ctrl.Step(TensionLevel.WhiteSafe, 360);
            ctrl.Step(TensionLevel.None, 370);
            Assert.False(ctrl.IsHolding);
            ctrl.Step(TensionLevel.YellowCaution, 380);
            ctrl.Step(TensionLevel.YellowCaution, 390);
            ctrl.Step(TensionLevel.WhiteSafe, 400);
            Assert.True(ctrl.InRedRecovery);
            ctrl.Step(TensionLevel.WhiteSafe, 425);
            Assert.False(ctrl.InRedRecovery);
            Assert.True(ctrl.IsHolding);
        }
    }

    [Fact]
    public void TensionController_AllSixAlgorithms_BehaveDeterministically()
    {
        var yellowPreempt = new FishingTensionController(new FishingControlOptions
        {
            Algorithm = FishingReelAlgorithm.YellowPreempt,
            StartupHoldMs = 350
        });
        var redGraceFast = new FishingTensionController(new FishingControlOptions
        {
            Algorithm = FishingReelAlgorithm.RedGraceFast,
            StartupHoldMs = 350
        });

        // A valid initial white can start the normal startup hold.
        var y0 = yellowPreempt.Step(TensionLevel.WhiteSafe, 0, isFishStalled: true);
        var f0 = redGraceFast.Step(TensionLevel.WhiteSafe, 0, isFishStalled: true);
        Assert.Single(y0);
        Assert.Single(f0);
        Assert.True(((FishingMouseButtonCommand)y0[0]).Pressed);
        Assert.True(yellowPreempt.IsHolding && redGraceFast.IsHolding);

        // After startup (400ms), YellowCaution stays holding in Round 1
        Assert.Empty(yellowPreempt.Step(TensionLevel.YellowCaution, 400, isFishStalled: true));
        Assert.Empty(redGraceFast.Step(TensionLevel.YellowCaution, 400, isFishStalled: true));

        // RedDanger at 500ms: both push initially; YellowPreempt enters recovery at +65ms when stalled
        Assert.Empty(yellowPreempt.Step(TensionLevel.RedDanger, 500, isFishStalled: true));
        Assert.True(yellowPreempt.IsHolding);
        var yRel = yellowPreempt.Step(TensionLevel.RedDanger, 565, isFishStalled: true);
        Assert.Single(yRel);
        Assert.False(((FishingMouseButtonCommand)yRel[0]).Pressed);
        Assert.True(yellowPreempt.InRedRecovery);

        // RedGraceFast holds through 150ms grace and releases at +160ms
        Assert.Empty(redGraceFast.Step(TensionLevel.RedDanger, 500, isFishStalled: true));
        var fRel = redGraceFast.Step(TensionLevel.RedDanger, 660, isFishStalled: true);
        Assert.Single(fRel);
        Assert.False(((FishingMouseButtonCommand)fRel[0]).Pressed);

        // Both strategies now require two consecutive evidence-backed white frames.
        var fSafe1 = redGraceFast.Step(TensionLevel.WhiteSafe, 700, isFishStalled: false);
        Assert.Empty(fSafe1);
        Assert.True(redGraceFast.InRedRecovery);
        redGraceFast.Step(TensionLevel.WhiteSafe, 720, isFishStalled: false);
        Assert.True(redGraceFast.IsHolding);
        Assert.False(redGraceFast.InRedRecovery);

        yellowPreempt.Step(TensionLevel.WhiteSafe, 700, isFishStalled: false);
        Assert.True(yellowPreempt.InRedRecovery);
        yellowPreempt.Step(TensionLevel.WhiteSafe, 720, isFishStalled: false);
        Assert.False(yellowPreempt.InRedRecovery);
        Assert.True(yellowPreempt.IsHolding);

        // Reset releases cleanly for all 6 registered algorithms
        foreach (FishingReelAlgorithm algo in Enum.GetValues<FishingReelAlgorithm>())
        {
            var ctrl = new FishingTensionController(new FishingControlOptions { Algorithm = algo });
            ctrl.Step(TensionLevel.WhiteSafe, 0, isFishStalled: false);
            Assert.True(ctrl.IsHolding);
            var rst = ctrl.Reset();
            Assert.Single(rst);
            Assert.False(((FishingMouseButtonCommand)rst[0]).Pressed);
        }
    }

    [Fact]
    public void ReelAssistEngine_NonFishingToolAndSpuriousIcon_NeverHijackMouse()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            Algorithm = FishingReelAlgorithm.YellowPreempt,
            StartupHoldMs = 350
        });

        // 1. Holding BeachClamp (even with TabVisible=false & spurious IsReelIconPresent=true): must emit ZERO mouse commands
        var beachObs = new FishingFrameObservation(
            TimestampMs: 100,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.BeachClamp, 0.85, TabVisible: false),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(IsBiting: true),
            Tension: new TensionResult(TensionLevel.WhiteSafe, IsReelIconPresent: true, HasLineEvidence: false));
        var cmds1 = engine.Step(beachObs);
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.Empty(cmds1.OfType<FishingMouseButtonCommand>());
        Assert.Empty(cmds1.OfType<FishingMouseClickCommand>());
        Assert.False(engine.IsHoldingReel);

        // 2. Unknown tool with spurious IsReelIconPresent=true but NO fishing line: must NOT enter Reeling
        var spuriousObs = new FishingFrameObservation(
            TimestampMs: 200,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.Unknown, 0.0, TabVisible: false),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(),
            Tension: new TensionResult(TensionLevel.None, IsReelIconPresent: true, HasLineEvidence: false));
        var cmds2 = engine.Step(spuriousObs);
        Assert.NotEqual(FishingAssistStage.Reeling, engine.Stage);
        Assert.Empty(cmds2.OfType<FishingMouseButtonCommand>());
        Assert.False(engine.IsHoldingReel);

        // 3. Real reeling (IsReelIconPresent=true AND HasLineEvidence=true for 2 consecutive frames) enters Reeling cleanly
        var realReel1 = new FishingFrameObservation(
            TimestampMs: 300,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.Unknown, 0.0, TabVisible: false),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(),
            Tension: new TensionResult(TensionLevel.WhiteSafe, IsReelIconPresent: true, HasLineEvidence: true));
        engine.Step(realReel1);
        var cmds3 = engine.Step(realReel1 with { TimestampMs = 316 });
        Assert.Equal(FishingAssistStage.Reeling, engine.Stage);
        Assert.True(engine.IsHoldingReel);
        Assert.Contains(cmds3.OfType<FishingMouseButtonCommand>(), c => c.Pressed);

        // 4. If line disappears for >=1500ms after startup hold, engine aborts Reeling and releases mouse
        var lost = engine.Step(spuriousObs with { TimestampMs = 800 });
        Assert.Contains(lost.OfType<FishingMouseButtonCommand>(), c => !c.Pressed);
        var cmdsAbort = engine.Step(spuriousObs with { TimestampMs = 2400 });
        Assert.NotEqual(FishingAssistStage.Reeling, engine.Stage);
        Assert.False(engine.IsHoldingReel);
        Assert.Empty(cmdsAbort.OfType<FishingMouseButtonCommand>());
    }

    [Fact]
    public void ReelAssistEngine_HookedDaytimeGlare_NeverAbortsReelingAndCountsCatch()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoHookOnBiteEnabled = true,
            SettlingTimeoutMs = 3000
        });

        var waitObs = new FishingFrameObservation(
            TimestampMs: 0,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.FishingRod, 0.95, TabVisible: false, HasFishingActionUi: true),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(),
            Tension: new TensionResult());

        engine.Step(waitObs);
        Assert.Equal(FishingAssistStage.WaitingBite, engine.Stage);

        // Bite -> Hooking
        engine.Step(waitObs with { TimestampMs = 200, Bite = new BiteResult(IsBiting: true) });
        Assert.Equal(FishingAssistStage.Hooking, engine.Stage);

        // Hooking -> Reeling (2 frames with reel icon + line evidence)
        var reelObs = waitObs with
        {
            CurrentTool = new CurrentToolResult(FishingToolType.Unknown, 0.0, TabVisible: false),
            Tension = new TensionResult(TensionLevel.WhiteSafe, IsReelIconPresent: true, HasLineEvidence: true)
        };
        engine.Step(reelObs with { TimestampMs = 300 });
        engine.Step(reelObs with { TimestampMs = 350 });
        Assert.Equal(FishingAssistStage.Reeling, engine.Stage);

        // Daytime glare hides line evidence for > 3000ms while reel icon stays visible: must NOT abort
        var glareObs = reelObs with { Tension = new TensionResult(TensionLevel.WhiteSafe, IsReelIconPresent: true, HasLineEvidence: false) };
        engine.Step(glareObs with { TimestampMs = 1000 });
        engine.Step(glareObs with { TimestampMs = 4500 });
        Assert.Equal(FishingAssistStage.Reeling, engine.Stage);

        // Reel icon disappears for >= 500ms -> Reeling completes, counts catch, enters Settling (4.5s window)
        var iconGoneObs = waitObs with { Tension = new TensionResult(TensionLevel.WhiteSafe, IsReelIconPresent: false, HasLineEvidence: false) };
        engine.Step(iconGoneObs with { TimestampMs = 5000 });
        engine.Step(iconGoneObs with { TimestampMs = 5600 });
        Assert.Equal(FishingAssistStage.Settling, engine.Stage);
        Assert.Equal(1, engine.CompletedRounds);

        // Still settling at 3500ms (past 3000ms default, inside 4500ms hooked window), then returns to Idle when Tab returns
        engine.Step(iconGoneObs with { TimestampMs = 9100 });
        Assert.Equal(FishingAssistStage.Settling, engine.Stage);
        engine.Step(iconGoneObs with
        {
            TimestampMs = 9400,
            CurrentTool = new CurrentToolResult(FishingToolType.FishingRod, 0.95, TabVisible: true, HasFishingActionUi: true)
        });
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
    }

    [Fact]
    public void ReelAssistEngine_AutoCast_AimsSolidLockCastsAndRespectsGuards()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            SolidLockConfirmMs = 40,
            CastFlightGraceMs = 300,
            OutOfRangeTimeoutMs = 500,
            CastCooldownMs = 400
        });

        var rodIdleObs = new FishingFrameObservation(
            TimestampMs: 100,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.FishingRod, 0.92, TabVisible: true),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(),
            Tension: new TensionResult());

        // 0. Holding FishingRod with NO fish shadow -> must stay in Idle and emit ZERO mouse commands
        var noShadowCmds1 = engine.Step(rodIdleObs);
        var noShadowCmds2 = engine.Step(rodIdleObs with { TimestampMs = 140 });
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.False(engine.IsHoldingAim);
        Assert.Empty(noShadowCmds1.OfType<FishingMouseButtonCommand>());
        Assert.Empty(noShadowCmds2.OfType<FishingMouseButtonCommand>());

        // 0b. Far deep-sea shadow outside cast range (e.g. normY=0.16) -> must stay Idle and NOT cast
        var farShadow = new ShadowResult(
            ShadowType.SingleShadow,
            new FishingPoint2f(720f, 173f),
            Candidates: [new ShadowCandidate(ShadowType.SingleShadow, new FishingPoint2f(720f, 173f), 20_000, 350)]);
        var farCmds1 = engine.Step(rodIdleObs with { TimestampMs = 150, Shadow = farShadow });
        var farCmds2 = engine.Step(rodIdleObs with { TimestampMs = 170, Shadow = farShadow });
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.False(engine.IsHoldingAim);
        Assert.Empty(farCmds1.OfType<FishingMouseButtonCommand>());
        Assert.Empty(farCmds2.OfType<FishingMouseButtonCommand>());

        var bank = new FishingReelAssistEngine(new FishingControlOptions
            { BankPatrol = true, AutoCastEnabled = true, ShadowConfirmFrames = 1 });
        var offAxis = rodIdleObs with { Shadow = new ShadowResult(ShadowType.SingleShadow, new FishingPoint2f(480, 450)) };
        Assert.Contains(bank.Step(offAxis), c => c is FishingMouseMoveRelativeCommand { Dx: -300, Dy: 0 });
        Assert.False(bank.IsHoldingAim);

        // 1. Holding FishingRod with fish shadow confirmed for 2 frames -> enters Aiming and presses LMB down
        var centeredShadow = new ShadowResult(
            ShadowType.SingleShadow,
            new FishingPoint2f(960f, 500f),
            Candidates: [new ShadowCandidate(ShadowType.SingleShadow, new FishingPoint2f(960f, 500f), 20_000, 350)]);
        var rodWithShadow1 = rodIdleObs with { TimestampMs = 180, Shadow = centeredShadow };
        var preAimCmds = engine.Step(rodWithShadow1);
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.Empty(preAimCmds.OfType<FishingMouseButtonCommand>());

        var startAimCmds = engine.Step(rodWithShadow1 with { TimestampMs = 220 });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.True(engine.IsHoldingAim);
        Assert.Contains(startAimCmds.OfType<FishingMouseButtonCommand>(), c => c.Pressed);

        // 2. Dashed ring with off-center shadow -> steers aim ring without releasing LMB
        var dashedObs = rodIdleObs with
        {
            TimestampMs = 260,
            CurrentTool = new CurrentToolResult(FishingToolType.Unknown, 0.0, TabVisible: false),
            Shadow = new ShadowResult(
                ShadowType.GoldenShadow,
                new FishingPoint2f(1200f, 500f),
                Candidates: [new ShadowCandidate(ShadowType.GoldenShadow, new FishingPoint2f(1200f, 500f), 100_000, 400)]),
            AimRing = new AimRingResult(AimRingState.DashedNotLocked, 0, 16, new Rect(900, 500, 120, 80), new FishingPoint2f(0.50f, 0.50f))
        };
        Assert.Empty(engine.Step(dashedObs).OfType<FishingMouseMoveRelativeCommand>());
        var steerCmds = engine.Step(dashedObs with { TimestampMs = 280 });
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.True(engine.IsHoldingAim);
        Assert.Contains(steerCmds.OfType<FishingMouseMoveRelativeCommand>(), m => m.Dx > 0);

        // 3. SolidLocked ring confirmed for >= SolidLockConfirmMs -> releases LMB and enters Casting
        var solid1 = dashedObs with
        {
            TimestampMs = 300,
            AimRing = new AimRingResult(AimRingState.SolidLocked, 420, 0, new Rect(1120, 460, 140, 90), new FishingPoint2f(0.62f, 0.47f))
        };
        engine.Step(solid1);
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        var releaseCmds = engine.Step(solid1 with { TimestampMs = 350 });
        Assert.Equal(FishingAssistStage.Casting, engine.Stage);
        Assert.False(engine.IsHoldingAim);
        Assert.Contains(releaseCmds.OfType<FishingMouseButtonCommand>(), c => !c.Pressed);

        // 4. After CastFlightGraceMs -> enters WaitingBite with 8ms fast polling
        var waitCmds = engine.Step(solid1 with { TimestampMs = 660, AimRing = default });
        Assert.Equal(FishingAssistStage.WaitingBite, engine.Stage);
        Assert.Contains(waitCmds.OfType<FishingSetIntervalCommand>(), c => c.IntervalMs == 8);

        // 5. Non-fishing tool guard during Aiming must immediately release LMB and abort to Idle
        var engine2 = new FishingReelAssistEngine(new FishingControlOptions { AutoCastEnabled = true, ShadowConfirmFrames = 1 });
        engine2.Step(rodWithShadow1);
        Assert.Equal(FishingAssistStage.Aiming, engine2.Stage);
        Assert.True(engine2.IsHoldingAim);
        var guardCmds = engine2.Step(rodIdleObs with
        {
            TimestampMs = 220,
            CurrentTool = new CurrentToolResult(FishingToolType.BugNet, 0.90, TabVisible: true)
        });
        Assert.Equal(FishingAssistStage.Idle, engine2.Stage);
        Assert.False(engine2.IsHoldingAim);
        Assert.Contains(guardCmds.OfType<FishingMouseButtonCommand>(), c => !c.Pressed);

        // 6. AutoCastEnabled=false preserves manual-cast behavior (zero mouse commands in Idle)
        var manualEngine = new FishingReelAssistEngine(new FishingControlOptions { AutoCastEnabled = false });
        var manualCmds = manualEngine.Step(rodWithShadow1);
        Assert.Equal(FishingAssistStage.Idle, manualEngine.Stage);
        Assert.False(manualEngine.IsHoldingAim);
        Assert.Empty(manualCmds.OfType<FishingMouseButtonCommand>());

        // 7. Out-of-range dashed ring timeout enters Cancelling (drags toward shore), cancels cleanly on InvalidTerrain, and blacklists target
        var engine3 = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            ShadowConfirmFrames = 1,
            OutOfRangeTimeoutMs = 300,
            CancelDragTimeoutMs = 400
        });
        engine3.Step(rodWithShadow1);
        Assert.Equal(FishingAssistStage.Aiming, engine3.Stage);
        engine3.Step(dashedObs with { TimestampMs = 220 });
        var enterCancelCmds = engine3.Step(dashedObs with { TimestampMs = 550 });
        Assert.Equal(FishingAssistStage.Cancelling, engine3.Stage);
        Assert.True(engine3.IsHoldingAim);
        Assert.Empty(enterCancelCmds.OfType<FishingMouseButtonCommand>());

        // Dragging emits downward shore-cancel movement while still holding LMB
        Assert.Empty(engine3.Step(dashedObs with { TimestampMs = 600 }).OfType<FishingMouseMoveRelativeCommand>());
        var dragCancelCmds = engine3.Step(dashedObs with { TimestampMs = 640 });
        Assert.Contains(dragCancelCmds.OfType<FishingMouseMoveRelativeCommand>(), m => m.Dy > 0);
        Assert.True(engine3.IsHoldingAim);

        // Once InvalidTerrain (red ring) appears, releases LMB straight to Idle with zero Retracting click
        var redRingObs = dashedObs with
        {
            TimestampMs = 680,
            AimRing = new AimRingResult(AimRingState.InvalidTerrain, 260, 0, new Rect(900, 620, 120, 80), new FishingPoint2f(0.50f, 0.62f))
        };
        var cleanCancelCmds = engine3.Step(redRingObs);
        Assert.Equal(FishingAssistStage.Idle, engine3.Stage);
        Assert.False(engine3.IsHoldingAim);
        Assert.Contains(cleanCancelCmds.OfType<FishingMouseButtonCommand>(), c => !c.Pressed);
        Assert.Empty(cleanCancelCmds.OfType<FishingMouseClickCommand>());

        // Same shadowed spot stays blacklisted during UnreachableCooldownMs
        engine3.Step(rodIdleObs with { TimestampMs = 1200, Shadow = centeredShadow });
        Assert.Equal(FishingAssistStage.Idle, engine3.Stage);

        // 8. If InvalidTerrain never appears during Cancelling, falls back to Retracting and clicks to pull back bobber
        var engine4 = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            ShadowConfirmFrames = 1,
            OutOfRangeTimeoutMs = 300,
            CancelDragTimeoutMs = 350
        });
        engine4.Step(rodWithShadow1);
        engine4.Step(dashedObs with { TimestampMs = 220 });
        engine4.Step(dashedObs with { TimestampMs = 550 });
        Assert.Equal(FishingAssistStage.Cancelling, engine4.Stage);
        var fallbackCmds = engine4.Step(dashedObs with { TimestampMs = 950 });
        Assert.Equal(FishingAssistStage.Retracting, engine4.Stage);
        Assert.False(engine4.IsHoldingAim);
        Assert.Contains(fallbackCmds.OfType<FishingMouseButtonCommand>(), c => !c.Pressed);
        var hidden = dashedObs with { TimestampMs = 2050, AimRing = default };
        Assert.Empty(engine4.Step(hidden).OfType<FishingMouseClickCommand>());
        var retractCmds = engine4.Step(hidden with { TimestampMs = 2150,
            CurrentTool = new CurrentToolResult(FishingToolType.FishingRod, HasFishingActionUi: true) });
        Assert.Contains(retractCmds.OfType<FishingMouseClickCommand>(), c => c.HoldMs > 0);

        // 9. Manual movement guard: walking / settle window defers auto-cast in Idle, and pressing movement during Aiming hands back immediately
        var engine5 = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            ShadowConfirmFrames = 1,
            AimEntryRejectMs = 500
        });
        var walkingCmds = engine5.Step(rodWithShadow1 with { TimestampMs = 100, IsManualInputBusy = true, IsManualMoveHeld = true });
        Assert.Equal(FishingAssistStage.Idle, engine5.Stage);
        Assert.Empty(walkingCmds.OfType<FishingMouseButtonCommand>());

        // After settle window clears, auto-cast enters Aiming; if Tab stays visible & no ring appears for AimEntryRejectMs, releases cleanly to Idle
        engine5.Step(rodWithShadow1 with { TimestampMs = 600, IsManualInputBusy = false, IsManualMoveHeld = false });
        Assert.Equal(FishingAssistStage.Aiming, engine5.Stage);
        var rejectCmds = engine5.Step(rodWithShadow1 with { TimestampMs = 1150, IsManualInputBusy = false });
        Assert.Equal(FishingAssistStage.Idle, engine5.Stage);
        Assert.False(engine5.IsHoldingAim);
        Assert.Contains(rejectCmds.OfType<FishingMouseButtonCommand>(), c => !c.Pressed);

        // Pressing WASD during active Aiming immediately aborts to Cancelling
        engine5.Step(rodWithShadow1 with { TimestampMs = 2000, IsManualInputBusy = false });
        Assert.Equal(FishingAssistStage.Aiming, engine5.Stage);
        engine5.Step(dashedObs with { TimestampMs = 2050, IsManualInputBusy = true, IsManualMoveHeld = true });
        Assert.Equal(FishingAssistStage.Cancelling, engine5.Stage);
    }

    [Fact]
    public void ReelAssistEngine_NeverCastsOnStableDashedRing()
    {
        var rod = new FishingFrameObservation(0, 1920, 1080,
            new CurrentToolResult(FishingToolType.FishingRod, TabVisible: true, HasFishingActionUi: true), new(), new(), new(),
            new ShadowResult(ShadowType.SingleShadow, new(.5f, .4f), YoloDetections:
                [new(YoloModelKind.Fishing, 5, "dashed", "ring", .9f, 0, 0, 0, 0, .55, .35, .1, .1, "") ]));
        var aim = rod with { TimestampMs = 500, CurrentTool = rod.CurrentTool with { TabVisible = false },
            AimRing = new(AimRingState.DashedNotLocked, 0, 16, NormalizedCenter: new(.6f, .4f)) };
        FishingAssistStage After(FishingFrameObservation followUp, bool patrol = true)
        {
            var engine = new FishingReelAssistEngine(new FishingControlOptions
                { AutoCastEnabled = true, BankPatrol = patrol, ShadowConfirmFrames = 1 });
            engine.Step(rod);
            Assert.DoesNotContain(engine.Step(aim with { TimestampMs = 450 }), c => c is FishingMouseMoveRelativeCommand);
            Assert.Contains(engine.Step(aim), c => c is FishingMouseMoveRelativeCommand);
            engine.Step(followUp with { TimestampMs = 850 });
            return engine.Stage;
        }
        Assert.Equal(FishingAssistStage.Aiming, After(aim));
        Assert.Equal(FishingAssistStage.Aiming, After(aim, false));
        Assert.Equal(FishingAssistStage.Aiming, After(aim with { Shadow = new() }));
        Assert.Equal(FishingAssistStage.Aiming, After(aim with { IsManualInputBusy = true }));
        Assert.Equal(FishingAssistStage.Aiming, After(aim with { AimRing = aim.AimRing with { NormalizedCenter = new(.55f, .4f) } }));
    }

    [Theory]
    [InlineData(300, false, true)]
    [InlineData(300, true, false)]
    [InlineData(1200, false, false)]
    public void DelayedRodHudRespectsAutomaticReleaseWindow(int delay, bool manual, bool retract)
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true, RequireShadowBeforeCast = false
        });
        var rod = new FishingFrameObservation(0, 1920, 1080,
            new CurrentToolResult(FishingToolType.FishingRod, TabVisible: true, HasFishingActionUi: true), new(), new(), new());
        engine.Step(rod);
        var early = engine.Step(rod with { TimestampMs = 35 }, 780);
        Assert.True(engine.IsHoldingAim);
        Assert.Empty(early.OfType<FishingMouseButtonCommand>());
        var released = engine.Step(rod with { TimestampMs = 800 });
        Assert.Contains(released, cmd => cmd is FishingMouseButtonCommand { Pressed: false });
        Assert.True(engine.AwaitingCastHud(801));
        var wet = rod with { CurrentTool = rod.CurrentTool with { TabVisible = false } };
        engine.Step(wet with { TimestampMs = 800 + delay, IsManualInputBusy = manual });
        Assert.False(engine.AwaitingCastHud(800 + delay));
        Assert.Equal(FishingAssistStage.WaitingBite, engine.Stage);
        Assert.Equal(retract, engine.Step(wet with { TimestampMs = 22000 }).OfType<FishingMouseClickCommand>().Any());
    }

    [Fact]
    public void ReelAssistEngine_ChatOrHiddenHud_NeverEntersWaitingBiteOrClicksMouse()
    {
        var opts = new FishingControlOptions
        {
            AutoCastEnabled = true,
            ShadowConfirmFrames = 1,
            SolidLockConfirmMs = 40,
            CastFlightGraceMs = 200,
            WaitBiteTimeoutMs = 18000
        };

        var rodIdleObs = new FishingFrameObservation(
            TimestampMs: 100,
            FrameWidth: 1920,
            FrameHeight: 1080,
            CurrentTool: new CurrentToolResult(FishingToolType.FishingRod, 0.92, TabVisible: true, HasFishingActionUi: true),
            ToolWheel: new ToolWheelResult(),
            Bite: new BiteResult(),
            Tension: new TensionResult());

        var chatHiddenHudObs = rodIdleObs with
        {
            CurrentTool = new CurrentToolResult(FishingToolType.Unknown, 0.0, TabVisible: false, HasFishingActionUi: false),
            Tension = new TensionResult(TensionLevel.WhiteSafe, IsReelIconPresent: false, HasLineEvidence: false)
        };

        var bobberInWaterObs = rodIdleObs with
        {
            CurrentTool = new CurrentToolResult(FishingToolType.FishingRod, 0.96, TabVisible: false, HasFishingActionUi: true),
            Tension = new TensionResult(TensionLevel.WhiteSafe, IsReelIconPresent: false, HasLineEvidence: false)
        };

        // 1. Holding FishingRod then opening chat (bottom-right HUD completely hidden):
        //    must stay in Idle and emit ZERO mouse clicks even past 18s WaitBiteTimeoutMs.
        var engine1 = new FishingReelAssistEngine(opts);
        engine1.Step(rodIdleObs);
        Assert.Equal(FishingAssistStage.Idle, engine1.Stage);

        for (long t = 500; t <= 40000; t += 500)
        {
            var cmds = engine1.Step(chatHiddenHudObs with { TimestampMs = t });
            Assert.Equal(FishingAssistStage.Idle, engine1.Stage);
            Assert.Empty(cmds.OfType<FishingMouseClickCommand>());
            Assert.Empty(cmds.OfType<FishingMouseButtonCommand>());
        }

        // 2. Manual cast (Tab hidden + FishingRod action UI visible):
        //    enters WaitingBite for bite monitoring, but NEVER auto-clicks on 18s timeout.
        var engine2 = new FishingReelAssistEngine(opts);
        engine2.Step(rodIdleObs);
        var enterManualWait = engine2.Step(bobberInWaterObs with { TimestampMs = 500 });
        Assert.Equal(FishingAssistStage.WaitingBite, engine2.Stage);
        Assert.Empty(enterManualWait.OfType<FishingMouseClickCommand>());

        var afterTimeoutManual = engine2.Step(bobberInWaterObs with { TimestampMs = 25000 });
        Assert.Equal(FishingAssistStage.WaitingBite, engine2.Stage);
        Assert.Empty(afterTimeoutManual.OfType<FishingMouseClickCommand>());

        // 3. Auto-cast followed by opening chat (HUD disappears for >= 2s):
        //    exits WaitingBite cleanly to Idle with ZERO mouse clicks.
        var centeredShadow = new ShadowResult(
            ShadowType.SingleShadow,
            new FishingPoint2f(960f, 500f),
            Candidates: [new ShadowCandidate(ShadowType.SingleShadow, new FishingPoint2f(960f, 500f), 20_000, 350)]);
        var solidObs = bobberInWaterObs with
        {
            AimRing = new AimRingResult(AimRingState.SolidLocked, 420, 0, new Rect(900, 460, 140, 90), new FishingPoint2f(0.50f, 0.47f))
        };

        var engine3 = new FishingReelAssistEngine(opts);
        engine3.Step(rodIdleObs with { TimestampMs = 100, Shadow = centeredShadow });
        Assert.Equal(FishingAssistStage.Aiming, engine3.Stage);
        engine3.Step(solidObs with { TimestampMs = 200 });
        engine3.Step(solidObs with { TimestampMs = 250 });
        Assert.Equal(FishingAssistStage.Casting, engine3.Stage);
        engine3.Step(bobberInWaterObs with { TimestampMs = 500 });
        Assert.Equal(FishingAssistStage.WaitingBite, engine3.Stage);

        engine3.Step(chatHiddenHudObs with { TimestampMs = 1000 });
        Assert.Equal(FishingAssistStage.WaitingBite, engine3.Stage);
        var abortCmds = engine3.Step(chatHiddenHudObs with { TimestampMs = 3100 });
        Assert.Equal(FishingAssistStage.Idle, engine3.Stage);
        Assert.Empty(abortCmds.OfType<FishingMouseClickCommand>());

        // 4. Auto-cast where fishing HUD stays visible and no bite arrives for 18s:
        //    still retracts with a single left click and enters Settling.
        var engine4 = new FishingReelAssistEngine(opts);
        engine4.Step(rodIdleObs with { TimestampMs = 100, Shadow = centeredShadow });
        engine4.Step(solidObs with { TimestampMs = 200 });
        engine4.Step(solidObs with { TimestampMs = 250 });
        engine4.Step(bobberInWaterObs with { TimestampMs = 500 });
        Assert.Equal(FishingAssistStage.WaitingBite, engine4.Stage);

        var retractCmds = engine4.Step(bobberInWaterObs with { TimestampMs = 19000 });
        Assert.Equal(FishingAssistStage.Settling, engine4.Stage);
        Assert.Single(retractCmds.OfType<FishingMouseClickCommand>());
    }
}
