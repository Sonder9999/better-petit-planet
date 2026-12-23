using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Planning;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Execution;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

internal static class FishingRunHelper
{
    public static (string Outcome, string? Failure, int Goals, double? Error, int MapOpens) ExecuteRehearse(
        NavRunRequest request, INavGridProvider grid, TwinFrame initialPose, SessionObstacleOverlay overlay,
        ILakeCoveragePlanner lakePlanner, ICoastPatrolPlanner coastPlanner, IRoutePlanner routePlanner,
        NavEventWriter writer, Func<long> clockMs, Action<RoutePlan, TwinFrame, ImmutableArray<GridPoint>> onComplete,
        CancellationToken ct, FishingTourMap? preview = null, FishingTourPlanner? spotPlanner = null)
    {
        if (spotPlanner is not null)
        {
            var tour = spotPlanner.Plan(grid, overlay.Snapshot(clockMs()), initialPose,
                request.Case == NavCase.FishCoast, request.ProfileId, ct);
            preview?.Compile(tour);
            if (tour.Nodes.IsEmpty) return ("Failed", EmptyReason(tour), 0, null, 0);
            return Complete(tour.FullPlan, tour.Nodes.Length, tour.Nodes[^1].End);
        }

        if (request.Case == NavCase.FishCoast)
            return CoastRunHelper.ExecuteRehearse(request with { Case = NavCase.CoastV2 }, grid, initialPose,
                overlay, coastPlanner, routePlanner, writer, clockMs, onComplete, ct, preview);

        var obstacles = overlay.Snapshot(clockMs());
        var start = CoastSweepRunner.StartCell(grid, initialPose.State);
        var coverage = lakePlanner.Solve(grid, obstacles, start, CastSector.DefaultPreliminary, ct);
        if (coverage.Stops.IsDefaultOrEmpty) return ("Failed", "EmptyLakeTour", 0, null, 0);

        preview?.Compile([.. coverage.Stops.Select(FishingPatrolRunner.FaceWater)]);
        // Compile one continuous route, preserving drift, anchor scheduling and same-cell goal indices.
        var goals = coverage.Stops.Select(s => s.Goal).ToImmutableArray();
        RoutePlan plan;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (goals.IsEmpty) return ("Failed", "NoLakeStopsVisited", 0, null, 0);
            try
            {
                plan = routePlanner.Rehearse(grid, obstacles,
                    new(initialPose, goals, FishingPatrolRunner.InlandPolicy, request.ProfileId), ct);
                break;
            }
            catch (NavPlanException ex) when (ex.Code is "UnsafeEndpoint" or "NoPath" or "ArrivalTolerance")
            {
                var remaining = goals.RemoveAll(g => g.Cell == ex.Target);
                if (remaining.Length == goals.Length) throw;
                preview?.MarkUnreachable(ex.Target);
                goals = remaining;
                Serilog.Log.Warning("Lake rehearsal {RunId} skipped {Cell} ({Code}), skipped so far {Skipped}",
                    request.RunId, ex.Target, ex.Code, coverage.Stops.Length - goals.Length);
            }
        }

        return Complete(plan, goals.Length, goals[^1].Cell);

