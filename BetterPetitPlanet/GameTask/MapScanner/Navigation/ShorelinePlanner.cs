using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

public static class ShorelinePlanner
{
    // One pass from a free origin. The executor routes between stops, including gaps and transfers.
    public static IReadOnlyList<WaterlineStop> Sweep(OfflineNavigationMap map, GridCell origin, bool coastal,
        DynamicObstacleStore? obstacles, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);
        ct.ThrowIfCancellationRequested();
        var t = map.Topology;
        double scale = t.Scope.Grid.MetersPerCell;
        var excluded = obstacles?.GetBlockedCells(t).ToHashSet() ?? new HashSet<GridCell>();
        if (map.Coast is { } coast) excluded.UnionWith(coast.DockMask);
        if (!t.IsWalkable(origin) || excluded.Contains(origin)) return [];
        var reachable = WaterlinePatrolPlanner.Reachable(t, origin, ct, excluded);
        var rings = new List<List<WaterlineStop>>();
        if (coastal)
        {
            var (raw, _) = WaterlinePatrolPlanner.OrderedCoastCandidates(map, reachable, ct);
            // Adjacent parallel rows can project to the same contour point.
            if (raw.Count > 0)
                rings.Add(raw.GroupBy(c => c.Along).Select(g =>
                    g.MinBy(c => Math.Abs(c.Spot.WaterlineMeters - 1.05)).Spot).ToList());
        }
        else
        {
            foreach (var pond in PondPlanner.Cluster(map))
            {
                ct.ThrowIfCancellationRequested();
                var stands = pond.Stands.Where(s => reachable.Contains(s.Cell)).ToArray();
                if (stands.Length > 0) AddPondContours(pond, stands, scale, rings, ct);
            }
        }

        var result = new List<WaterlineStop>();
        var planner = new NavigationPlanner(t, obstacles);
        var current = origin;
        bool directional = t.Stairs.Any(s => s.Direction != StairDirection.Both);
        double Meters(GridCell a, GridCell b) => double.Hypot(a.Col - b.Col, a.Row - b.Row) * scale;
        while (rings.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            // A nearby stand across a narrow channel may require a long walk around the water.
            var ring = rings[0];
            int first = -1;
            double bestCost = double.PositiveInfinity;
            foreach (var candidate in rings.SelectMany(r => r.Select((s, i) => (Ring: r, Index: i, s.Cell)))
                .Where(c => reachable.Contains(c.Cell)).OrderBy(c => current.ManhattanDistance(c.Cell)))
            {
                if (current.ManhattanDistance(candidate.Cell) >= bestCost) break;
                var path = planner.FindPath(current, candidate.Cell, ct);
                if (!path.Success || path.Cost >= bestCost) continue;
                bestCost = path.Cost;
                ring = candidate.Ring;
                first = candidate.Index;
            }
            if (first < 0) break;
            rings.Remove(ring);
            // Follow the continuous bank first when starting beside a missing stretch of contour.
            int direction = SweepDirection(ring, first, scale);
            WaterlineStop At(int offset) => ring[(first + direction * offset + ring.Count) % ring.Count];
            WaterlineStop? last = null;
            for (int i = 0; i < ring.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var stop = At(i);
                if (!reachable.Contains(stop.Cell)) continue;
                if (last is not null)
                {
                    double turn = Math.Abs(Math.IEEERemainder(stop.WaterFacingYawDeg - last.WaterFacingYawDeg, 360));
                    double spacing = turn >= 75 ? 0 : turn >= 30 ? 1.5 : 2.5;
                    var next = At(i + 1);
                    // Keep the last stand before a gap and shorten steps around bends.
                    if (Meters(last.Cell, stop.Cell) + scale / 2 < spacing && Meters(last.Cell, next.Cell) <= 3) continue;
                }
                result.Add(stop);
                last = stop;
                current = stop.Cell;
                // One-way stairs can make earlier parts of the island inaccessible after a transfer.
                if (directional) reachable = WaterlinePatrolPlanner.Reachable(t, current, ct, excluded);
            }
        }
        return result;
    }

    internal static int SweepDirection(IReadOnlyList<WaterlineStop> ring, int first, double scale)
    {
        int ContinuousSteps(int direction)
        {
            var previous = ring[first];
            for (int i = 1; i < ring.Count; i++)
            {
                var next = ring[(first + i * direction + ring.Count) % ring.Count];
                if (double.Hypot(next.Cell.Col - previous.Cell.Col, next.Cell.Row - previous.Cell.Row) * scale > 3.2)
                    return i - 1;
                previous = next;
            }
            return ring.Count - 1;
        }
        return ContinuousSteps(-1) > ContinuousSteps(1) ? -1 : 1;
    }

    private static void AddPondContours(WaterBody pond, ShoreStand[] stands, double scale,
        List<List<WaterlineStop>> rings, CancellationToken ct)
    {
        // A 3x raster gives each wet cell four distinct edge midpoints, even on one-cell channels.
        int left = pond.Water.Min(c => c.Col), top = pond.Water.Min(c => c.Row);
        int width = pond.Water.Max(c => c.Col) - left + 1, height = pond.Water.Max(c => c.Row) - top + 1;
        Point Center(GridCell c) => new(3 * (c.Col - left) + 2, 3 * (c.Row - top) + 2);
        using var mask = new Mat(3 * height + 2, 3 * width + 2, MatType.CV_8UC1, Scalar.Black);
        foreach (var cell in pond.Water)
        {
            ct.ThrowIfCancellationRequested();
            var p = Center(cell);
            Cv2.Rectangle(mask, new Rect(p.X - 1, p.Y - 1, 3, 3), Scalar.White, -1);
        }
        var edges = new Dictionary<Point, ShoreStand>();
        foreach (var stand in stands)
        {
            var p = Center(stand.Water);
            edges[new Point(p.X - stand.Facing.Col, p.Y - stand.Facing.Row)] = stand;
        }
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);
        foreach (var contour in contours)
        {
            var ring = new List<WaterlineStop>();
            foreach (var p in contour)
                if (edges.Remove(p, out var stand))
                    ring.Add(WaterlinePatrolPlanner.InlandStop(pond.Id, stand, scale));
            if (ring.Count > 0) rings.Add(ring);
        }
    }
}
