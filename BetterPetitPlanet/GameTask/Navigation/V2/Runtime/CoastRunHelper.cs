using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Patrol.Coast;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

internal static class CoastRunHelper
{
    public static (string Outcome, string? Failure, int Goals, double? Error, int MapOpens) ExecuteRehearse(
        NavRunRequest request, INavGridProvider grid, TwinFrame initialPose, SessionObstacleOverlay overlay,
        ICoastPatrolPlanner coastPlanner, IRoutePlanner routePlanner, NavEventWriter writer, Func<long> clockMs,
        Action<RoutePlan, TwinFrame, ImmutableArray<GridPoint>> onComplete, CancellationToken ct,
        FishingTourMap? preview = null)
    {
        CoastMode mode = request.Case == NavCase.CoastV2 ? CoastMode.Fine : CoastMode.Orthogonal;
        var startCell = CoastSweepRunner.StartCell(grid, initialPose.State);
        var obstacles = overlay.Snapshot(clockMs());
        var tour = coastPlanner.Plan(grid, obstacles, startCell, mode, clockwise: true, ct);
        if (tour.Stops.IsDefaultOrEmpty) return ("Failed", "EmptyCoastTour", 0, null, 0);

        preview?.Compile(tour.Stops);
        var segments = ImmutableArray.CreateBuilder<RouteSegment>();
        var ends = ImmutableArray.CreateBuilder<int>();
        var trace = ImmutableArray.CreateBuilder<TracePoint>();
        var anchors = ImmutableArray.CreateBuilder<PlannedFix>();
        var frame = initialPose;
        double elapsed = 0, cost = 0;
        bool calibrated = true;

        if (CoastSweepRunner.DepartureFor(tour) is { } dep)
            AppendLeg(dep.Goal, dep.Policy);

        int skipped = 0;
        foreach (var stop in tour.Stops)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                AppendLeg(stop.Goal, tour.Policy);
            }
            catch (NavPlanException ex)
            {
                ct.ThrowIfCancellationRequested();
                skipped++;
                preview?.MarkUnreachable(stop.Goal.Cell);
                Serilog.Log.Warning("Coast rehearsal {RunId} skipped {Cell} ({Code}), skipped so far {Skipped}",
                    request.RunId, stop.Goal.Cell, ex.Code, skipped);
            }
        }

        int visited = tour.Stops.Length - skipped;
        if (visited == 0) return ("Failed", "NoCoastStopsVisited", 0, null, 0);

        var plan = new RoutePlan(grid.Metadata.Key, obstacles.Version, initialPose.Seq, request.ProfileId,
            segments.ToImmutable(), ends.ToImmutable(), elapsed)
        {
            Trajectory = trace.ToImmutable(), Anchors = anchors.ToImmutable(),
            Calibrated = calibrated, CostSeconds = cost
        };
        writer.WritePlan(plan);
        for (int i = 0; i < plan.Segments.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var segment = plan.Segments[i];
            var pose = FrameAt(i + 1, segment.ElapsedSeconds, segment.ExpectedEnd);
            writer.WriteSegmentDone(pose.Seq, clockMs(), i, segment.Kind, segment.Edges.Sum(e => e.LengthM), pose, 0);
        }

        var trail = plan.Trajectory.Select(t => new GridPoint(t.Pose.Col, t.Pose.Row)).ToImmutableArray();
        onComplete(plan, frame, trail);
        var first = tour.Stops[0].Goal.Cell;
        double closureErr = NavMath.Distance(frame.State.Col - first.Col, frame.State.Row - first.Row);
        return ("Completed", null, visited, closureErr, 0);

        TwinFrame FrameAt(int count, double seconds, TwinState state) => initialPose with
        {
            Seq = initialPose.Seq + count,
            MonoMs = initialPose.MonoMs + (long)Math.Round(seconds * 1000),
            State = state
        };

        void AppendLeg(NavGoal goal, RoutePolicy policy)
        {
            var leg = routePlanner.Rehearse(grid, obstacles, new RouteRequest(frame, [goal], policy, request.ProfileId), ct);
            int offset = segments.Count;
            foreach (var segment in leg.Segments)
                segments.Add(segment with
                {
                    ElapsedSeconds = elapsed + segment.ElapsedSeconds,
                    TurnPairId = offset + segment.TurnPairId
                });
            foreach (int end in leg.GoalEndIndices) ends.Add(offset + end);

            // Each compiler emits a local start sample and fix. Keep only the tour's first pair.
            foreach (var point in leg.Trajectory)
                if (point.Segment >= 0 || trace.Count == 0)
                    trace.Add(point with { Segment = offset + point.Segment, Seconds = elapsed + point.Seconds });
            foreach (var fix in leg.Anchors)
                if (fix.Reason != FixReason.Start || anchors.Count == 0)
                    anchors.Add(fix with { Segment = offset + fix.Segment });

            elapsed += leg.TotalSeconds;
            cost += leg.CostSeconds;
            calibrated &= leg.Calibrated;
            var state = leg.Segments.IsEmpty ? frame.State : leg.Segments[^1].ExpectedEnd;
            // SegmentCompiler records ExpectedEnd before applying the planned stop fix.
            if (leg.Anchors is [.., { Reason: not FixReason.Start } last] && last.Segment == leg.Segments.Length - 1)
                state = state with { EstimatedDriftCells = 0 };
            frame = FrameAt(segments.Count, elapsed, state);
        }
    }

    public static async Task<(string Outcome, string? Failure, int Goals, double? Error, int MapOpens)> ExecuteLiveAsync(
        NavRunRequest request, INavGridProvider grid, INavInput input, INavigationDigitalTwin twin,
        RouteExecutor executor, ReversibleCamera camera, SessionObstacleOverlay overlay,
        ICoastPatrolPlanner coastPlanner, CancellationToken ct)
    {
        CoastMode mode = request.Case == NavCase.CoastV2 ? CoastMode.Fine : CoastMode.Orthogonal;
        await using var session = new NavigationSession(grid, input, twin, executor, camera, request.ProfileId);
        var runner = new CoastSweepRunner(coastPlanner, session, overlay,
            request.CoastStop is { } stop ? (_, _, token) => stop(token) : null);
        var summary = await runner.RunAsync(mode, clockwise: true, request.MaxLoops, ct).ConfigureAwait(false);
        return (summary.VisitedStops > 0 ? "Completed" : "Failed",
            summary.VisitedStops > 0 ? null : "NoCoastStopsVisited",
            summary.VisitedStops, summary.ClosureErrorCells, session.MapOpens);
    }
}
