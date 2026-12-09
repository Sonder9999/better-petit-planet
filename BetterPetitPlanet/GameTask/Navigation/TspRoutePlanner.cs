using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Flat-zone partitioned TSP route planner using weighted A* pair costs,
/// nearest-neighbor ordering, and open-loop 2-opt refinement.
/// </summary>
public static class TspRoutePlanner
{
    public static TspRoute PlanRoute(
        WeightedNavigationGrid grid,
        Point2D startPx,
        IReadOnlyList<IslandPoi> pois,
        bool allowJump = true,
        int twoOptMaxPasses = 8)
    {
        if (pois is null || pois.Count == 0)
            return TspRoute.Empty;

        var active = pois.Where(p => !p.Excluded && !p.Completed).ToList();
        if (active.Count == 0)
            return TspRoute.Empty;

        var startCell = grid.FindNearestWalkableCell(grid.PixelToCell(startPx.X, startPx.Y), maxRadius: 14, preferFlat: true);
        if (!startCell.HasValue)
            return new TspRoute(Array.Empty<TspSegment>(), 0, active.Select(p => p.Id).ToList());

        var zoneLabels = ComputeFlatZoneLabels(grid);

        // Node 0 = start; nodes 1..N = active POIs
        var nodeCells = new GridCell[active.Count + 1];
        var nodeZones = new int[active.Count + 1];
        var validNode = new bool[active.Count + 1];

        nodeCells[0] = startCell.Value;
        nodeZones[0] = zoneLabels[startCell.Value.Row, startCell.Value.Col];
        validNode[0] = true;

        var unreachableIds = new List<string>();
        var groupedByZone = new Dictionary<int, List<int>>();

        for (int i = 0; i < active.Count; i++)
        {
            var poi = active[i];
            var targetPx = new Point2D(
                poi.ApproachX > 0 ? poi.ApproachX : poi.X,
                poi.ApproachY > 0 ? poi.ApproachY : poi.Y);
            var cell = grid.FindNearestWalkableCell(grid.PixelToCell(targetPx.X, targetPx.Y), maxRadius: 6, preferFlat: true);
            if (!cell.HasValue)
            {
                unreachableIds.Add(poi.Id);
                continue;
            }

            int idx = i + 1;
            nodeCells[idx] = cell.Value;
            nodeZones[idx] = zoneLabels[cell.Value.Row, cell.Value.Col];
            validNode[idx] = true;

            if (!groupedByZone.TryGetValue(nodeZones[idx], out var bucket))
            {
                bucket = new List<int>();
                groupedByZone[nodeZones[idx]] = bucket;
            }
            bucket.Add(idx);
        }

        if (groupedByZone.Count == 0)
            return new TspRoute(Array.Empty<TspSegment>(), 0, unreachableIds);

        var pairCache = new PairCostCache(grid, nodeCells, allowJump);

        // Order zones greedily starting from the player's current flat zone.
        var remainingZones = new HashSet<int>(groupedByZone.Keys);
        var orderedNodes = new List<int>(active.Count);
        int currentNode = 0;

        while (remainingZones.Count > 0)
        {
            int nextZone;
            if (remainingZones.Contains(nodeZones[currentNode]))
            {
                nextZone = nodeZones[currentNode];
            }
            else
            {
                nextZone = remainingZones
                    .OrderBy(z => groupedByZone[z].Min(n => pairCache.GetFastEstimate(currentNode, n)))
                    .First();
            }

            remainingZones.Remove(nextZone);
            var members = groupedByZone[nextZone];

            var seq = OrderZoneNearestNeighbor(currentNode, members, pairCache);
            if (seq.Count >= 3)
                TwoOptOpen(currentNode, seq, pairCache, twoOptMaxPasses);

            foreach (int n in seq)
            {
                orderedNodes.Add(n);
                currentNode = n;
            }
        }

        // Materialize exact weighted A* paths along the final sequence.
        var segments = new List<TspSegment>(orderedNodes.Count);
        double totalCost = 0.0;
        int prevNode = 0;

        foreach (int nextNode in orderedNodes)
        {
            var path = pairCache.GetPath(prevNode, nextNode);
            if (!path.Reachable)
            {
                unreachableIds.Add(active[nextNode - 1].Id);
                continue;
            }

            segments.Add(new TspSegment(active[nextNode - 1].Id, path));
            totalCost += path.TotalCost;
            prevNode = nextNode;
        }

        return new TspRoute(segments, totalCost, unreachableIds);
    }

