using System.Diagnostics;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

public sealed partial class AutoFishingModule
{
    private void StartPatrol(FishingRun run, FishingPatrolMode mode, bool continuousLoop, CancellationToken stopToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        var state = new PatrolRunState(mode, linked);
        run.Patrol = state;

        IFishingPatrolStrategy strategy = mode == FishingPatrolMode.CoastPatrol
            ? new CoastFishingStrategy(CoastMode.Fine, clockwise: true)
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
                    linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new FishingPatrolSummary(mode, 0, 0, 0, 0, 0, 0, false, 0, "Cancelled");
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("FishingPatrolFaulted Mode={0} Error={1}", mode, ex.Message);
                state.PublishProgress(new FishingPatrolProgress(FishingPatrolPhase.Completed, 0, 0, 0, 0, ex.GetType().Name));
                return new FishingPatrolSummary(mode, 0, 0, 0, 0, 0, 0, false, 0, ex.GetType().Name);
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
        patrolState.ObserveStamina(context.Stamina);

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

        if (patrolState.TryBeginPendingStop(out var stopOptions))
            run.State.ConfigureStopMode(stopOptions);

        if (patrolState.IsFishingStopActive)
        {
            var tickResult = TickFixedStateMachine(run, context);
            if (run.State.StopCompleted)
            {
                var outcome = run.State.StopOutcome;
                int caught = run.State.StopCaughtCount;
                run.State.ConfigureStopMode(null);
                patrolState.CompleteStopFishing(new PatrolStopExecutionResult(outcome, caught));
                tickResult = tickResult with { Completed = false };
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
        bool safeToEat = progress.Phase == FishingPatrolPhase.WaitingStamina;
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
        var reason = context.Interruption;
        if (reason == GuardStopReason.None)
            reason = CheckFishingFrame(context, state, frame, snapshot);
        if (reason != GuardStopReason.None)
            return Finish(run, before, state.Interrupt(reason), frame?.Info);

        if (state.ReceiveInput(context.InputReceipt) is { } cleanup)
            return Finish(run, before, cleanup, frame!.Info);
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
            return Finish(run, before, state.Interrupt(reason), frame.Info);
        var decision = state.Observe(observation, settings, context.Stamina, context.PulseReleasedAt);
        return Finish(run, before, decision, frame.Info, observation);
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
        public FishingPatrolProgress LatestProgress { get; private set; } = new(FishingPatrolPhase.Initializing, 0, 0, 0, 0);
        public bool IsFishingStopActive { get { lock (_gate) return _stopActive; } }

        public void PublishProgress(FishingPatrolProgress progress) => LatestProgress = progress;

        public void ObserveStamina(StaminaGuardStatus status)
        {
            TaskCompletionSource<StaminaOutcome>? waiter = null;
            lock (_gate)
            {
                if (_staminaWaiter is not null &&
                    status.Outcome is StaminaOutcome.Ready or StaminaOutcome.Replenished or StaminaOutcome.Disabled or StaminaOutcome.OutOfFood)
                {
                    waiter = _staminaWaiter;
                    _staminaWaiter = null;
                }
            }
            waiter?.TrySetResult(status.Outcome);
        }

        public Task<StaminaOutcome> WaitStaminaOutcomeAsync(CancellationToken ct)
        {
            TaskCompletionSource<StaminaOutcome> tcs;
            lock (_gate)
            {
                _staminaWaiter = tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            ct.Register(() => tcs.TrySetCanceled(ct));
            return tcs.Task;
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
            ct.Register(() =>
            {
                lock (_gate) { _stopActive = false; _pendingStopOptions = null; }
                tcs.TrySetCanceled(ct);
            });
            return tcs.Task;
        }

        public bool TryBeginPendingStop(out FishingStopModeOptions? options)
        {
            lock (_gate)
            {
                if (_pendingStopOptions is null)
                {
                    options = null;
                    return false;
                }
                options = _pendingStopOptions;
                _pendingStopOptions = null;
                return true;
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

        public void CancelAndDispose()
        {
            try { cts.Cancel(); } catch { }
            lock (_gate)
            {
                _stopActive = false;
                _staminaWaiter?.TrySetCanceled();
                _stopWaiter?.TrySetCanceled();
            }
            cts.Dispose();
        }
    }
}
