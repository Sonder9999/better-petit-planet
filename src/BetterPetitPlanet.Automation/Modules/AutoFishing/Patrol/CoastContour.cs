using System.Collections.Immutable;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

public sealed class CoastContour
{
    internal readonly record struct Point(CellId Cell, double WaterYawDeg, int? WaterBodyId);
    internal const Region Band = Region.Beach | Region.SeaCatching | Region.Shoal;
    private const Region Wet = Region.Ocean | Region.Water;
    private static readonly (int X, int Y)[] Directions = [(0, -1), (1, 0), (0, 1), (-1, 0)];
    private static readonly (int X, int Y)[] Neighbors =
        [.. Directions, (1, -1), (1, 1), (-1, 1), (-1, -1), (0, -2), (2, 0), (0, 2), (-2, 0)];
    private readonly Dictionary<(int, int), int?> _sea = new();
    private readonly double _metersPerCell;

    internal CoastContour(INavGridProvider grid, CancellationToken ct)
    {
        var spec = grid.Metadata.Spec;
        _metersPerCell = spec.MetersPerCell;
        var water = new Dictionary<(int, int), int?>();
        var queue = new Queue<(int, int)>();
        foreach (var cell in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if ((cell.Tags & Wet) == 0) continue;
            var (x, y, _) = cell.Id;
            var key = (x, y);
            if ((cell.Tags & Region.Ocean) != 0 || x == 0 || y == 0 ||
                x == spec.Width - 1 || y == spec.Height - 1)
            {
                if (_sea.TryAdd(key, cell.WaterBodyId)) queue.Enqueue(key);
            }
            else water.TryAdd(key, cell.WaterBodyId);
        }

        while (queue.TryDequeue(out var p))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (dx, dy) in Directions)
            {
                var next = (p.Item1 + dx, p.Item2 + dy);
                if (water.Remove(next, out var body) && _sea.TryAdd(next, body)) queue.Enqueue(next);
            }
        }
    }

    internal static bool Dry(NavCell cell) => GridEdgeBuilder.Walkable(cell) &&
        (cell.Tags & (Wet | Region.Dock | Region.Cliff)) == 0 && !cell.StepSeam &&
        !cell.NoLanding && !cell.Narrow && !cell.StairOnly && cell.SupportsTerrace is null;

    internal List<Point> Trace(INavGridProvider grid, ObstacleView obstacles, bool clockwise,
        CancellationToken ct, bool hugWaterline = false, IReadOnlySet<CellId>? forbidden = null)
    {
        var points = new List<Point>();
        var seen = new HashSet<CellId>();
        bool IsForbidden(CellId id) => obstacles.Blocked.Contains(id) || (forbidden?.Contains(id) ?? false);
        foreach (var cell in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if (!Dry(cell) || (cell.Tags & Band) == 0 || IsForbidden(cell.Id)) continue;
            var (x, y, layer) = cell.Id;
            foreach (var (dx, dy) in Neighbors)
            {
                if (!_sea.TryGetValue((x + dx, y + dy), out var body)) continue;
                if (Closer(dx, 0) || Closer(0, dy)) break;
                var target = cell.Id;
                int? waterBody = body ?? cell.WaterBodyId;
                if (!hugWaterline && Math.Abs(dx) + Math.Abs(dy) == 1)
                {
                    var inland = new CellId(x - dx, y - dy, layer);
                    if (grid.TryGet(inland, out var inward) && Dry(inward) && (inward.Tags & Band) != 0 &&
                        !IsForbidden(inland))
                    {
                        target = inland;
                        waterBody = body ?? inward.WaterBodyId;
                    }
                }
                if (seen.Add(target))
                    points.Add(new(target, OutwardSeaYaw(target.Col, target.Row, dx, dy), waterBody));
                break;
            }

            bool Closer(int dx, int dy)
            {
                if (dx == 0 && dy == 0) return false;
                var next = new CellId(x + Math.Sign(dx), y + Math.Sign(dy), layer);
                return grid.TryGet(next, out var n) && Dry(n) && (n.Tags & Band) != 0 && !IsForbidden(next);
            }
        }
        if (points.Count <= 2) return points;
        var ordered = OrderConnectedLoop(points);
        if (!clockwise) ordered.Reverse();
        return ordered;
    }

    private static List<Point> OrderConnectedLoop(List<Point> points)
    {
        double cx = points.Average(p => p.Cell.Col), cy = points.Average(p => p.Cell.Row);
        int startIdx = 0;
        for (int i = 1; i < points.Count; i++)
        {
            var a = points[i].Cell;
            var b = points[startIdx].Cell;
            if (a.Row < b.Row || (a.Row == b.Row && a.Col < b.Col)) startIdx = i;
        }

        var remaining = new HashSet<int>(Enumerable.Range(0, points.Count));
        var ordered = new List<Point>(points.Count) { points[startIdx] };
        remaining.Remove(startIdx);

        int cur = startIdx;
        if (remaining.Count > 0)
        {
            int firstNext = -1;
            double bestScore = double.PositiveInfinity;
            var curCell = points[cur].Cell;
            double rx = curCell.Col - cx, ry = curCell.Row - cy;
            double tx = -ry, ty = rx;
            foreach (int idx in remaining)
            {
                var cand = points[idx].Cell;
                double dx = cand.Col - curCell.Col, dy = cand.Row - curCell.Row;
                double dist = NavMath.Distance(dx, dy);
                double align = dx * tx + dy * ty;
                double score = dist + (align < 0 ? 6.0 : 0.0);
                if (score < bestScore) { bestScore = score; firstNext = idx; }
            }
            if (firstNext >= 0)
            {
                ordered.Add(points[firstNext]);
                remaining.Remove(firstNext);
                cur = firstNext;
            }
        }

        while (remaining.Count > 0)
        {
            var curCell = points[cur].Cell;
            var prevCell = ordered[^2].Cell;
            double vx = curCell.Col - prevCell.Col, vy = curCell.Row - prevCell.Row;
            double vLen = NavMath.Distance(vx, vy);
            int bestIdx = -1;
            double bestScore = double.PositiveInfinity;
            foreach (int idx in remaining)
            {
                var cand = points[idx].Cell;
                double dx = cand.Col - curCell.Col, dy = cand.Row - curCell.Row;
                double dist = NavMath.Distance(dx, dy);
                double turnPenalty = 0;
                if (vLen > 1e-6 && dist > 1e-6 && dist <= 3.5)
                {
                    double cos = (dx * vx + dy * vy) / (dist * vLen);
                    turnPenalty = (1.0 - cos) * 0.25;
                }
                double score = dist + turnPenalty;
                if (score < bestScore) { bestScore = score; bestIdx = idx; }
            }
            ordered.Add(points[bestIdx]);
            remaining.Remove(bestIdx);
            cur = bestIdx;
        }
        return ordered;
    }

    private double OutwardSeaYaw(int x, int y, int fallbackDx, int fallbackDy)
    {
        double nx = 0, ny = 0;
        for (int dy = -3; dy <= 3; dy++)
        for (int dx = -3; dx <= 3; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            if (!_sea.ContainsKey((x + dx, y + dy))) continue;
            double w = 1.0 / (dx * dx + dy * dy);
            nx += dx * w;
            ny += dy * w;
        }
        return nx * nx + ny * ny > 1e-9 ? NavMath.Bearing(nx, ny) : NavMath.Bearing(fallbackDx, fallbackDy);
    }

    internal Point NearestWater(CellId cell)
    {
        foreach (var (dx, dy) in Neighbors)
            if (_sea.TryGetValue((cell.Col + dx, cell.Row + dy), out var body))
                return new(cell, NavMath.Bearing(dx, dy), body);

        var (x, y) = _sea.Keys.MinBy(p => NavMath.Distance(p.Item1 - cell.Col, p.Item2 - cell.Row));
        return new(cell, NavMath.Bearing(x - cell.Col, y - cell.Row), _sea[(x, y)]);
    }

    internal double Length(CellId from, CellId to) => _metersPerCell *
        NavMath.Distance(to.Col - from.Col, to.Row - from.Row);
}

internal sealed record DockDeparture(CellId Exit, ImmutableArray<CellId> Path, ImmutableHashSet<CellId> Forbidden)
{
    private static readonly (int X, int Y)[] Directions = [(0, -1), (1, 0), (0, 1), (-1, 0)];

    internal static DockDeparture Find(INavGridProvider grid, ObstacleView obstacles, CellId start, CancellationToken ct)
    {
        var docks = ImmutableHashSet.CreateBuilder<CellId>();
        foreach (var cell in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if ((cell.Tags & Region.Dock) != 0) docks.Add(cell.Id);
        }
        var forbidden = docks.ToImmutable();
        if (!forbidden.Contains(start)) return new(start, [], forbidden);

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
                while (forbidden.Contains(new(current.Col + (n + 1) * dx, current.Row + (n + 1) * dy, current.Layer))) n++;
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
