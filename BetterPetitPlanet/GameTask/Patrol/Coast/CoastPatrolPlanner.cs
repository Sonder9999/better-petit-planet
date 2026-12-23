using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;

namespace BetterPetitPlanet.GameTask.Patrol.Coast;

public sealed class CoastPatrolPlanner : ICoastPatrolPlanner
{
    internal static (CoastContour Coast, DockDeparture Departure, RoutePolicy Policy, List<CoastContour.Point> Points)
        Survey(INavGridProvider grid, ObstacleView obstacles, CellId start, CoastMode mode, bool clockwise, CancellationToken ct,
            CoastRoutingConfig? routing = null)
    {
        ct.ThrowIfCancellationRequested();
        bool spotTour = routing is not null;
        routing ??= new();
        var departure = DockDeparture.Find(grid, obstacles, start, ct);
        var coast = new CoastContour(grid, ct);
        bool fine = mode == CoastMode.Fine;
        var dockApron = ImmutableHashSet.CreateBuilder<CellId>();
        foreach (var d in departure.Forbidden)
        {
            dockApron.Add(d);
            if (!fine) continue;
            // Keep a 4-cell safety apron around Region.Dock free of coast stops and penalized in routing,
            // while keeping departure.Exit unboxed when starting on the pier.
            for (int dx = -4; dx <= 4; dx++)
            for (int dy = -4; dy <= 4; dy++)
            {
                var n = new CellId(d.Col + dx, d.Row + dy, d.Layer);
                if (grid.TryGet(n, out _)) dockApron.Add(n);
            }
        }
        var traceForbidden = dockApron.ToImmutable();
        var points = coast.Trace(grid, obstacles, clockwise, ct, hugWaterline: fine, forbidden: traceForbidden);
        var waterlineDist = new Dictionary<CellId, int>();
        if (fine && points.Count > 0)
        {
            // Distance is measured across dry beach cells, without crossing water or jumping layers.
            var bfs = new Queue<(CellId Id, int Dist)>();
            foreach (var p in points)
            {
                if (waterlineDist.TryAdd(p.Cell, 0))
                    bfs.Enqueue((p.Cell, 0));
            }
            while (bfs.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (cur, dist) = bfs.Dequeue();
                if (dist >= 3) continue;
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var n = new CellId(cur.Col + dx, cur.Row + dy, cur.Layer);
                    if (grid.TryGet(n, out var nc) && CoastContour.Dry(nc) && (nc.Tags & CoastContour.Band) != 0 && waterlineDist.TryAdd(n, dist + 1))
                        bfs.Enqueue((n, dist + 1));
                }
            }
        }
        var inland = ImmutableDictionary.CreateBuilder<CellId, double>();
        var openShore = ImmutableHashSet.CreateBuilder<CellId>();
        foreach (var cell in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if (!CoastContour.Dry(cell) && !(spotTour && GridEdgeBuilder.Walkable(cell))) continue;
            if (fine)
            {
                int distance = waterlineDist.GetValueOrDefault(cell.Id, int.MaxValue);
                bool constrained = distance <= 2 && ConstrainedBank(grid, obstacles, cell, routing);
                if (spotTour && distance <= 2 && !constrained) openShore.Add(cell.Id);
                double extra = distance switch
                {
                    0 when constrained || cell.RiskSeconds > 0 => routing.ReefPenaltySec,
                    0 or 1 => 0,
                    2 => routing.SecondRowPenaltySec,
                    3 => routing.ThirdRowPenaltySec,
                    _ => routing.InlandPenaltySec
                };
                if (extra > 0) inland[cell.Id] = extra;
            }
            else if ((cell.Tags & CoastContour.Band) == 0)
            {
                inland[cell.Id] = 0.15;
            }
        }
        if (fine)
        {
            foreach (var n in traceForbidden)
            {
                if (!departure.Forbidden.Contains(n))
                    inland[n] = 5.0;
            }
        }
        var policy = new RoutePolicy(fine, TravelMode.Walk, departure.Forbidden, inland.ToImmutable())
        {
            TurnPenaltySeconds = fine ? routing.TurnPenaltySec : 0, OpenShore = openShore.ToImmutable()
        };
        return (coast, departure, policy, points);
    }

    private static bool ConstrainedBank(INavGridProvider grid, ObstacleView obstacles, NavCell cell, CoastRoutingConfig routing)
    {
        if (cell.ClearanceM < routing.TightClearanceM ||
            obstacles.RiskSeconds.GetValueOrDefault(cell.Id) > 0) return true;
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
        {
            var id = new CellId(cell.Id.Col + dx, cell.Id.Row + dy, cell.Id.Layer);
            if (obstacles.Blocked.Contains(id) || grid.TryGet(id, out var neighbor) &&
                (neighbor.Tags & (Region.Water | Region.Ocean)) == 0 && !GridEdgeBuilder.Walkable(neighbor)) return true;
        }
        return false;
    }

    public CoastTour Plan(INavGridProvider grid, ObstacleView obstacles, CellId start,
        CoastMode mode, bool clockwise, CancellationToken ct)
    {
        var (coast, departure, policy, points) = Survey(grid, obstacles, start, mode, clockwise, ct);
        bool fine = mode == CoastMode.Fine;
        var graph = new WalkGraph(grid, obstacles, policy, ct);
        var reachable = graph.ReachableFromStart(departure.Exit);
        var uncovered = points.Where(p => !reachable.Contains(p.Cell)).Select(p => p.Cell).ToImmutableArray();
        points.RemoveAll(p => !reachable.Contains(p.Cell));
        if (points.Count == 0) return new([], policy, departure.Path, uncovered, 0, mode);

        var first = points.MinBy(p => coast.Length(departure.Exit, p.Cell));
        int begin = points.IndexOf(first);
        var stops = ImmutableArray.CreateBuilder<PatrolStop>();
        double arc = 0;
        var covered = ImmutableHashSet.CreateBuilder<CellId>();
        covered.Add(first.Cell);
        Stop(first, keyTarget: true);
        // Tighter contour-following spacing on fine coast scans (8 cells vs 16) plus chord-deviation vertices
        // so curved bays and coves stay tightly hugged by the patrol path without cutting inland.
        double spacing = (fine ? 8 : 5) * grid.Metadata.Spec.MetersPerCell;
        double along = 0;
        var previous = first;
        int prevIdx = 0;
        for (int i = 1; i <= points.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var point = At(i);
            along += coast.Length(At(i - 1).Cell, point.Cell);
            if (i < points.Count) covered.Add(point.Cell);
            bool curvedAway = fine && i < points.Count && i - prevIdx >= 2 &&
                MaxChordDeviation(prevIdx, i) >= 1.2;
            if (i < points.Count && along < spacing && !Corner(i) && !curvedAway) continue;

            var path = graph.Connect(previous.Cell, point.Cell);
            for (int j = 0; j < path.Count; j++)
            {
                var edge = path[j];
                arc += edge.LengthM;
                if (fine || j == path.Count - 1) continue;
                var next = path[j + 1];
                if (edge.BearingDeg != next.BearingDeg || arc - stops[^1].ArcLengthM >= spacing)
                    Stop(coast.NearestWater(edge.To));
            }
            Stop(point, keyTarget: i == points.Count);
            previous = point;
            prevIdx = i;
            along = 0;
        }
        return new(stops.ToImmutable(), policy, departure.Path, uncovered, arc, mode);

        CoastContour.Point At(int i) => points[(begin + i + points.Count) % points.Count];

        double MaxChordDeviation(int startI, int endI)
        {
            var a = At(startI).Cell;
            var b = At(endI).Cell;
            double dx = b.Col - a.Col, dy = b.Row - a.Row;
            double len = NavMath.Distance(dx, dy);
            if (len < 1e-6) return 0;
            double maxDev = 0;
            for (int k = startI + 1; k < endI; k++)
            {
                var p = At(k).Cell;
                double dev = Math.Abs((p.Col - a.Col) * dy - (p.Row - a.Row) * dx) / len;
                if (dev > maxDev) maxDev = dev;
            }
            return maxDev;
        }

        bool Corner(int i)
        {
            var a = At(i - 1).Cell;
            var b = At(i).Cell;
            var c = At(i + 1).Cell;
            return (b.Col - a.Col) * (c.Col - b.Col) + (b.Row - a.Row) * (c.Row - b.Row) <= 0;
        }

        void Stop(CoastContour.Point point, bool keyTarget = false)
        {
            double? view = fine ? NavMath.Wrap180(90 * Math.Round(point.WaterYawDeg / 90)) : null;
            if (view == -180) view = 180;
            stops.Add(new(new NavGoal(point.Cell, 1.15, keyTarget, null), point.WaterYawDeg,
                point.WaterBodyId, covered.ToImmutable(), arc, view));
            covered.Clear();
        }
    }

    private sealed class WalkGraph(INavGridProvider grid, ObstacleView obstacles,
        RoutePolicy policy, CancellationToken ct)
    {
        private bool Blocked(CellId id) => policy.Forbidden.Contains(id) || obstacles.Blocked.Contains(id);

        private IEnumerable<NavEdge> Edges(CellId id, bool allowAllWalkable = false)
        {
            foreach (var edge in grid.EdgesFrom(id))
            {
                if (!policy.AllowDiagonal && id.Col != edge.To.Col && id.Row != edge.To.Row) continue;
                if (Blocked(edge.To) || edge.Swept.Any(Blocked)) continue;
                if (!grid.TryGet(edge.To, out var cell)) continue;
                if (allowAllWalkable ? GridEdgeBuilder.Walkable(cell) : CoastContour.Dry(cell))
                    yield return edge;
            }
        }

        internal HashSet<CellId> ReachableFromStart(CellId start)
        {
            var seen = new HashSet<CellId>();
            if (Blocked(start) || !grid.TryGet(start, out _)) return seen;
            var queue = new Queue<CellId>();
            queue.Enqueue(start);
            seen.Add(start);
            while (queue.TryDequeue(out var cell))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var edge in Edges(cell, allowAllWalkable: true))
                    if (seen.Add(edge.To)) queue.Enqueue(edge.To);
            }
            return seen;
        }

        internal HashSet<CellId> Reachable(CellId start)
        {
            var seen = new HashSet<CellId>();
            if (Blocked(start) || !grid.TryGet(start, out _)) return seen;
            var queue = new Queue<CellId>();
            queue.Enqueue(start);
            seen.Add(start);
            while (queue.TryDequeue(out var cell))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var edge in Edges(cell))
                    if (seen.Add(edge.To)) queue.Enqueue(edge.To);
            }
            return seen;
        }

        // Connect nearby samples on the grid so a break in the shoreline cannot create a jump.
        internal List<NavEdge> Connect(CellId from, CellId to) =>
            TryConnect(from, to, allowAllWalkable: false)
            ?? TryConnect(from, to, allowAllWalkable: true)
            ?? throw new NavPlanException("CoastDisconnected", to, "No return path between coast samples");

        private List<NavEdge>? TryConnect(CellId from, CellId to, bool allowAllWalkable)
        {
            var parent = new Dictionary<CellId, NavEdge>();
            var cost = new Dictionary<CellId, double> { [from] = 0 };
            var queue = new PriorityQueue<CellId, double>();
            queue.Enqueue(from, 0);
            while (queue.TryDequeue(out var cell, out _))
            {
                ct.ThrowIfCancellationRequested();
                if (cell == to)
                {
                    var path = new List<NavEdge>();
                    while (cell != from)
                    {
                        path.Add(parent[cell]);
                        cell = path[^1].From;
                    }
                    path.Reverse();
                    return path;
                }
                foreach (var edge in Edges(cell, allowAllWalkable))
                {
                    var next = edge.To;
                    double distance = cost[cell] + edge.LengthM + policy.ExtraSeconds.GetValueOrDefault(next);
                    if (parent.TryGetValue(cell, out var last) && last.BearingDeg != edge.BearingDeg)
                        distance += 0.05;
                    if (cost.TryGetValue(next, out var known) && known <= distance) continue;
                    cost[next] = distance;
                    parent[next] = edge;
                    double estimate = NavMath.Distance(to.Col - next.Col, to.Row - next.Row);
                    queue.Enqueue(next, distance + estimate * grid.Metadata.Spec.MetersPerCell);
                }
            }
            return null;
        }
    }
}
