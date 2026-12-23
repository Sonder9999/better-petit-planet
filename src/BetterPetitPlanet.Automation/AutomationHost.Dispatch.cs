using BetterPetitPlanet.Automation.Modules.AutoDialogue;
using BetterPetitPlanet.Automation.Modules.AutoFishing;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public sealed partial class AutomationHost
{
    private bool DispatchCritical(List<ModuleDecision> decisions, in GuardTickContext context, PerceptionSnapshot? stamina)
    {
        foreach (var decision in decisions)
        {
            if (decision.Result.Command is { } command && IsRelease(command.Kind))
                DispatchRelease(decision.Run, command, decision.Evidence?.FrameSeq);
        }

        bool used = false;
        foreach (var decision in decisions)
        {
            if (decision.Result.Command is not { Kind: not AutomationCommandKind.None } command ||
                IsRelease(command.Kind) || CommandPriority(decision.Run, command) != InputPriority.CriticalAction)
                continue;

            var reason = ValidateCommand(decision, command, context, stamina);
            if (reason != GuardStopReason.None || used || _modal is not null)
            {
                Deny(decision, reason == GuardStopReason.None ? GuardStopReason.InputDenied : reason);
                continue;
            }

            if (_staminaStatus.State == StaminaGuardState.PressingEat)
                _stamina.Interrupt(GuardStopReason.InputDenied);
            used = DispatchCommand(decision, command, context);
        }
        return used;
    }

    private void ProcessNormalDecisions(List<ModuleDecision> decisions, in GuardTickContext context,
        PerceptionSnapshot? stamina, bool usedInput, bool incompatible)
    {
        foreach (var decision in decisions)
        {
            var run = decision.Run;
            var result = decision.Result;
            if (result.Command is { Kind: not AutomationCommandKind.None } command)
            {
                if (CommandPriority(run, command) == InputPriority.CriticalAction || IsRelease(command.Kind))
                    continue;
                var reason = ValidateCommand(decision, command, context, stamina);
                if (reason != GuardStopReason.None || usedInput || _modal is not null)
                    Deny(decision, reason == GuardStopReason.None ? GuardStopReason.InputDenied : reason);
                else
                    usedInput |= DispatchCommand(decision, command, context);
            }
            else if (result.RequestedTool.HasValue || result.DismissPostCatch)
            {
                var reason = ValidateEvidence(decision, context, worldRequired: false);
                if (reason == GuardStopReason.None && result is { RequestedTool: not null, DismissPostCatch: false } &&
                    SceneGuard.IsPlayable(context.Perception) && !CanStartStaminaWork(run, context, stamina))
                    reason = GuardStopReason.InvalidEvidence;
                if (reason != GuardStopReason.None || usedInput || incompatible || _modal is not null ||
                    _staminaStatus.State == StaminaGuardState.PressingEat)
                {
                    Deny(decision, reason == GuardStopReason.None ? GuardStopReason.InputDenied : reason);
                    continue;
                }
                usedInput |= StartModal(decision, context);
            }
            else if (run.Registration.Status.Code is ModuleStatusCode.InputAccepted or ModuleStatusCode.InputDenied)
            {
                Publish(run.Registration, run.Id.RunId, ModuleStatusCode.Running);
            }
        }
    }

    private GuardStopReason ValidateCommand(ModuleDecision decision, AutomationCommand command, in GuardTickContext latest,
        PerceptionSnapshot? stamina)
    {
        var reason = ValidateEvidence(decision, latest, worldRequired: true, command);
        if (reason != GuardStopReason.None)
            return reason;
        return command.StartsNewWork && !CanStartStaminaWork(decision.Run, latest, stamina)
            ? GuardStopReason.InvalidEvidence : GuardStopReason.None;
    }

    private bool CanStartStaminaWork(ModuleRun run, in GuardTickContext latest, PerceptionSnapshot? stamina)
    {
        if (!run.Module.SupportsStaminaGuard)
            return true;
        if (_staminaStatus.BlocksNewWork || stamina is { StaminaWarning: { IsValid: true,
                Value: { IsDepleted: true } or { IsNoFoodToast: true } } })
            return false;
        if (!_config.Config.Stamina.AutoEatEnabled)
            return true;

        return stamina is { StaminaWarning: { IsValid: true, Value.IsNoFoodEvidenceAvailable: true } } &&
            _scene.CheckWorld(latest with { Perception = stamina }, SceneGuard.NormalMaxAge) == GuardStopReason.None;
    }

    private GuardStopReason ValidateEvidence(ModuleDecision decision, in GuardTickContext latest, bool worldRequired,
        AutomationCommand? command = null, bool checkStageEvidence = true)
    {
        if (decision.Run.Interruption != GuardStopReason.None)
            return decision.Run.Interruption;
        if (decision.Epoch != _safetyEpoch)
            return IsFishingHold(decision.Run) ? GuardStopReason.StaleFrame : GuardStopReason.InvalidEvidence;
        if (decision.Evidence is not { } evidence ||
            !decision.Run.Module.RequiredCapabilities.HasFlag(AutomationCapabilities.Input) ||
            !HasRequiredSignals(evidence, decision.Run.Module.RequiredPerception))
            return GuardStopReason.InvalidEvidence;
        if (_input.IsAdmissionFrozen || decision.Run.Stop.IsCancellationRequested)
            return GuardStopReason.Stopped;
        var maxAge = MaxAge(command is { } input ? CommandPriority(decision.Run, input) : decision.Run.Module.InputPriority);
        var current = latest with { InputBaselineTimestamp = decision.Run.InputBaselineTimestamp, StopToken = decision.Run.Stop.Token };
        var source = current with { Perception = evidence };
        var reason = CheckDispatchScene(decision.Run.Module, current, maxAge, worldRequired, command.HasValue);
        if (reason != GuardStopReason.None)
            return reason;
        reason = CheckDispatchScene(decision.Run.Module, source, maxAge, worldRequired, command.HasValue);
        if (reason != GuardStopReason.None)
            return reason;
        if (command is not { } action || latest.Perception is not { } snapshot)
            return GuardStopReason.None;
        if (decision.Run.Module.RequiresCurrentCommandFrame && evidence.Frame != snapshot.Frame)
            return GuardStopReason.InvalidEvidence;
        if (!checkStageEvidence || decision.Run.Module.RequiresCurrentCommandFrame)
            return decision.Run.Module.CheckCommand(action, snapshot);

        var dispatchEvidence = _commandRead.Current(snapshot) ?? snapshot;
        return decision.Run.Module.CheckCommand(action, evidence.Frame, dispatchEvidence);
    }

    private GuardStopReason CheckDispatchScene(IAutomationModule module, in GuardTickContext context,
        TimeSpan maxAge, bool worldRequired, bool isCommand)
    {
        if (isCommand && context.Perception is { } snapshot && module.CheckInputScene(snapshot) is { } moduleReason)
        {
            var reason = _scene.CheckFrame(context, maxAge);
            return reason != GuardStopReason.None ? reason : moduleReason;
        }
        return worldRequired ? _scene.CheckWorld(context, maxAge) : _scene.CheckFrame(context, maxAge);
    }

    private bool DispatchCommand(ModuleDecision decision, AutomationCommand command, in GuardTickContext latest)
    {
        var run = decision.Run;
        var priority = CommandPriority(run, command);
        var ttl = command.LeaseDurationMs is { } milliseconds
            ? TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 1, LeaseTTL.TotalMilliseconds)) : LeaseTTL;
        var lease = run.Lease;
        if (lease is not null && (lease.Priority != priority || !_input.TryRenew(lease, ttl)))
        {
            Release(run);
            Deny(decision, GuardStopReason.LeaseLost);
            return false;
        }
        bool acquired = lease is null;
        bool needsLease = command.RequiresExistingLease ||
            command.Kind is AutomationCommandKind.RenewLease or AutomationCommandKind.CommitLeftRelease;
        if (acquired && !needsLease)
            lease = _input.TryAcquire($"module.{run.Id.RunId:N}", priority, ttl, latest.Window);
        if (lease is null)
        {
            Deny(decision, needsLease ? GuardStopReason.LeaseLost : GuardStopReason.InputDenied);
            return false;
        }

        // The safety frame is unchanged under the host lock. Recheck age, target and input activity after lease admission.
        var reason = ValidateEvidence(decision, latest, worldRequired: true, command, checkStageEvidence: false);
        if (reason != GuardStopReason.None)
        {
            if (acquired) lease.Dispose();
            Deny(decision, reason);
            return false;
        }
        bool sent = Send(lease, command);
        if (sent && command.Kind != AutomationCommandKind.CommitLeftRelease &&
            (command.Kind is AutomationCommandKind.HoldAction or AutomationCommandKind.HoldLeft or AutomationCommandKind.AcquireLease || !acquired))
        {
            run.Lease = lease;
            if (command.LeaseRequiresFreshEvidence && run.Module is AutoFishingModule && !command.LeftHoldMs.HasValue)
            {
                // Dispatch has checked both frames at 50/100 ms. Start the short hold watchdog
                // at admission so readback time does not consume the next renewal interval.
                // MaintainModuleInput independently fences the latest scene and takeover.
                run.LeaseEvidence = (latest.NowTimestamp, ttl);
            }
            else if (command.LeaseRequiresFreshEvidence)
            {
                long evidenceTs = decision.Evidence!.Frame.CapturedTimestamp;
                if (latest.Perception is { Status: PerceptionFrameStatus.Valid } verified &&
                    verified.Frame.Generation == decision.Evidence.Frame.Generation &&
                    verified.Frame.CapturedTimestamp > evidenceTs)
                {
                    evidenceTs = verified.Frame.CapturedTimestamp;
                }
                run.LeaseEvidence = (evidenceTs, MaxAge(priority));
            }
            var holdMs = command.Kind switch
            {
                AutomationCommandKind.HoldLeft => command.LeftHoldMs,
                AutomationCommandKind.HoldAction => command.ActionHoldMs,
                _ => null
            };
            if (holdMs is > 0)
            {
                bool isLeftButton = command.Kind == AutomationCommandKind.HoldLeft;
                double duration = isLeftButton ? Math.Min(holdMs.Value, ttl.TotalMilliseconds) : holdMs.Value;
                run.Pulse = (_clock.GetTimestamp(), TimeSpan.FromMilliseconds(duration), isLeftButton);
                run.PulseReleasedAt = null;
            }
        }
        else
        {
            lease.Dispose();
            ClearLease(run);
        }
        if (!sent)
        {
            Deny(decision, GuardStopReason.InputDenied);
            return false;
        }

        Acknowledge(run, decision.Evidence!.FrameSeq, GuardStopReason.None);
        return true;
    }

    private bool Send(InputLease lease, AutomationCommand command) => command.Kind switch
    {
        AutomationCommandKind.TapAction when command.Action is { } action => _input.TapAction(lease, action),
        AutomationCommandKind.HoldAction when command.Action is { } action =>
            (command.ActionModifier is not { } modifier || _input.ActionDown(lease, modifier)) && _input.ActionDown(lease, action),
        AutomationCommandKind.HoldLeft =>
            (command.VerifyCursorTolerancePx is not int tol || !command.Point.IsValid ||
                _input.IsCursorNearNormalized(lease, command.Point.X, command.Point.Y, tol)) &&
            _input.LeftDown(lease),
        AutomationCommandKind.LeftClick =>
            (command.VerifyCursorTolerancePx is not int tol || !command.Point.IsValid ||
                _input.IsCursorNearNormalized(lease, command.Point.X, command.Point.Y, tol)) &&
            _input.LeftClick(lease),
        AutomationCommandKind.RightClick => _input.RightClick(lease),
        AutomationCommandKind.ScrollWheel => _input.ScrollWheel(lease, command.DeltaY),
        AutomationCommandKind.MoveCursor when command.Point.IsValid => _input.MoveCursorNormalized(lease, command.Point.X, command.Point.Y),
        AutomationCommandKind.MoveCursorRelative => SendRelativeMove(lease, command.DeltaX, command.DeltaY),
        AutomationCommandKind.ConfineCursor when command.Point.IsValid =>
            _input.ConfineCursorNormalized(lease, command.Point.X, command.Point.Y, command.ConfineHalfExtentPx ?? 2),
        AutomationCommandKind.ReleaseCursorConfinement => _input.ReleaseCursorConfinement(lease),
        AutomationCommandKind.RenewLease or AutomationCommandKind.AcquireLease => true,
        AutomationCommandKind.CommitLeftRelease => _input.LeftUp(lease),
        _ => false
    };

    private bool SendRelativeMove(InputLease lease, int deltaX, int deltaY)
    {
        int clampedX = Math.Clamp(deltaX, -1200, 1200);
        int clampedY = Math.Clamp(deltaY, -1200, 1200);
        if (Math.Abs(clampedX) <= InputArbiter.MaxRelativeMouseDelta &&
            Math.Abs(clampedY) <= InputArbiter.MaxRelativeMouseDelta)
        {
            return _input.MoveCursorRelative(lease, clampedX, clampedY);
        }

        int steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(clampedX), Math.Abs(clampedY)) / (double)InputArbiter.MaxRelativeMouseDelta));
        int sentX = 0, sentY = 0;
        for (int i = 1; i <= steps; i++)
        {
            int targetX = (int)Math.Round(clampedX * (i / (double)steps));
            int targetY = (int)Math.Round(clampedY * (i / (double)steps));
            int stepX = targetX - sentX;
            int stepY = targetY - sentY;
            if (stepX == 0 && stepY == 0)
                continue;
            if (!_input.MoveCursorRelative(lease, stepX, stepY))
                return false;
            sentX += stepX;
            sentY += stepY;
        }
        return true;
    }

    private void DispatchRelease(ModuleRun run, AutomationCommand command, long? frameSeq)
    {
        if (run.Lease is not { } lease)
        {
            if (run.Module.ReceivesInterruptions)
                Acknowledge(run, frameSeq, command.KeepLeaseOnRelease ? GuardStopReason.LeaseLost : GuardStopReason.None);
            return;
        }
        bool pulse = run.Pulse.HasValue;
        bool released = command.Kind switch
        {
            AutomationCommandKind.ReleaseAction when command.Action is { } action => _input.ActionUp(lease, action),
            AutomationCommandKind.ReleaseLeft => _input.LeftUp(lease),
            _ => true
        };
        if (!released || !command.KeepLeaseOnRelease || pulse)
            Release(run);
        if (released && pulse && command.Kind == AutomationCommandKind.ReleaseLeft)
            run.PulseReleasedAt = _clock.GetTimestamp();
        if (!released)
            Interrupt(run, GuardStopReason.LeaseLost);
        Acknowledge(run, frameSeq, released ? GuardStopReason.None : GuardStopReason.LeaseLost,
            releasedAfterLeaseLoss: !released && run.Lease is null && _input.PendingReleaseCount == 0);
    }

    private static bool IsFishingHold(ModuleRun run) => run.Module is AutoFishingModule &&
        run.Lease is { Priority: InputPriority.NormalAction } && run.Pulse is null;

    private void MaintainModuleInput(in GuardTickContext context, GuardStopReason worldReason, GuardStopReason frameReason)
    {
        long now = context.NowTimestamp;
        foreach (var run in _runs.Values)
        {
            var reason = ModuleSceneReason(run.Module, context.Perception, worldReason, frameReason);
            if (reason == GuardStopReason.StaleFrame && run.Module is AutoFishingModule)
            {
                // Recheck physical takeover and scene even when the latest frame is slightly late.
                // Between casts there is no held input. Keep observation state across a
                // missed safety read, but never admit an action on this older frame.
                reason = _scene.CheckWorld(context with { InputBaselineTimestamp = run.InputBaselineTimestamp },
                    run.Lease is null ? LeaseTTL + LeaseTTL : LeaseTTL);
            }
            if (reason == GuardStopReason.None && IsFishingHold(run) &&
                context.Perception?.ToolWheel is not { IsValid: true, Value.State: ToolWheelState.Closed })
                reason = GuardStopReason.SceneBlocked;
            if (reason == GuardStopReason.None && run.InputBaselineTimestamp is { } baseline)
                reason = _scene.CheckEnvironment(context with { InputBaselineTimestamp = baseline });
            if (reason != GuardStopReason.None)
            {
                if (run.LastSafetyReason != reason || run.Lease is not null || run.InputBaselineTimestamp.HasValue)
                    Interrupt(run, reason);
                run.LastSafetyReason = reason;
                Release(run);
                continue;
            }
            run.LastSafetyReason = GuardStopReason.None;

            if (run.LeaseEvidence is { } evidence && run.Pulse is not { IsLeftButton: true } &&
                _clock.GetElapsedTime(evidence.CapturedAt, now) > evidence.MaxAge)
            {
                Release(run);
                Interrupt(run, GuardStopReason.StaleFrame);
                continue;
            }
            if (run.Pulse is { } pulse && _clock.GetElapsedTime(pulse.Started, now) >= pulse.Duration)
            {
                bool released = run.Lease is { } lease && (!pulse.IsLeftButton || _input.LeftUp(lease));
                Release(run);
                if (!pulse.IsLeftButton)
                    released &= _input.PendingReleaseCount == 0;
                if (released)
                    run.PulseReleasedAt = _clock.GetTimestamp();
                else
                    Interrupt(run, GuardStopReason.LeaseLost);
            }
        }
    }

    private static void Interrupt(ModuleRun run, GuardStopReason reason)
    {
        if (!run.Module.ReceivesInterruptions)
            return;
        run.Interruption = reason;
        run.PulseReleasedAt = null;
        run.SafeToEat = false;
        run.PhaseEpoch = -1;
        run.InputBaselineTimestamp = null;
    }

    private bool CanDismissPostCatch(IAutomationModule module) => module.SupportsPostCatchDismissal &&
        (module is not AutoDialogueModule || _config.Config.AutoDialogue.Enabled);

    private bool StartModal(ModuleDecision decision, in GuardTickContext latest)
    {
        var run = decision.Run;
        var evidence = decision.Evidence!;
        var context = latest with { Perception = evidence, StopToken = run.Stop.Token };
        var requestId = Guid.NewGuid();
        GuardOperationStatus status;
        ModalKind kind;
        var dialogueSettings = _config.Config.AutoDialogue;
        if (decision.Result.DismissPostCatch && CanDismissPostCatch(run.Module))
        {
            if (run.Module.RequiresVisibleDialogToStart &&
                (DialogSkipGuard.EligiblePage(evidence, decision.Result.PreviouslyAdvancedDialogPages) is null ||
                 !DialogSkipGuard.IsDialog(latest.Perception)))
            {
                Deny(decision, GuardStopReason.SceneBlocked);
                return false;
            }
            kind = ModalKind.Dialog;
            status = _dialog.TryStart(new(requestId, run.Id, evidence.FrameSeq, evidence.Frame.Generation)
            {
                ClickIntervalMs = dialogueSettings.ClickIntervalMs,
                PreviouslyAdvancedPages = decision.Result.PreviouslyAdvancedDialogPages
            }, context);
        }
        else if (decision.Result is { RequestedTool: { } tool, DismissPostCatch: false })
        {
            if (latest.Perception is not { } current || evidence.Frame != current.Frame || evidence.Scene != current.Scene)
            {
                Deny(decision, GuardStopReason.InvalidEvidence);
                return false;
            }
            kind = ModalKind.Wheel;
            status = _toolWheel.TryStart(new(requestId, run.Id, tool), context);
        }
        else
        {
            Deny(decision, GuardStopReason.InputDenied);
            return false;
        }

        if (status.State == GuardOperationState.Active)
        {
            _modalRead.Reset();
            _modal = new(run, requestId, kind);
        }
        PublishOperation(run, status);
        return status.Dispatched || status.State == GuardOperationState.Active;
    }

    private bool AdvanceModal(in GuardTickContext context, bool allowDispatch)
    {
        var operation = _modal!;
        var guarded = context with { StopToken = operation.Owner.Stop.Token };
        var status = operation.Kind == ModalKind.Wheel ? _toolWheel.Tick(guarded, allowDispatch) : _dialog.Tick(guarded, allowDispatch);
        PublishOperation(operation.Owner, status);
        if (status.State != GuardOperationState.Active)
        {
            _modal = null;
            _modalRead.Reset();
        }
        return status.Dispatched;
    }

    private void CancelModal(GuardStopReason reason)
    {
        var operation = _modal!;
        GuardOperationStatus status;
        if (operation.Kind == ModalKind.Wheel)
        {
            _toolWheel.Cancel(operation.RequestId, reason);
            status = new(operation.RequestId, GuardOperationState.Cancelled, reason);
        }
        else
        {
            status = _dialog.Cancel(operation.RequestId, reason);
        }
        _modal = null;
        _modalRead.Reset();
        PublishOperation(operation.Owner, status);
    }

    private void PublishOperation(ModuleRun run, GuardOperationStatus status)
    {
        run.Operation = status with
        {
            Dispatched = false,
            CancelledAfterFrameSeq = status.State == GuardOperationState.Cancelled ? _capture.CurrentFrameSeq : null
        };
        Publish(run.Registration, run.Id.RunId, ModuleStatusCode.GuardOperation, new(status.StopReason, Operation: run.Operation));
    }

    private void Deny(ModuleDecision decision, GuardStopReason reason)
    {
        var run = decision.Run;
        bool retryAim = reason == GuardStopReason.StaleFrame && IsFishingHold(run) &&
            decision.Result.Command is { Kind: AutomationCommandKind.RenewLease or
                AutomationCommandKind.MoveCursorRelative or AutomationCommandKind.CommitLeftRelease };
        // A late no-op renewal cannot authorize new input. Keep the original
        // watchdog deadline and let the next fresh frame retry.
        bool retryReel = reason == GuardStopReason.StaleFrame && run.Module is AutoFishingModule &&
            run.Lease is { Priority: InputPriority.CriticalAction } && run.Pulse is null &&
            decision.Result.Command is { Kind: AutomationCommandKind.RenewLease };
        if (!retryAim && !retryReel && decision.Result.Command is { LeaseRequiresFreshEvidence: true } && run.Lease is not null)
        {
            Release(run);
            Interrupt(run, reason);
        }
        Acknowledge(run, decision.Evidence?.FrameSeq, reason);
    }

    private void Acknowledge(ModuleRun run, long? frameSeq, GuardStopReason reason, bool releasedAfterLeaseLoss = false)
    {
        run.InputReceipt = new(frameSeq, _clock.GetTimestamp(), reason) { ReleasedAfterLeaseLoss = releasedAfterLeaseLoss };
        run.LastInput = reason == GuardStopReason.None ? ModuleStatusCode.InputAccepted : ModuleStatusCode.InputDenied;
        Publish(run.Registration, run.Id.RunId, run.LastInput, new(reason, frameSeq));
    }

    private static void Release(ModuleRun run)
    {
        run.Lease?.Dispose();
        ClearLease(run);
    }

    private static void ClearLease(ModuleRun run)
    {
        run.Lease = null;
        run.LeaseEvidence = null;
        run.Pulse = null;
    }

    private static InputPriority CommandPriority(ModuleRun run, AutomationCommand command) =>
        command.Priority ?? run.Module.InputPriority;

    private static TimeSpan MaxAge(InputPriority priority) => priority == InputPriority.CriticalAction
        ? SceneGuard.CriticalMaxAge : SceneGuard.NormalMaxAge;

    private static bool IsRelease(AutomationCommandKind kind) => kind is
        AutomationCommandKind.ReleaseAction or AutomationCommandKind.ReleaseLeft or AutomationCommandKind.ReleaseLease;

    private static bool HasRequiredSignals(PerceptionSnapshot snapshot, PerceptionMask mask) =>
        (!mask.HasFlag(PerceptionMask.Scene) || snapshot.Scene.IsValid) &&
        ((mask & (PerceptionMask.Tool | PerceptionMask.ToolPrompt)) == 0 || snapshot.CurrentTool.IsValid) &&
        (!mask.HasFlag(PerceptionMask.ToolWheel) || snapshot.ToolWheel.IsValid) &&
        (!mask.HasFlag(PerceptionMask.Stamina) || snapshot.StaminaWarning.IsValid) &&
        (!mask.HasFlag(PerceptionMask.Sprint) || snapshot.Sprint.IsValid) &&
        (!mask.HasFlag(PerceptionMask.Jump) || snapshot.JumpPrompt.IsValid) &&
        (!mask.HasFlag(PerceptionMask.HighlightPin) || snapshot.HighlightPin.IsValid) &&
        (!mask.HasFlag(PerceptionMask.CollectiblePopup) || snapshot.CollectiblePopup.IsValid) &&
        (!mask.HasFlag(PerceptionMask.Dialog) || snapshot.Dialog.IsValid);
}
