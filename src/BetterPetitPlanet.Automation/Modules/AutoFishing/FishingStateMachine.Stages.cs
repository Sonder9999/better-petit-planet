using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

internal sealed partial class FishingStateMachine
{
    private AutomationTickResult StepIdle(FishingObservation observation, AppConfig config, StaminaGuardStatus stamina, long now)
    {
        _roundOptions = config.AutoFishing;
        if (_awaitingRodRecovery && !observation.RodIdle)
            return Result(incompatible: !observation.Tool.TabVisible);
        _awaitingRodRecovery = false;
        if (!observation.RodIdle) _recoveryFrames = 0;
        if (TryAdoptManual(observation, now) is { } adopted)
            return adopted;

        // Never transfer control to navigation during flight or a hidden HUD.
        if (_stopMode is not null && _interruptedAims >= 2)
        {
            if (!ConfirmRodRecovery(observation))
                return Result(incompatible: true);
            _recentAutoCast = null;
            return CompleteStop(FishingStopOutcome.AimFailed);
        }

        if (!observation.RodIdle || _eligibleFrames < 2)
        {
            _aim.ResetAim();
            return Result();
        }
        if (!_roundOptions.AutoCastEnabled || !_roundOptions.EnableShadowDetection)
            return Result(safeToEat: true);
        if (StaminaBlocks(config, stamina))
        {
            _aim.ResetAim();
            _stopIdleSince = null;
            Enter(FishingStage.CheckingStamina, now);
            return Result();
        }
        if (_lastCastEndedAt is { } ended && ElapsedMs(ended, now) < 700)
            return Result(safeToEat: true);
        var target = _aim.ConfirmTarget(observation.Shadows, _roundOptions.GetShadowPreference(), now, _stopMode?.TargetFilter);
        if (target is { } selected)
        {
            _stopIdleSince = null;
            return Submit(Intent.AimDown, observation, AutomationCommandKind.HoldLeft, startsNewWork: true, target: selected);
        }
        if (_stopMode is { } stop)
        {
            _stopIdleSince ??= now;
            if (ElapsedMs(_stopIdleSince.Value, now) >= Math.Max(200, stop.NoFishTimeoutMs))
                return CompleteStop(StopCaughtCount > 0 ? FishingStopOutcome.Caught : FishingStopOutcome.NoFish);
        }
        return Result(safeToEat: true);
    }

    private AutomationTickResult StepStamina(FishingObservation observation, AppConfig config, StaminaGuardStatus stamina, long now)
    {
        _roundOptions = config.AutoFishing;
        if (TryAdoptManual(observation, now) is { } adopted)
            return adopted;
        if (!observation.RodIdle)
            return Result();
        if (!StaminaBlocks(config, stamina) || !_roundOptions.AutoCastEnabled || !_roundOptions.EnableShadowDetection)
        {
            Enter(FishingStage.Idle, now);
            return Result(safeToEat: true);
        }

        // A new-work check hands eating to the host at a verified resting boundary.
        _settlingForStamina = true;
        Enter(FishingStage.Settling, now);
        return Result(safeToEat: true);
    }

    private AutomationTickResult? TryAdoptManual(FishingObservation observation, long now)
    {
        if (observation.ReelVisible)
        {
            if (!ConfirmReelLine(observation) || _eligibleFrames < 2)
                return Result(incompatible: true);

            if (Stage == FishingStage.Idle)
                return Submit(Intent.StartReeling, observation, AutomationCommandKind.AcquireLease, critical: true);
            _settlingForStamina = false;
            Enter(FishingStage.Idle, now);
            return Result(incompatible: true);
        }
        _reelFrames = 0;
        bool recovering = CanRecoverAutoCast(observation.Frame, now);
        if (observation.Tool.TabVisible || !(_rodKnown || recovering) ||
            (!observation.Tool.HasFishingActionUI && !observation.WaterPin.HasValue))
            return null;

        if (_eligibleFrames == 2)
        {
            _settlingForStamina = false;
            if (recovering)
                StartWaiting(observation, _recentAutoCast!.Value.WaitStarted ?? now, FishingCastOrigin.Auto,
                    allowRetract: _roundOptions.AutoCastEnabled && observation.Tool.HasFishingActionUI);
            else
                StartWaiting(observation, now, FishingCastOrigin.Manual);
        }
        return Result(incompatible: true);
    }

