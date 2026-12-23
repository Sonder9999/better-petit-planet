using System.Diagnostics;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation;

public sealed partial class AutomationHost
{
    private void TickCore()
    {
        using var frame = ReadSafety();
        var window = _windows.GetSnapshot();
        long generation = _capture.CurrentGeneration;
        if (_evaluatedGeneration is { } previousGeneration && generation != previousGeneration)
        {
            _safetyEpoch++;
            foreach (var run in _runs.Values)
            {
                Interrupt(run, GuardStopReason.WindowChanged);
                Release(run);
            }
        }
        _evaluatedGeneration = generation;
        long now = _clock.GetTimestamp();
        var context = Context(_latestSafety, window, generation, now);
        var frameReason = _session ? _scene.CheckFrame(context, SceneGuard.NormalMaxAge) : GuardStopReason.CaptureUnavailable;
        if (_environmentReason != frameReason)
        {
            _environmentReason = frameReason;
            _safetyEpoch++;
        }

        var worldReason = frameReason != GuardStopReason.None ? frameReason : _scene.CheckWorld(context, SceneGuard.NormalMaxAge);
        if (_modal is not null && frameReason != GuardStopReason.None)
            CancelModal(frameReason);
        if (_modal is { Kind: ModalKind.Dialog } dialog && !CanDismissPostCatch(dialog.Owner.Module))
            CancelModal(GuardStopReason.Stopped);

        _commandRead.Collect();
        _staminaRead.Collect();
        var decisions = CollectDecisions();
        if (decisions.RemoveAll(decision =>
            {
                if (!decision.Result.Completed)
                    return false;
                decision.Run.Registration.Telemetry = decision.Result.Telemetry;
                EndRun(decision.Run, ModuleStatusCode.Completed, GuardStopReason.None);
                return true;
            }) > 0)
            UpdateSession();
        foreach (var decision in decisions)
        {
            var run = decision.Run;
            if ((decision.Epoch != _safetyEpoch || run.Interruption != GuardStopReason.None) && run.NeedsFrame)
                continue;
            run.SafeToEat = decision.Result.SafeToEat;
            run.Incompatible = decision.Result.IncompatibleWithGuards;
            run.InputBaselineTimestamp = decision.Result.InputBaselineTimestamp;
            run.PhaseEpoch = decision.Epoch;
            run.ObservedFrame = decision.Evidence is { Status: PerceptionFrameStatus.Valid, Scene.IsValid: true } evidence &&
                evidence.Frame.Generation == generation && evidence.FrameSeq == run.LastScheduledFrame ? evidence.FrameSeq : 0;
            if (decision.Result.NextCadenceMs is { } cadence)
                run.CadenceMs = Math.Clamp(cadence, 1, 60_000);
            if (decision.Result.Telemetry is { } telemetry)
            {
                run.Registration.Telemetry = telemetry;
                var status = run.Registration.Status;
                Publish(run.Registration, run.Id.RunId, status.Code, status.Parameters);
            }
        }
        MaintainModuleInput(context, worldReason, frameReason);

        var staminaEvidence = _staminaRead.Compatible(_latestSafety, _safetyEpoch);
        if (_modal is { } operation && (_runs.Values.Any(run => run != operation.Owner &&
            run.Module.InputPriority == InputPriority.CriticalAction && run.Incompatible) ||
            decisions.Any(decision => decision.Run != operation.Owner && decision.Result.Command is { } command &&
                CommandPriority(decision.Run, command) == InputPriority.CriticalAction &&
                ValidateEvidence(decision, context, worldRequired: true, command) == GuardStopReason.None)))
            CancelModal(GuardStopReason.InputDenied);
        bool usedInput = DispatchCritical(decisions, context, staminaEvidence);
        bool incompatible = usedInput || _modal is not null || _runs.Values.Any(run => run.Incompatible || run.Lease is not null);
        var optedIn = _runs.Values.Where(run => run.Module.SupportsStaminaGuard).ToArray();
        var staminaContext = context with { Perception = staminaEvidence };
        // A module can carry a published safe phase through frames with positive rest evidence.
        // An intervening unresolved frame still requires a fresh module decision.
        bool phaseObserved = worldReason == GuardStopReason.None && _latestSafety is { } safety &&
            _runs.Values.Where(run => run.NeedsFrame &&
                (run.Module.SupportsStaminaGuard || run.Module.InputPriority == InputPriority.CriticalAction ||
                 run.Module.RequiredCapabilities.HasFlag(AutomationCapabilities.Input)))
            .All(run => run.PhaseEpoch == _safetyEpoch && (run.ObservedFrame == safety.FrameSeq ||
                (run.SafeToEat && run.ObservedFrame > 0 && run.ObservedFrame >= run.UnconfirmedPhaseFrame)));
        bool safeToEat = worldReason == GuardStopReason.None && !incompatible &&
            optedIn.Length > 0 && optedIn.All(run => run.SafeToEat && run.PhaseEpoch == _safetyEpoch);
        _staminaStatus = _stamina.Tick(staminaContext, new(optedIn.Length > 0, safeToEat, phaseObserved)
        {
            PhaseObservation = phaseObserved ? _latestSafety : null
        });
        usedInput |= _staminaStatus.Dispatched;

        if (_modal is not null)
        {
            if (frame is not null)
                ScheduleModalRead(frame);
            _modalRead.Collect();
            bool dispatched = AdvanceModal(context with { Perception = _modalRead.Current(_latestSafety) }, !usedInput);
            usedInput |= dispatched;
        }
        ProcessNormalDecisions(decisions, context, staminaEvidence, usedInput, incompatible);
        PublishWaitingStates(worldReason, frameReason);

        if (frame is not null && _session && _latestSafety is { Status: PerceptionFrameStatus.Valid } snapshot &&
            snapshot.Frame.Generation == generation && frame.Info == snapshot.Frame)
        {
            if (optedIn.Length > 0 && worldReason == GuardStopReason.None)
                _staminaRead.Schedule(_perception, frame, PerceptionMask.Scene | PerceptionMask.Stamina, _safetyEpoch);
            foreach (var run in _runs.Values)
            {
                if (run.NeedsFrame && run.Pending is not null)
                    run.DeferredFrame = snapshot.FrameSeq;
            }
            ScheduleModuleTicks(frame, snapshot, window, now);
        }
        else if (_session && frameReason == GuardStopReason.None && _latestSafety is { } current &&
            _capture.CurrentFrameSeq == current.FrameSeq)
        {
            // Retry the still-current frame when an earlier module tick kept it from being scheduled.
            bool CanCatchUp(ModuleRun run) =>
                (run.Module.RequiresCurrentCommandFrame || run.DeferredFrame == current.FrameSeq) &&
                (ModuleSceneReason(run.Module, current, worldReason, frameReason) == GuardStopReason.None ||
                 run.Module.RequiresVisibleDialogToStart && DialogSkipGuard.IsDialog(current));

            if (_runs.Values.Any(run => CanCatchUp(run) && CanSchedule(run, current.FrameSeq, now)))
            {
                using var currentFrame = _capture.TryAcquireLatestFrame(current.FrameSeq - 1);
                if (currentFrame?.Info == current.Frame)
                    ScheduleModuleTicks(currentFrame, current, window, now, CanCatchUp);
            }
        }
        ScheduleModuleTicks(null, null, window, now);
        PullSafety();
    }

