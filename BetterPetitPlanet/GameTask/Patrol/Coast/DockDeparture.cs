using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;

namespace BetterPetitPlanet.GameTask.Patrol.Coast;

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

        // Dock surfaces may be masked out of the walking graph. Only this BFS can cross them.
        var parent = new Dictionary<CellId, CellId>();
        var depth = new Dictionary<CellId, int> { [start] = 0 };
        var score = new Dictionary<CellId, int> { [start] = 0 };
        var queue = new Queue<CellId>();
        queue.Enqueue(start);
        CellId? exit = null;
        while (queue.TryDequeue(out var current))
        {
            ct.ThrowIfCancellationRequested();
            int steps = depth[current] + 1;
            if (exit.HasValue && steps > depth[exit.Value]) break;
            foreach (var (dx, dy) in Directions)
            {
                var next = new CellId(current.Col + dx, current.Row + dy, current.Layer);
                if (obstacles.Blocked.Contains(next) || !grid.TryGet(next, out var cell)) continue;
                bool dock = forbidden.Contains(next);
                if (!dock && (!CoastContour.Dry(cell) || (cell.Tags & Region.Beach) == 0)) continue;
                if (depth.TryGetValue(next, out int seen) && seen < steps) continue;

                // Among equally short exits prefer paths flanked by dock on both sides.
                int value = score[current] + Math.Min(Span(dy, -dx), Span(-dy, dx));
                if (seen == steps && score[next] >= value) continue;
                parent[next] = current;
                depth[next] = steps;
                score[next] = value;
                if (dock)
                {
                    if (seen == 0) queue.Enqueue(next);
                }
                else if (!exit.HasValue || value > score[exit.Value]) exit = next;
            }

            int Span(int dx, int dy)
            {
                int n = 0;
                while (forbidden.Contains(new(current.Col + (n + 1) * dx, current.Row + (n + 1) * dy,
                           current.Layer))) n++;
                return n;
            }
        }
        if (exit is not { } beach) throw new NavPlanException("DockExitMissing", start, "No dry beach exit");
        var path = new List<CellId> { beach };
        while (path[^1] != start) path.Add(parent[path[^1]]);
        path.Reverse();
        return new(beach, [.. path], forbidden);
    }
}