    private AutomationTickResult StepAiming(FishingObservation observation, AutoFishingConfig settings, long now)
    {
        if (!settings.AutoCastEnabled)
            return Settle(now);
        if (!observation.Aim.IsValid)
            return Interrupt(GuardStopReason.CaptureUnavailable);
        double heldMs = ElapsedMs(_enteredAt, now);
        var ring = observation.Aim.Value;
        // The client animates a drag over several frames. Never calibrate or drag again
        // against the old position while the first movement is still being rendered.
        if (_lastAimMoveAt is { } moved && heldMs < 4_500 && !observation.Tool.TabVisible &&
            ElapsedMs(moved, observation.Frame.CapturedTimestamp) < 120)
        {
            _firstSolidAt = null;
            return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);
        }
        if (observation.Tool.TabVisible || !observation.AimVisible)
        {
            _hiddenAimFrames = 0;
            _firstSolidAt = _outOfRangeAt = null;
            if (!observation.AimVisible && !IsInAimEntryGrace)
            {
                if (observation.Tool.TabVisible)
                {
                    if (_stopMode is not null)
                        StopOutcome = FishingStopOutcome.CastEntryRejected;
                    return CancelAim(observation, settings, now);
                }
                if (!observation.Tool.HasFishingActionUI)
                    return Interrupt(GuardStopReason.HUDHidden);
            }
        }
        if (heldMs >= 4_500)
        {
            if (_stopMode is not null)
                StopOutcome = FishingStopOutcome.AimFailed;
            return CancelAim(observation, settings, now);
        }
        var capturedAt = observation.Frame.CapturedTimestamp;
        if (capturedAt <= (_lastAimMoveAt ?? _enteredAt))
            return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);

        if (observation.Tool.TabVisible || !observation.AimVisible)
            return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);
        _hiddenAimFrames = Math.Min(2, _hiddenAimFrames + 1);
        if (ring.State == AimRingState.SolidLocked)
        {
            bool hasCenter = ring.Center.IsValid && ring.Center != default;
            if (hasCenter) _castPoint = ring.Center;
            _outOfRangeAt = null;
            _firstSolidAt ??= capturedAt;
            if (hasCenter && _hiddenAimFrames >= 2)
                _aim.UpdateCalibration(ring.Center, capturedAt, _lastAimMoveAt ?? _enteredAt, trackSolidStall: true);
            if (settings.EnableShadowDetection && hasCenter && _hiddenAimFrames >= 2 &&
                _aim.TryRefineSolidCenter(ring.Center, observation.Shadows, now, _firstSolidAt.Value,
                    _stopMode is not null, _stopMode?.TargetFilter, out var fineMove))
            {
                if (fineMove.Dx != 0 || fineMove.Dy != 0)
                    return Submit(Intent.Steer, observation, AutomationCommandKind.MoveCursorRelative,
                        existingLease: true, dx: fineMove.Dx, dy: fineMove.Dy);
                return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);
            }
            if (capturedAt > _firstSolidAt.Value &&
                ElapsedMs(_firstSolidAt.Value, capturedAt) >= Math.Clamp(_roundOptions.SolidLockConfirmMs, 1, 1_000))
                return Submit(Intent.CastRelease, observation, AutomationCommandKind.CommitLeftRelease);
        }
        else
        {
            _firstSolidAt = null;
            _aim.ResetSolidCenter();
            _outOfRangeAt ??= now;
            if (ElapsedMs(_outOfRangeAt.Value, now) >= 2_200 ||
                _aim.UpdateCalibration(ring.Center, capturedAt, _lastAimMoveAt ?? _enteredAt))
            {
                if (_stopMode is not null)
                    StopOutcome = FishingStopOutcome.AimFailed;
                return CancelAim(observation, settings, now);
            }

            if (settings.EnableShadowDetection && _hiddenAimFrames >= 2 && ring.State == AimRingState.DashedNotLocked)
            {
                var (dx, dy) = _aim.Steer(ring.Center, observation.Shadows, now, _stopMode?.TargetFilter);
                if (dx != 0 || dy != 0)
                    return Submit(Intent.Steer, observation, AutomationCommandKind.MoveCursorRelative,
                        existingLease: true, dx: dx, dy: dy);
            }
        }
        return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);
    }

    private AutomationTickResult CancelAim(FishingObservation observation, AutoFishingConfig settings, long now)
    {
        _aim.RejectTarget(now);
        _hiddenAimFrames = 0;
        Enter(FishingStage.Cancelling, now);
        return StepCancelling(observation, settings, now);
    }

    private AutomationTickResult StepCancelling(FishingObservation observation, AutoFishingConfig settings, long now)
    {
        bool timedOut = ElapsedMs(_enteredAt, now) >= 900;
        if (!settings.AutoCastEnabled || !observation.AimVisible || observation.Tool.TabVisible ||
            observation.Aim.Value.State == AimRingState.InvalidTerrain || timedOut)
        {
            // If cancelling timed out while still aiming over water (never reached InvalidTerrain),
            // releasing LMB drops the bobber into empty water; schedule a follow-up retract pulse.
            bool castOverWaterOnTimeout = timedOut && settings.AutoCastEnabled && !observation.Tool.TabVisible &&
                observation.AimVisible && observation.Aim.Value.State != AimRingState.InvalidTerrain;
            var settled = Settle(now);
            if (castOverWaterOnTimeout)
            {
                _pendingRetractAt = now + (long)(1.05 * clock.TimestampFrequency);
                _retractRetriesLeft = 2;
            }
            return settled;
        }

        // Confirm aiming on a second frame before moving. A late drag rotates the world camera.
        if (++_hiddenAimFrames < 2 || (_lastCancelMoveAt is { } moved && ElapsedMs(moved, now) < 80))
            return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);
        _lastCancelMoveAt = now;
        double cancelElapsed = ElapsedMs(_enteredAt, now);
        int dx;
        int dy = _stopMode is not null ? 750 : 220;
        if (_stopMode is not null)
        {
            // Pull inward toward center-bottom dry land first rather than sweeping out to open water.
            if (cancelElapsed < 500)
                dx = observation.Aim.Value.Center.IsValid
                    ? Math.Clamp((int)Math.Round((0.48 - observation.Aim.Value.Center.X) * 3200.0), -750, 750)
                    : -350;
            else
            {
                int phase = (int)((cancelElapsed - 500) / 200);
                dx = phase % 2 == 0 ? -820 : 820;
                dy = 500;
            }
        }
        else
        {
            dx = Math.Clamp((int)Math.Round((0.48 - observation.Aim.Value.Center.X) * 260), -120, 120);
        }
        return Submit(Intent.Steer, observation, AutomationCommandKind.MoveCursorRelative, existingLease: true, dx: dx, dy: dy);
    }

    private AutomationTickResult StepCasting(FishingObservation observation, AutoFishingConfig settings, long now)
    {
        double flight = ElapsedMs(_enteredAt, observation.Frame.CapturedTimestamp);
        if (flight < Math.Clamp(_roundOptions.CastFlightGraceMs, 1, 999))
            return Result();
        if (observation.Tool.TabVisible || flight >= 1_000)
            return Settle(now, release: false);
        if (observation.ReelVisible)
            return Settle(now, release: false);
        if (observation.Tool.HasFishingActionUI)
            StartWaiting(observation, now, FishingCastOrigin.Auto, allowRetract: settings.AutoCastEnabled);
        else if (observation.WaterPin.HasValue)
            StartWaiting(observation, now, FishingCastOrigin.Unconfirmed);
        return Result();
    }

    private AutomationTickResult StepWaitingBite(FishingObservation observation, AutoFishingConfig settings, long now)
    {
        if (observation.Tool.TabVisible)
            return Settle(now, release: false);
        var round = Round!.Value;
        if (!observation.Tool.HasFishingActionUI || !settings.AutoCastEnabled)
            round = round with { RetractAllowed = false };
        _round = round;
        bool manualReel = ConfirmReelLine(observation);
        if (observation.Tool.HasFishingActionUI || observation.WaterPin.HasValue || manualReel)
            _missingWaitHUDAt = null;
        else
        {
            _missingWaitHUDAt ??= now;
            if (ElapsedMs(_missingWaitHUDAt.Value, now) >= 2_000)
            {
                EndRound();
                Enter(FishingStage.Idle, now);
                return Result();
            }
        }

        if (manualReel)
            return Submit(Intent.StartReeling, observation, AutomationCommandKind.AcquireLease, critical: true);
        if (observation.ReelVisible || !observation.Tool.HasFishingActionUI)
            return Result();
        if (observation.BiteVisible && settings.AutoHookOnBiteEnabled && !round.BiteConsumed)
            return Submit(Intent.HookDown, observation, AutomationCommandKind.HoldLeft, critical: true, pulse: true);

        if (round is { Origin: FishingCastOrigin.Auto, RetractAllowed: true, RetractAttempted: false } &&
            observation.NegativeBite && round.WaitStartedTimestamp is { } started &&
            ShouldRetract(observation, started, now))
        {
            _round = round with { RetractAttempted = true };
            _retractRetriesLeft = 1;
            return Submit(Intent.Retract, observation, AutomationCommandKind.HoldLeft, pulse: true);
        }
        return Result();
    }

    private bool ShouldRetract(FishingObservation observation, long started, long now)
    {
        double elapsed = ElapsedMs(started, now);
        double timeoutMs = _stopMode is not null
            ? Math.Min(Math.Max(0, _roundOptions.WaitBiteTimeoutMs), 16_000)
            : Math.Max(0, _roundOptions.WaitBiteTimeoutMs);
        if (elapsed >= timeoutMs) return true;
        if (_castPoint is not { } landing ||
            observation.Shadows is not { } shadows ||
            shadows.Source.Generation != observation.Frame.Generation || shadows.Source.CapturedTimestamp < started)
        {
            _awayStreak = 0;
            _lastWaitDistance = null;
            return false;
        }
        if (shadows.Candidates.Count == 0 && !shadows.FromYOLO)
        {
            _awayStreak = 0;
            _lastWaitDistance = null;
            return false;
        }
        // Several host ticks can share the same asynchronous YOLO result.
        if (shadows.Source.FrameSeq <= _lastShadowFrame) return false;
        _lastShadowFrame = shadows.Source.FrameSeq;
        var limits = _roundOptions.Tour.Reel;
        double? nearest = shadows.Candidates.Count > 0
            ? shadows.Candidates.Min(fish => double.Hypot(fish.Center.X - landing.X, fish.Center.Y - landing.Y))
            : null;
        bool approaching = _lastWaitDistance.HasValue && nearest.HasValue &&
            (_lastWaitDistance.Value - nearest.Value) >= limits.WaitApproachDelta;
        _lastWaitDistance = nearest;
        double sampleElapsed = ElapsedMs(started, shadows.Source.CapturedTimestamp);
        bool away = sampleElapsed >= limits.WaitAwayStartMs &&
            (nearest is null || nearest.Value > limits.WaitAwayDistance) && !approaching;
        _awayStreak = away ? _awayStreak + 1 : 0;
        return _awayStreak >= Math.Max(1, limits.WaitAwaySamples);
    }

    private AutomationTickResult StepHooking(FishingObservation observation, long now, long? pulseReleasedAt)
    {
        if (_pulsePending && !observation.Tool.HasFishingActionUI && !observation.ReelVisible)
            return Result(new(AutomationCommandKind.ReleaseLeft));
        if (ElapsedMs(_enteredAt, now) >= 1_600 || ConfirmRodRecovery(observation))
            return Settle(now);

        if (!_pulsePending && observation.ReelVisible && pulseReleasedAt is { } release &&
            release >= _enteredAt && observation.Frame.CapturedTimestamp > release)
            return Submit(Intent.StartReeling, observation, AutomationCommandKind.AcquireLease, critical: true);
        return Result();
    }

    private AutomationTickResult StepReeling(FishingObservation observation, long now)
    {
        if (_reelLeaseLostAt is { } lost)
        {
            // Reacquisition never presses a button. Require two distinct fresh line
            // observations and let dispatch independently verify the latest frame.
            if (ElapsedMs(lost, now) >= 1_500 || ElapsedMs(_enteredAt, now) >= 45_000 || !observation.ReelVisible)
                return Settle(now, release: false);
            return ConfirmReelLine(observation)
                ? Submit(Intent.ResumeReeling, observation, AutomationCommandKind.AcquireLease, critical: true)
                : Result();
        }
        long time = AlgorithmTime(now);
        if (observation.ReelVisible)
            _missingIconAt = null;
        else
            _missingIconAt ??= now;

        if (observation.Tool.TabVisible || (_missingIconAt is { } missing &&
            !_tension.InStartupHold(time) && ElapsedMs(missing, now) >= 500))
        {
            if (_reelingEnteredThisRound)
            {
                // Keep reel provenance until rod recovery in case the announcement follows this frame.
                _hookSentThisRound = false;
                StopCaughtCount++;
            }
            return Settle(now);
        }
        if (observation.ReelVisible && !observation.Tension.IsValid)
            return Interrupt(GuardStopReason.CaptureUnavailable);
        if (ElapsedMs(_enteredAt, now) >= 45_000)
            return Settle(now);

        var tension = observation.ReelVisible ? observation.Tension.Value : default;
        if (tension.HasLineEvidence)
            _missingLineAt = null;
        else
        {
            _missingLineAt ??= now;
            if (!_hookSentThisRound && ElapsedMs(_missingLineAt.Value, now) >= 1_500)
                return Settle(now);
        }

        var edges = _tension.Step(tension.Level, time, tension.IsFishStalled, tension.FishVel1080PerSec, tension.HasLineEvidence);
        if (edges.Count > 0 && edges[0] is FishingMouseButtonCommand edge)
            return Submit(Intent.ReelEdge, observation, edge.Pressed ? AutomationCommandKind.HoldLeft : AutomationCommandKind.ReleaseLeft,
                critical: true, existingLease: true, keepLease: !edge.Pressed);
        // Never extend a held lease on an absent icon. A second miss releases
        // through the tension controller, independently of the catch debounce.
        if (!observation.ReelVisible && _tension.IsHolding)
            return Result(incompatible: true);
        return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease, critical: true);
    }

    internal bool HasPostCatchContext(AutomationInputReceipt? receipt) =>
        IsCritical ||
        (Stage == FishingStage.Settling && (_hookSentThisRound || _reelingEnteredThisRound) &&
            ElapsedMs(_enteredAt, clock.GetTimestamp()) < 2_500) ||
        (_pending is { Kind: Intent.HookDown or Intent.StartReeling } pending &&
            receipt is { Accepted: true } accepted && accepted.FrameSeq == pending.Frame.FrameSeq);

    internal bool ReelAlreadyCounted => Stage == FishingStage.Settling && _reelingEnteredThisRound;

    internal AutomationTickResult DismissPostCatch(bool alreadyCounted)
    {
        // The host already released the fishing lease on leaving the world scene.
        // A disappearing reel may have counted this catch before the dialog appeared.
        if (!alreadyCounted)
            StopCaughtCount++;
        _pending = null;
        _hookSentThisRound = _reelingEnteredThisRound = false;
        Settle(clock.GetTimestamp(), release: false);
        return new AutomationTickResult(DismissPostCatch: true) { NextCadenceMs = StandardCadenceMs };
    }

    private AutomationTickResult StepSettling(FishingObservation observation, AppConfig config, StaminaGuardStatus stamina, long now)
    {
        if (_pulsePending)
            return Result();
        if (_settlingForStamina)
        {
            _roundOptions = config.AutoFishing;
            if (TryAdoptManual(observation, now) is { } adopted)
                return adopted;
            if (observation.RodIdle && StaminaBlocks(config, stamina) && _roundOptions.AutoCastEnabled && _roundOptions.EnableShadowDetection)
                return Result(safeToEat: true);
            _settlingForStamina = false;
            Enter(FishingStage.Idle, now);
            return Result(safeToEat: observation.RodIdle);
        }

        if (ConfirmRodRecovery(observation))
        {
            _recentAutoCast = null;
            _awaitingRodRecovery = false;
            _pendingRetractAt = null;
            _retractRetriesLeft = 0;
            if (_hookSentThisRound)
            {
                _hookSentThisRound = false;
                if (!_reelingEnteredThisRound)
                    StopCaughtCount++;
            }
            _reelingEnteredThisRound = false;
            Enter(FishingStage.Idle, now);
            if (_stopMode is { } stop)
            {
                if (StopOutcome is FishingStopOutcome.CastEntryRejected or FishingStopOutcome.AimFailed)
                    return CompleteStop(StopOutcome);
                if (StopCaughtCount >= Math.Max(1, stop.MaxRoundsPerStop))
                    return CompleteStop(FishingStopOutcome.Caught);
                _stopIdleSince = now;
            }
            return Result(safeToEat: true);
        }
        if (_pendingRetractAt is { } retryAt && now >= retryAt)
        {
            _pendingRetractAt = null;
            if (!observation.Tool.TabVisible && observation.Tool.HasFishingActionUI &&
                observation.NegativeBite && config.AutoFishing.AutoCastEnabled)
                return Submit(Intent.Retract, observation, AutomationCommandKind.HoldLeft, pulse: true);
            _retractRetriesLeft = 0;
        }
        // An instant catch may still be playing the landing animation at 2.5 s.
        // Wait for two idle rod frames without extending dialog or input authority.
        double settleLimitMs = _pendingRetractAt.HasValue ? 3_500 : _hookSentThisRound ? 5_000 : 2_500;
        if (ElapsedMs(_enteredAt, now) >= settleLimitMs)
        {
            _pendingRetractAt = null;
            _retractRetriesLeft = 0;
            _hookSentThisRound = false;
            _reelingEnteredThisRound = false;
            Enter(FishingStage.Idle, now);
        }
        return Result(incompatible: !observation.Tool.TabVisible);
    }

    private AutomationTickResult CompleteStop(FishingStopOutcome outcome)
    {
        StopOutcome = outcome;
        StopCompleted = true;
        return Result(safeToEat: true) with { Completed = true };
    }

    private bool ConfirmReelLine(FishingObservation observation)
    {
        bool evidence = observation.ReelVisible && observation.Tension is { IsValid: true, Value.HasLineEvidence: true };
        _reelFrames = evidence ? Math.Min(2, _reelFrames + 1) : 0;
        return _reelFrames == 2;
    }

    private bool ConfirmRodRecovery(FishingObservation observation)
    {
        _recoveryFrames = observation.RodIdle ? Math.Min(2, _recoveryFrames + 1) : 0;
        return _recoveryFrames == 2;
    }

    internal static bool StaminaBlocks(AppConfig config, StaminaGuardStatus status) =>
        status.BlocksNewWork || (config.Stamina.AutoEatEnabled &&
            status.Outcome is not (StaminaOutcome.Ready or StaminaOutcome.Replenished));
}
