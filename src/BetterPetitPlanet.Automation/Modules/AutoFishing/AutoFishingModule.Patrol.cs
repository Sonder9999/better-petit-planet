using System.Diagnostics;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

public sealed partial class AutoFishingModule
{
    public bool IsObservingProgressOnly => Volatile.Read(ref _run)?.Patrol is { Work.IsCompleted: false } patrolState &&
        patrolState.LatestProgress.Phase is FishingPatrolPhase.Initializing or FishingPatrolPhase.Moving or FishingPatrolPhase.AligningWaterline;

    private void StartPatrol(FishingRun run, FishingPatrolMode mode, bool continuousLoop, CancellationToken stopToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        var state = new PatrolRunState(mode, linked);
        run.Patrol = state;

        IFishingPatrolStrategy strategy = mode == FishingPatrolMode.CoastPatrol
            ? new CoastFishingStrategy(CoastMode.Fine, clockwise: null)
            : new InlandLakeFishingStrategy(CastSector.InlandLive);

        state.Work = Task.Run(async () =>
        {
            try
            {
                return await patrol!.RunAsync(
                    strategy,
                    continuousLoop,
                    ct => state.WaitStaminaOutcomeAsync(ct),
                    (session, stop, arrival, filter, ct) => ExecuteStopWithRetryAsync(state, strategy, session, stop, filter, ct),
                    progress => state.PublishProgress(progress),
                    linked.Token,
                    config.Config.AutoFishing.Tour,
                    config.Config.Navigation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                return new FishingPatrolSummary(mode, 0, 0, 0, 0, 0, 0, false, 0, "Cancelled");
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("FishingPatrolFaulted Mode={0} Error={1}", mode, ex.Message);
                throw;
            }
        }, CancellationToken.None);
    }

    private static async Task<PatrolStopExecutionResult> ExecuteStopWithRetryAsync(
        PatrolRunState patrolState,
        IFishingPatrolStrategy strategy,
        INavigationSession session,
        PatrolStop stop,
        Func<double, double, bool>? filter,
        CancellationToken ct)
    {
        var result = await patrolState.RequestStopFishingAsync(new FishingStopModeOptions(filter), ct).ConfigureAwait(false);
        if (result.Outcome == FishingStopOutcome.CastEntryRejected)
        {
            // Head-shake / too far from shore recovery: take one careful step toward water and retry once.
            int holdMs = strategy.IsInland ? 140 : 360;
            try
            {
                await session.AlignHeadingAsync(stop.WaterYawDeg, ct).ConfigureAwait(false);
                await session.NudgeAsync(KeyMask.W, holdMs, ct).ConfigureAwait(false);
                result = await patrolState.RequestStopFishingAsync(new FishingStopModeOptions(filter), ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Keep the original rejection if nudge cannot proceed safely.
            }
        }
        return result;
    }

    private AutomationTickResult TickPatrol(FishingRun run, AutomationTickContext context)
    {
        var patrolState = run.Patrol!;

        if (patrolState.Work is { IsCompleted: true } work)
        {
            var summary = work.GetAwaiter().GetResult();
            var finalPhase = summary.PausedOutOfFood ? FishingPatrolPhase.PausedOutOfFood : FishingPatrolPhase.Completed;
            var statusCode = summary.PausedOutOfFood ? FishingStatusCode.PausedOutOfFood : FishingStatusCode.Observing;
            return new AutomationTickResult(SafeToEat: true)
            {
                Completed = true,
                Telemetry = new FishingTelemetry(FishingStage.Idle, statusCode, GuardStopReason.None,
                    FishingCastOrigin.Unconfirmed, null, context.Frame?.Info.FrameSeq, context.Frame?.Info.Generation,
                    TensionLevel.None, ShadowType.None, [])
                {
                    PatrolMode = patrolState.Mode,
                    PatrolPhase = finalPhase,
                    PatrolLoop = summary.CompletedLoops,
                    PatrolStopIndex = summary.VisitedStops,
                    PatrolTotalStops = patrolState.LatestProgress.TotalStops,
                    PatrolCaughtCount = summary.CaughtCount,
                    PatrolFailureCode = summary.StatusCode
                }
            };
        }

        if (patrolState.TryGetFishingStop(out var stopOptions))
        {
            if (stopOptions is not null)
                run.State.ConfigureStopMode(stopOptions);
            var tickResult = TickFixedStateMachine(run, context);
            if (run.State.StopCompleted)
            {
                var outcome = run.State.StopOutcome;
                int caught = run.State.StopCaughtCount;
                run.PostCatch = null;
                run.State.ConfigureStopMode(null);
                patrolState.CompleteStopFishing(new PatrolStopExecutionResult(outcome, caught));
                // The coordinator can already be restoring the camera or nudging toward shore.
                tickResult = tickResult with { Completed = false, SafeToEat = false, IncompatibleWithGuards = true };
            }
            if (tickResult.Telemetry is FishingTelemetry t)
            {
                var p = patrolState.LatestProgress;
                tickResult = tickResult with
                {
                    Telemetry = t with
                    {
                        PatrolMode = patrolState.Mode,
                        PatrolPhase = p.Phase,
                        PatrolLoop = p.Loop,
                        PatrolStopIndex = p.StopIndex,
                        PatrolTotalStops = p.TotalStops,
                        PatrolCaughtCount = p.CaughtCount + run.State.StopCaughtCount,
                        PatrolFailureCode = p.FailureCode
                    }
                };
            }
            return tickResult;
        }

        // While NavigationSession is moving/localizing between stops, yield safeToEat only during WaitingStamina
        // so StaminaGuardService handles eating cleanly without colliding with NavigationSession's input leases.
        var progress = patrolState.LatestProgress;
        bool safeToEat = progress.Phase == FishingPatrolPhase.WaitingStamina &&
            context.Interruption == GuardStopReason.None && context.Perception is { } snapshot &&
            ConfirmsSafePhase(snapshot) && context.Frame?.Info == snapshot.Frame &&
            !patrolState.TryResume(context.Stamina, config.Config.Stamina.AutoEatEnabled);
        var code = progress.Phase switch
        {
            FishingPatrolPhase.PausedOutOfFood => FishingStatusCode.PausedOutOfFood,
            FishingPatrolPhase.WaitingStamina => FishingStatusCode.WaitingForStamina,
            _ => FishingStatusCode.Working
        };
        return new AutomationTickResult(SafeToEat: safeToEat, IncompatibleWithGuards: !safeToEat)
        {
            NextCadenceMs = FishingStateMachine.StandardCadenceMs,
            Telemetry = new FishingTelemetry(FishingStage.Idle, code, GuardStopReason.None,
                FishingCastOrigin.Unconfirmed, null, context.Frame?.Info.FrameSeq, context.Frame?.Info.Generation,
                TensionLevel.None, ShadowType.None, [])
            {
                PatrolMode = patrolState.Mode,
                PatrolPhase = progress.Phase,
                PatrolLoop = progress.Loop,
                PatrolStopIndex = progress.StopIndex,
                PatrolTotalStops = progress.TotalStops,
                PatrolCaughtCount = progress.CaughtCount,
                PatrolFailureCode = progress.FailureCode
            }
        };
    }

    private AutomationTickResult TickFixedStateMachine(FishingRun run, AutomationTickContext context)
    {
        var state = run.State;
        var frame = context.Frame;
        var snapshot = context.Perception;
        var before = state.Stage;
        // Keep dismissal inside the active stop so it retains patrol telemetry
        // and cannot claim a dialog after control returns to navigation.
        if (InspectPostCatch(run, context) is { } dismissal)
            return Finish(run, before, dismissal, frame?.Info);
        // Consume the previous dispatch even if this frame interrupts an accepted aim-down.
        var cleanup = state.ReceiveInput(context.InputReceipt);
        var reason = context.Interruption;
        if (reason == GuardStopReason.None)
            reason = CheckFishingFrame(context, state, frame, snapshot);
        if (reason != GuardStopReason.None)
            return Finish(run, before, HandleFrameFailure(reason), frame?.Info);

        if (cleanup is { } result)
            return Finish(run, before, result, frame!.Info);
        if (frame!.Info.FrameSeq <= state.LastSequence)
            return state.Observe(new(frame.Info, snapshot!.CurrentTool.Value), config.Config, context.Stamina);

        var settings = config.Config;
        if (run.Patrol is not null)
        {
            settings = settings with
            {
                AutoFishing = settings.AutoFishing with
                {
                    AutoCastEnabled = true,
                    EnableShadowDetection = true
                }
            };
        }
        state.ObserveToolOperation(context.Operation);
        if (context.Operation.State == GuardOperationState.Active)
            return Finish(run, before, new(IncompatibleWithGuards: true), frame.Info);
        var observation = FishingObservation.CanEquip(snapshot!.CurrentTool.Value)
            ? new FishingObservation(frame.Info, snapshot.CurrentTool.Value)
            : ReadFishing(run, frame, snapshot, settings, context.Stamina, context.StopToken);
        reason = CheckFishingFrame(context, state, frame, snapshot);
        if (reason != GuardStopReason.None)
            return Finish(run, before, HandleFrameFailure(reason), frame.Info);
        var decision = state.Observe(observation, settings, context.Stamina, context.PulseReleasedAt);
        return Finish(run, before, decision, frame.Info, observation);

        AutomationTickResult HandleFrameFailure(GuardStopReason failure)
        {
            // A host interruption means the lease is already gone. Only skip a late worker frame.
            if (failure == GuardStopReason.StaleFrame && context.Interruption == GuardStopReason.None &&
                state.Stage is FishingStage.Aiming or FishingStage.Cancelling or FishingStage.Casting or
                    FishingStage.WaitingBite or FishingStage.Hooking or FishingStage.Reeling or FishingStage.Settling && snapshot is not null &&
                SceneGuard.IsPlayable(snapshot) && CheckToolAndWheel(snapshot) == GuardStopReason.None)
                return state.SkipLateFrame();
            return state.Interrupt(failure);
        }
    }

    private sealed class PatrolRunState(FishingPatrolMode mode, CancellationTokenSource cts)
    {
        private readonly object _gate = new();
        private TaskCompletionSource<StaminaOutcome>? _staminaWaiter;
        private TaskCompletionSource<PatrolStopExecutionResult>? _stopWaiter;
        private FishingStopModeOptions? _pendingStopOptions;
        private bool _stopActive;

        public FishingPatrolMode Mode { get; } = mode;
        public Task<FishingPatrolSummary>? Work { get; set; }
        private FishingPatrolProgress _progress = new(FishingPatrolPhase.Initializing, 0, 0, 0, 0);
        public FishingPatrolProgress LatestProgress => Volatile.Read(ref _progress);
        public void PublishProgress(FishingPatrolProgress progress) => Volatile.Write(ref _progress, progress);

        public bool TryResume(StaminaGuardStatus status, bool autoEat)
        {
            bool exhausted = status.Outcome == StaminaOutcome.OutOfFood ||
                !autoEat && status.Outcome == StaminaOutcome.StillDepleted;
            if (!exhausted && (status.BlocksNewWork ||
                status.Outcome is not (StaminaOutcome.Ready or StaminaOutcome.Replenished) &&
                (autoEat || status.Outcome != StaminaOutcome.Disabled)))
                return false;

            lock (_gate)
            {
                if (_staminaWaiter is not { } waiter) return false;
                _staminaWaiter = null;
                return waiter.TrySetResult(status.Outcome);
            }
        }

        public Task<StaminaOutcome> WaitStaminaOutcomeAsync(CancellationToken ct)
        {
            TaskCompletionSource<StaminaOutcome> tcs;
            lock (_gate)
            {
                _staminaWaiter = tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return tcs.Task.WaitAsync(ct);
        }

        public Task<PatrolStopExecutionResult> RequestStopFishingAsync(FishingStopModeOptions options, CancellationToken ct)
        {
            TaskCompletionSource<PatrolStopExecutionResult> tcs;
            lock (_gate)
            {
                _pendingStopOptions = options;
                _stopActive = true;
                _stopWaiter = tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return tcs.Task.WaitAsync(ct);
        }

        public bool TryGetFishingStop(out FishingStopModeOptions? options)
        {
            lock (_gate)
            {
                options = _pendingStopOptions;
                _pendingStopOptions = null;
                return _stopActive;
            }
        }

        public void CompleteStopFishing(PatrolStopExecutionResult result)
        {
            TaskCompletionSource<PatrolStopExecutionResult>? waiter;
            lock (_gate)
            {
                _stopActive = false;
                waiter = _stopWaiter;
                _stopWaiter = null;
            }
            waiter?.TrySetResult(result);
        }

        public async ValueTask CancelAndDisposeAsync()
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
                if (Work is { } work)
                    await ((Task)work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            finally { cts.Dispose(); }
        }
    }
}
