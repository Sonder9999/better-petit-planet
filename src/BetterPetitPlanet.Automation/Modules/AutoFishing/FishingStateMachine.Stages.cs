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
        if (TryAdoptManual(observation, now) is { } adopted)
            return adopted;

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
            if (_stopMode is not null && stamina.Outcome == StaminaOutcome.OutOfFood)
                return CompleteStop(FishingStopOutcome.OutOfFood);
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
            if (!ConfirmManualReel(observation) || _eligibleFrames < 2)
                return Result(incompatible: true);

            if (Stage == FishingStage.Idle)
                return Submit(Intent.StartReeling, observation, AutomationCommandKind.AcquireLease, critical: true);
            _settlingForStamina = false;
            Enter(FishingStage.Idle, now);
            return Result(incompatible: true);
        }
        _reelFrames = 0;
        if (observation.Tool.TabVisible || !_rodKnown ||
            (!observation.Tool.HasFishingActionUI && !observation.WaterPin.HasValue))
            return null;

        if (_eligibleFrames == 2)
        {
            _settlingForStamina = false;
            if (_stopMode is not null)
                StartWaiting(observation, now, FishingCastOrigin.Auto, allowRetract: true);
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
        if (!observation.AimVisible && !observation.Tool.HasFishingActionUI)
        {
            if (heldMs < 600)
                return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);
            return Interrupt(GuardStopReason.HUDHidden);
        }

        var ring = observation.Aim.Value;
        _hiddenAimFrames = observation.Tool.TabVisible ? 0 : _hiddenAimFrames + 1;
        if (observation.Tool.TabVisible && ring.State == AimRingState.None && heldMs >= 750)
        {
            if (_stopMode is not null)
                StopOutcome = FishingStopOutcome.CastEntryRejected;
            return CancelAim(observation, settings, now);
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

        if (observation.Tool.TabVisible)
            return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);
        if (ring.State == AimRingState.SolidLocked)
        {
            if (ring.Center.IsValid && ring.Center != default) _castPoint = ring.Center;
            _outOfRangeAt = null;
            _firstSolidAt ??= capturedAt;
            if (capturedAt > _firstSolidAt.Value &&
                ElapsedMs(_firstSolidAt.Value, capturedAt) >= Math.Clamp(_roundOptions.SolidLockConfirmMs, 1, 1_000))
                return Submit(Intent.CastRelease, observation, AutomationCommandKind.CommitLeftRelease);
        }
        else
        {
            _firstSolidAt = null;
            if (observation.AimVisible)
            {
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
                    var (dx, dy) = _aim.Steer(ring.Center, observation.Shadows, now);
                    if (dx != 0 || dy != 0)
                        return Submit(Intent.Steer, observation, AutomationCommandKind.MoveCursorRelative,
                            existingLease: true, dx: dx, dy: dy);
                }
            }
            else
                _outOfRangeAt = null;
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
        if (!settings.AutoCastEnabled || !observation.AimVisible || observation.Tool.TabVisible ||
            observation.Aim.Value.State == AimRingState.InvalidTerrain || ElapsedMs(_enteredAt, now) >= 900)
            return Settle(now);

        // Confirm aiming on a second frame before moving. A late drag rotates the world camera.
        if (++_hiddenAimFrames < 2 || (_lastCancelMoveAt is { } moved && ElapsedMs(moved, now) < 80))
            return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease);
        _lastCancelMoveAt = now;
        int dx = Math.Clamp((int)Math.Round((0.50 - observation.Aim.Value.Center.X) * 240), -120, 120);
        return Submit(Intent.Steer, observation, AutomationCommandKind.MoveCursorRelative, existingLease: true, dx: dx, dy: 220);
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
        bool manualReel = ConfirmManualReel(observation);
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
            return Submit(Intent.Retract, observation, AutomationCommandKind.HoldLeft, pulse: true);
        }
        return Result();
    }

    private bool ShouldRetract(FishingObservation observation, long started, long now)
    {
        double elapsed = ElapsedMs(started, now);
        if (elapsed >= Math.Max(0, _roundOptions.WaitBiteTimeoutMs)) return true;
        if (elapsed < 5_000 || _castPoint is not { } landing ||
            observation.Shadows is not { Candidates.Count: > 0 } shadows ||
            shadows.Source.Generation != observation.Frame.Generation || shadows.Source.CapturedTimestamp < started)
        {
            _awayStreak = 0;
            return false;
        }
        // Several host ticks can share the same asynchronous YOLO result.
        if (shadows.Source.FrameSeq <= _lastShadowFrame) return false;
        _lastShadowFrame = shadows.Source.FrameSeq;
        bool away = shadows.Candidates.All(fish =>
            double.Hypot(fish.Center.X - landing.X, fish.Center.Y - landing.Y) > .095);
        _awayStreak = away ? _awayStreak + 1 : 0;
        return _awayStreak >= 3;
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
        if (!observation.ReelVisible)
        {
            if (_reelingEnteredThisRound)
            {
                _reelingEnteredThisRound = false;
                StopCaughtCount++;
            }
            return Settle(now);
        }
        if (!observation.Tension.IsValid)
            return Interrupt(GuardStopReason.CaptureUnavailable);
        if (ElapsedMs(_enteredAt, now) >= 45_000)
            return Settle(now);

        var tension = observation.Tension.Value;
        long time = AlgorithmTime(now);
        if (tension.HasLineEvidence)
            _missingLineAt = null;
        else
        {
            _missingLineAt ??= now;
            if (ElapsedMs(_missingLineAt.Value, now) >= 1_500)
                return Settle(now);
        }

        var edges = _tension.Step(tension.Level, time, tension.IsFishStalled, tension.FishVel1080PerSec, tension.HasLineEvidence);
        if (edges.Count > 0 && edges[0] is FishingMouseButtonCommand edge)
            return Submit(Intent.ReelEdge, observation, edge.Pressed ? AutomationCommandKind.HoldLeft : AutomationCommandKind.ReleaseLeft,
                critical: true, existingLease: true, keepLease: !edge.Pressed);
        return Submit(Intent.MaintainLease, observation, AutomationCommandKind.RenewLease, critical: true);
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
            _awaitingRodRecovery = false;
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
        if (ElapsedMs(_enteredAt, now) >= 2_500)
            Enter(FishingStage.Idle, now);
        return Result(incompatible: !observation.Tool.TabVisible);
    }

    private AutomationTickResult CompleteStop(FishingStopOutcome outcome)
    {
        StopOutcome = outcome;
        StopCompleted = true;
        return Result(safeToEat: true) with { Completed = true };
    }

    private bool ConfirmManualReel(FishingObservation observation)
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

    private static bool StaminaBlocks(AppConfig config, StaminaGuardStatus status) =>
        config.Stamina.AutoEatEnabled && (status.BlocksNewWork ||
            status.Outcome is not (StaminaOutcome.Ready or StaminaOutcome.Replenished));
}
