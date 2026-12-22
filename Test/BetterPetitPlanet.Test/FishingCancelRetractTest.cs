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
}
