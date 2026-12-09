using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.Common;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Deterministic state machine for fishing assist (Tool guard + Auto-Cast Aiming + Bite Hook + Reeling tension control).
/// Hardened so non-fishing tools (e.g. BeachClamp) or stray UI icons can never hijack mouse control.
/// </summary>
public sealed class FishingReelAssistEngine
{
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
    private const int AimDragCooldownMs = 130;
    private const double DefaultSteerScaleX = 950.0;
    private const double DefaultSteerScaleY = 750.0;
    private const double MinSteerScale = 400.0;
    private const double MaxSteerScale = 2600.0;
    private const int AimDragMaxDx = 140;
    private const int AimDragMaxDy = 95;
    private const int CancelDragStepMs = 80;
    private const int EdgeStallAbortSteps = 3;
    private const int RetractTimeoutMs = 3600;
    private const int PostRetractGuardMs = 1200;
    private const int WaitBiteHudAbsentAbortMs = 2000;

    private FishingControlOptions _options;
    private readonly FishingTensionController _tensionController;
    private readonly FishingSightingWindow _sightingWindow = new();

    private FishingAssistStage _stage = FishingAssistStage.Idle;
    private long _stageEnteredMs;
    private int _completedRounds;
    private int _emptyHandStreak;
    private long? _lastTabTapMs;
    private long? _hookSentMs;
    private long? _reelIconAbsentSinceMs;
    private long? _noLineSinceMs;
    private long? _waitHudAbsentSinceMs;
    private int _reelingConfirmStreak;
    private FishingToolType _lastKnownTool = FishingToolType.Unknown;
    private bool _biteConsumed;
    private bool _waitingFromAutoCast;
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
    private long? _lastRetractClickMs;
    private long? _dragShadowLostSinceMs;
    private FishingPoint2f? _lastKnownAimShadowNorm;
    private FishingPoint2f? _lastKnownAimRingNorm;
    private bool _shouldPausePatrol;
    private readonly List<(double NormX, double NormY, long ExpireMs)> _unreachableTargets = new();

    public FishingReelAssistEngine(FishingControlOptions? options = null)
    {
        _options = options ?? new FishingControlOptions();
        _tensionController = new FishingTensionController(_options);
        _sightingWindow.ConfigureFrom(_options);
    }

    public FishingControlOptions Options
    {
        get => _options;
        set
        {
            _options = value ?? new FishingControlOptions();
            _tensionController.Options = _options;
            _sightingWindow.ConfigureFrom(_options);
        }
    }