    private CaptureFrameRef? ReadSafety()
    {
        if (_safetyRead is not { Task.IsCompleted: true } read)
            return null;
        _safetyRead = null;
        try
        {
            var next = read.Task.GetAwaiter().GetResult();
            if (next.Frame != read.Frame.Info)
                next = new(read.Frame.Info, PerceptionFrameStatus.CaptureInvalid);
            var previous = _latestSafety;
            if (next.Scene is { IsValid: true, Value.State: SceneState.BlockingNotice } &&
                (previous?.Scene.Value.State != SceneState.BlockingNotice || previous.Frame.Generation != next.Frame.Generation))
                ObserveFault(ReportNoticeAsync(read.Frame), "NoticeRecognitionFailed");
            if (previous is null || previous.Status != next.Status || previous.Frame.Generation != next.Frame.Generation ||
                previous.Scene.Status != next.Scene.Status || previous.Scene.Value.State != next.Scene.Value.State ||
                previous.Scene.Value.HasTopHUD != next.Scene.Value.HasTopHUD)
                _safetyEpoch++;
            Volatile.Write(ref _latestSafety, next);
            foreach (var run in _runs.Values)
            {
                run.Module.ObserveSafety(run.Id, next);
                if (!run.Module.ConfirmsSafePhase(next))
                    run.UnconfirmedPhaseFrame = next.FrameSeq;
            }
            return read.Frame;
        }
        catch
        {
            read.Frame.Dispose();
            throw;
        }
    }

