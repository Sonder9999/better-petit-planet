using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

internal static class FishingRunHelper
{
    public static (string Outcome, string? Failure, int Goals, double? Error, int MapOpens) ExecuteRehearse(
        NavRunRequest request, INavGridProvider grid, TwinFrame initialPose, SessionObstacleOverlay overlay,
        ILakeCoveragePlanner lakePlanner, ICoastPatrolPlanner coastPlanner, IRoutePlanner routePlanner,
        NavEventWriter writer, Func<long> clockMs, Action<RoutePlan, TwinFrame, ImmutableArray<GridPoint>> onComplete,
        CancellationToken ct)
    {
        if (request.Case == NavCase.FishCoast)
            return CoastRunHelper.ExecuteRehearse(request with { Case = NavCase.CoastV2 }, grid, initialPose,
                overlay, coastPlanner, routePlanner, writer, clockMs, onComplete, ct);

        var obstacles = overlay.Snapshot(clockMs());
        var start = CoastSweepRunner.StartCell(grid, initialPose.State);
        var coverage = lakePlanner.Solve(grid, obstacles, start, CastSector.DefaultPreliminary, ct);
        if (coverage.Stops.IsDefaultOrEmpty) return ("Failed", "EmptyLakeTour", 0, null, 0);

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
                goals = remaining;
                Serilog.Log.Warning("Lake rehearsal {RunId} skipped {Cell} ({Code}), skipped so far {Skipped}",
                    request.RunId, ex.Target, ex.Code, coverage.Stops.Length - goals.Length);
            }
        }

        writer.WritePlan(plan);
        var frame = initialPose;
        for (int i = 0; i < plan.Segments.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var segment = plan.Segments[i];
            frame = initialPose with
            {
                Seq = initialPose.Seq + i + 1, State = segment.ExpectedEnd,
                MonoMs = initialPose.MonoMs + (long)Math.Round(segment.ElapsedSeconds * 1000)
            };
            writer.WriteSegmentDone(frame.Seq, clockMs(), i, segment.Kind, segment.Edges.Sum(e => e.LengthM), frame, 0);
        }
        onComplete(plan, frame, [.. plan.Trajectory.Select(p => new GridPoint(p.Pose.Col, p.Pose.Row))]);
        var last = goals[^1].Cell;
        double err = NavMath.Distance(frame.State.Col - last.Col, frame.State.Row - last.Row);
        return ("Completed", null, goals.Length, err, 0);
    }

    public static async Task<(string Outcome, string? Failure, int Goals, double? Error, int MapOpens)> ExecuteLiveAsync(
        NavRunRequest request, INavGridProvider grid, NavLiveRuntimeContext context, INavigationDigitalTwin twin,
        GroundMotion ground, RouteExecutor executor, ReversibleCamera camera, SessionObstacleOverlay overlay,
        ILakeCoveragePlanner lakePlanner, ICoastPatrolPlanner coastPlanner, CancellationToken ct)
    {
        await using var session = new NavigationSession(grid, context.Input, twin, executor, camera, request.ProfileId);
        if (context.FishingRunner is LiveFishingStopRunner live)
        {
            live.Bind(twin, ground);
            if (request.Case == NavCase.FishCoast)
            {
                live.MaxDriftCells = 14.0;
                ground.MoveScanPredicate = live.TryMoveScan;
                executor.OnTargetInterrupt = live.FishOpportunisticAsync;
            }
            else if (request.Case == NavCase.FishInland)
            {
                live.MaxDriftCells = 5.0;
                live.IsInland = true;
                live.RequestPositionCheck = executor.RequestPositionCheck;
            }
        }
        var runner = new FishingPatrolRunner(lakePlanner, coastPlanner, session, overlay, context.FishingRunner);
        var sector = request.Case == NavCase.FishInland ? CastSector.InlandLive : CastSector.DefaultPreliminary;
        var patrol = request.Case switch
        {
            NavCase.LakeCover => runner.RunLakeCoverOnlyAsync(sector, request.MaxLoops, ct),
            NavCase.FishInland => runner.RunInlandAsync(sector, request.MaxLoops, ct),
            NavCase.FishCoast => runner.RunCoastAsync(CoastMode.Fine, true, request.MaxLoops, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
        var summary = await patrol.ConfigureAwait(false);
        Serilog.Log.Information("Fishing patrol loops={Loops} visited={Visited} skipped={Skipped} caught={Caught} empty={Empty} rejected={Rejected}",
            summary.CompletedLoops, summary.VisitedStops, summary.SkippedStops, summary.CaughtCount, summary.NoFishCount, summary.RejectedCount);
        var outcome = summary.FailureCode switch { null => "Completed", "Interrupted" or "OutOfFood" => "Cancelled", _ => "Failed" };
        return (outcome, summary.FailureCode, summary.VisitedStops, null, session.MapOpens);
    }
}
