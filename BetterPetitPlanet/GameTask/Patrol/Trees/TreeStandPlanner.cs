using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Patrol.Trees;

public sealed class TreeStandPlanner
{
    private sealed record Option(int Index, CellId Cell, double DistanceM, double Penalty);

    public (ImmutableArray<TreeStand> Stands, ImmutableArray<TreeCandidate> Skipped) OrderTrees(
        INavGridProvider grid, ObstacleView obstacles, CellId start, IEnumerable<TreeCandidate> trees,
        ChopRing ring, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (obstacles.Map != grid.Metadata.Key) throw new ArgumentException("Stale obstacle view.", nameof(obstacles));
        if (!(ring.DMinM >= 0 && ring.DMaxM >= ring.DMinM && double.IsFinite(ring.DMaxM)))
            throw new ArgumentOutOfRangeException(nameof(ring));

        var targets = trees.ToArray();
        var pending = new HashSet<int>();
        var planned = ImmutableArray.CreateBuilder<TreeStand>();
        var options = new Dictionary<CellId, List<Option>>();
        var spec = grid.Metadata.Spec;
        double scale = spec.MetersPerCell;
        var profile = new MotionProfile();
        var forbidden = targets.Where(t => !t.Footprint.IsDefaultOrEmpty).SelectMany(t => t.Footprint).ToImmutableHashSet();
        var policy = new RoutePolicy(true, TravelMode.Walk, forbidden, ImmutableDictionary<CellId, double>.Empty);
        var search = new TimeCostSearch(grid, obstacles, policy, new MotionModel(profile, scale));
        double middle = (ring.DMinM + ring.DMaxM) / 2;
        int range = (int)Math.Min(Math.Max(spec.Width, spec.Height), Math.Ceiling(ring.DMaxM / scale + .5));
        for (int i = 0; i < targets.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            pending.Add(i);
            var tree = targets[i];
            if (tree.Footprint.IsDefaultOrEmpty || tree.Footprint.Any(c => c.Layer != tree.Layer) ||
                !double.IsFinite(tree.Trunk.Col) || !double.IsFinite(tree.Trunk.Row)) continue;
            int x0 = Math.Max(0, tree.Footprint.Min(c => c.Col) - range);
            int x1 = Math.Min(spec.Width - 1, tree.Footprint.Max(c => c.Col) + range);
            int y0 = Math.Max(0, tree.Footprint.Min(c => c.Row) - range);
            int y1 = Math.Min(spec.Height - 1, tree.Footprint.Max(c => c.Row) + range);
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                var id = new CellId(x, y, tree.Layer);
                if (!Dry(id) || !grid.TryGet(id, out var cell)) continue;
                // Multi-cell collider margins can extend a full cell beyond the trunk.
                double dx = tree.Trunk.Col - x, dy = tree.Trunk.Row - y;
                double d = (ring.IsCalibrated ? NavMath.Distance(dx, dy) : EdgeDistance(id, tree)) * scale;
                if (d + 1e-9 < ring.DMinM || d > ring.DMaxM + 1e-9) continue;
                int exits = grid.EdgesFrom(id).Count(e => Ground(e) && EdgeDistance(e.To, tree) >= EdgeDistance(id, tree));
                if (exits == 0) continue;
                double penalty = 2 * Math.Abs(d - middle) + Math.Max(0, scale * 2 - cell.ClearanceM) +
                    scale / exits + profile.Walk * obstacles.RiskSeconds.GetValueOrDefault(id);
                if (ring.IsCalibrated)
                {
                    double absBearing = Math.Abs(NavMath.Wrap180(NavMath.Bearing(dx, dy)));
                    if (absBearing > 95) penalty += 12 * scale;
                    else if (absBearing > 60) penalty += 5 * scale;
                    penalty += Math.Max(0, d - 1.5 * scale);
                }
                if (!options.TryGetValue(id, out var list)) options[id] = list = [];
                list.Add(new(i, id, d, penalty));
            }
        }

        var current = start;
        while (pending.Count > 0 && options.Count > 0 && Nearest(current) is { } best)
        {
            pending.Remove(best.Index);
            var tree = targets[best.Index];
            current = best.Cell;
            double yaw = NavMath.Bearing(tree.Trunk.Col - current.Col, tree.Trunk.Row - current.Row);
            planned.Add(new(tree, new(current, ring.IsCalibrated ? .70 : 1.15, KeyTarget: false, FacingDeg: yaw) { AllowPerimeterStop = ring.IsCalibrated },
                yaw, best.DistanceM, Pickups(tree, current)));
        }
        return (planned.ToImmutable(), [.. pending.Order().Select(i => targets[i])]);

        bool Dry(CellId id) => !forbidden.Contains(id) && !obstacles.Blocked.Contains(id) &&
            grid.TryGet(id, out var c) && GridEdgeBuilder.Walkable(c) &&
            (!c.NoLanding || ring.IsCalibrated && c.SupportedPerimeter) &&
            !c.Narrow && !c.StairOnly && !c.StepSeam && c.WaterBodyId is null &&
            (c.Tags & (Region.Dock | Region.Shoal | Region.Cliff | Region.Water | Region.Ocean | Region.Waterfall)) == 0;

