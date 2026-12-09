using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// 8-connected weighted A* pathfinder with jump-preserving line-of-sight simplification.
/// </summary>
public static class WeightedAStarPlanner
{
    private static readonly (int Dr, int Dc)[] Directions8 =
    [
        (-1, 0), (1, 0), (0, -1), (0, 1),
        (-1, -1), (-1, 1), (1, -1), (1, 1)
    ];

    public static NavPath PlanPixels(
        WeightedNavigationGrid grid,
        Point2D startPx,
        Point2D goalPx,
        bool allowJump = true,
        int maxExpansions = 60_000)
    {
        var rawStart = grid.PixelToCell(startPx.X, startPx.Y);
        var rawGoal = grid.PixelToCell(goalPx.X, goalPx.Y);

        var startCell = grid.FindNearestWalkableCell(rawStart, maxRadius: 14, preferFlat: true);
        var goalCell = grid.FindNearestWalkableCell(rawGoal, maxRadius: 6, preferFlat: true);

        if (!startCell.HasValue || !goalCell.HasValue)
            return NavPath.Unreachable;

        return PlanCells(grid, startCell.Value, goalCell.Value, allowJump, maxExpansions);
    }

    public static NavPath PlanCells(
        WeightedNavigationGrid grid,
        GridCell start,
        GridCell goal,
        bool allowJump = true,
        int maxExpansions = 60_000)
    {
        if (!grid.InBounds(start.Row, start.Col) || !grid.InBounds(goal.Row, goal.Col))
            return NavPath.Unreachable;

        if (start == goal)
        {
            var pt = grid.CellToPixelCenter(start);
            return new NavPath([new NavWaypoint(pt.X, pt.Y, false, 0.0)], 0.0, true, 0);
        }

        int rows = grid.Rows;
        int cols = grid.Cols;
        int total = rows * cols;

        var gScore = new double[total];
        Array.Fill(gScore, double.PositiveInfinity);
        var cameFrom = new int[total];
        Array.Fill(cameFrom, -1);
        var stepJump = new bool[total];
        var stepCostArr = new double[total];
        var closed = new bool[total];

        int startIdx = start.Row * cols + start.Col;
        int goalIdx = goal.Row * cols + goal.Col;

        gScore[startIdx] = 0.0;
        var open = new PriorityQueue<int, double>();
        open.Enqueue(startIdx, Octile(start.Row, start.Col, goal.Row, goal.Col));

        int expansions = 0;
        bool found = false;

        while (open.Count > 0 && expansions < maxExpansions)
        {
            int curIdx = open.Dequeue();
            if (closed[curIdx]) continue;
            closed[curIdx] = true;
            expansions++;

            if (curIdx == goalIdx)
            {
                found = true;
                break;
            }

            int cr = curIdx / cols;
            int cc = curIdx % cols;
            var curCell = new GridCell(cr, cc);
            double curG = gScore[curIdx];

            for (int i = 0; i < Directions8.Length; i++)
            {
                int nr = cr + Directions8[i].Dr;
                int nc = cc + Directions8[i].Dc;
                if (nr < 0 || nr >= rows || nc < 0 || nc >= cols) continue;

                int nIdx = nr * cols + nc;
                if (closed[nIdx]) continue;

                var nextCell = new GridCell(nr, nc);
                if (!grid.CanTraverse(curCell, nextCell, allowJump, out double edgeCost, out bool reqJump))
                    continue;

                double tentativeG = curG + edgeCost;
                if (tentativeG < gScore[nIdx])
                {
                    gScore[nIdx] = tentativeG;
                    cameFrom[nIdx] = curIdx;
                    stepJump[nIdx] = reqJump;
                    stepCostArr[nIdx] = edgeCost;
                    double f = tentativeG + Octile(nr, nc, goal.Row, goal.Col);
                    open.Enqueue(nIdx, f);
                }
            }
        }

        if (!found)
            return NavPath.Unreachable;

        var rawCells = new List<(GridCell Cell, bool Jump, double Cost)>();
        int trace = goalIdx;
        while (trace != -1)
        {
            rawCells.Add((new GridCell(trace / cols, trace % cols), stepJump[trace], stepCostArr[trace]));
            if (trace == startIdx) break;
            trace = cameFrom[trace];
        }
        rawCells.Reverse();

        var simplified = SimplifyPreservingJumps(grid, rawCells);
        int jumpCount = 0;
        var waypoints = new List<NavWaypoint>(simplified.Count);
        foreach (var item in simplified)
        {
            if (item.Jump) jumpCount++;
            var pt = grid.CellToPixelCenter(item.Cell);
            waypoints.Add(new NavWaypoint(pt.X, pt.Y, item.Jump, item.Cost));
        }

        return new NavPath(waypoints, gScore[goalIdx], true, jumpCount);
    }

    public static bool HasFlatLineOfSight(WeightedNavigationGrid grid, GridCell a, GridCell b)
    {
        if (grid.Elevation[a.Row, a.Col] != grid.Elevation[b.Row, b.Col])
            return false;

        int elev = grid.Elevation[a.Row, a.Col];
        int x0 = a.Col, y0 = a.Row;
        int x1 = b.Col, y1 = b.Row;
        int dx = Math.Abs(x1 - x0);
        int dy = Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1;
        int sy = y0 < y1 ? 1 : -1;
        int err = dx - dy;

        var prev = a;
        while (true)
        {
            var cur = new GridCell(y0, x0);
            if (!grid.InBounds(cur.Row, cur.Col)) return false;
            if (grid.Kinds[cur.Row, cur.Col] is not (TerrainCellKind.Flat or TerrainCellKind.Bridge))
                return false;
            if (grid.Elevation[cur.Row, cur.Col] != elev)
                return false;
            if (cur != prev && grid.IsEdgeBlocked(prev, cur))
                return false;

            if (x0 == x1 && y0 == y1)
                return true;

            int e2 = 2 * err;
            prev = cur;
            if (e2 > -dy) { err -= dy; x0 += sx; }
            if (e2 < dx) { err += dx; y0 += sy; }
        }
    }

    private static List<(GridCell Cell, bool Jump, double Cost)> SimplifyPreservingJumps(
        WeightedNavigationGrid grid,
        List<(GridCell Cell, bool Jump, double Cost)> raw)
    {
        if (raw.Count <= 2) return raw;

        var result = new List<(GridCell Cell, bool Jump, double Cost)> { raw[0] };
        int anchor = 0;

        while (anchor < raw.Count - 1)
        {
            // Never collapse across a jump step: keep both pre-jump and post-jump cells intact.
            if (raw[anchor + 1].Jump)
            {
                result.Add(raw[anchor + 1]);
                anchor++;
                continue;
            }

            int farthest = anchor + 1;
            double accCost = raw[anchor + 1].Cost;

            for (int probe = anchor + 2; probe < raw.Count; probe++)
            {
                if (raw[probe].Jump) break;
                if (!HasFlatLineOfSight(grid, raw[anchor].Cell, raw[probe].Cell)) break;
                farthest = probe;
                accCost += raw[probe].Cost;
            }

            result.Add((raw[farthest].Cell, false, accCost));
            anchor = farthest;
        }

        return result;
    }

    private static double Octile(int r1, int c1, int r2, int c2)
    {
        int dr = Math.Abs(r1 - r2);
        int dc = Math.Abs(c1 - c2);
        int diag = Math.Min(dr, dc);
        int straight = Math.Abs(dr - dc);
        return diag * 1.41421356237 + straight;
    }
}
