using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Deterministic state machine for fishing assist (Tool guard + Auto-Cast Aiming + Bite Hook + Reeling tension control).
/// Hardened so non-fishing tools (e.g. BeachClamp) or stray UI icons can never hijack mouse control.
/// </summary>
public sealed class FishingReelAssistEngine
{
    // Single source of truth for sea-facing BankPatrol castable window (shared with AutoFishingService.QuickScan).
    internal const double BankPatrolMinNormX = 0.14;
    internal const double BankPatrolMaxNormX = 0.86;
    internal const double BankPatrolMinNormY = 0.105;
    internal const double BankPatrolMaxNormY = 0.66;
    internal const double BankPatrolMinDist = 0.06;
    internal const double BankPatrolMaxDist = 0.49;
    internal const float BankPatrolMinConfidence = 0.28f;

    private const int NormalIntervalMs = 33;
    private const int FastIntervalMs = 8;
    private const int UnhookedReelingConfirmFrames = 2;
    private const int NoLineAbortMs = 1500;
    private const int OutOfRangeNoneGraceMs = 1200;
    private const double AimYawDeadzone = 0.06;
    private const int AimYawCooldownMs = 200;
    private const double AimYawGainPx = 300.0;
    private const int AimYawMaxStepPx = 120;
    private const int MaxIdleYawAttempts = 3;
    private int AimDragCooldownMs => _options.BankPatrol ? 75 : 130;
    private const double DefaultSteerScaleX = 3800.0;
    private const double DefaultSteerScaleY = 3200.0;
    private const double MinSteerScale = 800.0;
    private const double MaxSteerScale = 6200.0;
    private int AimDragMaxDx => _options.BankPatrol ? 680 : 140;
    private int AimDragMaxDy => _options.BankPatrol ? 500 : 95;
    private const int CancelDragStepMs = 70;
    private const int EdgeStallAbortSteps = 2;
    private const int MaxSolidCenterSteps = 6;
    private const int RetractInitialDelayMs = 1050;
    private const int RetractRetryIntervalMs = 1800;
    private const int MaxRetractClicks = 2;
    private const int RetractTimeoutMs = 4800;
    private const int PostRetractGuardMs = 1200;
    private const int WaitBiteHudAbsentAbortMs = 2000;

    private FishingControlOptions _options;
    private readonly FishingTensionController _tensionController;

    private FishingAssistStage _stage = FishingAssistStage.Idle;
    private long _stageEnteredMs;
    private int _completedRounds;
    private int _emptyHandStreak;
    private long? _lastTabTapMs;
    private long? _rodSelectedMs;
    private long? _retractTabSinceMs;
    private long? _hookSentMs;
    private bool _reelingFromHook;
    private bool _roundCountedForCurrentCast;
    private long? _reelIconAbsentSinceMs;
    private long? _noLineSinceMs;
    private long? _waitHudAbsentSinceMs;
    private int _reelingConfirmStreak;
    private FishingToolType _lastKnownTool = FishingToolType.Unknown;
    private bool _biteConsumed;
    private bool _waitingFromAutoCast;
    private long? _pendingCastUntilMs;
    internal bool AwaitingCastHud(long nowMs) => nowMs <= _pendingCastUntilMs;
    private int _currentIntervalMs = NormalIntervalMs;

    // Auto-cast, adaptive steering & clean-cancel state
    private bool _leftHeldByAim;
    private int _shadowConfirmStreak;
    private long? _firstSolidMs;
    private long? _lastSolidMs;
    private long? _outOfRangeSinceMs;
    private long? _lastOutOfRangeMs;
    private long? _lastCastEndedMs;
    private long? _lastYawAdjustMs;
    private int _idleYawAttempts;
    private long? _lastAimDragMs;
    private long? _lastCancelDragMs;
    private long? _postRetractGuardUntilMs;
    private FishingPoint2f? _lockedTargetNorm;
    private int _aimTabHiddenStreak;
    private int _invalidTerrainStreak;
    private int _waitAwayStreak;
    private long? _lastWaitShadowMs;
    private double? _lastWaitDistance;
    private FishingPoint2f? _landing;
    private bool _wheelRetried;
    private long? _lastTargetUpdateMs;
    private double _targetVelNx;
    private double _targetVelNy;
    private bool _aimCameraAnchored;
    private double _steerScaleX = DefaultSteerScaleX;
    private double _steerScaleY = DefaultSteerScaleY;
    private FishingPoint2f? _prevRingNorm;
    private int _pendingMoveDx;
    private int _pendingMoveDy;
    private double _pendingTargetDist;
    private int _edgeStallStreak;
    private int _solidMissingShadowStreak;
    private int _solidCenterSteps;
    private int _solidStallStreak;
    private long? _lastRetractClickMs;
    private int _retractClickCount;
    private readonly List<(double NormX, double NormY, long ExpireMs)> _unreachableTargets = new();

    public FishingReelAssistEngine(FishingControlOptions? options = null)
    {
        _options = options ?? new FishingControlOptions();
        _tensionController = new FishingTensionController(_options);
    }

    public FishingControlOptions Options
    {
        get => _options;
        set
        {
            _options = value ?? new FishingControlOptions();
            _tensionController.Options = _options;
        }
    }

    public FishingAssistStage Stage => _stage;
    public TensionPhase TensionPhase => _tensionController.Phase;
    public bool IsHoldingReel => _tensionController.IsHolding;
    public bool IsHoldingAim => _leftHeldByAim;
    internal bool BankCastRejected { get; private set; }
    internal string LastRejectReason { get; private set; } = "None";
    public int CompletedRounds => _completedRounds;

    public IReadOnlyList<FishingActionCommand> Reset()
    {
        var cmds = new List<FishingActionCommand>();
        ReleaseAimHold(cmds);
        cmds.AddRange(_tensionController.Reset());
        if (_currentIntervalMs != NormalIntervalMs)
        {
            _currentIntervalMs = NormalIntervalMs;
            cmds.Add(new FishingSetIntervalCommand(NormalIntervalMs));
        }
        _stage = FishingAssistStage.Idle;
        _stageEnteredMs = 0;
        _emptyHandStreak = 0;
        _lastTabTapMs = null;
        _rodSelectedMs = _retractTabSinceMs = null;
        _hookSentMs = null;
        _reelingFromHook = false;
        _roundCountedForCurrentCast = false;
        BankCastRejected = false;
        LastRejectReason = "None";
        _reelIconAbsentSinceMs = null;
        _noLineSinceMs = null;
        _waitHudAbsentSinceMs = null;
        _reelingConfirmStreak = 0;
        _lastKnownTool = FishingToolType.Unknown;
        _biteConsumed = false;
        _waitingFromAutoCast = false;
        _pendingCastUntilMs = null;
        _shadowConfirmStreak = 0;
        ResetAimTracking();
        _lastCastEndedMs = null;
        _lastYawAdjustMs = null;
        _idleYawAttempts = 0;
        _lastRetractClickMs = null;
        _retractClickCount = 0;
        _lastCancelDragMs = null;
        _postRetractGuardUntilMs = null;
        _unreachableTargets.Clear();
        return cmds;
    }

    public IReadOnlyList<FishingActionCommand> Step(FishingFrameObservation obs) => Step(obs, obs.TimestampMs);

