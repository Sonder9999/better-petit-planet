using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

public sealed record WaterlineStop(GridCell Cell, int? PondId, double WaterFacingYawDeg, double WaterlineMeters)
{
    public GridCell? Water { get; init; }
    public double? SeaFacingYawDeg => PondId == null ? WaterFacingYawDeg : null;
}

public sealed record WaterlinePatrolPlan(IReadOnlyList<WaterBody> Ponds, IReadOnlyList<WaterlineStop> Inland,
    IReadOnlyList<WaterlineStop> Coast, IReadOnlyList<WaterlineStop> Order, IReadOnlyList<NavigationPathResult> Legs,
    bool ClosedLoop);

public sealed record CoastalPatrolPlan(
    GridCell Origin,
    GridCell LoopEntryCell,
    bool StartedOnDock,
    IReadOnlyList<GridCell> DockExitPath,
    IReadOnlyList<WaterlineStop> Stops,
    IReadOnlyList<NavigationPathResult> Legs,
    bool ClosedLoop);

/// <summary>Plans reachable water-facing stops independently of the actions performed there.</summary>
public static class WaterlinePatrolPlanner
{
    internal const double MinSeaMarginM = 0.85;
    internal const double MaxSeaMarginM = 1.65;
    internal const double BankToleranceCells = 1.15;

    internal static bool WithinCoastalArrivalWindow(double errorCells, double marginMeters) =>
        marginMeters is >= MinSeaMarginM and <= MaxSeaMarginM &&
        errorCells <= (marginMeters <= 1.25 ? 1.25 : BankToleranceCells);

    internal static double DistanceToWaterCell(double col, double row, GridCell water, double scale) =>
        double.Hypot(Math.Max(0, Math.Abs(water.Col - col) - .5), Math.Max(0, Math.Abs(water.Row - row) - .5)) * scale;

    // Clockwise from grid north. Ocean distance is center to nearest wet cell boundary.
    public static double Yaw(double dc, double dr) => (Math.Atan2(dc, -dr) * 180 / Math.PI + 360) % 360;

    /// <summary>
    /// Computes distance in meters from cell center to the nearest exterior ocean cell boundary
    /// (same metric used by SampleCoast). Returns double.PositiveInfinity if no ocean lies within searchRadiusCells.
    /// </summary>
    public static double DistanceToOceanMeters(OfflineNavigationMap map, GridCell cell, int searchRadiusCells = 8)
        => OceanMargin(map, cell.Col, cell.Row, searchRadiusCells);

    internal static double OceanMargin(OfflineNavigationMap map, double col, double row, int searchRadiusCells = 8)
    {
        var cell = new GridCell((int)Math.Round(col), (int)Math.Round(row));
        var coast = map.Coast;
        var t = map.Topology;
        if (coast is null || !t.Contains(cell)) return double.PositiveInfinity;
        if (coast.Ocean[cell.Row, cell.Col]) return 0.0;

        double scale = t.Scope.Grid.MetersPerCell;
        double best = double.PositiveInfinity;
        int r = Math.Clamp(searchRadiusCells, 1, 20);
        for (int dy = -r; dy <= r; dy++)
        {
            for (int dx = -r; dx <= r; dx++)
            {
                var q = new GridCell(cell.Col + dx, cell.Row + dy);
                if (!t.Contains(q) || !coast.Ocean[q.Row, q.Col]) continue;
                double d = DistanceToWaterCell(col, row, q, scale);
                if (d < best) best = d;
            }
        }
        return best;
    }