    public static int[,] ComputeFlatZoneLabels(WeightedNavigationGrid grid)
    {
        int rows = grid.Rows;
        int cols = grid.Cols;
        var labels = new int[rows, cols];
        int nextLabel = 1;
        var queue = new Queue<GridCell>();

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (labels[r, c] != 0) continue;
                if (grid.Kinds[r, c] is not (TerrainCellKind.Flat or TerrainCellKind.Bridge)) continue;

                int elev = grid.Elevation[r, c];
                labels[r, c] = nextLabel;
                queue.Enqueue(new GridCell(r, c));

                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    ReadOnlySpan<(int Dr, int Dc)> dirs = [(-1, 0), (1, 0), (0, -1), (0, 1)];
                    foreach (var (dr, dc) in dirs)
                    {
                        int nr = cur.Row + dr;
                        int nc = cur.Col + dc;
                        if (!grid.InBounds(nr, nc) || labels[nr, nc] != 0) continue;
                        if (grid.Kinds[nr, nc] is not (TerrainCellKind.Flat or TerrainCellKind.Bridge)) continue;
                        if (grid.Elevation[nr, nc] != elev) continue;

                        labels[nr, nc] = nextLabel;
                        queue.Enqueue(new GridCell(nr, nc));
                    }
                }

                nextLabel++;
            }
        }

        return labels;
    }

    private static List<int> OrderZoneNearestNeighbor(int entryNode, List<int> members, PairCostCache cache)
    {
        var remaining = new HashSet<int>(members);
        var result = new List<int>(members.Count);
        int cur = entryNode;

        while (remaining.Count > 0)
        {
            // Evaluate exact A* for the top-K Euclidean candidates to stay fast on 60+ trees.
            var candidates = remaining
                .OrderBy(n => cache.GetFastEstimate(cur, n))
                .Take(6)
                .ToList();

            int best = candidates[0];
            double bestCost = double.PositiveInfinity;
            foreach (int cand in candidates)
            {
                double c = cache.GetCost(cur, cand);
                if (c < bestCost)
                {
                    bestCost = c;
                    best = cand;
                }
            }

            remaining.Remove(best);
            result.Add(best);
            cur = best;
        }

        return result;
    }

    private static void TwoOptOpen(int entryNode, List<int> seq, PairCostCache cache, int maxPasses)
    {
        int n = seq.Count;
        for (int pass = 0; pass < maxPasses; pass++)
        {
            bool improved = false;
            for (int i = 0; i < n - 1; i++)
            {
                int prev = i == 0 ? entryNode : seq[i - 1];
                for (int k = i + 1; k < n; k++)
                {
                    double before = cache.GetCost(prev, seq[i]);
                    double after = cache.GetCost(prev, seq[k]);
                    if (k + 1 < n)
                    {
                        before += cache.GetCost(seq[k], seq[k + 1]);
                        after += cache.GetCost(seq[i], seq[k + 1]);
                    }

                    if (after + 1e-4 < before)
                    {
                        seq.Reverse(i, k - i + 1);
                        improved = true;
                    }
                }
            }
            if (!improved) break;
        }
    }

    private sealed class PairCostCache
    {
        private readonly WeightedNavigationGrid _grid;
        private readonly GridCell[] _cells;
        private readonly bool _allowJump;
        private readonly Dictionary<(int A, int B), NavPath> _cache = new();

        public PairCostCache(WeightedNavigationGrid grid, GridCell[] cells, bool allowJump)
        {
            _grid = grid;
            _cells = cells;
            _allowJump = allowJump;
        }

        public double GetFastEstimate(int a, int b)
        {
            var ca = _cells[a];
            var cb = _cells[b];
            return double.Hypot(ca.Row - cb.Row, ca.Col - cb.Col);
        }

        public double GetCost(int a, int b)
        {
            var path = GetPath(a, b);
            return path.Reachable ? path.TotalCost : 1e9;
        }

        public NavPath GetPath(int a, int b)
        {
            if (_cache.TryGetValue((a, b), out var cached))
                return cached;

            var path = WeightedAStarPlanner.PlanCells(_grid, _cells[a], _cells[b], _allowJump);
            _cache[(a, b)] = path;
            return path;
        }
    }
}