    internal IReadOnlyList<FishingActionCommand> Step(FishingFrameObservation obs, long nowMs)
    {
        var cmds = new List<FishingActionCommand>();
        if (nowMs > _pendingCastUntilMs || obs.IsManualInputBusy || obs.IsManualMoveHeld ||
            obs.ToolWheel.IsOpen || !_options.AutoCastEnabled || CurrentToolDetector.IsNonFishingTool(obs.CurrentTool.Tool))
            _pendingCastUntilMs = null;

        // Track last explicitly recognized tool (FishingRod vs BeachClamp/BugNet/Axe/etc.)
        // Only trust tool classification when Tab HUD is visible (or outside active fishing stages),
        // because during Reeling/Aiming/Casting the bottom tool slot is hidden and bright sea/sand pixels
        // can false-match BugNet/other tools.
        bool inActiveFishing = _stage is FishingAssistStage.Aiming or FishingAssistStage.Cancelling
            or FishingAssistStage.Casting or FishingAssistStage.WaitingBite or FishingAssistStage.Hooking
            or FishingAssistStage.Reeling or FishingAssistStage.Settling;
        bool nonFishingDetected = CurrentToolDetector.IsNonFishingTool(obs.CurrentTool.Tool) &&
            (!inActiveFishing || obs.CurrentTool.TabVisible);

        if (obs.CurrentTool.Tool != FishingToolType.Unknown && (!inActiveFishing || obs.CurrentTool.TabVisible))
        {
            _lastKnownTool = obs.CurrentTool.Tool;
        }

        // Hard guard #1: if a non-fishing tool (e.g. BeachClamp / BugNet / Axe / Hands) is detected
        // while the tool HUD is actually visible, immediately abort any fishing stage and release mouse input.
        if (nonFishingDetected)
        {
            _reelingConfirmStreak = 0;
            _reelIconAbsentSinceMs = null;
            _noLineSinceMs = null;
            _biteConsumed = false;
            if (_stage != FishingAssistStage.Idle && _stage != FishingAssistStage.EquippingRod)
            {
                EnterStage(FishingAssistStage.Idle, nowMs, cmds);
                SetInterval(NormalIntervalMs, cmds);
            }
            else if (!obs.IsManualInputBusy && !obs.IsManualMoveHeld)
            {
                if (_stage == FishingAssistStage.EquippingRod)
                    StepEquippingRod(obs, nowMs, cmds);
                else if (_options.AutoEquipRodEnabled && obs.CurrentTool.TabVisible && !obs.ToolWheel.IsOpen)
                    StepIdle(obs, nowMs, cmds);
            }
            return cmds;
        }

        // Hard guard #2: if the Tab tool wheel is open during active fishing stages,
        // immediately release mouse and return to Idle.
        if (obs.ToolWheel.IsOpen && _stage is FishingAssistStage.Aiming or FishingAssistStage.Cancelling or FishingAssistStage.Casting or FishingAssistStage.WaitingBite or FishingAssistStage.Hooking or FishingAssistStage.Reeling or FishingAssistStage.Settling)
        {
            _reelingConfirmStreak = 0;
            _reelIconAbsentSinceMs = null;
            _noLineSinceMs = null;
            _biteConsumed = false;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return cmds;
        }

        // Guarded entry into Reeling:
        // - From Hooking (just detected a real bite and hooked): 1 frame of ReelIcon is sufficient.
        // - From Idle / Casting / WaitingBite / Settling: require BOTH ReelIcon AND real fishing line evidence
        //   for 2 consecutive frames so non-fishing HUD icons can never trigger Reeling.
        if (_stage != FishingAssistStage.Reeling &&
            _stage != FishingAssistStage.Aiming &&
            _stage != FishingAssistStage.Cancelling &&
            !obs.ToolWheel.IsOpen &&
            !obs.CurrentTool.TabVisible &&
            obs.Tension.IsReelIconPresent)
        {
            bool cameFromHook = _stage == FishingAssistStage.Hooking;
            if (cameFromHook)
            {
                _reelingConfirmStreak = UnhookedReelingConfirmFrames;
            }
            else if (obs.Tension.HasLineEvidence)
            {
                _reelingConfirmStreak++;
            }
            else
            {
                _reelingConfirmStreak = 0;
            }

            if (_reelingConfirmStreak >= UnhookedReelingConfirmFrames)
            {
                _reelingConfirmStreak = 0;
                _lastKnownTool = FishingToolType.FishingRod;
                EnterStage(FishingAssistStage.Reeling, nowMs, cmds);
                SetInterval(FastIntervalMs, cmds);
                _reelIconAbsentSinceMs = null;
                _noLineSinceMs = obs.Tension.HasLineEvidence ? null : nowMs;
                cmds.AddRange(_tensionController.Step(
                    obs.Tension.Level,
                    nowMs,
                    obs.Tension.IsFishStalled,
                    obs.Tension.FishVel1080PerSec,
                    obs.Tension.HasLineEvidence));
                return cmds;
            }
        }
        else if (_stage != FishingAssistStage.Reeling)
        {
            _reelingConfirmStreak = 0;
        }

        switch (_stage)
        {
            case FishingAssistStage.Idle:
                StepIdle(obs, nowMs, cmds);
                break;

            case FishingAssistStage.EquippingRod:
                StepEquippingRod(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Aiming:
                StepAiming(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Cancelling:
                StepCancelling(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Casting:
                StepCasting(obs, nowMs, cmds);
                break;

            case FishingAssistStage.WaitingBite:
                StepWaitingBite(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Hooking:
                StepHooking(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Reeling:
                StepReeling(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Settling:
                StepSettling(obs, nowMs, cmds);
                break;

            case FishingAssistStage.Retracting:
                StepRetracting(obs, nowMs, cmds);
                break;
        }

        return cmds;
    }

    private void StepIdle(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        SetInterval(NormalIntervalMs, cmds);

        if (obs.ToolWheel.IsOpen)
        {
            if (_options.AutoEquipRodEnabled)
            {
                EnterStage(FishingAssistStage.EquippingRod, nowMs, cmds);
                if (TryClickRodSlot(obs, cmds)) _rodSelectedMs = nowMs;
            }
            return;
        }

        // Bobber is in water (Tab badge hidden) -> only monitor bite when:
        // 1. Last known tool is NOT a non-fishing tool, AND
        // 2. Bottom-right fishing action UI is actually visible (or a live bite pin is present),
        //    so opening chat, backpack, map, or menus never falsely enters WaitingBite.
        if (!obs.CurrentTool.TabVisible)
        {
            if (CurrentToolDetector.IsNonFishingTool(_lastKnownTool))
            {
                return;
            }

            if (_postRetractGuardUntilMs is { } guardUntil && nowMs < guardUntil)
            {
                return;
            }
            _postRetractGuardUntilMs = null;

            if (!obs.CurrentTool.HasFishingActionUi && !obs.Bite.IsBiting)
            {
                return;
            }

            _emptyHandStreak = 0;
            if (obs.Bite.IsBiting && _options.AutoHookOnBiteEnabled)
            {
                _biteConsumed = true;
                _hookSentMs = nowMs;
                cmds.Add(new FishingMouseClickCommand(45));
                EnterStage(FishingAssistStage.Hooking, nowMs, cmds);
                SetInterval(FastIntervalMs, cmds);
            }
            else
            {
                _biteConsumed = false;
                EnterStage(FishingAssistStage.WaitingBite, nowMs, cmds);
                // A slow client can hide Tab one frame after the automatic hold was released.
                _waitingFromAutoCast = _pendingCastUntilMs.HasValue && obs.CurrentTool.HasFishingActionUi &&
                    obs.CurrentTool.Tool == FishingToolType.FishingRod;
                _pendingCastUntilMs = null;
                SetInterval(FastIntervalMs, cmds);
            }
            return;
        }

        _postRetractGuardUntilMs = null;

        // Standing idle with Tab badge visible: check if FishingRod is equipped
        if (obs.CurrentTool.Tool == FishingToolType.FishingRod)
        {
            _emptyHandStreak = 0;

            if (!_options.AutoCastEnabled)
                return;

            // Defer auto-cast while the player is walking, adjusting the camera, or still inside the post-move settle window.
            if (obs.IsManualInputBusy)
            {
                _shadowConfirmStreak = 0;
                _idleYawAttempts = 0;
                return;
            }

            if (_lastCastEndedMs is { } lastEnded && (nowMs - lastEnded) < _options.CastCooldownMs)
            {
                _shadowConfirmStreak = 0;
                return;
            }

            var targetPt = SelectTargetShadow(obs, nowMs);
            if (_options.RequireShadowBeforeCast)
            {
                if (targetPt is null)
                {
                    _shadowConfirmStreak = 0;
                    return;
                }

                _shadowConfirmStreak++;
                if (_shadowConfirmStreak < Math.Max(1, _options.ShadowConfirmFrames))
                    return;
            }

            if (targetPt is { } pt &&
                _options.AutoAimYawEnabled &&
                _options.AllowIdleYaw && _idleYawAttempts < MaxIdleYawAttempts)
            {
                double normX = ToNormX(pt.X, obs.FrameWidth);
                double errX = normX - 0.5;
                if (Math.Abs(errX) > AimYawDeadzone)
                {
                    if (_lastYawAdjustMs is null || (nowMs - _lastYawAdjustMs.Value) >= AimYawCooldownMs)
                    {
                        // At the top-down bank pitch, small turns leave off-axis shadows outside the ring.
                        int rawDx = (int)Math.Round(errX * (_options.BankPatrol ? 1500 : AimYawGainPx));
                        if (rawDx == 0) rawDx = errX > 0 ? 12 : -12;
                        int limit = _options.BankPatrol ? 300 : AimYawMaxStepPx;
                        int dx = Math.Clamp(rawDx, -limit, limit);
                        cmds.Add(new FishingMouseMoveRelativeCommand(dx, 0));
                        _lastYawAdjustMs = nowMs;
                        _idleYawAttempts++;
                    }
                    return;
                }
            }

            _shadowConfirmStreak = 0;
            ResetAimTracking();
            _idleYawAttempts = 0;
            if (targetPt is { } lockedPt)
            {
                _lockedTargetNorm = new FishingPoint2f(
                    (float)ToNormX(lockedPt.X, obs.FrameWidth),
                    (float)ToNormY(lockedPt.Y, obs.FrameHeight));
            }
            EnterStage(FishingAssistStage.Aiming, nowMs, cmds);
            _pendingCastUntilMs = null;
            PressAimHold(cmds);
            return;
        }

        if (_options.AutoEquipRodEnabled)
        {
            bool needsEquip = obs.CurrentTool.Tool != FishingToolType.Unknown || ++_emptyHandStreak >= 2;
            if (needsEquip)
            {
                _emptyHandStreak = 0;
                EnterStage(FishingAssistStage.EquippingRod, nowMs, cmds);
                _lastTabTapMs = nowMs;
                cmds.Add(new FishingKeyTapCommand("Tab", 45));
            }
        }
    }

    private void StepEquippingRod(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (nowMs - _stageEnteredMs >= 3500)
        {
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            return;
        }
        if (obs.IsManualInputBusy || obs.IsManualMoveHeld) return;
        if (obs.CurrentTool.TabVisible && obs.CurrentTool.Tool == FishingToolType.FishingRod && !obs.ToolWheel.IsOpen)
        {
            _rodSelectedMs = null;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            return;
        }

        // A stale axe frame is common while the wheel closes. Wait for the actual rod HUD.
        if (_rodSelectedMs is long selected && nowMs - selected < 850) return;
        if (obs.ToolWheel.IsOpen)
        {
            if (_rodSelectedMs is null && TryClickRodSlot(obs, cmds))
            {
                _rodSelectedMs = nowMs;
                return;
            }
        }
        else if (obs.CurrentTool.TabVisible && !_wheelRetried &&
                 (_lastTabTapMs is null || nowMs - _lastTabTapMs.Value >= 1200))
        {
            _wheelRetried = true;
            _rodSelectedMs = null;
            _lastTabTapMs = nowMs;
            cmds.Add(new FishingKeyTapCommand("Tab", 45));
        }
    }

    private static bool TryClickRodSlot(FishingFrameObservation obs, List<FishingActionCommand> cmds)
    {
        var rodSlot = obs.ToolWheel.SafeSlots.FirstOrDefault(s => s.Tool == FishingToolType.FishingRod);
        if (rodSlot?.NormCenter is { } nc)
        {
            cmds.Add(new FishingMouseMoveNormalizedCommand(nc.X, nc.Y));
            cmds.Add(new FishingMouseClickCommand(45));
            return true;
        }
        return false;
    }

    private void StepAiming(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (!_options.AutoCastEnabled)
        {
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        // Immediate handback if the player presses a movement key during aiming.
        if (obs.IsManualMoveHeld)
        {
            _lastCastEndedMs = nowMs;
            AbortAimingCleanly(obs, nowMs, cmds, blacklistTarget: false);
            return;
        }

        var ring = obs.AimRing.State;
        _aimTabHiddenStreak = obs.CurrentTool.TabVisible ? 0 : _aimTabHiddenStreak + 1;
        _invalidTerrainStreak = (!obs.CurrentTool.TabVisible && ring == AimRingState.InvalidTerrain)
            ? _invalidTerrainStreak + 1
            : 0;
        if (ring is not (AimRingState.DashedNotLocked or AimRingState.SolidLocked) && _options.BankPatrol)
            _prevRingNorm = null;

        // A late ring result must not commit a cast after the normal tool HUD returns.
        if (obs.CurrentTool.TabVisible)
        {
            _firstSolidMs = _lastSolidMs = null;
            _solidMissingShadowStreak = 0;
            _solidCenterSteps = 0;
            _solidStallStreak = 0;
            ring = AimRingState.None;
        }
        if (ring == AimRingState.SolidLocked)
        {
            bool hasRingCenter = obs.AimRing.NormalizedCenter.X > 0f || obs.AimRing.NormalizedCenter.Y > 0f;
            if (hasRingCenter)
                _landing = obs.AimRing.NormalizedCenter;
            _outOfRangeSinceMs = null;
            _lastOutOfRangeMs = null;
            _firstSolidMs ??= nowMs;
            _lastSolidMs = nowMs;

            bool solidEdgeStalled = false;
            if (hasRingCenter && _aimTabHiddenStreak >= 2)
            {
                solidEdgeStalled = UpdateCalibrationAndCheckEdgeStall(
                    obs.AimRing.NormalizedCenter,
                    out bool evaluatedPendingMove,
                    out bool fineStalled);
                if (evaluatedPendingMove)
                    _solidStallStreak = fineStalled ? _solidStallStreak + 1 : 0;
                solidEdgeStalled |= _solidStallStreak >= 2;
            }

            bool shouldRefineCenter = _options.RefineSolidLockToCenter
                && _options.AutoAimYawEnabled
                && hasRingCenter
                && _aimTabHiddenStreak >= 2
                && !solidEdgeStalled
                && _solidCenterSteps < MaxSolidCenterSteps
                && (nowMs - _firstSolidMs.Value) < _options.SolidCenterTimeoutMs;

            if (shouldRefineCenter)
            {
                var ringCenter = obs.AimRing.NormalizedCenter;
                var targetNorm = TryResolveSolidCenterTarget(obs, nowMs, ringCenter, out bool liveOnThisFrame);
                if (liveOnThisFrame)
                    _solidMissingShadowStreak = 0;
                else
                    _solidMissingShadowStreak++;

                // Allow at most one gentle nudge using a freshly tracked target if the bright white ring
                // briefly occludes the fish shadow; if occluded for 2+ frames, release and cast immediately.
                bool usableTarget = targetNorm.HasValue && (liveOnThisFrame ||
                    (_solidMissingShadowStreak == 1 && _lastTargetUpdateMs is { } lastUpd && (nowMs - lastUpd) <= 250));

                if (usableTarget && targetNorm is { } tn)
                {
                    double leadNx = liveOnThisFrame ? Math.Clamp(_targetVelNx * 0.18, -0.025, 0.025) : 0.0;
                    double leadNy = liveOnThisFrame ? Math.Clamp(_targetVelNy * 0.18, -0.020, 0.020) : 0.0;
                    double aimNx = Math.Clamp(tn.X + leadNx, 0.05, 0.95);
                    double aimNy = Math.Clamp(tn.Y + leadNy, 0.10, 0.85);

                    double errNx = aimNx - ringCenter.X;
                    double errNy = aimNy - ringCenter.Y;
                    double dist = Math.Sqrt(errNx * errNx + errNy * errNy);
                    double centerTol = Math.Clamp(_options.SolidCenterToleranceNorm, 0.006, 0.05);

                    if (dist > centerTol)
                    {
                        int fineCooldownMs = _options.BankPatrol ? 55 : 70;
                        if (_lastAimDragMs is null || (nowMs - _lastAimDragMs.Value) >= fineCooldownMs)
                        {
                            const double fineGain = 0.62;
                            int maxDx = _options.BankPatrol ? 240 : 110;
                            int maxDy = _options.BankPatrol ? 180 : 85;
                            int dx = Math.Clamp((int)Math.Round(errNx * _steerScaleX * fineGain), -maxDx, maxDx);
                            int dy = Math.Clamp((int)Math.Round(errNy * _steerScaleY * fineGain), -maxDy, maxDy);
                            if (dx == 0 && Math.Abs(errNx) > centerTol * 0.5)
                                dx = errNx > 0 ? 12 : -12;
                            if (dy == 0 && Math.Abs(errNy) > centerTol * 0.5)
                                dy = errNy > 0 ? 12 : -12;

                            if (dx != 0 || dy != 0)
                            {
                                _prevRingNorm = ringCenter;
                                _pendingMoveDx = dx;
                                _pendingMoveDy = dy;
                                _pendingTargetDist = dist;
                                cmds.Add(new FishingMouseMoveRelativeCommand(dx, dy));
                                _lastAimDragMs = nowMs;
                                _solidCenterSteps++;
                            }
                        }
                        return;
                    }
                }
            }

            if ((nowMs - _firstSolidMs.Value) >= _options.SolidLockConfirmMs)
            {
                _biteConsumed = false;
                if (_options.CastFlightGraceMs <= 0)
                {
                    EnterStage(FishingAssistStage.WaitingBite, nowMs, cmds);
                    SetInterval(FastIntervalMs, cmds);
                }
                else
                {
                    EnterStage(FishingAssistStage.Casting, nowMs, cmds);
                    SetInterval(NormalIntervalMs, cmds);
                }
            }
            return;
        }

        // A frame captured just after pressing LMB can take longer than the rejection window to analyze.
        // Only reject when Tab was still visible at a sufficiently late capture (character shook head / too far from water).
        if (obs.CurrentTool.TabVisible &&
            ring == AimRingState.None &&
            (obs.TimestampMs - _stageEnteredMs) >= _options.AimEntryRejectMs)
        {
            if (_leftHeldByAim && !obs.IsManualInputBusy)
                _pendingCastUntilMs = nowMs + Math.Clamp(_options.CastCooldownMs, 0, 1000);
            _lastCastEndedMs = nowMs;
            if (_options.BankPatrol)
            {
                BankCastRejected = true;
                LastRejectReason = "CastEntryRejected";
                BlacklistLockedOrCurrentTarget(obs, nowMs);
            }
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        // Anti-deadlock aiming timeout: cancel onto dry land if aiming is active, otherwise return to Idle.
        if ((nowMs - _stageEnteredMs) >= _options.AimingTimeoutMs)
        {
            _lastCastEndedMs = nowMs;
            AbortAimingCleanly(obs, nowMs, cmds, blacklistTarget: true);
            return;
        }

        if (ring == AimRingState.DashedNotLocked)
        {
            _firstSolidMs = null;
            _lastSolidMs = null;
            _solidMissingShadowStreak = 0;
            _solidCenterSteps = 0;
            _solidStallStreak = 0;
            _outOfRangeSinceMs ??= nowMs;
            _lastOutOfRangeMs = nowMs;

            bool hasRingCenter = obs.AimRing.NormalizedCenter.X > 0f || obs.AimRing.NormalizedCenter.Y > 0f;
            if (hasRingCenter && UpdateCalibrationAndCheckEdgeStall(obs.AimRing.NormalizedCenter, out _, out _))
            {
                _lastCastEndedMs = nowMs;
                AbortAimingCleanly(obs, nowMs, cmds, blacklistTarget: true);
                return;
            }

            if ((nowMs - _outOfRangeSinceMs.Value) >= _options.OutOfRangeTimeoutMs)
            {
                _lastCastEndedMs = nowMs;
                AbortAimingCleanly(obs, nowMs, cmds, blacklistTarget: true);
                return;
            }

            // Closed-loop adaptive steering toward the re-anchored target shadow while holding LMB.
            // Never emit relative mouse moves while Tab HUD is visible (outside aiming mode, relative mouse
            // movement rotates the 3D navigation camera).
            if (_options.AutoAimYawEnabled && hasRingCenter && _aimTabHiddenStreak >= 2)
            {
                var ringCenter = obs.AimRing.NormalizedCenter;
                var targetNorm = TrackAimTargetNorm(obs, nowMs, ringCenter);
                if (targetNorm is { } tn &&
                    (_lastAimDragMs is null || (nowMs - _lastAimDragMs.Value) >= AimDragCooldownMs))
                {
                    // Apply a small bounded predictive lead for moving fish shadows.
                    double leadNx = Math.Clamp(_targetVelNx * 0.30, -0.04, 0.04);
                    double leadNy = Math.Clamp(_targetVelNy * 0.30, -0.03, 0.03);
                    double aimNx = Math.Clamp(tn.X + leadNx, 0.05, 0.95);
                    double aimNy = Math.Clamp(tn.Y + leadNy, 0.10, 0.85);

                    double errNx = aimNx - ringCenter.X;
                    double errNy = aimNy - ringCenter.Y;
                    double dist = Math.Sqrt(errNx * errNx + errNy * errNy);

                    if (Math.Abs(errNx) > 0.014 || Math.Abs(errNy) > 0.014)
                    {
                        double scaleBoost = _options.BankPatrol
                            ? (dist > 0.14 ? 0.72 : dist > 0.07 ? 0.65 : 0.55)
                            : 1.0;
                        int stepMaxDx = _options.BankPatrol
                            ? (dist > 0.14 ? AimDragMaxDx : dist > 0.07 ? 380 : 220)
                            : AimDragMaxDx;
                        int stepMaxDy = _options.BankPatrol
                            ? (dist > 0.14 ? AimDragMaxDy : dist > 0.07 ? 290 : 170)
                            : AimDragMaxDy;
                        int dx = Math.Clamp((int)Math.Round(errNx * _steerScaleX * scaleBoost), -stepMaxDx, stepMaxDx);
                        int dy = Math.Clamp((int)Math.Round(errNy * _steerScaleY * scaleBoost), -stepMaxDy, stepMaxDy);
                        if (dx != 0 || dy != 0)
                        {
                            _prevRingNorm = ringCenter;
                            _pendingMoveDx = dx;
                            _pendingMoveDy = dy;
                            _pendingTargetDist = dist;
                            cmds.Add(new FishingMouseMoveRelativeCommand(dx, dy));
                            _lastAimDragMs = nowMs;
                        }
                    }
                }
            }
            return;
        }

        if (ring == AimRingState.InvalidTerrain)
        {
            // Over dry land, wait for confirmation without moving the camera.
            _firstSolidMs = null;
            _lastSolidMs = null;
            _solidMissingShadowStreak = 0;
            _solidCenterSteps = 0;
            _solidStallStreak = 0;
            _outOfRangeSinceMs ??= nowMs;
            _lastOutOfRangeMs = nowMs;

            if ((nowMs - _outOfRangeSinceMs.Value) >= _options.OutOfRangeTimeoutMs)
            {
                _lastCastEndedMs = nowMs;
                BlacklistLockedOrCurrentTarget(obs, nowMs);
                // Already over invalid terrain (red ring), so releasing LMB cancels cleanly with zero cast.
                if (!obs.CurrentTool.TabVisible)
                    _postRetractGuardUntilMs = nowMs + PostRetractGuardMs;
                EnterStage(FishingAssistStage.Idle, nowMs, cmds);
                SetInterval(NormalIntervalMs, cmds);
                return;
            }

            return;
        }

        // AimRingState.None: tolerate brief occlusion for solid lock & out-of-range
        if (_firstSolidMs is not null && _lastSolidMs is not null &&
            (nowMs - _lastSolidMs.Value) > _options.SolidOcclusionGraceMs)
        {
            _firstSolidMs = null;
            _lastSolidMs = null;
            _solidMissingShadowStreak = 0;
            _solidCenterSteps = 0;
            _solidStallStreak = 0;
        }

        if (_outOfRangeSinceMs is not null && _lastOutOfRangeMs is not null &&
            (nowMs - _lastOutOfRangeMs.Value) > OutOfRangeNoneGraceMs)
        {
            _outOfRangeSinceMs = null;
            _lastOutOfRangeMs = null;
        }
    }

    private void StepCancelling(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        // Once the ring turns red on dry land (InvalidTerrain) or Tab reappears, releasing LMB cancels with zero cast.
        if (obs.AimRing.State == AimRingState.InvalidTerrain ||
            (obs.CurrentTool.TabVisible && obs.AimRing.State == AimRingState.None))
        {
            _lastCastEndedMs = nowMs;
            // Guard against transient Tab-hidden frames while the rod lowers after a red-ring cancel.
            if (!obs.CurrentTool.TabVisible)
                _postRetractGuardUntilMs = nowMs + PostRetractGuardMs;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        // Fallback if no dry land is reachable within CancelDragTimeoutMs (e.g. surrounded by water): release & retract.
        long cancelTimeoutMs = _options.BankPatrol
            ? Math.Clamp(_options.CancelDragTimeoutMs, 2200, 3200)
            : _options.CancelDragTimeoutMs;
        long elapsedMs = nowMs - _stageEnteredMs;
        if (elapsedMs >= cancelTimeoutMs)
        {
            _lastCastEndedMs = nowMs;
            _lastRetractClickMs = _retractTabSinceMs = null;
            _retractClickCount = 0;
            EnterStage(FishingAssistStage.Retracting, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        // Never emit raw relative mouse drags when Tab HUD is visible or no aim ring is active:
        // outside aiming mode, relative mouse movement rotates the 3D navigation camera!
        _aimTabHiddenStreak = obs.CurrentTool.TabVisible ? 0 : _aimTabHiddenStreak + 1;
        if (obs.CurrentTool.TabVisible ||
            obs.AimRing.State == AimRingState.None ||
            _aimTabHiddenStreak < 2)
            return;

        if (_lastCancelDragMs is null || (nowMs - _lastCancelDragMs.Value) >= CancelDragStepMs)
        {
            int dx = 0;
            int dy = _options.BankPatrol ? 750 : 140;
            if (_options.BankPatrol)
            {
                bool hasRing = obs.AimRing.NormalizedCenter.X > 0f || obs.AimRing.NormalizedCenter.Y > 0f;
                // First pull inward toward the player's feet (center-bottom dry beach) instead of sweeping out to sea;
                // only sweep laterally left/right if center-bottom did not hit dry land.
                if (elapsedMs < 700)
                {
                    if (hasRing)
                    {
                        double toCenterX = 0.48 - obs.AimRing.NormalizedCenter.X;
                        dx = Math.Clamp((int)Math.Round(toCenterX * 3200.0), -750, 750);
                    }
                    else
                    {
                        dx = -350;
                    }
                    dy = 750;
                }
                else if (elapsedMs < 1400)
                {
                    dx = -820;
                    dy = 480;
                }
                else
                {
                    int phase = (int)((elapsedMs - 1400) / 400);
                    dx = (phase % 2 == 0) ? 820 : -820;
                    dy = 520;
                }
            }
            else if (obs.AimRing.NormalizedCenter.X > 0f)
            {
                double errCenter = 0.50 - obs.AimRing.NormalizedCenter.X;
                dx = Math.Clamp((int)Math.Round(errCenter * 260.0), -80, 80);
            }
            // Pull decisively downward toward the dry beach under the player's feet so the ring turns red before releasing LMB.
            cmds.Add(new FishingMouseMoveRelativeCommand(dx, dy));
            _lastCancelDragMs = nowMs;
        }
    }

    private void AbortAimingCleanly(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds, bool blacklistTarget)
    {
        if (blacklistTarget)
        {
            BankCastRejected = _options.BankPatrol;
            LastRejectReason = "AimFailed";
            BlacklistLockedOrCurrentTarget(obs, nowMs);
        }

        // If Tab is still visible and no ring was shown, or ring is already over invalid terrain, release directly to Idle.
        if ((obs.CurrentTool.TabVisible && obs.AimRing.State == AimRingState.None) ||
            obs.AimRing.State == AimRingState.InvalidTerrain)
        {
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        // Otherwise keep LMB held and drag the cast ring onto dry land to cancel cleanly without throwing the bobber.
        _lastCancelDragMs = null;
        _aimTabHiddenStreak = 0;
        EnterStage(FishingAssistStage.Cancelling, nowMs, cmds);
        SetInterval(NormalIntervalMs, cmds);
    }

    private bool UpdateCalibrationAndCheckEdgeStall(
        FishingPoint2f currentRingNorm,
        out bool evaluatedPendingMove,
        out bool fineMoveStalled)
    {
        evaluatedPendingMove = false;
        fineMoveStalled = false;
        if (_prevRingNorm is not { } prev || (_pendingMoveDx == 0 && _pendingMoveDy == 0))
            return false;
        evaluatedPendingMove = true;

        double dnx = currentRingNorm.X - prev.X;
        double dny = currentRingNorm.Y - prev.Y;
        double moved = Math.Sqrt(dnx * dnx + dny * dny);

        if (Math.Abs(_pendingMoveDx) >= 24 && Math.Abs(dnx) >= 0.015 && Math.Sign(_pendingMoveDx) == Math.Sign(dnx))
        {
            double obsScaleX = Math.Clamp(_pendingMoveDx / dnx, MinSteerScale, MaxSteerScale);
            _steerScaleX = _steerScaleX * 0.80 + obsScaleX * 0.20;
        }

        if (Math.Abs(_pendingMoveDy) >= 20 && Math.Abs(dny) >= 0.015 && Math.Sign(_pendingMoveDy) == Math.Sign(dny))
        {
            double obsScaleY = Math.Clamp(_pendingMoveDy / dny, MinSteerScale, MaxSteerScale);
            _steerScaleY = _steerScaleY * 0.80 + obsScaleY * 0.20;
        }

        bool significantCommand = Math.Abs(_pendingMoveDx) >= 24 || Math.Abs(_pendingMoveDy) >= 18;
        if (significantCommand && moved < 0.004)
            fineMoveStalled = true;
        if (significantCommand && _pendingTargetDist >= 0.045 && moved < 0.006)
        {
            _edgeStallStreak++;
        }
        else if (moved >= 0.010)
        {
            _edgeStallStreak = 0;
        }

        _prevRingNorm = null;
        _pendingMoveDx = 0;
        _pendingMoveDy = 0;
        _pendingTargetDist = 0;

        return _edgeStallStreak >= EdgeStallAbortSteps;
    }

    private void StepCasting(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible)
        {
            if ((nowMs - _stageEnteredMs) < _options.CastFlightGraceMs) return;
            BankCastRejected = _options.BankPatrol;
            _lastCastEndedMs = nowMs;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        if ((nowMs - _stageEnteredMs) >= _options.CastFlightGraceMs)
        {
            _biteConsumed = false;
            EnterStage(FishingAssistStage.WaitingBite, nowMs, cmds);
            SetInterval(FastIntervalMs, cmds);
        }
    }

    private void StepWaitingBite(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible || CurrentToolDetector.IsNonFishingTool(_lastKnownTool))
        {
            // A rejected bank cast can hide Tab through the entire flight grace period.
            if (_options.BankPatrol && _waitingFromAutoCast && obs.CurrentTool.TabVisible &&
                nowMs - _stageEnteredMs < 750)
                BankCastRejected = true;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        if (obs.CurrentTool.HasFishingActionUi || obs.Bite.IsBiting || obs.Tension.IsReelIconPresent)
        {
            _waitHudAbsentSinceMs = null;
        }
        else
        {
            _waitAwayStreak = 0;
            _lastWaitDistance = null;
            _waitHudAbsentSinceMs ??= nowMs;
            if ((nowMs - _waitHudAbsentSinceMs.Value) >= WaitBiteHudAbsentAbortMs)
            {
                // Bottom-right fishing HUD disappeared (e.g. chat/menu/map opened):
                // exit cleanly to Idle with zero mouse clicks.
                EnterStage(FishingAssistStage.Idle, nowMs, cmds);
                SetInterval(NormalIntervalMs, cmds);
                return;
            }
        }

        if (!_biteConsumed && obs.Bite.IsBiting && _options.AutoHookOnBiteEnabled)
        {
            _biteConsumed = true;
            _hookSentMs = nowMs;
            cmds.Add(new FishingMouseClickCommand(45));
            EnterStage(FishingAssistStage.Hooking, nowMs, cmds);
            return;
        }

        // Only fresh, persistently distant samples can shorten the hard timeout.
        if (_options.AutoCastEnabled && !obs.IsManualInputBusy && !obs.IsManualMoveHeld &&
            _waitingFromAutoCast && !obs.Bite.IsBiting && !obs.Tension.IsReelIconPresent &&
            obs.CurrentTool.HasFishingActionUi)
        {
            long waitElapsedMs = nowMs - _stageEnteredMs;
            var waitShadow = obs.SafeShadow;
            var limits = _options.Reel;
            if (_landing is { } castPt && waitShadow.SampledAtMs is long sampled &&
                sampled >= _stageEnteredMs && sampled <= nowMs && (_lastWaitShadowMs is null || sampled > _lastWaitShadowMs))
            {
                _lastWaitShadowMs = sampled;
                double Distance(FishingPoint2f center) => double.Hypot(ToNormX(center.X, obs.FrameWidth) - castPt.X,
                    ToNormY(center.Y, obs.FrameHeight) - castPt.Y);
                double? nearest = waitShadow.SafeCandidates.Count > 0
                    ? waitShadow.SafeCandidates.Min(c => Distance(c.Center))
                    : waitShadow.Center is { } center ? Distance(center) : null;
                bool approaching = _lastWaitDistance - nearest >= limits.WaitApproachDelta;
                _lastWaitDistance = nearest;
                _waitAwayStreak = sampled - _stageEnteredMs >= limits.WaitAwayStartMs &&
                    nearest > limits.WaitAwayDistance && !approaching ? _waitAwayStreak + 1 : 0;
            }

            if (_waitAwayStreak >= Math.Max(1, limits.WaitAwaySamples) || waitElapsedMs >= _options.WaitBiteTimeoutMs)
            {
                LastRejectReason = "NoBite";
                cmds.Add(new FishingMouseClickCommand(45));
                _lastCastEndedMs = nowMs;
                EnterStage(FishingAssistStage.Settling, nowMs, cmds);
                SetInterval(NormalIntervalMs, cmds);
            }
        }
    }

    private void StepHooking(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible)
        {
            TryCountCompletedRound();
            _lastCastEndedMs = nowMs;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        long refMs = _hookSentMs ?? _stageEnteredMs;
        if ((nowMs - refMs) >= 1600)
        {
            EnterStage(FishingAssistStage.Settling, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
        }
    }

    // An unavailable capture is not evidence that the round ended or a fish was caught.
    internal IReadOnlyList<FishingActionCommand> StepMissingFrame(long nowMs)
    {
        _reelingConfirmStreak = 0;
        if (_stage != FishingAssistStage.Reeling)
            return Array.Empty<FishingActionCommand>();

        _noLineSinceMs ??= nowMs;
        return _tensionController.Step(TensionLevel.None, nowMs, hasLineEvidence: false);
    }

    private void StepReeling(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        bool iconGone = !obs.Tension.IsReelIconPresent;
        bool timedOut = (nowMs - _stageEnteredMs) >= _options.ReelingTimeoutMs;

        if (iconGone)
            _reelIconAbsentSinceMs ??= nowMs;
        else
            _reelIconAbsentSinceMs = null;

        if (iconGone || !obs.Tension.HasLineEvidence)
            _noLineSinceMs ??= nowMs;
        else
            _noLineSinceMs = null;

        bool noLineAbort = !_reelingFromHook &&
                           !_tensionController.InStartupHold(nowMs) &&
                           _noLineSinceMs is { } noLineStart &&
                           (nowMs - noLineStart) >= NoLineAbortMs;

        bool finished =
            timedOut ||
            obs.CurrentTool.TabVisible ||
            noLineAbort ||
            (!_tensionController.InStartupHold(nowMs) &&
             _reelIconAbsentSinceMs is { } absentSince &&
             (nowMs - absentSince) >= 500);

        if (finished)
        {
            cmds.AddRange(_tensionController.Reset());
            if (!noLineAbort && !timedOut)
                TryCountCompletedRound();
            else
                LastRejectReason = "ReelLost";
            _noLineSinceMs = null;
            EnterStage(FishingAssistStage.Settling, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        cmds.AddRange(_tensionController.Step(
            obs.Tension.Level,
            nowMs,
            obs.Tension.IsFishStalled,
            obs.Tension.FishVel1080PerSec,
            !iconGone && obs.Tension.HasLineEvidence));
    }

    private void StepSettling(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        // Small fish skip Reeling. The catch animation can keep Tab hidden for
        // ~4.6 s after the hook. Wait for actual HUD recovery, never count a timeout.
        long elapsed = nowMs - _stageEnteredMs;
        int timeout = (_hookSentMs.HasValue || _reelingFromHook) ? Math.Max(4500, _options.SettlingTimeoutMs) : _options.SettlingTimeoutMs;
        if (obs.CurrentTool.TabVisible || elapsed >= timeout)
        {
            if (_hookSentMs.HasValue && elapsed < timeout && obs.CurrentTool.TabVisible)
                TryCountCompletedRound();
            _biteConsumed = false;
            _lastCastEndedMs = nowMs;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
        }
    }

    private void TryCountCompletedRound()
    {
        if (_roundCountedForCurrentCast)
            return;
        _roundCountedForCurrentCast = true;
        _completedRounds++;
    }

    private void StepRetracting(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible)
        {
            // A single Tab flash during flight is not a return to the bank HUD.
            _retractTabSinceMs ??= nowMs;
            if (_options.BankPatrol && nowMs - _retractTabSinceMs < 250) return;
            _biteConsumed = false;
            _lastCastEndedMs = nowMs;
            _lastRetractClickMs = null;
            _retractClickCount = 0;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        _retractTabSinceMs = null;
        long elapsed = nowMs - _stageEnteredMs;
        if (elapsed >= RetractTimeoutMs)
        {
            // Never fall into WaitingBite after a cancelled cast; always return cleanly to Idle.
            _lastCastEndedMs = nowMs;
            _lastRetractClickMs = null;
            _retractClickCount = 0;
            _postRetractGuardUntilMs = nowMs + PostRetractGuardMs;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        // Releasing LMB over a white dashed ring casts the bobber into water.
        // Wait for the full cast flight + splash (~1.05s) before sending a single retract click,
        // and wait >=1.8s (longer than the retract animation) before any retry so a second click
        // can never fire right after retracting and accidentally re-cast into empty water.
        if (_retractClickCount >= MaxRetractClicks) return;
        if (!obs.CurrentTool.HasFishingActionUi || obs.IsManualInputBusy || obs.IsManualMoveHeld) return;
        if (elapsed >= RetractInitialDelayMs &&
            (_lastRetractClickMs is null || (nowMs - _lastRetractClickMs.Value) >= RetractRetryIntervalMs))
        {
            _lastRetractClickMs = nowMs;
            _retractClickCount++;
            cmds.Add(new FishingMouseClickCommand(45));
        }
    }

    private void BlacklistLockedOrCurrentTarget(FishingFrameObservation obs, long nowMs)
    {
        var blNorm = _lockedTargetNorm;
        if (blNorm is null && SelectTargetShadow(obs, nowMs) is { } candPt)
        {
            blNorm = new FishingPoint2f(
                (float)ToNormX(candPt.X, obs.FrameWidth),
                (float)ToNormY(candPt.Y, obs.FrameHeight));
        }
        if (blNorm is { } bl)
        {
            BlacklistTarget(bl.X, bl.Y, nowMs);
        }
    }

    private void EnterStage(FishingAssistStage next, long nowMs, List<FishingActionCommand> cmds)
    {
        bool wasHoldingAimStage = _stage is FishingAssistStage.Aiming or FishingAssistStage.Cancelling;
        bool nextHoldsAimStage = next is FishingAssistStage.Aiming or FishingAssistStage.Cancelling;
        if (wasHoldingAimStage && !nextHoldsAimStage)
            ReleaseAimHold(cmds);
        if (_stage == FishingAssistStage.Reeling && next != FishingAssistStage.Reeling)
            cmds.AddRange(_tensionController.Reset());
        _waitingFromAutoCast = next == FishingAssistStage.WaitingBite &&
                               _stage is FishingAssistStage.Aiming or FishingAssistStage.Casting;
        _waitHudAbsentSinceMs = null;
        if (next == FishingAssistStage.Reeling)
            _reelingFromHook = _stage == FishingAssistStage.Hooking || _hookSentMs.HasValue;
        else if (!(next == FishingAssistStage.Settling && _stage == FishingAssistStage.Reeling))
            _reelingFromHook = false;
        if (next != FishingAssistStage.Hooking &&
            !(next == FishingAssistStage.Settling && _stage == FishingAssistStage.Hooking))
            _hookSentMs = null;
        if (next is FishingAssistStage.Idle or FishingAssistStage.Aiming or FishingAssistStage.Casting or FishingAssistStage.WaitingBite or FishingAssistStage.Hooking)
            _roundCountedForCurrentCast = false;
        if (next is FishingAssistStage.Idle or FishingAssistStage.Aiming)
            _aimTabHiddenStreak = 0;
        _invalidTerrainStreak = 0;
        _waitAwayStreak = 0;
        _lastWaitDistance = null;
        _lastWaitShadowMs = null;
        if (next is FishingAssistStage.Idle or FishingAssistStage.Aiming) _landing = null;
        if (next == FishingAssistStage.EquippingRod)
        {
            _wheelRetried = false;
            _rodSelectedMs = null;
        }
        _stage = next;
        _stageEnteredMs = nowMs;
    }

    private void PressAimHold(List<FishingActionCommand> cmds)
    {
        if (_leftHeldByAim) return;
        _leftHeldByAim = true;
        cmds.Add(new FishingMouseButtonCommand(Pressed: true));
    }

    private void ReleaseAimHold(List<FishingActionCommand> cmds)
    {
        if (!_leftHeldByAim) return;
        _leftHeldByAim = false;
        cmds.Add(new FishingMouseButtonCommand(Pressed: false));
    }

    private void ResetAimTracking()
    {
        _firstSolidMs = null;
        _lastSolidMs = null;
        _outOfRangeSinceMs = null;
        _lastOutOfRangeMs = null;
        _lastAimDragMs = null;
        _lastCancelDragMs = null;
        _lockedTargetNorm = null;
        _aimTabHiddenStreak = 0;
        _invalidTerrainStreak = 0;
        _waitAwayStreak = 0;
        _lastWaitDistance = null;
        _lastTargetUpdateMs = null;
        _targetVelNx = 0.0;
        _targetVelNy = 0.0;
        if (_options.BankPatrol)
        {
            _steerScaleX = 3200;
            _steerScaleY = 2800;
        }
        _aimCameraAnchored = false;
        _prevRingNorm = null;
        _pendingMoveDx = 0;
        _pendingMoveDy = 0;
        _pendingTargetDist = 0.0;
        _edgeStallStreak = 0;
        _solidMissingShadowStreak = 0;
        _solidCenterSteps = 0;
        _solidStallStreak = 0;
    }

    internal Func<double, double, bool>? StopTargetFilter { get; init; }

    internal FishingPoint2f? SelectTargetShadow(FishingFrameObservation obs, long nowMs)
    {
        PruneUnreachableTargets(nowMs);
        var shadow = obs.SafeShadow;
        if (shadow.SafeCandidates.Count > 0)
        {
            foreach (var cand in shadow.SafeCandidates)
            {
                if (_options.BankPatrol && cand.Confidence > 0f && cand.Confidence < BankPatrolMinConfidence)
                    continue;
                double nx = ToNormX(cand.Center.X, obs.FrameWidth);
                double ny = ToNormY(cand.Center.Y, obs.FrameHeight);
                if (IsWithinCastRange(nx, ny) && !IsUnreachable(nx, ny))
                    return cand.Center;
            }
            return null;
        }

        if (shadow.Center is { } center)
        {
            double nx = ToNormX(center.X, obs.FrameWidth);
            double ny = ToNormY(center.Y, obs.FrameHeight);
            if (IsWithinCastRange(nx, ny) && !IsUnreachable(nx, ny))
                return center;
        }
        return null;
    }

    private bool IsWithinCastRange(double normX, double normY)
    {
        if (StopTargetFilter?.Invoke(normX, normY) == false) return false;
        if (normY < _options.MinCastNormY || normY > _options.MaxCastNormY)
            return false;
        if (_options.BankPatrol && (normX < BankPatrolMinNormX || normX > BankPatrolMaxNormX))
            return false;

        // Character stands near (0.50, 0.54) in top-down locked BankPatrol vs (0.50, 0.75) in normal view.
        // Rod effective annulus is ~2..6 tiles: filter targets too close to player feet (<0.06) or beyond max range.
        double playerY = _options.BankPatrol ? 0.54 : 0.75;
        double dx = (normX - 0.50) * (16.0 / 9.0) * 0.56;
        double dy = normY - playerY;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (_options.BankPatrol && dist < BankPatrolMinDist)
            return false;
        return dist <= _options.MaxCastDistFromPlayer;
    }

    private FishingPoint2f? TrackAimTargetNorm(FishingFrameObservation obs, long nowMs, FishingPoint2f? ringCenterNorm)
    {
        var shadow = obs.SafeShadow;
        if (shadow.SafeCandidates.Count > 0)
        {
            // On the first live frame after the aiming camera locks, re-anchor from the current frame
            // (allowing a wider match radius since the aiming camera pans/zooms when LMB is pressed).
            // The zoom changes screen coordinates. Track the chosen fish locally, never
            // reacquire an unrelated shadow from a neighbouring pool after zoom.
            double maxRadius = _aimCameraAnchored
                ? (StopTargetFilter is null ? 0.16 : 0.12)
                : (StopTargetFilter is null ? 0.28 : 0.14);
            double bestDistSq = maxRadius * maxRadius;
            ShadowCandidate? closest = null;

            foreach (var cand in shadow.SafeCandidates)
            {
                double nx = ToNormX(cand.Center.X, obs.FrameWidth);
                double ny = ToNormY(cand.Center.Y, obs.FrameHeight);

                // For anchored inland ponds (StopTargetFilter != null), never allow target tracking
                // to jump laterally across a dividing dike onto a neighbouring pond's fish.
                if (StopTargetFilter is not null && _lockedTargetNorm is { } anchorLock)
                {
                    if (Math.Abs(nx - anchorLock.X) > 0.14)
                        continue;
                }

                // Ignore bright halo artifacts sitting right on top of the active cast ring after anchoring.
                if (_aimCameraAnchored && ringCenterNorm is { } rc)
                {
                    bool nearRing = Math.Abs(nx - rc.X) < 0.045 && Math.Abs(ny - rc.Y) < 0.045;
                    bool farFromLock = _lockedTargetNorm is { } lk &&
                                       (Math.Abs(nx - lk.X) > 0.06 || Math.Abs(ny - lk.Y) > 0.06);
                    if (nearRing && farFromLock)
                        continue;
                }

                if (_lockedTargetNorm is { } locked)
                {
                    double dx = nx - locked.X;
                    double dy = ny - locked.Y;
                    double d2 = dx * dx + dy * dy;
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        closest = cand;
                    }
                }
                else if (IsWithinCastRange(nx, ny) && !IsUnreachable(nx, ny))
                {
                    closest = cand;
                    break;
                }
            }

            if (closest is not null)
            {
                var updated = new FishingPoint2f(
                    (float)ToNormX(closest.Center.X, obs.FrameWidth),
                    (float)ToNormY(closest.Center.Y, obs.FrameHeight));

                if (_aimCameraAnchored && _lockedTargetNorm is { } prev && _lastTargetUpdateMs is { } prevMs)
                {
                    double dtSec = (nowMs - prevMs) / 1000.0;
                    if (dtSec is >= 0.04 and <= 0.60)
                    {
                        double ivx = (updated.X - prev.X) / dtSec;
                        double ivy = (updated.Y - prev.Y) / dtSec;
                        if (Math.Sqrt(ivx * ivx + ivy * ivy) <= 0.25)
                        {
                            _targetVelNx = _targetVelNx * 0.55 + ivx * 0.45;
                            _targetVelNy = _targetVelNy * 0.55 + ivy * 0.45;
                        }
                    }
                }
                else
                {
                    _targetVelNx = 0.0;
                    _targetVelNy = 0.0;
                }

                _aimCameraAnchored = true;
                _lockedTargetNorm = updated;
                _lastTargetUpdateMs = nowMs;
                return updated;
            }

            // Re-acquire a live fish shadow if the previously locked point has gone stale (fish swam or aiming
            // camera panned beyond local trackRadius) instead of freezing the dashed ring on empty water until timeout.
            if (_lockedTargetNorm is { } staleLock)
            {
                long staleMs = _lastTargetUpdateMs is { } lastUpd ? (nowMs - lastUpd) : long.MaxValue;
                bool ringParkedAtGhost = ringCenterNorm is { } rcp &&
                    Math.Abs(rcp.X - staleLock.X) <= 0.025 &&
                    Math.Abs(rcp.Y - staleLock.Y) <= 0.025;
                if (staleMs >= (ringParkedAtGhost ? 150 : 280))
                {
                    double reacquireRadius = StopTargetFilter is null ? 0.38 : 0.22;
                    double bestReacquireD2 = reacquireRadius * reacquireRadius;
                    ShadowCandidate? reacquired = null;
                    foreach (var cand in shadow.SafeCandidates)
                    {
                        if (_options.BankPatrol && cand.Confidence > 0f && cand.Confidence < BankPatrolMinConfidence)
                            continue;
                        double nx = ToNormX(cand.Center.X, obs.FrameWidth);
                        double ny = ToNormY(cand.Center.Y, obs.FrameHeight);
                        if (nx is < 0.08 or > 0.92 || ny is < 0.08 or > 0.78)
                            continue;
                        if (StopTargetFilter is not null)
                        {
                            if (!StopTargetFilter(nx, ny) || Math.Abs(nx - staleLock.X) > 0.22)
                                continue;
                        }
                        if (IsUnreachable(nx, ny))
                            continue;
                        if (_aimCameraAnchored && ringCenterNorm is { } rc)
                        {
                            bool nearRing = Math.Abs(nx - rc.X) < 0.045 && Math.Abs(ny - rc.Y) < 0.045;
                            bool farFromLock = Math.Abs(nx - staleLock.X) > 0.06 || Math.Abs(ny - staleLock.Y) > 0.06;
                            if (nearRing && farFromLock)
                                continue;
                        }

                        double dx = nx - staleLock.X;
                        double dy = ny - staleLock.Y;
                        double d2 = dx * dx + dy * dy;
                        if (d2 < bestReacquireD2)
                        {
                            bestReacquireD2 = d2;
                            reacquired = cand;
                        }
                    }

                    if (reacquired is not null)
                    {
                        var updated = new FishingPoint2f(
                            (float)ToNormX(reacquired.Center.X, obs.FrameWidth),
                            (float)ToNormY(reacquired.Center.Y, obs.FrameHeight));
                        UpdateLockedTargetVelocity(updated, nowMs, resetVelocity: true);
                        return updated;
                    }
                }
            }
        }

        if (StopTargetFilter is null && !_aimCameraAnchored && SelectTargetShadow(obs, nowMs) is { } fresh)
        {
            var updated = new FishingPoint2f(
                (float)ToNormX(fresh.X, obs.FrameWidth),
                (float)ToNormY(fresh.Y, obs.FrameHeight));
            _aimCameraAnchored = true;
            _lockedTargetNorm = updated;
            _lastTargetUpdateMs = nowMs;
            return updated;
        }

        return _lockedTargetNorm;
    }

    private FishingPoint2f? TryResolveSolidCenterTarget(
        FishingFrameObservation obs,
        long nowMs,
        FishingPoint2f ringCenterNorm,
        out bool liveOnThisFrame)
    {
        liveOnThisFrame = false;
        var shadow = obs.SafeShadow;
        if (shadow.SafeCandidates.Count > 0)
        {
            // First try tracking our locked fish candidate if it is still near the active solid ring.
            if (_lockedTargetNorm is { } locked)
            {
                double trackRadius = _aimCameraAnchored
                    ? (StopTargetFilter is null ? 0.16 : 0.12)
                    : (StopTargetFilter is null ? 0.28 : 0.14);
                double bestLockD2 = trackRadius * trackRadius;
                ShadowCandidate? lockedMatch = null;
                foreach (var cand in shadow.SafeCandidates)
                {
                    double nx = ToNormX(cand.Center.X, obs.FrameWidth);
                    double ny = ToNormY(cand.Center.Y, obs.FrameHeight);
                    if (StopTargetFilter is not null && Math.Abs(nx - locked.X) > 0.14)
                        continue;
                    double dx = nx - locked.X;
                    double dy = ny - locked.Y;
                    double d2 = dx * dx + dy * dy;
                    if (d2 < bestLockD2)
                    {
                        bestLockD2 = d2;
                        lockedMatch = cand;
                    }
                }

                if (lockedMatch is not null)
                {
                    var matchedNorm = new FishingPoint2f(
                        (float)ToNormX(lockedMatch.Center.X, obs.FrameWidth),
                        (float)ToNormY(lockedMatch.Center.Y, obs.FrameHeight));
                    double ringDist = Math.Sqrt(
                        Math.Pow(matchedNorm.X - ringCenterNorm.X, 2) +
                        Math.Pow(matchedNorm.Y - ringCenterNorm.Y, 2));
                    if (ringDist <= 0.14)
                    {
                        UpdateLockedTargetVelocity(matchedNorm, nowMs);
                        liveOnThisFrame = true;
                        return matchedNorm;
                    }
                }
            }

            // Otherwise, if the white ring actually locked onto a nearby fish shadow (e.g. second fish),
            // center onto THAT fish rather than dragging off a solid lock toward a distant fish.
            const double nearRingRadius = 0.11;
            double bestRingD2 = nearRingRadius * nearRingRadius;
            ShadowCandidate? nearestToRing = null;
            foreach (var cand in shadow.SafeCandidates)
            {
                double nx = ToNormX(cand.Center.X, obs.FrameWidth);
                double ny = ToNormY(cand.Center.Y, obs.FrameHeight);
                if (StopTargetFilter?.Invoke(nx, ny) == false)
                    continue;
                double dx = nx - ringCenterNorm.X;
                double dy = ny - ringCenterNorm.Y;
                double d2 = dx * dx + dy * dy;
                if (d2 < bestRingD2)
                {
                    bestRingD2 = d2;
                    nearestToRing = cand;
                }
            }

            if (nearestToRing is not null)
            {
                var snappedNorm = new FishingPoint2f(
                    (float)ToNormX(nearestToRing.Center.X, obs.FrameWidth),
                    (float)ToNormY(nearestToRing.Center.Y, obs.FrameHeight));
                UpdateLockedTargetVelocity(snappedNorm, nowMs, resetVelocity: true);
                liveOnThisFrame = true;
                return snappedNorm;
            }

            return null;
        }

        if (shadow.Center is { } rawCenter)
        {
            var norm = new FishingPoint2f(
                (float)ToNormX(rawCenter.X, obs.FrameWidth),
                (float)ToNormY(rawCenter.Y, obs.FrameHeight));
            double ringDist = Math.Sqrt(
                Math.Pow(norm.X - ringCenterNorm.X, 2) +
                Math.Pow(norm.Y - ringCenterNorm.Y, 2));
            if (ringDist <= 0.14)
            {
                UpdateLockedTargetVelocity(norm, nowMs);
                liveOnThisFrame = true;
                return norm;
            }
            return null;
        }

        // Fish shadow occluded on this frame: only reuse _lockedTargetNorm if it is near the solid ring.
        if (_lockedTargetNorm is { } fallbackLocked)
        {
            double ringDist = Math.Sqrt(
                Math.Pow(fallbackLocked.X - ringCenterNorm.X, 2) +
                Math.Pow(fallbackLocked.Y - ringCenterNorm.Y, 2));
            if (ringDist <= 0.11)
                return fallbackLocked;
        }
        return null;
    }

    private void UpdateLockedTargetVelocity(FishingPoint2f updated, long nowMs, bool resetVelocity = false)
    {
        if (!resetVelocity && _aimCameraAnchored && _lockedTargetNorm is { } prev && _lastTargetUpdateMs is { } prevMs)
        {
            double dtSec = (nowMs - prevMs) / 1000.0;
            if (dtSec is >= 0.04 and <= 0.60)
            {
                double ivx = (updated.X - prev.X) / dtSec;
                double ivy = (updated.Y - prev.Y) / dtSec;
                if (Math.Sqrt(ivx * ivx + ivy * ivy) <= 0.25)
                {
                    _targetVelNx = _targetVelNx * 0.55 + ivx * 0.45;
                    _targetVelNy = _targetVelNy * 0.55 + ivy * 0.45;
                }
            }
        }
        else
        {
            _targetVelNx = 0.0;
            _targetVelNy = 0.0;
        }

        _aimCameraAnchored = true;
        _lockedTargetNorm = updated;
        _lastTargetUpdateMs = nowMs;
    }

    private void BlacklistTarget(double normX, double normY, long nowMs)
    {
        PruneUnreachableTargets(nowMs);
        _unreachableTargets.Add((normX, normY, nowMs + _options.UnreachableCooldownMs));
    }

    private void PruneUnreachableTargets(long nowMs)
    {
        for (int i = _unreachableTargets.Count - 1; i >= 0; i--)
        {
            if (nowMs >= _unreachableTargets[i].ExpireMs)
                _unreachableTargets.RemoveAt(i);
        }
    }

    private bool IsUnreachable(double normX, double normY)
    {
        double r2 = _options.UnreachableRadiusNorm * _options.UnreachableRadiusNorm;
        foreach (var item in _unreachableTargets)
        {
            double dx = normX - item.NormX;
            double dy = normY - item.NormY;
            if ((dx * dx + dy * dy) <= r2)
                return true;
        }
        return false;
    }

    private static double ToNormX(float x, int frameWidth) =>
        x is >= 0f and <= 1f ? x : Math.Clamp(x / Math.Max(1.0, frameWidth), 0.0, 1.0);

    private static double ToNormY(float y, int frameHeight) =>
        y is >= 0f and <= 1f ? y : Math.Clamp(y / Math.Max(1.0, frameHeight), 0.0, 1.0);

    private void SetInterval(int intervalMs, List<FishingActionCommand> cmds)
    {
        if (_currentIntervalMs == intervalMs) return;
        _currentIntervalMs = intervalMs;
        cmds.Add(new FishingSetIntervalCommand(intervalMs));
    }
}