    /// <summary>
    /// Plans a universal coast-only closed-loop patrol around any island's reachable outer beaches:
    /// - Excludes wooden docks (CoastGeometry.DockMask) from every loop stop and A* leg;
    /// - Supports start_on_dock: when origin lies inside DockMask, generates a one-way centerline departure path
    ///   off the dock ramp to the nearest safe beach cell, then locks out DockMask for the entire coastal loop;
    /// - Respects runtime DynamicObstacleStore patches (skipping an individually buried stop instead of aborting).
    /// </summary>
    public static CoastalPatrolPlan PlanCoastOnly(
        OfflineNavigationMap map,
        GridCell origin,
        int samples = 28,
        bool clockwise = false,
        DynamicObstacleStore? dynamicObstacles = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(map);
        var t = map.Topology;
        var coast = map.Coast ?? throw new ArgumentException("Coastal patrol requires coast geometry.", nameof(map));
        if (!t.Contains(origin) || samples < 1 || samples > t.Rows * t.Cols)
            throw new ArgumentException("Invalid coastal patrol origin or sample count.");

        var blocked = dynamicObstacles?.GetBlockedCells(t);
        bool IsFreeWalkable(GridCell c) =>
            t.Contains(c) &&
            t.IsWalkable(c) &&
            !coast.DockMask.Contains(c) &&
            (blocked is null || !blocked.Contains(c));

        bool startedOnDock = coast.DockMask.Contains(origin);
        IReadOnlyList<GridCell> dockExitPath = Array.Empty<GridCell>();
        GridCell loopEntry;

        if (startedOnDock)
        {
            var exit = BuildDockDeparturePath(map, origin, IsFreeWalkable, ct);
            if (exit.Count == 0)
                return new CoastalPatrolPlan(origin, origin, true, [], [], [], false);
            dockExitPath = exit;
            loopEntry = exit[^1];
        }
        else if (IsFreeWalkable(origin))
        {
            loopEntry = origin;
        }
        else
        {
            var snapped = FindNearestCell(t, origin, maxRadius: 8, IsFreeWalkable);
            if (!snapped.HasValue)
                return new CoastalPatrolPlan(origin, origin, false, [], [], [], false);
            loopEntry = snapped.Value;
        }

        var coastStops = SampleCoast(map, loopEntry, samples, ct);
        if (coastStops.Count == 0)
            return new CoastalPatrolPlan(origin, loopEntry, startedOnDock, dockExitPath, [], [], false);

        if (clockwise && coastStops.Count > 2)
        {
            // Keep nearest stop first, reverse the tour direction around the island perimeter.
            var reversed = new List<WaterlineStop>(coastStops.Count) { coastStops[0] };
            for (int i = coastStops.Count - 1; i >= 1; i--)
                reversed.Add(coastStops[i]);
            coastStops = reversed;
        }

        var planner = new NavigationPlanner(t, dynamicObstacles);
        var orderedStops = new List<WaterlineStop>(coastStops.Count);
        var legs = new List<NavigationPathResult>(coastStops.Count + 1);
        var current = loopEntry;

        foreach (var spot in coastStops)
        {
            ct.ThrowIfCancellationRequested();
            if (blocked is not null && blocked.Contains(spot.Cell))
                continue;
            var leg = planner.FindPath(current, spot.Cell, ct);
            if (!leg.Success) continue;
            legs.Add(leg);
            orderedStops.Add(spot);
            current = spot.Cell;
        }

        bool closed = false;
        if (orderedStops.Count > 0)
        {
            var home = planner.FindPath(current, loopEntry, ct);
            if (home.Success)
            {
                legs.Add(home);
                closed = true;
            }
        }

        return new CoastalPatrolPlan(
            Origin: origin,
            LoopEntryCell: loopEntry,
            StartedOnDock: startedOnDock,
            DockExitPath: dockExitPath,
            Stops: orderedStops.AsReadOnly(),
            Legs: legs.AsReadOnly(),
            ClosedLoop: closed);
    }

