using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Trees;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

internal static class TreeRunHelper
{
    public static (string Outcome, string? Failure, int Goals, double? Error, int MapOpens) ExecuteRehearse(
        NavRunRequest request, INavGridProvider grid, TwinFrame initialPose, SessionObstacleOverlay overlay,
        IObjectAnchorSource anchors, ITreeDiscovery discovery, TreeStandPlanner treePlanner,
        IRoutePlanner routePlanner, NavEventWriter writer, Func<long> clockMs,
        Action<RoutePlan, TwinFrame, ImmutableArray<GridPoint>> onComplete, CancellationToken ct)
    {
        var obstacles = overlay.Snapshot(clockMs());
        var start = CoastSweepRunner.StartCell(grid, initialPose.State);
        var candidates = anchors.FindCandidates(grid.Metadata.Key, ct);
        var filtered = discovery.FilterCanopies(grid, candidates, ct);
        var (stands, skipped) = treePlanner.OrderTrees(grid, obstacles, start, filtered, ChopRing.CalibratedMelee, ct);
        if (stands.IsDefaultOrEmpty)
            return ("Completed", null, 0, 0.0, 0);

        var goals = stands.Select(s => s.Goal with { FacingDeg = NavMath.Wrap360(45 * Math.Round(s.TrunkYawDeg / 45.0)) }).ToImmutableArray();
        RoutePlan plan;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (goals.IsEmpty) return ("Completed", null, 0, 0.0, 0);
            try
            {
                plan = routePlanner.Rehearse(grid, obstacles,
                    new(initialPose, goals, TreeJob.Policy, request.ProfileId), ct);
                break;
            }
            catch (NavPlanException ex) when (ex.Code is "UnsafeEndpoint" or "NoPath" or "ArrivalTolerance")
            {
                var remaining = goals.RemoveAll(g => g.Cell == ex.Target);
                if (remaining.Length == goals.Length) throw;
                goals = remaining;
                Serilog.Log.Warning("Tree rehearsal {RunId} skipped {Cell} ({Code}), anchors={Anchors}, skipped={Skipped}",
                    request.RunId, ex.Target, ex.Code, candidates.Length, skipped.Length + (stands.Length - goals.Length));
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
        IObjectAnchorSource anchors, ITreeDiscovery discovery, TreeStandPlanner treePlanner, CancellationToken ct)
    {
        await using var session = new NavigationSession(grid, context.Input, twin, executor, camera, request.ProfileId);
        if (context.TreeAxe is LiveTreeActions live)
            live.Bind(twin, ground);
        var activeDiscovery = context.TreeDiscovery ?? discovery;

        if (request.Case == NavCase.DiscoverTrees)
        {
            var cands = anchors.FindCandidates(grid.Metadata.Key, ct);
            var filtered = activeDiscovery.FilterCanopies(grid, cands, ct);
            var (stands, _) = treePlanner.OrderTrees(grid, overlay.Snapshot(Environment.TickCount64),
                CoastSweepRunner.StartCell(grid, session.Current.State), filtered, ChopRing.CalibratedMelee, ct);
            int limit = Math.Max(3, request.MaxLoops * 5);
            int verified = 0;
            foreach (var stand in stands.Take(limit))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var navGoal = stand.Goal with { FacingDeg = NavMath.Wrap360(45 * Math.Round(stand.TrunkYawDeg / 45.0)) };
                    var arrival = await session.NavigateAsync(navGoal, TreeJob.Policy, ct).ConfigureAwait(false);
                    if (context.TreeAxe is LiveTreeActions actions && activeDiscovery is AtlasCanopyFilter atlas)
                        arrival = await actions.AlignAsync(grid, atlas, stand, arrival, ct).ConfigureAwait(false);
                    bool mature = await activeDiscovery.VerifyMatureAsync(stand.Tree, arrival, ct).ConfigureAwait(false);
                    Serilog.Log.Information("NavV2 DiscoverTree: id={Id} cell={Cell} view={View} mature={Mature}",
                        stand.Tree.Id, stand.Goal.Cell, arrival.Pose.State.CameraYawDeg, mature);
                    if (mature) verified++;
                }
                catch (InvalidOperationException ex) when (ex is NavPlanException || ex.Message.StartsWith("RouteExecutionFailed:", StringComparison.Ordinal))
                {
                    Serilog.Log.Warning("NavV2 DiscoverTree skipped {Id}: {Msg}", stand.Tree.Id, ex.Message);
                }
            }
            return ("Completed", null, verified, 0.0, session.MapOpens);
        }

        if (context.TreeAxe is null || context.TreePickup is null)
            return ("Failed", "TreeActionsUnavailable", 0, null, session.MapOpens);

        var job = new TreeJob(activeDiscovery, treePlanner, overlay, context.TreeAxe, context.TreePickup, ChopRing.CalibratedMelee);
        var runner = new TreeHarvestRunner(anchors, activeDiscovery, treePlanner, job, session, overlay, ChopRing.CalibratedMelee);
        var summary = await runner.HarvestAllAsync(Math.Max(5, request.MaxLoops * 6), ct).ConfigureAwait(false);
        Serilog.Log.Information("NavV2 HarvestTrees summary: discovered={D} cleared={C} reflected={R} rejected={J} partial={P} uncertain={U} outOfFood={O}",
            summary.DiscoveredCount, summary.ClearedCount, summary.ReflectedCount, summary.RejectedCount, summary.PartialCount, summary.UncertainCount, summary.StoppedOutOfFood);
        string outcome = summary.StoppedOutOfFood ? "Failed" : "Completed";
        return (outcome, summary.FailureCode, summary.ClearedCount + summary.ReflectedCount, 0.0, session.MapOpens);
    }
}