        bool Ground(NavEdge e) => e.Kind == EdgeKind.Ground && e.From.Layer == e.To.Layer &&
            search.Allowed(e, 0) && Dry(e.To) && e.Swept.All(Dry);

        // Stop at the nearest reachable tree, then refine the stand on that tree.
        // Dijkstra's lower bound avoids an island-wide search for every single stop.
        Option? Nearest(CellId from)
        {
            if (!grid.TryGet(from, out var origin) || !GridEdgeBuilder.Walkable(origin) ||
                obstacles.Blocked.Contains(from) || forbidden.Contains(from)) return null;
            var queue = new PriorityQueue<CellId, double>();
            var costs = new Dictionary<CellId, double> { [from] = 0 };
            queue.Enqueue(from, 0);
            Option? best = null;
            double score = double.PositiveInfinity;
            while (queue.TryDequeue(out var p, out double meters))
            {
                ct.ThrowIfCancellationRequested();
                if (meters > costs[p]) continue;
                if (.25 * meters > score) break;
                if (options.TryGetValue(p, out var choices))
                foreach (var choice in choices)
                {
                    if (!pending.Contains(choice.Index) || best != null && best.Index != choice.Index) continue;
                    double value = .25 * meters + choice.Penalty;
                    if (value < score) (best, score) = (choice, value);
                }
                foreach (var e in grid.EdgesFrom(p))
                {
                    if (!search.Allowed(e, 0) || !grid.TryGet(e.To, out var end)) continue;
                    if (!end.Narrow) Relax(e);
                    else if (e.Kind == EdgeKind.Step)
                    {
                        foreach (var next in grid.EdgesFrom(e.To))
                            if (next.Kind == EdgeKind.Step && next.BearingDeg == e.BearingDeg &&
                                Math.Sign(next.DeltaM) == Math.Sign(e.DeltaM) && search.Allowed(next, 0) &&
                                grid.TryGet(next.To, out var landing) && !landing.Narrow && !landing.StairOnly)
                                Relax(e, next);
                    }
                }

                void Relax(NavEdge edge, NavEdge? second = null)
                {
                    var to = second?.To ?? edge.To;
                    double length = edge.LengthM + (second?.LengthM ?? 0);
                    if (ring.IsCalibrated)
                    {
                        // Convert route time and obstacle risk to equivalent walking distance.
                        if (edge.Kind == EdgeKind.Step)
                            length = profile.Walk * (profile.JumpDuration(second == null ? 1 : 2, edge.DeltaM > 0)
                                + 2 * profile.CameraSeconds(NavMath.Wrap180(edge.BearingDeg)));
                        length += profile.Walk * (search.Risk(edge, 0) + (second == null ? 0 : search.Risk(second, 0)));
                    }
                    double cost = meters + length;
                    if (costs.TryGetValue(to, out var old) && old <= cost) return;
                    costs[to] = cost;
                    queue.Enqueue(to, cost);
                }
            }
            return best;
        }

        ImmutableArray<NavGoal> Pickups(TreeCandidate tree, CellId stand)
        {
            var queue = new Queue<(CellId Cell, int Depth)>();
            var visited = new HashSet<CellId> { stand };
            var quadrants = new Dictionary<int, (CellId Cell, double Error)>();
            queue.Enqueue((stand, 0));
            while (queue.TryDequeue(out var entry))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Depth >= 5) continue;
                var p = entry.Cell;
                foreach (var e in grid.EdgesFrom(p))
                {
                    var id = e.To;
                    if (visited.Contains(id) || !Ground(e) || EdgeDistance(id, tree) > range + 1) continue;
                    visited.Add(id);
                    queue.Enqueue((id, entry.Depth + 1));
                    double dx = id.Col - tree.Trunk.Col, dy = id.Row - tree.Trunk.Row;
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) > 2.5) continue;
                    int quadrant = (dx < 0 ? 1 : 0) + (dy < 0 ? 2 : 0);
                    double error = NavMath.Distance(Math.Abs(dx) - 1, Math.Abs(dy) - 1);
                    if (!quadrants.TryGetValue(quadrant, out var old) || old.Error > error)
                        quadrants[quadrant] = (id, error);
                }
            }
            return [.. quadrants.Values.OrderBy(q => NavMath.Bearing(q.Cell.Col - tree.Trunk.Col,
                q.Cell.Row - tree.Trunk.Row)).Select(q => new NavGoal(q.Cell, 1.15, false, null))];
        }
    }

    // The footprint is a union of closed unit squares centered on grid points.
    private static double EdgeDistance(CellId id, TreeCandidate tree)
    {
        double distance = double.PositiveInfinity;
        foreach (var c in tree.Footprint)
            distance = Math.Min(distance, NavMath.Distance(Math.Max(0, Math.Abs(id.Col - c.Col) - .5),
                Math.Max(0, Math.Abs(id.Row - c.Row) - .5)));
        return distance;
    }
}