    /// <summary>
    /// One-way centerline departure path off a raised wooden dock onto dry walkable beach outside DockMask.
    /// Penalizes cells adjacent to ocean water so the character walks straight down the dock ramp
    /// and never strafes sideways into wooden guardrails (SDD §3.3 & §6.3 start_on_dock).
    /// </summary>
    private static IReadOnlyList<GridCell> BuildDockDeparturePath(
        OfflineNavigationMap map,
        GridCell start,
        Func<GridCell, bool> isSafeExit,
        CancellationToken ct)
    {
        var t = map.Topology;
        var coast = map.Coast!;
        var nav = map.Nav;
        var hard = map.Perception?.HardColliders;

        bool IsTraversableOnDock(GridCell c)
        {
            if (!t.Contains(c)) return false;
            if (isSafeExit(c)) return true;
            if (!coast.DockMask.Contains(c)) return false;
            if (hard is not null && hard[c.Row, c.Col]) return false;
            return nav is null || (nav.Coverage[c.Row, c.Col] >= 0.35f && float.IsFinite(nav.Height[c.Row, c.Col]));
        }

        double CellStepCost(GridCell c)
        {
            double cost = 1.0;
            // Strongly prefer dock centerline over railing edges bordering ocean water.
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var nb = new GridCell(c.Col + dx, c.Row + dy);
                    if (t.Contains(nb) && coast.Ocean[nb.Row, nb.Col])
                        cost += 2.5;
                }
            }
            return cost;
        }

        var open = new PriorityQueue<(GridCell Cell, double Cost), double>();
        var costs = new Dictionary<GridCell, double> { [start] = 0.0 };
        var cameFrom = new Dictionary<GridCell, GridCell>();
        open.Enqueue((start, 0.0), 0.0);

        (int Dc, int Dr)[] dirs = [(0, -1), (1, 0), (0, 1), (-1, 0)];
        while (open.TryDequeue(out var cur, out _))
        {
            ct.ThrowIfCancellationRequested();
            if (cur.Cost > costs[cur.Cell] + 1e-6) continue;
            if (isSafeExit(cur.Cell))
            {
                var path = new List<GridCell> { cur.Cell };
                var node = cur.Cell;
                while (cameFrom.TryGetValue(node, out var prev))
                {
                    node = prev;
                    path.Add(node);
                }
                path.Reverse();
                return path;
            }

            foreach (var (dc, dr) in dirs)
            {
                var next = new GridCell(cur.Cell.Col + dc, cur.Cell.Row + dr);
                if (!IsTraversableOnDock(next)) continue;
                double nextCost = cur.Cost + CellStepCost(next);
                if (costs.TryGetValue(next, out double old) && nextCost >= old - 1e-6) continue;
                costs[next] = nextCost;
                cameFrom[next] = cur.Cell;
                open.Enqueue((next, nextCost), nextCost);
            }
        }

        return Array.Empty<GridCell>();
    }

    private static GridCell? FindNearestCell(NavigationTopology t, GridCell center, int maxRadius, Func<GridCell, bool> predicate)
    {
        if (predicate(center)) return center;
        GridCell? best = null;
        double bestDist = double.PositiveInfinity;
        for (int r = 1; r <= maxRadius; r++)
        {
            for (int dy = -r; dy <= r; dy++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    var c = new GridCell(center.Col + dx, center.Row + dy);
                    if (!predicate(c)) continue;
                    double d = double.Hypot(dx, dy);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = c;
                    }
                }
            }
            if (best.HasValue) return best;
        }
        return null;
    }

    internal static WaterlineStop InlandStop(int id, ShoreStand s, double scale) =>
        new(s.Cell, id, Yaw(s.Facing.Col, s.Facing.Row),
            DistanceToWaterCell(s.Cell.Col, s.Cell.Row, s.Water, scale)) { Water = s.Water };

    public static WaterlinePatrolPlan Plan(OfflineNavigationMap map, GridCell origin, int samples = 26,
        CancellationToken ct = default)
    {
        var t = map.Topology;
        if (!t.IsWalkable(origin) || samples < 1 || samples > t.Rows * t.Cols)
            throw new ArgumentException("Invalid patrol origin or sample count.");
        var planner = new NavigationPlanner(t);
        var ponds = PondPlanner.Cluster(map);
        double scale = t.Scope.Grid.MetersPerCell;
        var inland = ponds.SelectMany(b => b.Stands.Select(s => InlandStop(b.Id, s, scale))).ToArray();
        var pondLegs = PondPlanner.Tour(planner, origin, ponds, Math.Max(1, ponds.Count), ct);
        var order = pondLegs.Select(l => InlandStop(l.BodyId, l.Stand, scale)).ToList();
        var legs = pondLegs.Select(l => l.Path).ToList();
        var current = order.LastOrDefault()?.Cell ?? origin;
        var coast = SampleCoast(map, current, samples, ct);
        foreach (var spot in coast)
        {
            var leg = planner.FindPath(current, spot.Cell, ct);
            if (!leg.Success) break;
            legs.Add(leg);
            order.Add(spot);
            current = spot.Cell;
        }
        var home = planner.FindPath(current, origin, ct);
        bool closed = home.Success && coast.Count > 0 && pondLegs.Count == ponds.Count &&
                      order.Count == ponds.Count + coast.Count;
        if (closed) legs.Add(home);
        return new(ponds, inland, coast, order, legs, closed);
    }

    internal static HashSet<GridCell> Reachable(NavigationTopology t, GridCell start, CancellationToken ct,
        IReadOnlySet<GridCell>? excluded = null)
    {
        var reachable = new HashSet<GridCell> { start };
        var queue = new Queue<GridCell>();
        queue.Enqueue(start);
        while (queue.TryDequeue(out var cell))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var edge in t.GetEdges(cell))
                if (excluded?.Contains(edge.To) != true && reachable.Add(edge.To)) queue.Enqueue(edge.To);
        }
        return reachable;
    }

    internal static (List<(WaterlineStop Spot, double Along)> Candidates, double Perimeter) OrderedCoastCandidates(
        OfflineNavigationMap map, IReadOnlySet<GridCell> reachable, CancellationToken ct)
    {
        var t = map.Topology;
        var coast = map.Coast ?? throw new ArgumentException("Coastal patrol requires coast geometry.", nameof(map));
        using var land = new Mat(t.Rows, t.Cols, MatType.CV_8UC1, Scalar.Black);
        for (int y = 0; y < t.Rows; y++)
            for (int x = 0; x < t.Cols; x++)
                if (!coast.Ocean[y,x]) land.Set(y, x, (byte)255);
        Cv2.FindContours(land, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        var outline = contours.MaxBy(c => c.Length);
        if (outline == null || outline.Length < 3) return ([], 0);
        var arc = new double[outline.Length + 1];
        for (int i = 0; i < outline.Length; i++)
            arc[i + 1] = arc[i] + outline[i].DistanceTo(outline[(i + 1) % outline.Length]);
        double scale = t.Scope.Grid.MetersPerCell;
        int radius = (int)Math.Ceiling(3.6 / scale);
        var candidates = new List<(WaterlineStop Spot, double Along)>();
        foreach (var p in reachable.OrderBy(p => p.Row).ThenBy(p => p.Col))
        {
            ct.ThrowIfCancellationRequested();
            bool isCoastalStandSurface = map.Terrain!.TerrainGrid[p.Row, p.Col] == 2 || coast.IsShallowShoal(p);
            if (!isCoastalStandSurface || t.GetSoftCost(p) >= 1.5f ||
                t.IsStairProtected(p) || !t.GetEdges(p).Any(e => e.Kind == NavigationEdgeKind.Ground)) continue;
            double distance = double.PositiveInfinity, nx = 0, ny = 0;
            bool clear = true;
            for (int dy = -radius; dy <= radius; dy++)
                for (int dx = -radius; dx <= radius; dx++)
                {
                    var q = new GridCell(p.Col + dx, p.Row + dy);
                    if (!t.Contains(q)) continue;
                    if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1 &&
                        (!t.IsWalkable(q) || t.GetSoftCost(q) >= 1.5f)) clear = false;
                    if (!coast.Ocean[q.Row,q.Col]) continue;
                    double d = DistanceToWaterCell(p.Col, p.Row, q, scale);
                    distance = Math.Min(distance, d);
                    double weight = Math.Max(0, 3.6 - d);
                    nx += dx * weight;
                    ny += dy * weight;
                }
            double length = double.Hypot(nx, ny);
            if (!clear || distance is < MinSeaMarginM or > MaxSeaMarginM || length < 1e-6) continue;
            // Require an open water-facing ray clear of headlands, obstructions and docks.
            bool hitsSea = false;
            bool hitsDock = false;
            for (double step = .25; step <= radius; step += .25)
            {
                var q = new GridCell(p.Col + (int)Math.Round(nx / length * step), p.Row + (int)Math.Round(ny / length * step));
                if (!t.Contains(q)) break;
                if (coast.DockMask.Contains(q)) { hitsDock = true; break; }
                if (coast.Ocean[q.Row, q.Col]) { hitsSea = true; continue; }
                if (!hitsSea && !t.IsWalkable(q)) break;
            }
            if (!hitsSea || hitsDock) continue;
            int index = Enumerable.Range(0, outline.Length).MinBy(i => outline[i].DistanceTo(new Point(p.Col, p.Row)));
            candidates.Add((new(p, null, Yaw(nx, ny), distance), arc[index]));
        }
        candidates.Sort((a, b) => a.Along.CompareTo(b.Along));
        return (candidates, arc[^1]);
    }

    private static List<WaterlineStop> SampleCoast(OfflineNavigationMap map, GridCell start, int samples, CancellationToken ct)
    {
        var reachable = Reachable(map.Topology, start, ct);
        var (candidates, lengthCells) = OrderedCoastCandidates(map, reachable, ct);
        double scale = map.Topology.Scope.Grid.MetersPerCell;
        if (candidates.Count == 0) return [];
        // Compress long unsampleable gaps (locked shelves, piers) before placing arc bins.
        // Keep the original contour order, including around concave bays.
        double gapLimit = lengthCells / samples * .5;
        double previous = candidates[^1].Along - lengthCells, perimeter = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            var item = candidates[i];
            perimeter += Math.Min(gapLimit, item.Along - previous);
            previous = item.Along;
            candidates[i] = (item.Spot, perimeter);
        }
        double spacing = perimeter / samples;
        var selected = new List<WaterlineStop>();
        for (int i = 0; i < samples; i++)
        {
            double target = spacing * (i + .5);
            double Gap(double s) => Math.Min(Math.Abs(s - target), perimeter - Math.Abs(s - target));
            var spot = candidates.Where(c => Gap(c.Along) <= spacing / 2 &&
                    selected.All(s => double.Hypot(s.Cell.Col - c.Spot.Cell.Col, s.Cell.Row - c.Spot.Cell.Row) >= Math.Max(1, spacing * .45)))
                .OrderBy(c => Gap(c.Along) + Math.Abs(c.Spot.WaterlineMeters - 1.05) / scale).FirstOrDefault().Spot;
            if (spot != null) selected.Add(spot);
        }
        if (selected.Count == 0) return [];
        int first = Enumerable.Range(0, selected.Count).MinBy(i => selected[i].Cell.ManhattanDistance(start));
        return [.. selected.Skip(first), .. selected.Take(first)];
    }
}
