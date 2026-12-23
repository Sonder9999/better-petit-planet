using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Planning;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Telemetry;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Localization;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Runtime;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

public sealed record FishingPatrolProgress(
    FishingPatrolPhase Phase,
    int Loop,
    int StopIndex,
    int TotalStops,
    int CaughtCount,
    string? FailureCode = null);

public sealed record PatrolStopExecutionResult(FishingStopOutcome Outcome, int CaughtCount);

/// <summary>
/// Unidirectional fishing patrol coordinator: consumes INavigationService + IFishingPatrolStrategy / SpotTour
/// + FishingStateMachine stop execution + global StaminaGuardStatus. Navigation never calls back into fishing.
/// </summary>
public sealed partial class FishingPatrolCoordinator(
    INavigationService navigation,
    FishingHotspotRecorder? hotspots = null,
    AppPathResolver? paths = null,
    TimeProvider? clock = null,
    YOLOModelManager? models = null,
    IConfigService? config = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    public async Task<FishingPatrolSummary> RunAsync(
        IFishingPatrolStrategy strategy,
        bool continuousLoop,
        Func<CancellationToken, Task<StaminaOutcome>> checkStaminaAsync,
        Func<INavigationSession, PatrolStop, Arrival, Func<double, double, bool>?, CancellationToken, Task<PatrolStopExecutionResult>> fishStopAsync,
        Action<FishingPatrolProgress>? onProgress,
        CancellationToken ct,
        FishingTourConfig? tourConfig = null,
        NavigationConfig? navigationConfig = null)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        ArgumentNullException.ThrowIfNull(checkStaminaAsync);
        ArgumentNullException.ThrowIfNull(fishStopAsync);

        if ((tourConfig?.PatrolPlanner ?? FishingPatrolPlannerMode.SpotTour) == FishingPatrolPlannerMode.SpotTour)
        {
            return await RunSpotTourAsync(strategy, continuousLoop, checkStaminaAsync, fishStopAsync, onProgress,
                tourConfig ?? new(), navigationConfig ?? new(), ct).ConfigureAwait(false);
        }

        int completedLoops = 0, visited = 0, caught = 0, noFish = 0, rejected = 0, skipped = 0;
        double coverage = 0;
        int totalStops = 0;

        void Report(FishingPatrolPhase phase, int loop, int stopIdx, string? code = null) =>
            onProgress?.Invoke(new FishingPatrolProgress(phase, loop, stopIdx, totalStops, caught, code));

        Report(FishingPatrolPhase.Initializing, 0, 0);

        await using var session = await navigation.CreateSessionAsync(new NavigationSessionOptions
        {
            OwnerId = "fishing.patrol",
            LockPitchOnStart = true,
            LocalizeOnStart = true
        }, ct).ConfigureAwait(false);

        var obstacles = session.Overlay.Snapshot(Environment.TickCount64);
        var snapped = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Twin.Current);
        var startCell = NavMath.Round(new(snapped.State.Col, snapped.State.Row), snapped.State.Layer, session.Grid.Metadata.Spec);
        var plan = strategy.Plan(session.Grid, obstacles, startCell, ct);
        coverage = plan.CoverageRatio;
        totalStops = plan.Stops.Length;

        if (plan.Stops.IsDefaultOrEmpty)
        {
            Report(FishingPatrolPhase.Completed, 0, 0, "EmptyPatrolPlan");
            return new FishingPatrolSummary(strategy.Mode, 0, 0, 0, 0, 0, 0, false, coverage, "EmptyPatrolPlan");
        }

        if (!plan.Departure.IsDefaultOrEmpty && plan.Departure.Length >= 2)
        {
            Report(FishingPatrolPhase.Moving, 1, 0);
            var exitGoal = new NavGoal(plan.Departure[^1], 1.15, false, null);
            var exitPolicy = plan.Policy with { Forbidden = plan.Policy.Forbidden.Except(plan.Departure) };
            await session.NavigateToAsync(exitGoal, exitPolicy, ct: ct).ConfigureAwait(false);
        }

        int maxLoops = continuousLoop ? 0 : 1;
        int consecutiveSkips = 0;

        for (int loop = 1; maxLoops == 0 || completedLoops < maxLoops; loop++)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < plan.Stops.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var stop = plan.Stops[i];

                // Delegate stamina check exclusively to global IStaminaGuardService before starting a stop.
                Report(FishingPatrolPhase.WaitingStamina, loop, i + 1);
                var staminaOutcome = await checkStaminaAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (staminaOutcome is not (StaminaOutcome.Ready or StaminaOutcome.Replenished or StaminaOutcome.Disabled))
                {
                    string code = staminaOutcome.ToString();
                    Report(FishingPatrolPhase.PausedOutOfFood, loop, i + 1, code);
                    return new FishingPatrolSummary(strategy.Mode, completedLoops, visited, caught, noFish,
                        rejected, skipped, PausedOutOfFood: true, coverage, code);
                }

                Report(FishingPatrolPhase.Moving, loop, i + 1);
                var navResult = await session.NavigateToAsync(stop.Goal, plan.Policy, ct: ct).ConfigureAwait(false);
                if (!navResult.Succeeded || navResult.Arrivals.IsDefaultOrEmpty)
                {
                    skipped++;
                    Trace.TraceWarning("FishingPatrolStopSkipped Mode={0} Stop={1} Code={2}",
                        strategy.Mode, stop.Goal.Cell, navResult.FailureCode);
                    if (++consecutiveSkips > 5)
                    {
                        Report(FishingPatrolPhase.Completed, loop, i + 1, navResult.FailureCode ?? "TooManySkips");
                        return new FishingPatrolSummary(strategy.Mode, completedLoops, visited, caught, noFish,
                            rejected, skipped, PausedOutOfFood: false, coverage, navResult.FailureCode ?? "TooManySkips");
                    }
                    continue;
                }

                consecutiveSkips = 0;
                visited++;
                var arrival = navResult.Arrivals[^1];

                CameraReceipt? viewReceipt = null;
                try
                {
                    if (stop.ViewYawDeg is double viewYaw && Math.Abs(NavMath.Wrap180(viewYaw - session.Twin.Current.State.CameraYawDeg)) > 2.0)
                    {
                        double delta = NavMath.Wrap180(viewYaw - session.Twin.Current.State.CameraYawDeg);
                        viewReceipt = await session.TurnCameraAsync(delta, ct).ConfigureAwait(false);
                    }

                    await session.AlignHeadingAsync(stop.WaterYawDeg, ct).ConfigureAwait(false);

                    if (!strategy.IsInland)
                    {
                        Report(FishingPatrolPhase.AligningWaterline, loop, i + 1);
                        await CoastFishingStrategy.TryAlignCoastWaterlineAsync(
                            session,
                            stop,
                            token => new ValueTask<Mat?>(session.CaptureWorldFrameAsync(token)),
                            (ms, token) => session.BumpForwardWithoutTwinAsync(ms, token),
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await TryNudgeInlandBankAsync(session, stop, ct).ConfigureAwait(false);
                    }

                    Report(FishingPatrolPhase.FishingStop, loop, i + 1);
                    var filter = strategy.CreateTargetFilter(session.Grid, stop, session.Twin.Current.State);
                    long stopStarted = _clock.GetTimestamp();
                    var stopRes = await fishStopAsync(session, stop, arrival, filter, ct).ConfigureAwait(false);

                    if (stopRes.CaughtCount > 0)
                    {
                        caught += stopRes.CaughtCount;
                        var endState = session.Twin.Current.State;
                        hotspots?.RecordCatch(
                            session.Grid.Metadata.Key.ToString(),
                            endState.Col, endState.Row, endState.Layer,
                            stop.WaterYawDeg, endState.CameraYawDeg,
                            stopRes.CaughtCount,
                            _clock.GetElapsedTime(stopStarted).TotalMilliseconds,
                            strategy.Mode.ToString());
                    }

                    switch (stopRes.Outcome)
                    {
                        case FishingStopOutcome.OutOfFood:
                            Report(FishingPatrolPhase.PausedOutOfFood, loop, i + 1, "OutOfFood");
                            return new FishingPatrolSummary(strategy.Mode, completedLoops, visited, caught, noFish,
                                rejected, skipped, PausedOutOfFood: true, coverage, "OutOfFood");
                        case FishingStopOutcome.NoFish:
                            noFish++;
                            break;
                        case FishingStopOutcome.CastEntryRejected:
                        case FishingStopOutcome.AimFailed:
                            rejected++;
                            break;
                        case FishingStopOutcome.Interrupted:
                            Report(FishingPatrolPhase.Completed, loop, i + 1, "Interrupted");
                            return new FishingPatrolSummary(strategy.Mode, completedLoops, visited, caught, noFish,
                                rejected, skipped, PausedOutOfFood: false, coverage, "Interrupted");
                    }
                }
                finally
                {
                    if (viewReceipt is not null && !ct.IsCancellationRequested)
                    {
                        try { await session.RestoreCameraAsync(viewReceipt, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Trace.TraceWarning("FishingPatrolCameraRestoreFailed Error={0}", ex.Message);
                        }
                    }
                }
            }
            completedLoops++;
        }

        Report(FishingPatrolPhase.Completed, completedLoops, totalStops);
        return new FishingPatrolSummary(strategy.Mode, completedLoops, visited, caught, noFish,
            rejected, skipped, PausedOutOfFood: false, coverage, null);
    }

    private static async Task TryNudgeInlandBankAsync(INavigationSession session, PatrolStop stop, CancellationToken ct)
    {
        var pose = session.Twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown) return;
        if (Math.Abs(NavMath.Wrap180(stop.WaterYawDeg - pose.State.CameraYawDeg)) > MotionProfile.TurnToleranceDeg) return;
        using var frame = await session.CaptureWorldFrameAsync(ct).ConfigureAwait(false);
        if (frame is null || frame.Empty() || !InlandLakeFishingStrategy.DistantBank(frame)) return;
        try
        {
            await session.NudgeAsync(KeyMask.W, 110, ct).ConfigureAwait(false);
            Trace.TraceInformation("InlandBankNudge Stop={0} HoldMs=110", stop.Goal.Cell);
        }
        catch (InvalidOperationException)
        {
            // Keep current stand if pose is not strictly aligned for forward nudge.
        }
    }
}