        (string, string?, int, double?, int) Complete(RoutePlan route, int count, CellId target)
        {
            writer.WritePlan(route);
            var frame = initialPose;
            for (int i = 0; i < route.Segments.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var segment = route.Segments[i];
                frame = initialPose with
                {
                    Seq = initialPose.Seq + i + 1, State = segment.ExpectedEnd,
                    MonoMs = initialPose.MonoMs + (long)Math.Round(segment.ElapsedSeconds * 1000)
                };
                writer.WriteSegmentDone(frame.Seq, clockMs(), i, segment.Kind, segment.Edges.Sum(e => e.LengthM), frame, 0);
            }
            onComplete(route, frame, [.. route.Trajectory.Select(p => new GridPoint(p.Pose.Col, p.Pose.Row))]);
            double err = NavMath.Distance(frame.State.Col - target.Col, frame.State.Row - target.Row);
            return ("Completed", null, count, err, 0);
        }
    }

    public static async Task<(string Outcome, string? Failure, int Goals, double? Error, int MapOpens)> ExecuteLiveAsync(
        NavRunRequest request, INavGridProvider grid, NavLiveRuntimeContext context, INavigationDigitalTwin twin,
        GroundMotion ground, RouteExecutor executor, ReversibleCamera camera, SessionObstacleOverlay overlay,
        ILakeCoveragePlanner lakePlanner, ICoastPatrolPlanner coastPlanner, CancellationToken ct,
        FishingRunTelemetry? telemetry = null, FishingTourPlanner? spotPlanner = null, FishingTourMap? preview = null)
    {
        await using var session = new NavigationSession(grid, context.Input, twin, executor, camera, request.ProfileId);
        if (context.FishingRunner is LiveFishingStopRunner live)
        {
            live.Telemetry = telemetry;
            live.Bind(twin, ground);
            if (request.Case == NavCase.FishCoast)
            {
                live.MaxDriftCells = 14.0;
                if (spotPlanner is null)
                {
                    ground.MoveScanPredicate = live.TryMoveScan;
                    executor.OnTargetInterrupt = live.FishOpportunisticAsync;
                }
            }
            else if (request.Case == NavCase.FishInland)
            {
                live.MaxDriftCells = 5.0;
                live.IsInland = true;
                live.RequestPositionCheck = executor.RequestPositionCheck;
            }
        }
        var runner = new FishingPatrolRunner(lakePlanner, coastPlanner, session, overlay, context.FishingRunner, telemetry);
        var sector = request.Case == NavCase.FishInland ? CastSector.InlandLive : CastSector.DefaultPreliminary;
        var patrol = spotPlanner is not null
            ? RunTourAsync(spotPlanner, request, session, context.FishingRunner, overlay, telemetry, preview, ct, ground, executor)
            : request.Case switch
        {
            NavCase.LakeCover => runner.RunLakeCoverOnlyAsync(sector, request.MaxLoops, ct),
            NavCase.FishInland => runner.RunInlandAsync(sector, request.MaxLoops, ct),
            NavCase.FishCoast => runner.RunCoastAsync(CoastMode.Fine, true, request.MaxLoops, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
        FishingPatrolSummary summary;
        try { summary = await patrol.ConfigureAwait(false); }
        finally
        {
            if (context.FishingRunner is LiveFishingStopRunner stopRunner) stopRunner.Telemetry = null;
        }
        Serilog.Log.Information("Fishing patrol loops={Loops} visited={Visited} skipped={Skipped} caught={Caught} empty={Empty} rejected={Rejected}",
            summary.CompletedLoops, summary.VisitedStops, summary.SkippedStops, summary.CaughtCount, summary.NoFishCount, summary.RejectedCount);
        var outcome = summary.FailureCode switch { null => "Completed", "Interrupted" or "OutOfFood" => "Cancelled", _ => "Failed" };
        return (outcome, summary.FailureCode, summary.VisitedStops, null, session.MapOpens);
    }

    private static string EmptyReason(FishingTour tour) => tour.Unreachable.FirstOrDefault()?.Code ??
        tour.Coverage.SelectMany(c => c.Reasons).FirstOrDefault() ?? "EmptyFishingTour";

    internal static async Task<FishingPatrolSummary> RunTourAsync(FishingTourPlanner planner, NavRunRequest request,
        INavigationSession session, IFishingStopRunner? runner, IObstacleOverlay overlay, FishingRunTelemetry? telemetry,
        FishingTourMap? preview, CancellationToken ct, GroundMotion? ground = null, RouteExecutor? executor = null)
    {
        var obstacles = overlay.Snapshot(Environment.TickCount64);
        var initial = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Current);
        bool coast = request.Case == NavCase.FishCoast;
        bool fish = request.Case != NavCase.LakeCover;
        FishingTour tour;
        try
        {
            tour = planner.Plan(session.Grid, obstacles, initial with { OverlayVersion = obstacles.Version }, coast, request.ProfileId, ct);
        }
        catch (NavPlanException ex) when (ex.Code == "DockExitMissing" && executor is not null)
        {
            Serilog.Log.Warning(ex, "Startup dock exit missing at {Target}; invoking entrance rescue and replanning.", ex.Target);
            if (!await executor.UnstuckForTourAsync(preferEntrance: true, ct).ConfigureAwait(false))
                throw;
            obstacles = overlay.Snapshot(Environment.TickCount64);
            initial = PositionFixSupport.SnapStartFrameToSupported(session.Grid, obstacles, session.Current);
            tour = planner.Plan(session.Grid, obstacles, initial with { OverlayVersion = obstacles.Version }, coast, request.ProfileId, ct);
        }
        preview?.Compile(tour);
        var watch = new FishingWatchdog(planner.Settings, tour.FullPlan.Map, planner.Blacklist,
            planner.CurrentMap ?? (() => session.Grid.Metadata.Key),
            executor is null ? null : executor.LocateForTourAsync, executor is null ? null : executor.UnstuckForTourAsync,
            unstuckWithPreference: executor is null ? null : executor.UnstuckForTourAsync,
            isPaused: ground is null ? null : () => ground.IsPausedForFocus);
        var patrol = new FishingTourExecutor(planner, request, session, runner, tour, telemetry, watchdog: watch, overlay: overlay);
        if (ground is null || executor is null) return await patrol.RunAsync(ct).ConfigureAwait(false);
        var previousDrift = executor.ReplanDriftCells;
        var previousMovement = ground.OnMovement;
        var previousStep = executor.OnMovement;
        try
        {
            executor.ReplanDriftCells = planner.Settings.ReplanDriftCells;
            ground.OnMovement = executor.OnMovement = watch.Progress;
            if (!fish || runner is not LiveFishingStopRunner live) return await patrol.RunAsync(ct).ConfigureAwait(false);
            return await RunWithScanningAsync(patrol, watch, live, ground, executor, session, planner.Settings, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            executor.ReplanDriftCells = previousDrift;
            ground.OnMovement = previousMovement;
            executor.OnMovement = previousStep;
        }
    }

    private static async Task<FishingPatrolSummary> RunWithScanningAsync(FishingTourExecutor patrol,
        FishingWatchdog watch, LiveFishingStopRunner live, GroundMotion ground, RouteExecutor executor,
        INavigationSession session, Core.Config.FishingConfig settings, CancellationToken ct)
    {
        var previousCheck = live.RequestPositionCheck;
        var previousSettings = live.TourSettings;
        var previousProgress = live.OnFishingProgress;
        var previousRetry = live.OnRejectedRetry;
        var previousScan = ground.MoveScanPredicate;
        var previousInterrupt = executor.OnTargetInterrupt;
        var previousStop = live.OnOpportunisticStop;
        var previousTarget = live.MoveScanStop;
        var previousSideCast = live.SideCastAllowed;
        var previousAlignment = live.AlignAfterScan;
        var previousActivity = live.OnActivity;
        var previousSample = live.OnMoveScanSample;
        try
        {
            live.OnFishingProgress = watch.Progress;
            live.OnRejectedRetry = patrol.RecordRetry;
            live.RequestPositionCheck = watch.RequestFix;
            live.TourSettings = settings;
            live.SideCastAllowed = settings.SideCastAllowed;
            live.AlignAfterScan = true;
            live.OnActivity = patrol.OnActivity;
            live.OnMoveScanSample = patrol.OnMoveScanSample;
            live.OnOpportunisticStop = patrol.RecordOpportunity;
            ground.MoveScanPredicate = frame =>
            {
                live.MoveScanStop = patrol.VisibleStop(session.Current);
                return live.MoveScanStop is not null && live.TryMoveScan(frame);
            };
            executor.OnTargetInterrupt = patrol.InterruptAsync;
            return await patrol.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            live.OnFishingProgress = previousProgress;
            live.OnRejectedRetry = previousRetry;
            live.RequestPositionCheck = previousCheck;
            live.TourSettings = previousSettings;
            ground.MoveScanPredicate = previousScan;
            executor.OnTargetInterrupt = previousInterrupt;
            live.OnOpportunisticStop = previousStop;
            live.MoveScanStop = previousTarget;
            live.SideCastAllowed = previousSideCast;
            live.AlignAfterScan = previousAlignment;
            live.OnActivity = previousActivity;
            live.OnMoveScanSample = previousSample;
        }
    }
}
