using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

internal sealed record DockDeparture(CellId Exit, ImmutableArray<CellId> Path, ImmutableHashSet<CellId> Forbidden)
{
    private static readonly (int X, int Y)[] Directions = [(0, -1), (1, 0), (0, 1), (-1, 0)];

    internal static DockDeparture Find(INavGridProvider grid, ObstacleView obstacles, CellId start,
        CancellationToken ct)
    {
        var docks = ImmutableHashSet.CreateBuilder<CellId>();
        foreach (var cell in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if ((cell.Tags & Region.Dock) != 0) docks.Add(cell.Id);
        }
        var forbidden = docks.ToImmutable();
        if (!forbidden.Contains(start)) return new(start, [], forbidden);

        bool WalkableDock(CellId id) =>
            forbidden.Contains(id) && !obstacles.Blocked.Contains(id) &&
            grid.TryGet(id, out var cell) && GridEdgeBuilder.Walkable(cell);

        var origin = start;
        if (!WalkableDock(origin))
        {
            double bestDist = double.PositiveInfinity;
            foreach (var id in forbidden)
            {
                if (id.Layer != start.Layer || !WalkableDock(id)) continue;
                double d = NavMath.Distance(id.Col - start.Col, id.Row - start.Row);
                if (d < bestDist && d <= 5.0)
                {
                    bestDist = d;
                    origin = id;
                }
            }
        }

        bool useEdges = grid.EdgesFrom(origin).Any(e =>
            e.Kind == EdgeKind.Ground && (e.From.Col == e.To.Col || e.From.Row == e.To.Row));

        var parent = new Dictionary<CellId, CellId>();
        var costs = new Dictionary<CellId, double> { [origin] = 0 };
        var queue = new PriorityQueue<(CellId Id, double Cost), double>();
        queue.Enqueue((origin, 0), 0);
        CellId? exit = null;
        double bestExitCost = double.PositiveInfinity;

        while (queue.TryDequeue(out var item, out _))
        {
            ct.ThrowIfCancellationRequested();
            var current = item.Id;
            if (item.Cost > costs[current] + 1e-6) continue;
            if (item.Cost >= bestExitCost - 1e-6) break;

            if (useEdges)
            {
                foreach (var edge in grid.EdgesFrom(current))
                {
                    if (edge.Kind != EdgeKind.Ground) continue;
                    int dx = edge.To.Col - current.Col, dy = edge.To.Row - current.Row;
                    if (dx != 0 && dy != 0) continue;
                    var next = edge.To;
                    if (obstacles.Blocked.Contains(next) || edge.Swept.Any(obstacles.Blocked.Contains) ||
                        !grid.TryGet(next, out var cell) || !GridEdgeBuilder.Walkable(cell)) continue;
                    Relax(current, next, cell, dx, dy, item.Cost);
                }
            }
            else
            {
                foreach (var (dx, dy) in Directions)
                {
                    var next = new CellId(current.Col + dx, current.Row + dy, current.Layer);
                    if (obstacles.Blocked.Contains(next) || !grid.TryGet(next, out var cell)) continue;
                    Relax(current, next, cell, dx, dy, item.Cost);
                }
            }
        }

        if (exit is not { } beach) throw new NavPlanException("DockExitMissing", start, "No dry beach exit");
        var path = new List<CellId> { beach };
        while (path[^1] != origin) path.Add(parent[path[^1]]);
        path.Reverse();
        return new(beach, [.. path], forbidden);

        void Relax(CellId current, CellId next, NavCell cell, int dx, int dy, double currentCost)
        {
            bool dock = forbidden.Contains(next);
            if (!dock && (!CoastContour.Dry(cell) || (cell.Tags & Region.Beach) == 0)) return;
            double stepCost = 1.0;
            if (dock)
            {
                // Strongly prefer open deck and bridge centerline over obstacle/railing-adjacent cells.
                int flank = Math.Min(Span(next, dy, -dx), Span(next, -dy, dx));
                if (flank == 0) stepCost += 0.80;
                else stepCost -= Math.Min(flank, 3) * 0.02;
                if (useEdges && cell.ClearanceM < 0.50) stepCost += 0.45;
            }
            double nextCost = currentCost + stepCost;
            if (costs.TryGetValue(next, out double seen) && nextCost >= seen - 1e-6) return;
            costs[next] = nextCost;
            parent[next] = current;
            if (dock)
            {
                queue.Enqueue((next, nextCost), nextCost);
            }
            else if (nextCost < bestExitCost)
            {
                bestExitCost = nextCost;
                exit = next;
            }
        }

        int Span(CellId cell, int dx, int dy)
        {
            int n = 0;
            while (n < 6)
            {
                var probe = new CellId(cell.Col + (n + 1) * dx, cell.Row + (n + 1) * dy, cell.Layer);
                if (useEdges ? !WalkableDock(probe) : !forbidden.Contains(probe)) break;
                n++;
            }
            return n;
        }
    }
}
