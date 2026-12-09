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
    private const int AimDragCooldownMs = 160;
    private const double AimDragGainX = 900.0;
    private const double AimDragGainY = 700.0;
    private const int AimDragMaxDx = 120;
    private const int AimDragMaxDy = 80;

    private FishingControlOptions _options;
    private readonly FishingTensionController _tensionController;

    private FishingAssistStage _stage = FishingAssistStage.Idle;
    private long _stageEnteredMs;
    private int _completedRounds;
    private int _emptyHandStreak;
    private long? _lastTabTapMs;
    private long? _hookSentMs;
    private long? _reelIconAbsentSinceMs;
    private long? _noLineSinceMs;
    private int _reelingConfirmStreak;
    private FishingToolType _lastKnownTool = FishingToolType.Unknown;
    private bool _biteConsumed;
    private int _currentIntervalMs = NormalIntervalMs;

    // Auto-cast & aiming state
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
    private FishingPoint2f? _lockedTargetNorm;
    private long? _lastRetractClickMs;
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
        _reelingConfirmStreak = 0;
        _lastKnownTool = FishingToolType.Unknown;
        _biteConsumed = false;
        _shadowConfirmStreak = 0;
        ResetAimTracking();
        _lastCastEndedMs = null;
        _lastYawAdjustMs = null;
        _idleYawAttempts = 0;
        _lastRetractClickMs = null;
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

        // Hard guard #2: if the Tab tool wheel is open during Aiming/Casting/WaitingBite/Hooking/Reeling,
        // immediately release mouse and return to Idle.
        if (obs.ToolWheel.IsOpen && _stage is FishingAssistStage.Aiming or FishingAssistStage.Casting or FishingAssistStage.WaitingBite or FishingAssistStage.Hooking or FishingAssistStage.Reeling)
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

        // Bobber is in water (Tab badge hidden) -> only monitor bite if last known tool is NOT a non-fishing tool
        if (!obs.CurrentTool.TabVisible)
        {
            if (CurrentToolDetector.IsNonFishingTool(_lastKnownTool))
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

        // Standing idle with Tab badge visible: check if FishingRod is equipped
        if (obs.CurrentTool.Tool == FishingToolType.FishingRod)
        {
            _emptyHandStreak = 0;

            if (!_options.AutoCastEnabled)
                return;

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
            ResetAimTracking();
            _idleYawAttempts = 0;
            if (targetPt is { } lockedPt)
            {
                _lockedTargetNorm = new FishingPoint2f(
                    (float)ToNormX(lockedPt.X, obs.FrameWidth),
                    (float)ToNormY(lockedPt.Y, obs.FrameHeight));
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

        // Anti-deadlock aiming timeout regardless of ring state: releasing LMB casts the rod in-game,
        // so blacklist the unreachable target and enter Retracting to pull back any stray bobber.
        if ((nowMs - _stageEnteredMs) >= _options.AimingTimeoutMs)
        {
            BlacklistLockedOrCurrentTarget(obs, nowMs);
            _lastCastEndedMs = nowMs;
            _lastRetractClickMs = null;
            EnterStage(FishingAssistStage.Retracting, nowMs, cmds);
            SetInterval(NormalIntervalMs, cmds);
            return;
        }

        var ring = obs.AimRing.State;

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

        if (ring == AimRingState.DashedNotLocked)
        {
            // Immediately clear solid-lock progress on dashed ring
            _firstSolidMs = null;
            _lastSolidMs = null;
            _outOfRangeSinceMs ??= nowMs;
            _lastOutOfRangeMs = nowMs;

            if ((nowMs - _outOfRangeSinceMs.Value) >= _options.OutOfRangeTimeoutMs)
            {
                BlacklistLockedOrCurrentTarget(obs, nowMs);
                _lastCastEndedMs = nowMs;
                _lastRetractClickMs = null;
                EnterStage(FishingAssistStage.Retracting, nowMs, cmds);
                SetInterval(NormalIntervalMs, cmds);
                return;
            }

            // Closed-loop aim-ring steering toward locked target fish shadow while holding LMB
            if (_options.AutoAimYawEnabled &&
                (obs.AimRing.NormalizedCenter.X > 0f || obs.AimRing.NormalizedCenter.Y > 0f))
            {
                var targetNorm = TrackAimTargetNorm(obs, nowMs);
                if (targetNorm is { } tn &&
                    (_lastAimDragMs is null || (nowMs - _lastAimDragMs.Value) >= AimDragCooldownMs))
                {
                    double errNx = tn.X - obs.AimRing.NormalizedCenter.X;
                    double errNy = tn.Y - obs.AimRing.NormalizedCenter.Y;
                    if (Math.Abs(errNx) > 0.015 || Math.Abs(errNy) > 0.015)
                    {
                        int dx = Math.Clamp((int)Math.Round(errNx * AimDragGainX), -AimDragMaxDx, AimDragMaxDx);
                        int dy = Math.Clamp((int)Math.Round(errNy * AimDragGainY), -AimDragMaxDy, AimDragMaxDy);
                        if (dx != 0 || dy != 0)
                        {
                            cmds.Add(new FishingMouseMoveRelativeCommand(dx, dy));
                            _lastAimDragMs = nowMs;
                        }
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

        // Gentle sweep toward target shadow if ring hasn't been detected after 400ms
        if (_options.AutoAimYawEnabled &&
            _firstSolidMs is null &&
            (nowMs - _stageEnteredMs) >= 400 &&
            (_lastAimDragMs is null || (nowMs - _lastAimDragMs.Value) >= Math.Max(250, AimDragCooldownMs)))
        {
            var targetNorm = TrackAimTargetNorm(obs, nowMs);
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

        if (!_biteConsumed && obs.Bite.IsBiting && _options.AutoHookOnBiteEnabled)
        {
            _biteConsumed = true;
            _hookSentMs = nowMs;
            cmds.Add(new FishingMouseClickCommand(45));
            EnterStage(FishingAssistStage.Hooking, nowMs, cmds);
            return;
        }

        if (_options.AutoCastEnabled && (nowMs - _stageEnteredMs) >= _options.WaitBiteTimeoutMs)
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
        if (elapsed >= 2500)
        {
            _lastCastEndedMs = nowMs;
            _lastRetractClickMs = null;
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
        if (_stage == FishingAssistStage.Aiming && next != FishingAssistStage.Aiming)
            ReleaseAimHold(cmds);
        if (_stage == FishingAssistStage.Reeling && next != FishingAssistStage.Reeling)
            cmds.AddRange(_tensionController.Reset());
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
        _lockedTargetNorm = null;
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

    private FishingPoint2f? TrackAimTargetNorm(FishingFrameObservation obs, long nowMs)
    {
        var shadow = obs.SafeShadow;
        if (_lockedTargetNorm is { } locked && shadow.SafeCandidates.Count > 0)
        {
            ShadowCandidate? closest = null;
            double bestDistSq = 0.18 * 0.18;
            foreach (var cand in shadow.SafeCandidates)
            {
                double nx = ToNormX(cand.Center.X, obs.FrameWidth);
                double ny = ToNormY(cand.Center.Y, obs.FrameHeight);
                double dx = nx - locked.X;
                double dy = ny - locked.Y;
                double d2 = dx * dx + dy * dy;
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    closest = cand;
                }
            }
            if (closest is not null)
            {
                var updated = new FishingPoint2f(
                    (float)ToNormX(closest.Center.X, obs.FrameWidth),
                    (float)ToNormY(closest.Center.Y, obs.FrameHeight));
                _lockedTargetNorm = updated;
                return updated;
            }
        }

        if (SelectTargetShadow(obs, nowMs) is { } fresh)
        {
            var updated = new FishingPoint2f(
                (float)ToNormX(fresh.X, obs.FrameWidth),
                (float)ToNormY(fresh.Y, obs.FrameHeight));
            _lockedTargetNorm = updated;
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
