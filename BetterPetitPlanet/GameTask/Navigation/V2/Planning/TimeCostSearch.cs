using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Planning;

internal sealed record Traversal(ImmutableArray<NavEdge> Edges, bool Continue, double Turn,
    double PulseMs, double Seconds, double Cost, double Drift);

/// <summary>Labels preserve cheaper and lower-drift alternatives to the same oriented cell.</summary>
internal sealed class TimeCostSearch(INavGridProvider grid, ObstacleView overlay,
    RoutePolicy policy, MotionModel model)
{
    internal TimeCostSearch ForPolicy(RoutePolicy next) => next == policy ? this : new(grid, overlay, next, model);

    private readonly record struct State(CellId Id, double Heading, double Camera, bool Stopped, bool Stair);
    private sealed record Label(State State, double Cost, double Drift, double DistanceM, int Turns, int Jumps,
        double Clearance, Label? Parent, Traversal? Move);
    private readonly MotionProfile _profile = model.Profile;
    private readonly KeyMask _gait = policy.Mode switch
    {
        TravelMode.Slow => KeyMask.Ctrl, TravelMode.Sprint => KeyMask.Shift,
        TravelMode.Walk => KeyMask.None, _ => throw new ArgumentOutOfRangeException(nameof(policy))
    };

    public ImmutableArray<Traversal> Find(TwinState pose, NavGoal goal, CancellationToken ct, bool dijkstra = false,
        double distanceM = 0, bool initialLeg = false)
    {
        long searchStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        int expanded = 0;
        CellId start;
        try
        {
            start = NavMath.Round(new(pose.Col, pose.Row), pose.Layer, grid.Metadata.Spec);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new NavPlanException("UnsafeEndpoint", goal.Cell, $"start=({pose.Col:F2},{pose.Row:F2},{pose.Layer})");
        }
        if (!Stop(start) || !Stop(goal.Cell))
            throw new NavPlanException("UnsafeEndpoint", goal.Cell, $"start={start}");
        var queue = new PriorityQueue<Label, (double Cost, double Width, int Turns, int Jumps, long Order)>();
        var labels = new Dictionary<State, List<Label>>();
        var (speed, error) = _profile.Gait(_gait);
        // A step spans at most two cells and consumes at least one animation per tier.
        double upperSpeed = Math.Max(speed, 2 * model.Scale / _profile.JumpSeconds);
        long order = 0;
        Label? best = null;
        double bestCost = double.PositiveInfinity;
        Push(new(new(start, pose.BodyYawDeg, pose.CameraYawDeg, true, false), 0,
            pose.EstimatedDriftCells, distanceM, 0, 0, double.PositiveInfinity, null, null));
        while (queue.TryDequeue(out var node, out var priority))
        {
            ct.ThrowIfCancellationRequested();
            if (priority.Cost > bestCost + 1e-10) break;
            var state = node.State;
            if (!labels[state].Exists(l => ReferenceEquals(l, node))) continue;
            expanded++;
            if (state.Id == goal.Cell)
            {
                double total = node.Cost + (goal.FacingDeg is double yaw && Changed(state.Heading, yaw)
                    ? _profile.PulseMs / 1000 : 0);
                if (total < bestCost) (bestCost, best) = (total, node);
                continue;
            }
            foreach (var edge in grid.EdgesFrom(state.Id))
            {
                double departureDrift = initialLeg && node.Parent == null ? pose.EstimatedDriftCells : 0;
                if (!Allowed(edge, node.Drift, departureDrift)) continue;
                if (edge.Kind == EdgeKind.Step && grid.TryGet(edge.To, out var mid) && mid.Narrow)
                {
                    foreach (var second in grid.EdgesFrom(edge.To))
                        if (second.Kind == EdgeKind.Step && second.BearingDeg == edge.BearingDeg &&
                            Math.Sign(second.DeltaM) == Math.Sign(edge.DeltaM) && Stop(second.To) &&
                            Allowed(second, node.Drift)) Relax(node, edge, second);
                    continue;
                }
                Relax(node, edge, null);
            }
        }
        double searchMs = System.Diagnostics.Stopwatch.GetElapsedTime(searchStartTs).TotalMilliseconds;
        if (searchMs >= 40.0 || expanded >= 1500)
        {
            Serilog.Log.Information("[AStarPerf] from={Start} to={Goal} elapsedMs={Elapsed:F1} expanded={Expanded} found={Found} cost={Cost:F2}",
                start, goal.Cell, searchMs, expanded, best is not null, best is not null ? bestCost : -1);
        }
        if (best == null) throw new NavPlanException("NoPath", goal.Cell, $"from={start}, overlay={overlay.Version}");
        var path = new Stack<Traversal>();
        for (var label = best; label?.Move != null; label = label.Parent) path.Push(label.Move);
        return [.. path];

        void Relax(Label node, NavEdge edge, NavEdge? second)
        {
            var s = node.State;
            bool jump = edge.Kind == EdgeKind.Step;
            bool stair = edge.Kind == EdgeKind.Stair;
            bool turn = Changed(s.Heading, edge.BearingDeg);
            bool continuous = !s.Stopped && !jump && !turn && s.Stair == stair;
            double pulse = turn ? _profile.PulseMs : 0;
            // Keep the paired forward jump for traditional north-up routes.
            bool forwardJump = !policy.KeepViewOnStep && Math.Abs(NavMath.Wrap180(s.Camera)) <= MotionProfile.TurnToleranceDeg;
            double camera = jump && forwardJump ? NavMath.Wrap180(edge.BearingDeg - s.Camera) : 0;
            double seconds, drift = node.Drift + (turn ? _profile.Walking.PulseCells : 0);
            if (jump)
            {
                seconds = _profile.JumpDuration(second == null ? 1 : 2, edge.DeltaM > 0)
                    + 2 * _profile.CameraSeconds(camera);
                drift += _profile.Walking.JumpCells * (second == null ? 1 : 2);
            }
            else
            {
                double loss = continuous ? 0 : MotionProfile.LossSeconds(_gait, edge.BearingDeg, edge.BearingDeg);
                seconds = edge.LengthM / speed + loss;
                drift += (edge.LengthM / speed * error.SpeedMps + (continuous ? 0 : speed * error.TimingSeconds)
                    + edge.LengthM * Math.Sin(error.YawDeg * Math.PI / 180)) / model.Scale;
            }
            seconds += pulse / 1000;
            double width = Math.Min(edge.ClearanceM, second?.ClearanceM ?? double.PositiveInfinity);
            var last = second ?? edge;
            // Allowed checks physical clearance. Price the forecast drift before any anchor resets it.
            double restartPenalty = !jump && !continuous ? policy.TurnPenaltySeconds : 0;
            double cost = seconds + restartPenalty + Risk(edge, drift) + (second == null ? 0 : Risk(second, drift));
            if (!double.IsFinite(cost + node.Cost)) return;
            var move = new Traversal(second == null ? [edge] : [edge, second], continuous, camera, pulse,
                seconds, cost, drift);
            // Check the entire sweep before forecasting a fix, including both tiers of a jump.
            double distance = node.DistanceM + edge.LengthM + (second?.LengthM ?? 0);
            bool anchor = (distance >= _profile.AnchorMeters || policy.AnchorDistanceM.HasValue && (jump || stair)) && Stop(last.To);
            Push(new(new(last.To, edge.BearingDeg, s.Camera, jump || anchor, stair), node.Cost + cost,
                // A planned map check cannot guarantee a perfect fix. In tight orchards
                // that discount can make a loop to the next anchor cheaper than a few steps.
                anchor && !policy.PreserveDriftUntilFix ? 0 : drift, anchor ? 0 : distance,
                node.Turns + (turn ? 1 : 0), node.Jumps + (jump ? move.Edges.Length : 0),
                Math.Min(width, node.Clearance), node, move));
        }

        void Push(Label next)
        {
            if (!labels.TryGetValue(next.State, out var frontier)) labels[next.State] = frontier = [];
            bool ignoreDrift = policy.PreserveDriftUntilFix;
            if (frontier.Any(l => Dominates(l, next, ignoreDrift))) return;
            frontier.RemoveAll(l => Dominates(next, l, ignoreDrift));
            if (frontier.Count >= 4)
            {
                int worst = 0;
                for (int i = 1; i < frontier.Count; i++)
                    if (frontier[i].Cost > frontier[worst].Cost) worst = i;
                if (next.Cost >= frontier[worst].Cost && frontier.Any(l => l.Drift <= next.Drift + 0.1))
                    return;
                frontier.RemoveAt(worst);
            }
            frontier.Add(next);
            var id = next.State.Id;
            double h = dijkstra ? 0 : NavMath.Distance(goal.Cell.Col - id.Col, goal.Cell.Row - id.Row)
                * model.Scale / upperSpeed;
            queue.Enqueue(next, (next.Cost + h, -next.Clearance, next.Turns, next.Jumps, order++));
        }
    }

    private static bool Dominates(Label a, Label b, bool ignoreDrift) => (ignoreDrift || a.Drift <= b.Drift + 0.05) &&
        (a.Cost < b.Cost || a.Cost == b.Cost && a.Clearance >= b.Clearance &&
            a.Turns <= b.Turns && a.Jumps <= b.Jumps);

    internal static bool Changed(double a, double b) => Math.Abs(NavMath.Wrap180(a - b)) > 1e-6;

    private bool Blocked(CellId id) => policy.Forbidden.Contains(id) || overlay.Blocked.Contains(id);

    private bool Stop(CellId id) => !Blocked(id) && grid.TryGet(id, out var c) &&
        GridEdgeBuilder.Walkable(c) && !c.StairOnly && !c.Narrow;

    private double HardRequired() => _profile.RadiusM + _profile.StopMarginM;

    private double Required(double drift) => HardRequired() + drift * model.Scale;

    // The observed start already supports the body. Only its initial location uncertainty
    // can be discounted, never new motion error or the clearance of another cell.
    private bool CanDepart(NavEdge edge, double drift, double initialDrift)
    {
        if (initialDrift <= 0 || edge.Kind != EdgeKind.Ground ||
            !grid.TryGet(edge.From, out var start) || edge.ClearanceM != start.ClearanceM ||
            start.ClearanceM < Required(drift - initialDrift) ||
            !grid.TryGet(edge.To, out var end) || end.ClearanceM < Required(drift)) return false;
        foreach (var id in edge.Swept)
            if (!grid.TryGet(id, out var side) || side.ClearanceM < Required(drift)) return false;
        return true;
    }

    internal bool Allowed(NavEdge edge, double drift, double initialDrift = 0)
    {
        if (edge.Kind == EdgeKind.Step && overlay.BlockedSteps.Contains((edge.From, edge.To)) ||
            Blocked(edge.From) || Blocked(edge.To) ||
            edge.ClearanceM < HardRequired() && !CanDepart(edge, drift, initialDrift) ||
            !grid.TryGet(edge.From, out var a) || !grid.TryGet(edge.To, out var b) ||
            !GridEdgeBuilder.Walkable(a) || !GridEdgeBuilder.Walkable(b) ||
            !policy.AllowDiagonal && edge.From.Col != edge.To.Col && edge.From.Row != edge.To.Row) return false;
        foreach (var id in edge.Swept)
            if (Blocked(id) || !grid.TryGet(id, out var c) ||
                !(GridEdgeBuilder.Walkable(c) || edge.Kind == EdgeKind.Step && c.StepSeam)) return false;
        return true;
    }

    internal double Risk(NavEdge edge, double drift)
    {
        grid.TryGet(edge.To, out var cell);
        // A diagonal can brush the same contact without ever landing on it.
        double contactRisk = overlay.RiskSeconds.GetValueOrDefault(edge.To);
        foreach (var id in edge.Swept)
            contactRisk = Math.Max(contactRisk, overlay.RiskSeconds.GetValueOrDefault(id));
        double risk = cell.RiskSeconds + contactRisk + policy.ExtraSeconds.GetValueOrDefault(edge.To);
        double deficit = Required(drift) - edge.ClearanceM;
        // The island clearance transform counts adjacent sea as a wall. On open sand only,
        // use the surveyed shoreline cost. Hard clearance and observed contact costs still apply.
        if (deficit > 0 && edge.ClearanceM >= HardRequired() &&
            !(policy.OpenShore.Contains(edge.From) && policy.OpenShore.Contains(edge.To) && edge.Swept.All(policy.OpenShore.Contains)))
            risk += 4.0 * Math.Min(deficit, 0.5);
        if (edge.From.Col != edge.To.Col && edge.From.Row != edge.To.Row)
            risk += _profile.DiagonalPenaltySeconds;
        return risk;
    }
}
