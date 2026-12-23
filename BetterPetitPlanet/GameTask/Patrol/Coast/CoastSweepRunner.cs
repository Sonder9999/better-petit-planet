using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

namespace BetterPetitPlanet.GameTask.Patrol.Coast;

public sealed record CoastSweepSummary(int CompletedLoops, int VisitedStops,
    double TotalArcMeters, double ClosureErrorCells, int SkippedStops);

public sealed class CoastSweepRunner(ICoastPatrolPlanner planner, INavigationSession session,
    IObstacleOverlay overlay, Func<Arrival, PatrolStop, CancellationToken, Task>? onStop = null,
    Func<Arrival, PatrolStop, bool>? needsView = null, bool keepNorthView = false,
    Action<int, int>? onLoopStarted = null, FishingRunTelemetry? telemetry = null)
{
    internal static CellId StartCell(INavGridProvider grid, TwinState pose) =>
        NavMath.Round(new(pose.Col, pose.Row), pose.Layer, grid.Metadata.Spec);

    internal const double MaxViewTravelDriftCells = 12.0;

    internal static string? ViewTravelBlockReason(TwinFrame pose, NavGoal next)
    {
        var state = pose.State;
        if (state.EstimatedDriftCells >= MaxViewTravelDriftCells) return "Drift";
        if (!pose.NorthTrusted) return "NorthUntrusted";
        if (!pose.PitchLocked) return "PitchUnlocked";
        return NavMath.Distance(next.Cell.Col - state.Col, next.Cell.Row - state.Row) > 120 ? "Distance" : null;
    }

    internal static (NavGoal Goal, RoutePolicy Policy)? DepartureFor(CoastTour tour)
    {
        if (tour.Departure.IsDefaultOrEmpty || tour.Departure.Length < 2) return null;
        var exit = new NavGoal(tour.Departure[^1], 1.15, false, null);
        return (exit, tour.Policy with { Forbidden = tour.Policy.Forbidden.Except(tour.Departure) });
    }

    public async Task<CoastSweepSummary> RunAsync(CoastMode mode, bool clockwise, int maxLoops, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(maxLoops);
        var obstacles = overlay.Snapshot(Environment.TickCount64);
        var snapped = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Current);
        var start = StartCell(session.Grid, snapped.State);
        var tour = planner.Plan(session.Grid, obstacles, start,
            mode, clockwise, ct);
        if (tour.Stops.IsDefaultOrEmpty) return new(0, 0, 0, 0, 0);

        telemetry?.Prepare("Coast", tour.Stops);
        if (DepartureFor(tour) is { } departure)
            await session.NavigateAsync(departure.Goal, departure.Policy, ct).ConfigureAwait(false);

        int visited = 0, skipped = 0, consecutiveSkips = 0;
        double? previousYaw = null;
        for (int loop = 0; maxLoops == 0 || loop < maxLoops; loop++)
        {
            ct.ThrowIfCancellationRequested();
            using var lap = telemetry?.BeginLoop(loop + 1);
            onLoopStarted?.Invoke(loop, skipped);
            int retryUntil = 0;
            for (int i = 0; i < tour.Stops.Length;)
            {
                ct.ThrowIfCancellationRequested();
                if (onStop is null && i >= retryUntil)
                {
                    var goals = BatchGoals(i);
                    if (goals.Length > 1)
                    {
                        var route = new RouteRequest(session.Current, goals, tour.Policy, "CN-0.2");
                        int completed = 0;
                        try
                        {
                            await session.ExecuteAsync(route, (_, _) =>
                            {
                                completed++;
                                return Task.CompletedTask;
                            }, ct).ConfigureAwait(false);
                            completed = goals.Length;
                        }
                        catch (InvalidOperationException ex) when (CanSkip(ex))
                        {
                            ct.ThrowIfCancellationRequested();
                            // Retry only the suffix not yet confirmed by arrival callbacks.
                            retryUntil = i + goals.Length;
                        }
                        if (completed > 0) consecutiveSkips = 0;
                        visited += completed;
                        for (int j = 0; j < completed; j++)
                            previousYaw = Direction(tour.Stops[i++]) ?? previousYaw;
                        continue;
                    }
                }

                var stop = tour.Stops[i++];
                telemetry?.BeginNode(i - 1, stop);
                await TryEscapeDockAsync(tour.Policy, ct).ConfigureAwait(false);
                Arrival arrival;
                try
                {
                    arrival = await session.NavigateAsync(stop.Goal, tour.Policy, ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex) when (CanSkip(ex))
                {
                    ct.ThrowIfCancellationRequested();
                    if (await TryEscapeDockAsync(tour.Policy, ct).ConfigureAwait(false))
                    {
                        i--;
                        continue;
                    }
                    telemetry?.Skip(ex is NavPlanException);
                    skipped++;
                    Serilog.Log.Warning("Coast skipped station={Index} cell={Cell} reason={Reason}", i, stop.Goal.Cell, ex.Message);
                    if (++consecutiveSkips > 5) throw;
                    continue;
                }

                consecutiveSkips = 0;
                visited++;
                Task Observe(CancellationToken token) => onStop?.Invoke(arrival, stop, token) ?? Task.CompletedTask;
                if (Direction(stop) is double direction)
                {
                    bool changed = previousYaw != direction;
                    previousYaw = direction;
                    if (onStop is not null && session.SupportsViewTravel && (needsView?.Invoke(arrival, stop) ?? true))
                    {
                        await session.WithContinuousViewAsync(async (faceViewAsync, token) =>
                        {
                            double activeDir = direction;
                            await faceViewAsync(activeDir, token).ConfigureAwait(false);
                            await Observe(token).ConfigureAwait(false);
                            while (i < tour.Stops.Length)
                            {
                                token.ThrowIfCancellationRequested();
                                var next = tour.Stops[i];
                                if (Direction(next) is not double nextDir) break;
                                var pose = session.Current;
                                if (ViewTravelBlockReason(pose, next.Goal) is { } reason)
                                {
                                    Serilog.Log.Information("Coast split view before station={Index} yaw={Yaw} reason={Reason} arrivalDrift={Before:F6} drift={After:F6} distanceCells={Distance:F3}",
                                        i + 1, nextDir, reason, arrival.Pose.State.EstimatedDriftCells, pose.State.EstimatedDriftCells,
                                        NavMath.Distance(next.Goal.Cell.Col - pose.State.Col, next.Goal.Cell.Row - pose.State.Row));
                                    break;
                                }
                                telemetry?.BeginNode(i, next);
                                if (nextDir != activeDir)
                                {
                                    await faceViewAsync(nextDir, token).ConfigureAwait(false);
                                    activeDir = nextDir;
                                    previousYaw = activeDir;
                                }
                                try
                                {
                                    arrival = await session.NavigateAsync(next.Goal, tour.Policy, token).ConfigureAwait(false);
                                }
                                catch (InvalidOperationException ex) when (CanSkip(ex))
                                {
                                    Serilog.Log.Information("Coast retry before station={Index} reason={Reason}", i + 1, ex.Message);
                                    break;
                                }
                                i++;
                                visited++;
                                stop = next;
                                await Observe(token).ConfigureAwait(false);
                            }
                        }, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (direction != 0 && (onStop is not null || changed) && (needsView?.Invoke(arrival, stop) ?? true))
                    {
                        await session.WithViewAsync(direction, async token =>
                        {
                            await Observe(token).ConfigureAwait(false);
                        }, ct).ConfigureAwait(false);
                        continue;
                    }
                }
                if (onStop is not null) await Observe(ct).ConfigureAwait(false);
            }
        }

        var first = tour.Stops[0].Goal.Cell;
        var end = session.Current.State;
        return new(maxLoops, visited, maxLoops * tour.TotalArcMeters,
            NavMath.Distance(end.Col - first.Col, end.Row - first.Row), skipped);

        double? Direction(PatrolStop stop) =>
            !keepNorthView && mode == CoastMode.Fine && stop.ViewYawDeg is double yaw ? NavMath.Wrap180(yaw) : null;

        ImmutableArray<NavGoal> BatchGoals(int index)
        {
            double? last = previousYaw;
            var goals = ImmutableArray.CreateBuilder<NavGoal>(16);
            while (index < tour.Stops.Length && goals.Count < 16)
            {
                var direction = Direction(tour.Stops[index]);
                if (direction is not null and not 0 && direction != last) break;
                last = direction ?? last;
                goals.Add(tour.Stops[index++].Goal);
            }
            return goals.ToImmutable();
        }

        async Task<bool> TryEscapeDockAsync(RoutePolicy policy, CancellationToken token)
        {
            var curCell = StartCell(session.Grid, session.Current.State);
            if (!session.Grid.TryGet(curCell, out var cell) || (cell.Tags & Region.Dock) == 0)
                return false;
            using var recovery = telemetry?.Measure(FishingActivity.Recovery);
            var dockExit = DockDeparture.Find(session.Grid, overlay.Snapshot(Environment.TickCount64), curCell, token);
            if (dockExit.Path.IsDefaultOrEmpty || dockExit.Path.Length < 2)
                return false;
            Serilog.Log.Warning("Coast mid-run dock escape from={Start} to={Exit} steps={Steps}", curCell, dockExit.Exit, dockExit.Path.Length);
            var exitGoal = new NavGoal(dockExit.Exit, 1.15, false, null);
            var exitPolicy = policy with { Forbidden = policy.Forbidden.Except(dockExit.Path) };
            await session.NavigateAsync(exitGoal, exitPolicy, token).ConfigureAwait(false);
            return true;
        }
    }

    internal static bool CanSkip(InvalidOperationException ex) =>
        ex is NavPlanException ||
        ex is BetterPetitPlanet.GameTask.Navigation.V2.Localization.LocalizationException loc &&
            loc.Failure is BetterPetitPlanet.GameTask.Navigation.V2.Localization.LocalizationFailure.WeakTexture
                or BetterPetitPlanet.GameTask.Navigation.V2.Localization.LocalizationFailure.NameplateNotFound
                or BetterPetitPlanet.GameTask.Navigation.V2.Localization.LocalizationFailure.ZoomUnconfirmed
                or BetterPetitPlanet.GameTask.Navigation.V2.Localization.LocalizationFailure.CenteringBudgetExceeded ||
        ex.Message == "Unsupported position." ||
        ex.Message.StartsWith("RouteExecutionFailed:", StringComparison.Ordinal) &&
        ex.Message is not "RouteExecutionFailed:CaptureEnded";
}
