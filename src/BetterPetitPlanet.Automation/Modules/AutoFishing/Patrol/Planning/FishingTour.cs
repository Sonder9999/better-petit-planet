using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Planning;

internal sealed record UnreachableSpot(FishingSpot Spot, string Code, CellId Target);
internal sealed record FishingLeg(ImmutableArray<NavGoal> Transfer, RoutePolicy Policy, ImmutableArray<NavGoal> Sweep);

internal sealed record FishingTour(ImmutableArray<FishingSpot> Nodes, RoutePlan FullPlan,
    ImmutableArray<UnreachableSpot> Unreachable, ImmutableArray<BodyCoverage> Coverage, double EstimatedLoopSec,
    int EstimatedTurns, TourCostMatrix Matrix, ImmutableArray<FishingLeg> Legs, RoutePolicy SweepPolicy,
    RouteRequest? Departure, ImmutableArray<PatrolStop> Stops)
{
    internal ImmutableArray<FishingSpot> Blacklisted { get; init; } = [];
}

// Only append a node after all of its transfer and sweep goals rehearse successfully.
internal sealed class FishingTourCompiler(INavGridProvider grid, ObstacleView obstacles, TwinFrame initial,
    IRoutePlanner planner, string profileId, FishingTourConfig config, CancellationToken ct)
{
    private readonly ImmutableArray<RouteSegment>.Builder _segments = ImmutableArray.CreateBuilder<RouteSegment>();
    private readonly ImmutableArray<int>.Builder _ends = ImmutableArray.CreateBuilder<int>();
    private readonly ImmutableArray<TracePoint>.Builder _trace = ImmutableArray.CreateBuilder<TracePoint>();
    private readonly ImmutableArray<PlannedFix>.Builder _anchors = ImmutableArray.CreateBuilder<PlannedFix>();
    private double _elapsed, _cost, _distanceSinceFix;
    private bool _calibrated = true;
    private readonly TwinFrame _initial = initial;
    private TwinFrame _frame = initial;

    internal RoutePlan Finish() => new(grid.Metadata.Key, obstacles.Version, _initial.Seq, profileId,
        _segments.ToImmutable(), _ends.ToImmutable(), _elapsed)
    {
        Trajectory = _trace.ToImmutable(), Anchors = _anchors.ToImmutable(),
        Calibrated = _calibrated, CostSeconds = _cost
    };

    internal RouteRequest? LeaveDock(DockDeparture? departure, RoutePolicy policy)
    {
        if (departure is null || departure.Path.Length < 2) return null;
        var exitPolicy = policy with
        {
            AllowDiagonal = false,
            Mode = TravelMode.Walk,
            Forbidden = policy.Forbidden.Except(departure.Path),
            ExtraSeconds = ImmutableDictionary<CellId, double>.Empty
        };
        var request = new RouteRequest(_initial, [Goal(departure.Exit)], exitPolicy, profileId);
        Append(planner.Rehearse(grid, obstacles, request, ct));
        return request;
    }

    internal FishingLeg Visit(FishingSpot node, FishingTravelGraph.Row from, RoutePolicy transfer, RoutePolicy sweep,
        TourCostMatrix matrix)
    {
        ImmutableArray<NavGoal> goals = [.. from.Via(node.Stand, config.TransferWaypointCells).Select(Goal), Goal(node.Stand)];
        var path = ImmutableArray.CreateBuilder<NavGoal>();
        // Retain coast vertices for forward projection when recovering an interrupted sweep.
        for (int i = 1; i < node.Path.Length; i++)
        {
            var p = node.Path[i];
            if (i + 1 < node.Path.Length && !node.Covered.IsZero &&
                2 * p.Col == node.Path[i - 1].Col + node.Path[i + 1].Col &&
                2 * p.Row == node.Path[i - 1].Row + node.Path[i + 1].Row) continue;
            var goal = Goal(p);
            if (matrix.IsCoast) goal = goal with { TravelPolicy = matrix.SweepPolicy(sweep, node.Path[i - 1], p) };
            path.Add(goal);
        }
        var approach = planner.Rehearse(grid, obstacles,
            new(_frame, goals, transfer, profileId) { DistanceSinceFixM = _distanceSinceFix }, ct);
        var scan = path.Count == 0 ? null : planner.Rehearse(grid, obstacles,
            new(EndFrame(approach), path.ToImmutable(), sweep, profileId) { DistanceSinceFixM = approach.DistanceSinceFixM }, ct);
        Append(approach);
        if (scan is not null) Append(scan);
        return new(goals, transfer, path.ToImmutable());
    }

    private NavGoal Goal(CellId id) => new(id, config.PointArriveToleranceCells, false, null);

    private TwinFrame EndFrame(RoutePlan plan)
    {
        var state = plan.Segments.IsEmpty ? _frame.State : plan.Segments[^1].ExpectedEnd;
        if (plan.Anchors is [.., { Reason: not FixReason.Start } fix] && fix.Segment == plan.Segments.Length - 1)
            state = state with { EstimatedDriftCells = 0 };
        return _initial with
        {
            State = state, Seq = _initial.Seq + _segments.Count + plan.Segments.Length,
            MonoMs = _initial.MonoMs + (long)Math.Round((_elapsed + plan.TotalSeconds) * 1000)
        };
    }

    private void Append(RoutePlan plan)
    {
        _distanceSinceFix = plan.DistanceSinceFixM;
        _frame = EndFrame(plan);
        int offset = _segments.Count;
        foreach (var segment in plan.Segments)
            _segments.Add(segment with { ElapsedSeconds = _elapsed + segment.ElapsedSeconds, TurnPairId = offset + segment.TurnPairId });
        foreach (int end in plan.GoalEndIndices) _ends.Add(offset + end);
        foreach (var point in plan.Trajectory)
            if (point.Segment >= 0 || _trace.Count == 0)
                _trace.Add(point with { Segment = offset + point.Segment, Seconds = _elapsed + point.Seconds });
        foreach (var fix in plan.Anchors)
            if (fix.Reason != FixReason.Start || _anchors.Count == 0)
                _anchors.Add(fix with { Segment = offset + fix.Segment });
        _elapsed += plan.TotalSeconds;
        _cost += plan.CostSeconds;
        _calibrated &= plan.Calibrated;
    }
}
