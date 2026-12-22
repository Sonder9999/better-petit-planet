using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.AutoFishing;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class FishingCancelRetractTest
{
    private static FishingFrameObservation MakeObs(
        long tsMs,
        bool tabVisible,
        AimRingState ringState = AimRingState.None,
        bool hasShadow = false,
        bool hasActionUi = true)
    {
        var shadow = hasShadow
            ? new ShadowResult(
                ShadowType.SingleShadow,
                new FishingPoint2f(960, 480),
                0,
                new[] { new ShadowCandidate(ShadowType.SingleShadow, new FishingPoint2f(960, 480), 20500, 300, null, 0.72f) })
            : new ShadowResult();
        var aim = ringState == AimRingState.None
            ? default
            : new AimRingResult(ringState, 0, 12, default, new FishingPoint2f(0.45f, 0.45f));
        return new FishingFrameObservation(
            tsMs,
            1920,
            1080,
            new CurrentToolResult(FishingToolType.FishingRod, 0.95, tabVisible, "rod", hasActionUi),
            new ToolWheelResult(),
            new BiteResult(),
            new TensionResult(),
            shadow,
            aim);
    }

    [Fact]
    public void Retracting_AfterDashedCancelTimeout_ClicksOnceAfterFlightAndNeverDoubleCasts()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            OutOfRangeTimeoutMs = 300,
            CancelDragTimeoutMs = 2200
        });

        // Enter Aiming from Idle with a fish shadow.
        engine.Step(MakeObs(100, tabVisible: true, hasShadow: true));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Dashed ring persists past OutOfRangeTimeoutMs -> enters Cancelling.
        engine.Step(MakeObs(150, tabVisible: false, ringState: AimRingState.DashedNotLocked, hasShadow: true));
        engine.Step(MakeObs(500, tabVisible: false, ringState: AimRingState.DashedNotLocked, hasShadow: true));
        Assert.Equal(FishingAssistStage.Cancelling, engine.Stage);

        // No red terrain found -> Cancelling times out at 500 + 2200 = 2700ms -> enters Retracting (releases LMB).
        var enterRetractCmds = engine.Step(MakeObs(2750, tabVisible: false, ringState: AimRingState.DashedNotLocked, hasShadow: true));
        Assert.Equal(FishingAssistStage.Retracting, engine.Stage);
        Assert.Contains(enterRetractCmds, c => c is FishingMouseButtonCommand { Pressed: false });

        // During flight (<1050ms after 2750ms), zero retract clicks should fire.
        var clicks = new List<long>();
        for (long t = 2850; t <= 3750; t += 100)
        {
            var cmds = engine.Step(MakeObs(t, tabVisible: false, hasShadow: true));
            if (cmds.Any(c => c is FishingMouseClickCommand)) clicks.Add(t);
        }
        Assert.Empty(clicks);

        // After 1050ms flight (3800ms), exactly one retract click fires; no second click during 1.4s retract animation.
        for (long t = 3800; t <= 5200; t += 100)
        {
            var cmds = engine.Step(MakeObs(t, tabVisible: false, hasShadow: true));
            if (cmds.Any(c => c is FishingMouseClickCommand)) clicks.Add(t);
        }
        Assert.Single(clicks);
        Assert.Equal(3800, clicks[0]);

        // Tab returns after retract animation completes -> settles cleanly to Idle with BankCastRejected=true.
        engine.Step(MakeObs(5300, tabVisible: true, hasShadow: true));
        engine.Step(MakeObs(5600, tabVisible: true, hasShadow: true));
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.True(engine.BankCastRejected);
    }

    [Fact]
    public void Cancelling_InvalidTerrainExit_GuardsAgainstTransientWaitingBiteBounce()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            OutOfRangeTimeoutMs = 300
        });

        engine.Step(MakeObs(100, tabVisible: true, hasShadow: true));
        engine.Step(MakeObs(150, tabVisible: false, ringState: AimRingState.DashedNotLocked, hasShadow: true));
        engine.Step(MakeObs(500, tabVisible: false, ringState: AimRingState.DashedNotLocked, hasShadow: true));
        Assert.Equal(FishingAssistStage.Cancelling, engine.Stage);

        // Red ring detected -> releases LMB cleanly to Idle with Tab still temporarily hidden.
        engine.Step(MakeObs(700, tabVisible: false, ringState: AimRingState.InvalidTerrain));
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);

        // Next 400ms still have Tab=false while rod lowers -> must stay Idle, never bounce into WaitingBite.
        engine.Step(MakeObs(850, tabVisible: false, hasActionUi: true));
        engine.Step(MakeObs(1100, tabVisible: false, hasActionUi: true));
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
    }

    [Fact]
    public void Aiming_WhenTabStaysVisibleWithoutAimRing_SetsCastEntryRejected()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            AimEntryRejectMs = 450
        });

        // Enter Aiming from Idle with a fish shadow.
        var enterCmds = engine.Step(MakeObs(100, tabVisible: true, hasShadow: true));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.Contains(enterCmds, c => c is FishingMouseButtonCommand { Pressed: true });

        // Still before AimEntryRejectMs -> stays Aiming.
        engine.Step(MakeObs(400, tabVisible: true, ringState: AimRingState.None, hasShadow: true));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Past AimEntryRejectMs with Tab still visible & no ring (character shook head / too far from water).
        var rejectCmds = engine.Step(MakeObs(600, tabVisible: true, ringState: AimRingState.None, hasShadow: true));
        Assert.Equal(FishingAssistStage.Idle, engine.Stage);
        Assert.True(engine.BankCastRejected);
        Assert.Equal("CastEntryRejected", engine.LastRejectReason);
        Assert.Contains(rejectCmds, c => c is FishingMouseButtonCommand { Pressed: false });
    }

    [Fact]
    public void Aiming_TransientSolidLockedAtWrongPosition_DoesNotCorruptLockedTargetSteering()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            SolidLockConfirmMs = 80
        })
        {
            StopTargetFilter = (_, _) => true
        };

        var fishPos = new FishingPoint2f(1065, 335); // nx ~= 0.555, ny ~= 0.310
        FishingFrameObservation Frame(long ts, bool tab, AimRingState ring, FishingPoint2f ringNorm) =>
            new(
                ts, 1920, 1080,
                new CurrentToolResult(FishingToolType.FishingRod, 0.95, tab, "rod", true),
                new ToolWheelResult(), new BiteResult(), new TensionResult(),
                new ShadowResult(ShadowType.SingleShadow, fishPos, 0,
                    [new ShadowCandidate(ShadowType.SingleShadow, fishPos, 20500, 300, null, 0.85f)]),
                ring == AimRingState.None ? default : new AimRingResult(ring, 0, 12, default, ringNorm));

        // Lock onto fish at nx=0.555.
        engine.Step(Frame(100, tab: true, AimRingState.None, default));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // First tab-hidden frame: transient unconfirmed SolidLocked false positive on the left bank (nx=0.401).
        engine.Step(Frame(150, tab: false, AimRingState.SolidLocked, new(0.401f, 0.361f)));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Next frame: DashedNotLocked at nx=0.500; fish is still to the RIGHT at nx=0.555 -> must drag RIGHT (Dx > 0), never LEFT!
        var dragCmds = engine.Step(Frame(200, tab: false, AimRingState.DashedNotLocked, new(0.500f, 0.361f)));
        var move = Assert.Single(dragCmds.OfType<FishingMouseMoveRelativeCommand>());
        Assert.True(move.Dx > 0, $"Expected rightward drag toward fish at 0.555 from ring 0.500, got Dx={move.Dx}");
    }

    private static FishingFrameObservation MakeAimFrame(
        long tsMs,
        bool tabVisible,
        AimRingState ringState,
        FishingPoint2f ringNorm,
        params FishingPoint2f[] fishPixelCenters)
    {
        var shadow = fishPixelCenters.Length > 0
            ? new ShadowResult(
                ShadowType.SingleShadow,
                fishPixelCenters[0],
                0,
                fishPixelCenters.Select(p => new ShadowCandidate(ShadowType.SingleShadow, p, 20500, 300, null, 0.85f)).ToArray())
            : new ShadowResult();
        var aim = ringState == AimRingState.None
            ? default
            : new AimRingResult(ringState, 0, 12, default, ringNorm);
        return new FishingFrameObservation(
            tsMs,
            1920,
            1080,
            new CurrentToolResult(FishingToolType.FishingRod, 0.95, tabVisible, "rod", true),
            new ToolWheelResult(),
            new BiteResult(),
            new TensionResult(),
            shadow,
            aim);
    }

    [Fact]
    public void SolidLocked_OffCenterRing_FineSteersToFishBoxCenterBeforeReleasing()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            AllowIdleYaw = false,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            SolidLockConfirmMs = 45,
            SolidCenterToleranceNorm = 0.016
        });

        // Fish center at (1200, 400) -> normalized (0.625, 0.3704).
        var fishPx = new FishingPoint2f(1200f, 400f);

        // Enter Aiming from Idle.
        engine.Step(MakeAimFrame(100, tabVisible: true, AimRingState.None, default, fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Frame 1 tab-hidden: ring starts DashedNotLocked off to the lower-left.
        engine.Step(MakeAimFrame(150, tabVisible: false, AimRingState.DashedNotLocked, new(0.54f, 0.44f), fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Frame 2: ring turns SolidLocked at edge of fish zone (0.57, 0.42), dist ~= 0.074 > 0.016.
        // Must NOT release LMB yet; must emit micro-drag right (+X) and up (-Y) toward fish center.
        var step1 = engine.Step(MakeAimFrame(220, tabVisible: false, AimRingState.SolidLocked, new(0.57f, 0.42f), fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.DoesNotContain(step1, c => c is FishingMouseButtonCommand { Pressed: false });
        var move1 = Assert.Single(step1.OfType<FishingMouseMoveRelativeCommand>());
        Assert.True(move1.Dx > 0 && move1.Dy < 0, $"Expected +X/-Y fine drag toward fish center, got ({move1.Dx}, {move1.Dy})");

        // Frame 3: ring moved closer (0.60, 0.39), dist ~= 0.032 > 0.016 -> still refines while keeping LMB held.
        var step2 = engine.Step(MakeAimFrame(290, tabVisible: false, AimRingState.SolidLocked, new(0.60f, 0.39f), fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.DoesNotContain(step2, c => c is FishingMouseButtonCommand { Pressed: false });
        var move2 = Assert.Single(step2.OfType<FishingMouseMoveRelativeCommand>());
        Assert.True(move2.Dx > 0 && move2.Dy < 0, $"Expected second +X/-Y fine drag, got ({move2.Dx}, {move2.Dy})");

        // Frame 4: ring is now centered on fish box (0.620, 0.372), dist ~= 0.005 <= 0.016 and SolidLocked -> release LMB immediately!
        var releaseCmds = engine.Step(MakeAimFrame(360, tabVisible: false, AimRingState.SolidLocked, new(0.620f, 0.372f), fishPx));
        Assert.Equal(FishingAssistStage.Casting, engine.Stage);
        Assert.Contains(releaseCmds, c => c is FishingMouseButtonCommand { Pressed: false });
        Assert.DoesNotContain(releaseCmds, c => c is FishingMouseMoveRelativeCommand);
    }

    [Fact]
    public void SolidLocked_OccludedFishShadow_AllowsOneFreshNudgeThenCastsCleanly()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            AllowIdleYaw = false,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            SolidLockConfirmMs = 45,
            SolidCenterToleranceNorm = 0.016
        });

        var fishPx = new FishingPoint2f(1056f, 400f); // (0.550, 0.3704)

        engine.Step(MakeAimFrame(100, tabVisible: true, AimRingState.None, default, fishPx));
        engine.Step(MakeAimFrame(150, tabVisible: false, AimRingState.DashedNotLocked, new(0.49f, 0.41f), fishPx));
        // Frame 2: SolidLocked with live fish -> updates _lastTargetUpdateMs = 210 and sends first fine nudge.
        var liveStep = engine.Step(MakeAimFrame(210, tabVisible: false, AimRingState.SolidLocked, new(0.51f, 0.40f), fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.Single(liveStep.OfType<FishingMouseMoveRelativeCommand>());

        // Frame 3: White ring briefly occludes fish shadow (0 detections) while still slightly off-center (dist ~= 0.025).
        // Should allow at most ONE gentle nudge using the fresh locked target.
        var occluded1 = engine.Step(MakeAimFrame(270, tabVisible: false, AimRingState.SolidLocked, new(0.53f, 0.385f)));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        var nudge = Assert.Single(occluded1.OfType<FishingMouseMoveRelativeCommand>());
        Assert.True(nudge.Dx > 0 && nudge.Dy < 0);

        // Frame 4: Still occluded on 2nd consecutive frame -> release LMB cleanly and cast without stalling.
        var occluded2 = engine.Step(MakeAimFrame(330, tabVisible: false, AimRingState.SolidLocked, new(0.54f, 0.378f)));
        Assert.Equal(FishingAssistStage.Casting, engine.Stage);
        Assert.Contains(occluded2, c => c is FishingMouseButtonCommand { Pressed: false });
    }

    [Fact]
    public void SolidLocked_EdgeStallOrTimeout_ReleasesAndCastsInsteadOfAborting()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            AllowIdleYaw = false,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            SolidLockConfirmMs = 45,
            SolidCenterToleranceNorm = 0.016,
            SolidCenterTimeoutMs = 650
        });

        var fishPx = new FishingPoint2f(1152f, 345.6f); // (0.60, 0.32)

        engine.Step(MakeAimFrame(100, tabVisible: true, AimRingState.None, default, fishPx));
        engine.Step(MakeAimFrame(150, tabVisible: false, AimRingState.DashedNotLocked, new(0.55f, 0.37f), fishPx));

        // Ring turns SolidLocked at max rod boundary (0.56, 0.36) and refuses to move closer despite micro-drags.
        var s1 = engine.Step(MakeAimFrame(210, tabVisible: false, AimRingState.SolidLocked, new(0.56f, 0.36f), fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.Single(s1.OfType<FishingMouseMoveRelativeCommand>());

        // Still stuck at (0.56, 0.36) after 1st fine drag -> stall streak = 1, tries one more micro-drag.
        var s2 = engine.Step(MakeAimFrame(270, tabVisible: false, AimRingState.SolidLocked, new(0.56f, 0.36f), fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        Assert.Single(s2.OfType<FishingMouseMoveRelativeCommand>());

        // Still stuck at (0.56, 0.36) after 2nd fine drag -> stall streak = 2 -> releases LMB to Casting (never Cancelling!).
        var s3 = engine.Step(MakeAimFrame(330, tabVisible: false, AimRingState.SolidLocked, new(0.56f, 0.36f), fishPx));
        Assert.Equal(FishingAssistStage.Casting, engine.Stage);
        Assert.Contains(s3, c => c is FishingMouseButtonCommand { Pressed: false });
    }

    [Fact]
    public void SolidLocked_MultipleFish_CentersOnFishUnderWhiteRingNotDistantTarget()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            AllowIdleYaw = false,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            SolidLockConfirmMs = 45,
            SolidCenterToleranceNorm = 0.016
        });

        // Distant fish A at (0.72, 0.36), nearby fish B under white ring at (0.48, 0.40).
        var distantFish = new FishingPoint2f(1382.4f, 388.8f); // (0.72, 0.36)
        var nearFish = new FishingPoint2f(921.6f, 432.0f);     // (0.48, 0.40)

        // Initially locks onto distantFish.
        engine.Step(MakeAimFrame(100, tabVisible: true, AimRingState.None, default, distantFish, nearFish));
        engine.Step(MakeAimFrame(150, tabVisible: false, AimRingState.DashedNotLocked, new(0.52f, 0.42f), distantFish, nearFish));

        // White ring turns SolidLocked at (0.52, 0.42) — right next to nearFish (0.48, 0.40), far from distantFish (0.72, 0.36).
        // Must steer LEFT (-X) and UP (-Y) toward nearFish instead of pulling off a solid lock toward distantFish!
        var step = engine.Step(MakeAimFrame(220, tabVisible: false, AimRingState.SolidLocked, new(0.52f, 0.42f), distantFish, nearFish));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        var move = Assert.Single(step.OfType<FishingMouseMoveRelativeCommand>());
        Assert.True(move.Dx < 0 && move.Dy < 0, $"Expected drag toward nearby fish (0.48, 0.40), got ({move.Dx}, {move.Dy})");

        // Once centered on nearFish (0.485, 0.402), immediately casts.
        var castCmds = engine.Step(MakeAimFrame(290, tabVisible: false, AimRingState.SolidLocked, new(0.485f, 0.402f), distantFish, nearFish));
        Assert.Equal(FishingAssistStage.Casting, engine.Stage);
        Assert.Contains(castCmds, c => c is FishingMouseButtonCommand { Pressed: false });
    }

    [Fact]
    public void SolidLocked_StationaryMode_TimeoutStillCastsInsteadOfStalling()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            AllowIdleYaw = false,
            BankPatrol = false,
            ShadowConfirmFrames = 1,
            SolidLockConfirmMs = 45,
            SolidCenterToleranceNorm = 0.016,
            SolidCenterTimeoutMs = 200
        });

        var fishPx = new FishingPoint2f(1080f, 432f); // (0.5625, 0.40)

        engine.Step(MakeAimFrame(100, tabVisible: true, AimRingState.None, default, fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        engine.Step(MakeAimFrame(150, tabVisible: false, AimRingState.DashedNotLocked, new(0.49f, 0.44f), fishPx));

        // Enters SolidLocked off-center at t=200 -> refines with stationary damped step (max 110x85).
        var refine = engine.Step(MakeAimFrame(200, tabVisible: false, AimRingState.SolidLocked, new(0.51f, 0.43f), fishPx));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        var move = Assert.Single(refine.OfType<FishingMouseMoveRelativeCommand>());
        Assert.InRange(move.Dx, 1, 110);
        Assert.InRange(move.Dy, -85, -1);

        // Past SolidCenterTimeoutMs (200 + 200 = 400ms) while still SolidLocked -> releases LMB and casts cleanly.
        var timeoutCast = engine.Step(MakeAimFrame(410, tabVisible: false, AimRingState.SolidLocked, new(0.53f, 0.42f), fishPx));
        Assert.Equal(FishingAssistStage.Casting, engine.Stage);
        Assert.Contains(timeoutCast, c => c is FishingMouseButtonCommand { Pressed: false });
    }

    [Fact]
    public void DashedNotLocked_FishMovesBeyondLocalTrackRadius_ReacquiresLiveFishInsteadOfFreezingOnGhost()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            AllowIdleYaw = false,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            OutOfRangeTimeoutMs = 2200
        });

        // Replay the real 01:36:54..01:36:56 bug (2560x1440 scaled to 1920x1080 norm):
        // Initial fish at (0.6865, 0.5382), then after aiming zoom/swim the fish is at (0.525, 0.635) (dist ~= 0.188 > 0.16).
        var initialFish = new FishingPoint2f(1920f * 0.6865f, 1080f * 0.5382f);
        var movedFish = new FishingPoint2f(1920f * 0.525f, 1080f * 0.635f);

        engine.Step(MakeAimFrame(100, tabVisible: true, AimRingState.None, default, initialFish));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);

        // Anchor onto initialFish at t=200 and t=280.
        engine.Step(MakeAimFrame(200, tabVisible: false, AimRingState.DashedNotLocked, new(0.674f, 0.362f), initialFish));
        engine.Step(MakeAimFrame(280, tabVisible: false, AimRingState.DashedNotLocked, new(0.674f, 0.400f), initialFish));

        // 500ms later, dashed ring is parked right on top of the old ghost (0.686, 0.540),
        // while the live fish is now at (0.525, 0.635). Must re-acquire and steer LEFT (-X) and DOWN (+Y)!
        var reacquireCmds = engine.Step(MakeAimFrame(780, tabVisible: false, AimRingState.DashedNotLocked, new(0.686f, 0.540f), movedFish));
        Assert.Equal(FishingAssistStage.Aiming, engine.Stage);
        var move = Assert.Single(reacquireCmds.OfType<FishingMouseMoveRelativeCommand>());
        Assert.True(move.Dx < 0 && move.Dy > 0, $"Expected drag left-down toward live fish (0.525, 0.635), got ({move.Dx}, {move.Dy})");
    }

    [Fact]
    public void Cancelling_RingOnRightSide_PullsInwardLeftTowardBeachFirstInsteadOfSweepingRightToSea()
    {
        var engine = new FishingReelAssistEngine(new FishingControlOptions
        {
            AutoCastEnabled = true,
            AutoAimYawEnabled = true,
            AllowIdleYaw = false,
            BankPatrol = true,
            ShadowConfirmFrames = 1,
            OutOfRangeTimeoutMs = 300
        });

        var fish = new FishingPoint2f(1920f * 0.68f, 1080f * 0.52f);
        engine.Step(MakeAimFrame(100, tabVisible: true, AimRingState.None, default, fish));
        engine.Step(MakeAimFrame(150, tabVisible: false, AimRingState.DashedNotLocked, new(0.68f, 0.52f), fish));
        engine.Step(MakeAimFrame(500, tabVisible: false, AimRingState.DashedNotLocked, new(0.68f, 0.52f), fish));
        Assert.Equal(FishingAssistStage.Cancelling, engine.Stage);

        // Two tab-hidden frames in Cancelling with ring on right side (x=0.69): must pull LEFT (Dx < 0) and DOWN (Dy > 0).
        engine.Step(MakeAimFrame(550, tabVisible: false, AimRingState.DashedNotLocked, new(0.69f, 0.54f), fish));
        var cancelCmds = engine.Step(MakeAimFrame(620, tabVisible: false, AimRingState.DashedNotLocked, new(0.69f, 0.54f), fish));
        var move = Assert.Single(cancelCmds.OfType<FishingMouseMoveRelativeCommand>());
        Assert.True(move.Dx < 0 && move.Dy > 0, $"Expected inward-left/down cancel drag from right-side ring, got ({move.Dx}, {move.Dy})");
    }
}