    private async Task ReportNoticeAsync(CaptureFrameRef frame)
    {
        var result = await _perception.GetSnapshotAsync(frame, PerceptionMask.Dialog).ConfigureAwait(false);
        Trace.TraceWarning("BlockingNotice Kind={0} Action=WaitForSafeScene", result.Dialog.Value.Kind);
    }

    private void WakeWhenReady(Task work)
    {
        if (_autoTick && !work.IsCompleted)
            _ = work.ContinueWith(static (_, state) => ((AutomationHost)state!).Tick(), this,
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void PullSafety()
    {
        if (_modal is null && _latestSafety is { } last && last.Frame.Generation == _capture.CurrentGeneration &&
            _runs.Count != 0 && _runs.Values.All(run => run.Lease is null && run.Pulse is null &&
                run.Incompatible && run.Module.IsObservingProgressOnly) &&
            _clock.GetElapsedTime(last.Frame.CapturedTimestamp, _clock.GetTimestamp()).TotalMilliseconds < 200)
            return;
        if (!_session || _safetyRead is not null || _capture.TryAcquireLatestFrame(_afterFrame) is not { } frame)
            return;
        try
        {
            _afterFrame = frame.Info.FrameSeq;
            var mask = _runs.Values.Aggregate(PerceptionMask.Scene | PerceptionMask.ToolWheel,
                (signals, run) => signals | run.Module.DispatchPerception);
            var safety = _perception.GetSnapshotAsync(frame, mask).AsTask();
            if (_runs.Values.Any(run => run.Module.SupportsStaminaGuard))
                _staminaRead.Schedule(_perception, frame, PerceptionMask.Scene | PerceptionMask.Stamina, _safetyEpoch);
            // Start the previous tick's optional dispatch probes alongside safety.
            // The bus coalesces the next tick's request for this exact frame.
            var optional = _runs.Values
                .Aggregate(PerceptionMask.None, (signals, run) => signals | run.PendingDispatchPerception);
            _safetyRead = new(frame, safety);
            WakeWhenReady(safety);
            if (optional != PerceptionMask.None)
                _commandRead.Schedule(_perception, frame, mask | optional, _safetyEpoch, replacePending: true);
        }
        catch
        {
            if (_safetyRead is null)
                frame.Dispose();
            throw;
        }
        ScheduleModalRead(frame);
    }

    private void ScheduleModalRead(CaptureFrameRef frame)
    {
        if (_modal is { } modal)
        {
            var mask = modal.Kind == ModalKind.Wheel
                ? PerceptionMask.Scene | PerceptionMask.Tool | PerceptionMask.ToolWheel | PerceptionMask.Dialog
                : PerceptionMask.Scene | PerceptionMask.Dialog;
            _modalRead.Schedule(_perception, frame, mask, _safetyEpoch, replacePending: true);
        }
    }

    private bool CanSchedule(ModuleRun run, long? frameSeq, long now) => run.Pending is null &&
        (frameSeq is null && run.NeedsFrame && !run.Module.TicksWithoutCapture ? run.Interruption != GuardStopReason.None :
            (run.NeedsFrame == frameSeq.HasValue || frameSeq is null && run.Module.TicksWithoutCapture) &&
            (frameSeq is null || frameSeq > run.LastScheduledFrame) &&
            // Receipt-only polls must not postpone every fresh frame on a slow capture device.
            (run.Interruption != GuardStopReason.None ||
             (frameSeq.HasValue ? run.LastFrameTickAt : run.StartedAt) is not { } last ||
             _clock.GetElapsedTime(last, now).TotalMilliseconds >= run.CadenceMs));

    private void ScheduleModuleTicks(CaptureFrameRef? frame, PerceptionSnapshot? scene, GameWindowSnapshot window, long now,
        Func<ModuleRun, bool>? filter = null)
    {
        var due = _runs.Values.Where(run => CanSchedule(run, frame?.Info.FrameSeq, now) && (filter?.Invoke(run) ?? true))
            .OrderByDescending(run => run.Module.InputPriority).ThenBy(run => run.Id.ModuleId, StringComparer.Ordinal)
            .ToArray();
        if (due.Length == 0)
            return;

        const PerceptionMask secondary = PerceptionMask.Dialog | PerceptionMask.HighlightPin | PerceptionMask.CollectiblePopup;
        var criticalRead = ReadFast(critical: true);
        var normalRead = ReadFast(critical: false);

        foreach (var run in due)
        {
            var context = new AutomationTickContext(run.Id, null, scene, window, now, _staminaStatus, run.Operation,
                run.LastInput, run.Stop.Token)
            {
                InputReceipt = run.InputReceipt,
                Interruption = run.Interruption,
                PulseReleasedAt = run.PulseReleasedAt
            };
            var optional = frame is null ? PerceptionMask.None : run.Module.GetOptionalPerception(context);
            run.PendingDispatchPerception = optional & run.Module.OptionalDispatchPerception;
            var mask = run.Module.RequiredPerception | optional;
            var perception = frame is not null && (optional != PerceptionMask.None || (mask & secondary) != 0)
                ? _perception.GetSnapshotAsync(frame, mask | PerceptionMask.Scene).AsTask()
                : mask != PerceptionMask.None
                    ? run.Module.InputPriority == InputPriority.CriticalAction ? criticalRead : normalRead
                    : null;
            var pinned = run.Module.RequiredCapabilities.HasFlag(AutomationCapabilities.Capture) ? frame?.Retain() : null;
            context = context with { Frame = pinned };
            run.InputReceipt = null;
            run.Interruption = GuardStopReason.None;
            long epoch = _safetyEpoch;
            if (frame is not null || !run.NeedsFrame || run.Module.TicksWithoutCapture)
                run.StartedAt = now;
            if (frame is not null)
            {
                run.LastFrameTickAt = now;
                run.LastScheduledFrame = frame.Info.FrameSeq;
            }
            run.Pending = Task.Run(async () =>
            {
                using (pinned)
                {
                    var snapshot = perception is null ? scene : await perception.WaitAsync(context.StopToken).ConfigureAwait(false);
                    context.StopToken.ThrowIfCancellationRequested();
                    var result = await run.Module.TickAsync(context with { Perception = snapshot }).ConfigureAwait(false);
                    // Dispatch compares against the latest completed safety observation.
                    // Reading an unobserved raw frame here can block the next safety read.
                    if (run.Module is ICommandEvidenceReader reader && snapshot is not null &&
                        LatestPerception?.Frame != snapshot.Frame &&
                        result.Command is { StartsNewWork: false } command && !IsRelease(command.Kind))
                    {
                        context.StopToken.ThrowIfCancellationRequested();
                        using var newer = _capture.TryAcquireLatestFrame(snapshot.FrameSeq);
                        if (newer is not null && newer.Info.Generation == snapshot.Frame.Generation)
                            reader.PrepareCommand(command, snapshot.Frame, newer);
                    }
                    return new ModuleDecision(run, result, snapshot, epoch);
                }
            });
            WakeWhenReady(run.Pending);
        }

        Task<PerceptionSnapshot>? ReadFast(bool critical)
        {
            var mask = due.Where(run => (run.Module.RequiredPerception & secondary) == 0 &&
                    (run.Module.InputPriority == InputPriority.CriticalAction) == critical)
                .Aggregate(PerceptionMask.Scene, (mask, run) => mask | run.Module.RequiredPerception);
            return frame is not null && mask != PerceptionMask.Scene ? _perception.GetSnapshotAsync(frame, mask).AsTask() : null;
        }
    }

    private List<ModuleDecision> CollectDecisions()
    {
        var decisions = new List<ModuleDecision>();
        foreach (var run in _runs.Values.OrderByDescending(run => run.Module.InputPriority)
                     .ThenBy(run => run.Id.ModuleId, StringComparer.Ordinal).ToArray())
        {
            if (run.Pending is not { IsCompleted: true } pending)
                continue;
            run.Pending = null;
            try { decisions.Add(pending.GetAwaiter().GetResult()); }
            catch (Exception error)
            {
                Trace.TraceWarning("AutomationModuleTickFailed ModuleId={0} ErrorType={1} Message={2}",
                    run.Id.ModuleId, error.GetType().Name, error.Message);
                EndRun(run, ModuleStatusCode.Faulted, GuardStopReason.InvalidEvidence, error.GetType().Name);
                UpdateSession();
            }
        }
        return decisions;
    }

    private void PublishWaitingStates(GuardStopReason world, GuardStopReason frame)
    {
        foreach (var run in _runs.Values)
        {
            if (!run.NeedsFrame || _modal?.Owner == run)
                continue;
            var status = run.Registration.Status.Code;
            var scene = ModuleSceneReason(run.Module, _latestSafety, world, frame);
            if (frame == GuardStopReason.SceneBlocked)
                Publish(run.Registration, run.Id.RunId, ModuleStatusCode.WaitingForSafeScene, new(frame));
            else if (frame != GuardStopReason.None)
                Publish(run.Registration, run.Id.RunId, ModuleStatusCode.WaitingForCapture, new(frame));
            else if (scene != GuardStopReason.None && run.Module.RequiredCapabilities.HasFlag(AutomationCapabilities.Input))
                Publish(run.Registration, run.Id.RunId, ModuleStatusCode.WaitingForSafeScene, new(scene));
            else if (run.Module.SupportsStaminaGuard && _staminaStatus.BlocksNewWork && !run.Incompatible)
                Publish(run.Registration, run.Id.RunId, ModuleStatusCode.WaitingForStamina, new(Stamina: _staminaStatus));
            else if (status is ModuleStatusCode.WaitingForCapture or ModuleStatusCode.WaitingForSafeScene or ModuleStatusCode.WaitingForStamina)
                Publish(run.Registration, run.Id.RunId, ModuleStatusCode.Running);
        }
    }

    private static GuardStopReason ModuleSceneReason(IAutomationModule module, PerceptionSnapshot? snapshot,
        GuardStopReason world, GuardStopReason frame) =>
        frame != GuardStopReason.None ? frame : snapshot is { } current ? module.CheckInputScene(current) ?? world : world;

    private void DropFrameReads()
    {
        if (_safetyRead is { } safetyRead)
        {
            safetyRead.Frame.Dispose();
            ObserveFault(safetyRead.Task);
            _safetyRead = null;
        }
        _commandRead.Reset();
        _staminaRead.Reset();
        _modalRead.Reset();
        Volatile.Write(ref _latestSafety, null);
        _evaluatedGeneration = null;
        _safetyEpoch++;
    }

    private static void ObserveFault(Task task, string eventName = "AutomationPerceptionReadFailed") => _ = task.ContinueWith(
        static (failed, name) => Trace.TraceWarning("{0} ErrorType={1}", name, failed.Exception!.GetBaseException().GetType().Name),
        eventName, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    private static GuardTickContext Context(PerceptionSnapshot? snapshot, GameWindowSnapshot window, long generation, long now) =>
        new(snapshot, window, generation, now, ManualInputOverride: false, CancellationToken.None);

    private sealed class PerceptionRead
    {
        private Task<PerceptionSnapshot>? _pending;
        private long _pendingEpoch;
        private CaptureFrameInfo _source;
        private long _epoch;
        private PerceptionSnapshot? _snapshot;

        public void Schedule(IPerceptionBus bus, CaptureFrameRef frame, PerceptionMask mask, long epoch, bool replacePending = false)
        {
            if (_source == frame.Info || (_pending is not null && !replacePending))
                return;
            if (_pending is not null)
                ObserveFault(_pending);
            _pending = bus.GetSnapshotAsync(frame, mask).AsTask();
            _pendingEpoch = epoch;
            _source = frame.Info;
        }

        public void Collect()
        {
            if (_pending is not { IsCompleted: true } pending)
                return;
            _pending = null;
            var snapshot = pending.GetAwaiter().GetResult();
            _snapshot = snapshot.Frame == _source ? snapshot : null;
            _epoch = _pendingEpoch;
        }

        public PerceptionSnapshot? Compatible(PerceptionSnapshot? latest, long epoch) =>
            _snapshot is { Status: PerceptionFrameStatus.Valid } snapshot && (_epoch == epoch || snapshot.Frame == latest?.Frame) &&
            latest is { Status: PerceptionFrameStatus.Valid } && snapshot.Frame.Generation == latest.Frame.Generation &&
            snapshot.FrameSeq <= latest.FrameSeq &&
            snapshot.Scene.IsValid && latest.Scene.IsValid && snapshot.Scene.Value.State == latest.Scene.Value.State &&
            snapshot.Scene.Value.HasTopHUD == latest.Scene.Value.HasTopHUD ? snapshot : latest;

        // Modal input needs page or wheel evidence from the newest scene observation.
        public PerceptionSnapshot? Current(PerceptionSnapshot? latest) =>
            _snapshot is { Status: PerceptionFrameStatus.Valid } snapshot &&
            latest is { Status: PerceptionFrameStatus.Valid } && snapshot.Frame == latest.Frame &&
            snapshot.Scene == latest.Scene ? snapshot : latest;

        public void Reset()
        {
            if (_pending is not null)
                ObserveFault(_pending);
            _pending = null;
            _snapshot = null;
            _source = default;
        }
    }
}