    public FishingAssistStage Stage => _stage;
    public TensionPhase TensionPhase => _tensionController.Phase;
    public bool IsHoldingReel => _tensionController.IsHolding;
    public bool IsHoldingAim => _leftHeldByAim;
    public bool ShouldPausePatrol => _shouldPausePatrol;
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
        _hookSentMs = null;
        _reelIconAbsentSinceMs = null;
        _noLineSinceMs = null;
        _waitHudAbsentSinceMs = null;
        _reelingConfirmStreak = 0;
        _lastKnownTool = FishingToolType.Unknown;
        _biteConsumed = false;
        _waitingFromAutoCast = false;
        _shadowConfirmStreak = 0;
        _shouldPausePatrol = false;
        _sightingWindow.Reset();
        ResetAimTracking();
        _lastCastEndedMs = null;
        _lastYawAdjustMs = null;
        _idleYawAttempts = 0;
        _lastRetractClickMs = null;
        _lastCancelDragMs = null;
        _postRetractGuardUntilMs = null;
        _unreachableTargets.Clear();
        return cmds;
    }

    public IReadOnlyList<FishingActionCommand> Step(FishingFrameObservation obs)
    {
        var cmds = new List<FishingActionCommand>();
        long nowMs = obs.TimestampMs;

        // Track last explicitly recognized tool (FishingRod vs BeachClamp/BugNet/Axe/etc.)
        if (obs.CurrentTool.Tool != FishingToolType.Unknown)
        {
            _lastKnownTool = obs.CurrentTool.Tool;
        }

        // Hard guard #1: if a non-fishing tool (e.g. BeachClamp / BugNet / Axe / Hands) is detected,
        // immediately abort any fishing stage and release mouse input.
        if (CurrentToolDetector.IsNonFishingTool(obs.CurrentTool.Tool))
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
            if (_stage == FishingAssistStage.EquippingRod)
            {
                StepEquippingRod(obs, nowMs, cmds);
            }
            return cmds;
        }

        // Hard guard #2: if the Tab tool wheel is open during active fishing stages,
        // immediately release mouse and return to Idle.
        if (obs.ToolWheel.IsOpen && _stage is FishingAssistStage.Aiming or FishingAssistStage.Cancelling or FishingAssistStage.Casting or FishingAssistStage.WaitingBite or FishingAssistStage.Hooking or FishingAssistStage.Reeling)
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
                TryClickRodSlot(obs, cmds);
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
                _shouldPausePatrol = false;
                _sightingWindow.Reset();
                _idleYawAttempts = 0;
                return;
            }

            if (_lastCastEndedMs is { } lastEnded && (nowMs - lastEnded) < _options.CastCooldownMs)
            {
                _shadowConfirmStreak = 0;
                _shouldPausePatrol = false;
                _sightingWindow.Reset();
                return;
            }

            var targetPt = SelectTargetShadow(obs, nowMs);
            if (_options.UseTimeBasedSighting)
            {
                FishingPoint2f? targetNorm = targetPt is { } rawPt
                    ? new FishingPoint2f((float)ToNormX(rawPt.X, obs.FrameWidth), (float)ToNormY(rawPt.Y, obs.FrameHeight))
                    : null;
                _sightingWindow.Record(nowMs, targetNorm);
                var sighting = _sightingWindow.Evaluate(nowMs);
                _shouldPausePatrol = sighting.ShouldPausePatrol;

                if (_options.RequireShadowBeforeCast && !sighting.IsConfirmed)
                    return;

                if (targetPt is null && sighting.ConsensusNorm is { } consensus)
                {
                    targetPt = new FishingPoint2f(
                        consensus.X * Math.Max(1, obs.FrameWidth),
                        consensus.Y * Math.Max(1, obs.FrameHeight));
                }
            }
            else if (_options.RequireShadowBeforeCast)
            {
                if (targetPt is null)
                {
                    _shadowConfirmStreak = 0;
                    _shouldPausePatrol = false;
                    return;
                }

                _shouldPausePatrol = true;
                _shadowConfirmStreak++;
                if (_shadowConfirmStreak < Math.Max(1, _options.ShadowConfirmFrames))
                    return;
            }

            if (targetPt is { } pt &&
                _options.AutoAimYawEnabled &&
                _idleYawAttempts < MaxIdleYawAttempts)
            {
                double normX = ToNormX(pt.X, obs.FrameWidth);
                double errX = normX - 0.5;
                if (Math.Abs(errX) > AimYawDeadzone)
                {
                    if (_lastYawAdjustMs is null || (nowMs - _lastYawAdjustMs.Value) >= AimYawCooldownMs)
                    {
                        int rawDx = (int)Math.Round(errX * AimYawGainPx);
                        if (rawDx == 0) rawDx = errX > 0 ? 12 : -12;
                        int dx = Math.Clamp(rawDx, -AimYawMaxStepPx, AimYawMaxStepPx);
                        cmds.Add(new FishingMouseMoveRelativeCommand(dx, 0));
                        _lastYawAdjustMs = nowMs;
                        _idleYawAttempts++;
                    }
                    return;
                }
            }

            _shadowConfirmStreak = 0;
            _shouldPausePatrol = false;
            _sightingWindow.Reset();
            ResetAimTracking();
            _idleYawAttempts = 0;
            if (targetPt is { } lockedPt)
            {
                _lockedTargetNorm = new FishingPoint2f(
                    (float)ToNormX(lockedPt.X, obs.FrameWidth),
                    (float)ToNormY(lockedPt.Y, obs.FrameHeight));
                _lastKnownAimShadowNorm = _lockedTargetNorm;
            }
            EnterStage(FishingAssistStage.Aiming, nowMs, cmds);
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
        if (obs.CurrentTool.TabVisible && obs.CurrentTool.Tool == FishingToolType.FishingRod)
        {
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            return;
        }

        if (obs.ToolWheel.IsOpen)
        {
            if (TryClickRodSlot(obs, cmds))
            {
                EnterStage(FishingAssistStage.Idle, nowMs, cmds);
                return;
            }
        }
        else if (_lastTabTapMs is null || (nowMs - _lastTabTapMs.Value) >= 1200)
        {
            _lastTabTapMs = nowMs;
            cmds.Add(new FishingKeyTapCommand("Tab", 45));
        }

        if ((nowMs - _stageEnteredMs) >= 3500)
        {
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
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

        // Priority 1: Solid lock immediately confirms & releases without waiting on shadow re-detection.
        if (ring == AimRingState.SolidLocked)
        {
            _outOfRangeSinceMs = null;
            _lastOutOfRangeMs = null;
            _firstSolidMs ??= nowMs;
            _lastSolidMs = nowMs;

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

        // Fast-fail if the game rejected the LMB hold (e.g. character still finishing a movement animation):
        // Tab stays visible and no aim ring appears, so release right away without entering Retracting.
        if (obs.CurrentTool.TabVisible &&
            ring == AimRingState.None &&
            (nowMs - _stageEnteredMs) >= _options.AimEntryRejectMs)
        {
            _lastCastEndedMs = nowMs;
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
            _outOfRangeSinceMs ??= nowMs;
            _lastOutOfRangeMs = nowMs;

            bool hasRingCenter = obs.AimRing.NormalizedCenter.X > 0f || obs.AimRing.NormalizedCenter.Y > 0f;
            if (hasRingCenter)
                _lastKnownAimRingNorm = obs.AimRing.NormalizedCenter;

            // Drag-float brief shadow loss grace (1500ms) & 1.5x arrival fallback:
            // If fish shadow disappears momentarily due to water splash/occlusion while dragging the bobber,
            // grant DragShadowLossGraceMs; if still lost on timeout, release into WaitingBite when bobber is
            // within 1.5x ArrivalDistanceThresholdNorm of last known shadow, otherwise abort cleanly.
            bool hasLiveShadow = obs.SafeShadow.SafeCandidates.Count > 0 || obs.SafeShadow.Center is not null;
            if (hasLiveShadow)
            {
                _dragShadowLostSinceMs = null;
            }
            else if ((_lastKnownAimShadowNorm ?? _lockedTargetNorm) is { } lastShadow)
            {
                _dragShadowLostSinceMs ??= nowMs;
                long lostMs = nowMs - _dragShadowLostSinceMs.Value;
                if (lostMs >= _options.DragShadowLossGraceMs)
                {
                    var bobberPos = hasRingCenter ? obs.AimRing.NormalizedCenter : _lastKnownAimRingNorm;
                    if (bobberPos is { } bp)
                    {
                        double dx = bp.X - lastShadow.X;
                        double dy = bp.Y - lastShadow.Y;
                        double dist = Math.Sqrt(dx * dx + dy * dy);
                        if (dist <= _options.ArrivalDistanceThresholdNorm * 1.5)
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
                            return;
                        }
                    }

                    _lastCastEndedMs = nowMs;
                    AbortAimingCleanly(obs, nowMs, cmds, blacklistTarget: true);
                    return;
                }

                // Inside shadow-loss grace window: hold bobber steady and wait for shadow re-appearance.
                return;
            }

            if (hasRingCenter && UpdateCalibrationAndCheckEdgeStall(obs.AimRing.NormalizedCenter))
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
            if (_options.AutoAimYawEnabled && hasRingCenter)
            {
                var ringCenter = obs.AimRing.NormalizedCenter;
                var targetNorm = TrackAimTargetNorm(obs, nowMs, ringCenter);
                if (targetNorm is { } tn)
                {
                    _lastKnownAimShadowNorm = tn;
                    if (_lastAimDragMs is null || (nowMs - _lastAimDragMs.Value) >= AimDragCooldownMs)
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
                            int dx = Math.Clamp((int)Math.Round(errNx * _steerScaleX), -AimDragMaxDx, AimDragMaxDx);
                            int dy = Math.Clamp((int)Math.Round(errNy * _steerScaleY), -AimDragMaxDy, AimDragMaxDy);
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
            }
            return;
        }

        if (ring == AimRingState.InvalidTerrain)
        {
            // Ring started over dry land: nudge toward the target water shadow.
            _firstSolidMs = null;
            _lastSolidMs = null;
            _outOfRangeSinceMs ??= nowMs;
            _lastOutOfRangeMs = nowMs;

            if ((nowMs - _outOfRangeSinceMs.Value) >= _options.OutOfRangeTimeoutMs)
            {
                _lastCastEndedMs = nowMs;
                BlacklistLockedOrCurrentTarget(obs, nowMs);
                // Already over invalid terrain (red ring), so releasing LMB cancels cleanly with zero cast!
                EnterStage(FishingAssistStage.Idle, nowMs, cmds);
                SetInterval(NormalIntervalMs, cmds);
                return;
            }

            if (_options.AutoAimYawEnabled &&
                (_lastAimDragMs is null || (nowMs - _lastAimDragMs.Value) >= AimDragCooldownMs))
            {
                var ringCenter = obs.AimRing.NormalizedCenter;
                var targetNorm = TrackAimTargetNorm(obs, nowMs, ringCenter);
                if (targetNorm is { } tn && (ringCenter.X > 0f || ringCenter.Y > 0f))
                {
                    int dx = Math.Clamp((int)Math.Round((tn.X - ringCenter.X) * _steerScaleX), -AimDragMaxDx, AimDragMaxDx);
                    int dy = Math.Clamp((int)Math.Round((tn.Y - ringCenter.Y) * _steerScaleY), -AimDragMaxDy, AimDragMaxDy);
                    if (dx != 0 || dy != 0)
                    {
                        cmds.Add(new FishingMouseMoveRelativeCommand(dx, dy));
                        _lastAimDragMs = nowMs;
                    }
                }
            }
            return;
        }

        // AimRingState.None: tolerate brief occlusion for solid lock & out-of-range
        if (_firstSolidMs is not null && _lastSolidMs is not null &&
            (nowMs - _lastSolidMs.Value) > _options.SolidOcclusionGraceMs)
        {
            _firstSolidMs = null;
            _lastSolidMs = null;
        }

        if (_outOfRangeSinceMs is not null && _lastOutOfRangeMs is not null &&
            (nowMs - _lastOutOfRangeMs.Value) > OutOfRangeNoneGraceMs)
        {
            _outOfRangeSinceMs = null;
            _lastOutOfRangeMs = null;
        }

        // Gentle sweep toward target shadow if ring hasn't been detected after 350ms
        if (_options.AutoAimYawEnabled &&
            !obs.CurrentTool.TabVisible &&
            _firstSolidMs is null &&
            (nowMs - _stageEnteredMs) >= 350 &&
            (_lastAimDragMs is null || (nowMs - _lastAimDragMs.Value) >= Math.Max(220, AimDragCooldownMs)))
        {
            var targetNorm = TrackAimTargetNorm(obs, nowMs, null);
            if (targetNorm is { } tn)
            {
                double errNx = tn.X - 0.50;
                double errNy = tn.Y - 0.45;
                int dx = Math.Clamp((int)Math.Round(errNx * 400.0), -60, 60);
                int dy = Math.Clamp((int)Math.Round(errNy * 300.0), -40, 40);
                if (dx != 0 || dy != 0)
                {
                    cmds.Add(new FishingMouseMoveRelativeCommand(dx, dy));
                    _lastAimDragMs = nowMs;
                }
            }
        }
    }

    private void StepCancelling(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        // Once the ring turns red on dry land (InvalidTerrain) or Tab reappears, releasing LMB cancels with zero cast.
        if (obs.AimRing.State == AimRingState.InvalidTerrain || obs.CurrentTool.TabVisible)
        {
            _lastCastEndedMs = nowMs;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        // Fallback if no dry land is reachable within CancelDragTimeoutMs (e.g. surrounded by water): release & retract.
        if ((nowMs - _stageEnteredMs) >= _options.CancelDragTimeoutMs)
        {
            _lastCastEndedMs = nowMs;
            _lastRetractClickMs = null;
            EnterStage(FishingAssistStage.Retracting, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        if (_lastCancelDragMs is null || (nowMs - _lastCancelDragMs.Value) >= CancelDragStepMs)
        {
            int dx = 0;
            if (obs.AimRing.NormalizedCenter.X > 0f)
            {
                double errCenter = 0.50 - obs.AimRing.NormalizedCenter.X;
                dx = Math.Clamp((int)Math.Round(errCenter * 220.0), -65, 65);
            }
            cmds.Add(new FishingMouseMoveRelativeCommand(dx, 95));
            _lastCancelDragMs = nowMs;
        }
    }

    private void AbortAimingCleanly(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds, bool blacklistTarget)
    {
        if (blacklistTarget)
        {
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
        EnterStage(FishingAssistStage.Cancelling, nowMs, cmds);
        SetInterval(NormalIntervalMs, cmds);
    }

    private bool UpdateCalibrationAndCheckEdgeStall(FishingPoint2f currentRingNorm)
    {
        if (_prevRingNorm is not { } prev || (_pendingMoveDx == 0 && _pendingMoveDy == 0))
            return false;

        double dnx = currentRingNorm.X - prev.X;
        double dny = currentRingNorm.Y - prev.Y;
        double moved = Math.Sqrt(dnx * dnx + dny * dny);

        if (Math.Abs(_pendingMoveDx) >= 20 && Math.Abs(dnx) >= 0.008 && Math.Sign(_pendingMoveDx) == Math.Sign(dnx))
        {
            double obsScaleX = Math.Clamp(_pendingMoveDx / dnx, MinSteerScale, MaxSteerScale);
            _steerScaleX = _steerScaleX * 0.60 + obsScaleX * 0.40;
        }

        if (Math.Abs(_pendingMoveDy) >= 16 && Math.Abs(dny) >= 0.008 && Math.Sign(_pendingMoveDy) == Math.Sign(dny))
        {
            double obsScaleY = Math.Clamp(_pendingMoveDy / dny, MinSteerScale, MaxSteerScale);
            _steerScaleY = _steerScaleY * 0.60 + obsScaleY * 0.40;
        }

        bool significantCommand = Math.Abs(_pendingMoveDx) >= 24 || Math.Abs(_pendingMoveDy) >= 18;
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

        // Only auto-retract on timeout when THIS round was cast by AutoCast AND the fishing HUD is still visible.
        if (_options.AutoCastEnabled &&
            _waitingFromAutoCast &&
            obs.CurrentTool.HasFishingActionUi &&
            (nowMs - _stageEnteredMs) >= _options.WaitBiteTimeoutMs)
        {
            cmds.Add(new FishingMouseClickCommand(45));
            _lastCastEndedMs = nowMs;
            EnterStage(FishingAssistStage.Settling, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
        }
    }

    private void StepHooking(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible)
        {
            _completedRounds++;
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

    private void StepReeling(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        bool iconGone = !obs.Tension.IsReelIconPresent;
        bool timedOut = (nowMs - _stageEnteredMs) >= _options.ReelingTimeoutMs;

        if (iconGone)
            _reelIconAbsentSinceMs ??= nowMs;
        else
            _reelIconAbsentSinceMs = null;

        if (!obs.Tension.HasLineEvidence)
            _noLineSinceMs ??= nowMs;
        else
            _noLineSinceMs = null;

        bool noLineAbort = !_tensionController.InStartupHold(nowMs) &&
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
            if (!noLineAbort)
                _completedRounds++;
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
            obs.Tension.HasLineEvidence));
    }

    private void StepSettling(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible || (nowMs - _stageEnteredMs) >= _options.SettlingTimeoutMs)
        {
            _biteConsumed = false;
            _lastCastEndedMs = nowMs;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
        }
    }

    private void StepRetracting(FishingFrameObservation obs, long nowMs, List<FishingActionCommand> cmds)
    {
        if (obs.CurrentTool.TabVisible)
        {
            _biteConsumed = false;
            _lastCastEndedMs = nowMs;
            _lastRetractClickMs = null;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        long elapsed = nowMs - _stageEnteredMs;
        if (elapsed >= RetractTimeoutMs)
        {
            _lastCastEndedMs = nowMs;
            _lastRetractClickMs = null;
            _postRetractGuardUntilMs = nowMs + PostRetractGuardMs;
            EnterStage(FishingAssistStage.Idle, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        // Wait 450ms after releasing LMB so any unintended cast finishes flying before clicking to retract.
        if (elapsed >= 450 && (_lastRetractClickMs is null || (nowMs - _lastRetractClickMs.Value) >= 800))
        {
            _lastRetractClickMs = nowMs;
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
        _lastTargetUpdateMs = null;
        _targetVelNx = 0.0;
        _targetVelNy = 0.0;
        _aimCameraAnchored = false;
        _prevRingNorm = null;
        _pendingMoveDx = 0;
        _pendingMoveDy = 0;
        _pendingTargetDist = 0.0;
        _edgeStallStreak = 0;
        _dragShadowLostSinceMs = null;
        _lastKnownAimShadowNorm = null;
        _lastKnownAimRingNorm = null;
    }

    private FishingPoint2f? SelectTargetShadow(FishingFrameObservation obs, long nowMs)
    {
        PruneUnreachableTargets(nowMs);
        var shadow = obs.SafeShadow;
        if (shadow.SafeCandidates.Count > 0)
        {
            foreach (var cand in shadow.SafeCandidates)
            {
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
        if (normY < _options.MinCastNormY || normY > _options.MaxCastNormY)
            return false;

        // Character stands around (0.50, 0.75) in 16:9 view; aspect-adjusted distance rejects deep-sea / edge shadows.
        double dx = (normX - 0.50) * (16.0 / 9.0) * 0.56;
        double dy = normY - 0.75;
        return Math.Sqrt(dx * dx + dy * dy) <= _options.MaxCastDistFromPlayer;
    }

    private FishingPoint2f? TrackAimTargetNorm(FishingFrameObservation obs, long nowMs, FishingPoint2f? ringCenterNorm)
    {
        var shadow = obs.SafeShadow;
        if (shadow.SafeCandidates.Count > 0)
        {
            // On the first live frame after the aiming camera locks, re-anchor from the current frame
            // (allowing a wider match radius since the aiming camera pans/zooms when LMB is pressed).
            double maxRadius = !_aimCameraAnchored ? 0.28 : 0.16;
            double bestDistSq = maxRadius * maxRadius;
            ShadowCandidate? closest = null;

            foreach (var cand in shadow.SafeCandidates)
            {
                double nx = ToNormX(cand.Center.X, obs.FrameWidth);
                double ny = ToNormY(cand.Center.Y, obs.FrameHeight);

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
        }

        if (!_aimCameraAnchored && SelectTargetShadow(obs, nowMs) is { } fresh)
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
