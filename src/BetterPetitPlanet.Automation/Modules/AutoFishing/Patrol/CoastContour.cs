using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

internal sealed class CoastContour
{
    internal readonly record struct Point(CellId Cell, double WaterYawDeg, int? WaterBodyId);
    internal const Region Band = Region.Beach | Region.SeaCatching | Region.Shoal;
    private const Region Wet = Region.Ocean | Region.Water;
    private static readonly (int X, int Y)[] Directions = [(0, -1), (1, 0), (0, 1), (-1, 0)];
    private static readonly (int X, int Y)[] Neighbors =
        [.. Directions, (1, -1), (1, 1), (-1, 1), (-1, -1), (0, -2), (2, 0), (0, 2), (-2, 0)];
    private readonly Dictionary<(int, int), int?> sea = new();
    private readonly double metersPerCell;

    internal CoastContour(INavGridProvider grid, CancellationToken ct)
    {
        var spec = grid.Metadata.Spec;
        metersPerCell = spec.MetersPerCell;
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
                if (sea.TryAdd(key, cell.WaterBodyId)) queue.Enqueue(key);
            }
            else water.TryAdd(key, cell.WaterBodyId);
        }

        // A lake separated from the sea even by a diagonal pinch stays inland.
        while (queue.TryDequeue(out var p))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (dx, dy) in Directions)
            {
                var next = (p.Item1 + dx, p.Item2 + dy);
                if (water.Remove(next, out var body) && sea.TryAdd(next, body)) queue.Enqueue(next);
            }
        }
    }

    internal static bool Dry(NavCell cell) => GridEdgeBuilder.Walkable(cell) &&
        (cell.Tags & (Wet | Region.Dock | Region.Cliff | Region.Waterfall | Region.Crop)) == 0 && !cell.StepSeam &&
        !cell.NoLanding && !cell.Narrow && !cell.StairOnly && cell.SupportsTerrace is null;

    internal List<Point> Trace(INavGridProvider grid, ObstacleView obstacles, bool clockwise,
        CancellationToken ct, bool hugWaterline = false, IReadOnlySet<CellId>? forbidden = null)
    {
        var points = new List<Point>();
        var seen = new HashSet<CellId>();
        bool IsForbidden(CellId id) => obstacles.Blocked.Contains(id) || (forbidden?.Contains(id) ?? false);
        bool Eligible(NavCell cell) => Dry(cell) && !IsForbidden(cell.Id) &&
            ((cell.Tags & Band) != 0 || cell.Id.Layer == 0 && Directions.Any(d =>
                sea.ContainsKey((cell.Id.Col + d.X, cell.Id.Row + d.Y))));
        foreach (var cell in grid.Cells)
        {
            ct.ThrowIfCancellationRequested();
            if (!Eligible(cell)) continue;
            var (x, y, layer) = cell.Id;
            foreach (var (dx, dy) in Neighbors)
            {
                if (!sea.TryGetValue((x + dx, y + dy), out var body)) continue;
                // Use the second row only where the row closer to the sea is unavailable.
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
                return grid.TryGet(next, out var n) && Eligible(n);
            }
        }
        if (points.Count <= 2) return points;
        var ordered = OrderConnectedLoop(points);
        if (!clockwise) ordered.Reverse();
        return ordered;
    }

    // Order shoreline points by walking along adjacent coastline neighbors rather than polar angle,
    // preventing zig-zag jumps across concave coves or dock bays.
    private static List<Point> OrderConnectedLoop(List<Point> points)
    {
        double cx = points.Average(p => p.Cell.Col), cy = points.Average(p => p.Cell.Row);
        // Start at the northmost (smallest Row, then smallest Col) shoreline point.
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

        // Pick initial neighbor matching clockwise tangent around island center.
        int cur = startIdx;
        if (remaining.Count > 0)
        {
            int firstNext = -1;
            double bestScore = double.PositiveInfinity;
            var curCell = points[cur].Cell;
            double rx = curCell.Col - cx, ry = curCell.Row - cy;
            // In screen/grid coords (x right, y down), clockwise tangent is (-ry, rx).
            double tx = -ry;
            double ty = rx;
            foreach (int idx in remaining)
            {
                var cand = points[idx].Cell;
                double dx = cand.Col - curCell.Col, dy = cand.Row - curCell.Row;
                double dist = NavMath.Distance(dx, dy);
                double align = dx * tx + dy * ty;
                // Prefer immediate neighbors moving in the requested loop orientation.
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
            if (!sea.ContainsKey((x + dx, y + dy))) continue;
            double w = 1.0 / (dx * dx + dy * dy);
            nx += dx * w;
            ny += dy * w;
        }
        return nx * nx + ny * ny > 1e-9 ? NavMath.Bearing(nx, ny) : NavMath.Bearing(fallbackDx, fallbackDy);
    }

    internal Point NearestWater(CellId cell)
    {
        foreach (var (dx, dy) in Neighbors)
            if (sea.TryGetValue((cell.Col + dx, cell.Row + dy), out var body))
                return new(cell, NavMath.Bearing(dx, dy), body);

        var (x, y) = sea.Keys.MinBy(p => NavMath.Distance(p.Item1 - cell.Col, p.Item2 - cell.Row));
        return new(cell, NavMath.Bearing(x - cell.Col, y - cell.Row), sea[(x, y)]);
    }

    internal double Length(CellId from, CellId to) => metersPerCell *
        NavMath.Distance(to.Col - from.Col, to.Row - from.Row);
}
