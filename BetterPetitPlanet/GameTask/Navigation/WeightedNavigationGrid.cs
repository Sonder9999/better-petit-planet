using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.MapScanner;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Weighted 2.5D traversable grid built directly from MapScanner TerrainModel (including BTID/NVDB fused models).
/// Supports cliff/water soft buffers, 1-step jump transitions, tree approach selection, and dynamic stuck-edge banning.
/// </summary>
public sealed class WeightedNavigationGrid
{
    private static readonly (int Dr, int Dc, double Dist)[] Neighbors8 =
    [
        (-1, 0, 1.0), (1, 0, 1.0), (0, -1, 1.0), (0, 1, 1.0),
        (-1, -1, 1.41421356237), (-1, 1, 1.41421356237),
        (1, -1, 1.41421356237), (1, 1, 1.41421356237)
    ];

    public int Rows { get; }
    public int Cols { get; }
    public int CellSizePx { get; }
    public double MetersPerCell { get; }
    public TerrainCellKind[,] Kinds { get; }
    public int[,] Elevation { get; }
    public float[,] TraversalCost { get; }

    private readonly HashSet<DirectedEdge> _blockedEdges = new();

    public WeightedNavigationGrid(
        TerrainCellKind[,] kinds,
        int[,] elevation,
        int cellSizePx = 24,
        double metersPerCell = MetricField.DefaultMetersPerCell,
        bool applySoftHazardBuffer = true)
    {
        Kinds = kinds ?? throw new ArgumentNullException(nameof(kinds));
        Elevation = elevation ?? throw new ArgumentNullException(nameof(elevation));
        Rows = kinds.GetLength(0);
        Cols = kinds.GetLength(1);
        if (elevation.GetLength(0) != Rows || elevation.GetLength(1) != Cols)
            throw new ArgumentException("Elevation dimensions must match Kinds dimensions.");

        CellSizePx = Math.Max(1, cellSizePx);
        MetersPerCell = metersPerCell > 1e-4 ? metersPerCell : MetricField.DefaultMetersPerCell;
        TraversalCost = new float[Rows, Cols];

        ComputeBaseCosts();
        if (applySoftHazardBuffer)
            ApplyHazardSoftBuffer();
    }

    public static WeightedNavigationGrid FromTerrainModel(
        TerrainModel model,
        double metersPerCell = MetricField.DefaultMetersPerCell,
        bool applySoftHazardBuffer = true)
    {
        ArgumentNullException.ThrowIfNull(model);
        int rows = model.Rows;
        int cols = model.Cols;
        var kinds = new TerrainCellKind[rows, cols];
        var elev = new int[rows, cols];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                elev[r, c] = model.ElevationGrid[r, c];
                int cls = model.TerrainGrid[r, c];
                bool walkable = model.WalkableGrid[r, c] != 0;
                bool isCliff = model.CliffMaskGrid[r, c] != 0;

                kinds[r, c] = cls switch
                {
                    0 => TerrainCellKind.DeepWater,
                    1 => TerrainCellKind.ShallowWater,
                    5 => TerrainCellKind.CliffSteep,
                    6 => TerrainCellKind.Building,
                    7 => TerrainCellKind.Unknown,
                    _ when isCliff && !walkable => TerrainCellKind.CliffSteep,
                    _ when isCliff => TerrainCellKind.CliffOneStep,
                    _ when !walkable => TerrainCellKind.Building,
                    _ => TerrainCellKind.Flat
                };
            }
        }

        // Downgrade isolated 1-step cliff cells whose elevation delta to all walkable neighbors is <= 1.
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (kinds[r, c] != TerrainCellKind.CliffSteep) continue;
                int minNeighbor = int.MaxValue;
                int maxNeighbor = int.MinValue;
                for (int i = 0; i < 4; i++)
                {
                    int nr = r + Neighbors8[i].Dr;
                    int nc = c + Neighbors8[i].Dc;
                    if (!InBounds(nr, nc, rows, cols)) continue;
                    if (kinds[nr, nc] is TerrainCellKind.Flat or TerrainCellKind.Bridge)
                    {
                        minNeighbor = Math.Min(minNeighbor, elev[nr, nc]);
                        maxNeighbor = Math.Max(maxNeighbor, elev[nr, nc]);
                    }
                }
                if (minNeighbor <= maxNeighbor && maxNeighbor - minNeighbor <= 1)
                {
                    kinds[r, c] = TerrainCellKind.CliffOneStep;
                }
            }
        }

        return new WeightedNavigationGrid(kinds, elev, model.CellPx, metersPerCell, applySoftHazardBuffer);
    }

    public bool InBounds(int r, int c) => r >= 0 && r < Rows && c >= 0 && c < Cols;

    public GridCell PixelToCell(double xPx, double yPx)
    {
        int c = Math.Clamp((int)Math.Floor(xPx / CellSizePx), 0, Cols - 1);
        int r = Math.Clamp((int)Math.Floor(yPx / CellSizePx), 0, Rows - 1);
        return new GridCell(r, c);
    }

    public Point2D CellToPixelCenter(GridCell cell) =>
        new((cell.Col + 0.5) * CellSizePx, (cell.Row + 0.5) * CellSizePx);

    public bool IsWalkableKind(TerrainCellKind kind) =>
        kind is TerrainCellKind.Flat or TerrainCellKind.Bridge or TerrainCellKind.CliffOneStep or TerrainCellKind.ShallowWater;

    public bool IsStrictlyFlat(int r, int c, float maxCost = 1.25f) =>
        InBounds(r, c)
        && Kinds[r, c] is TerrainCellKind.Flat or TerrainCellKind.Bridge
        && TraversalCost[r, c] <= maxCost;

    public void StampTreeTrunk(double xPx, double yPx, double radiusPx)
    {
        var center = PixelToCell(xPx, yPx);
        int radCells = Math.Max(0, (int)Math.Ceiling(radiusPx / CellSizePx));
        double radSq = radiusPx * radiusPx;
        for (int dr = -radCells; dr <= radCells; dr++)
        {
            for (int dc = -radCells; dc <= radCells; dc++)
            {
                int r = center.Row + dr;
                int c = center.Col + dc;
                if (!InBounds(r, c)) continue;
                var pt = CellToPixelCenter(new GridCell(r, c));
                double dSq = (pt.X - xPx) * (pt.X - xPx) + (pt.Y - yPx) * (pt.Y - yPx);
                if (dSq <= radSq || (dr == 0 && dc == 0))
                {
                    Kinds[r, c] = TerrainCellKind.TreeTrunk;
                    TraversalCost[r, c] = float.PositiveInfinity;
                }
            }
        }
    }

    public void BlockEdge(GridCell from, GridCell to, bool bidirectional = true)
    {
        _blockedEdges.Add(new DirectedEdge(from, to));
        if (bidirectional)
            _blockedEdges.Add(new DirectedEdge(to, from));
    }

    public void BlockNeighborhoodAround(GridCell center)
    {
        foreach (var (dr, dc, _) in Neighbors8)
        {
            int nr = center.Row + dr;
            int nc = center.Col + dc;
            if (InBounds(nr, nc))
                BlockEdge(center, new GridCell(nr, nc), bidirectional: true);
        }
    }

    public void ClearBlockedEdges() => _blockedEdges.Clear();

    public int BlockedEdgeCount => _blockedEdges.Count;

    public bool IsEdgeBlocked(GridCell from, GridCell to) => _blockedEdges.Contains(new DirectedEdge(from, to));

    public bool CanTraverse(
        GridCell from,
        GridCell to,
        bool allowJump,
        out double stepCost,
        out bool requiresJump)
    {
        stepCost = double.PositiveInfinity;
        requiresJump = false;

        if (!InBounds(from.Row, from.Col) || !InBounds(to.Row, to.Col))
            return false;

        if (IsEdgeBlocked(from, to))
            return false;

        var dstKind = Kinds[to.Row, to.Col];
        if (!IsWalkableKind(dstKind))
            return false;

        float baseCost = TraversalCost[to.Row, to.Col];
        if (!float.IsFinite(baseCost))
            return false;

        int dr = to.Row - from.Row;
        int dc = to.Col - from.Col;
        bool isDiag = dr != 0 && dc != 0;

        // Prevent diagonal corner cutting through buildings, trunks, deep water, or steep cliffs.
        if (isDiag)
        {
            if (!IsWalkableKind(Kinds[from.Row + dr, from.Col]) || !IsWalkableKind(Kinds[from.Row, from.Col + dc]))
                return false;
        }

        int elevDelta = Math.Abs(Elevation[to.Row, to.Col] - Elevation[from.Row, from.Col]);
        if (elevDelta >= 2)
            return false;

        bool jumpNeeded = elevDelta == 1 || dstKind == TerrainCellKind.CliffOneStep;
        if (jumpNeeded && !allowJump)
            return false;

        double dist = isDiag ? 1.41421356237 : 1.0;
        double jumpPenalty = jumpNeeded ? 2.4 : 0.0;
        stepCost = dist * baseCost + jumpPenalty;
        requiresJump = jumpNeeded;
        return true;
    }

    /// <summary>
    /// Recovers a walkable starting cell if the player is standing in shallow water or clipped onto a border cell.
    /// </summary>
    public GridCell? FindNearestWalkableCell(GridCell origin, int maxRadius = 14, bool preferFlat = true)
    {
        if (InBounds(origin.Row, origin.Col))
        {
            var k = Kinds[origin.Row, origin.Col];
            if (preferFlat ? k is TerrainCellKind.Flat or TerrainCellKind.Bridge : IsWalkableKind(k))
                return origin;
        }

        GridCell? best = null;
        double bestScore = double.PositiveInfinity;

        for (int rad = 1; rad <= maxRadius; rad++)
        {
            for (int dr = -rad; dr <= rad; dr++)
            {
                for (int dc = -rad; dc <= rad; dc++)
                {
                    if (Math.Max(Math.Abs(dr), Math.Abs(dc)) != rad) continue;
                    int r = origin.Row + dr;
                    int c = origin.Col + dc;
                    if (!InBounds(r, c)) continue;

                    var k = Kinds[r, c];
                    bool ok = preferFlat ? k is TerrainCellKind.Flat or TerrainCellKind.Bridge : IsWalkableKind(k);
                    if (!ok) continue;

                    double score = double.Hypot(dr, dc) + TraversalCost[r, c] * 0.25;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = new GridCell(r, c);
                    }
                }
            }
            if (best.HasValue)
                return best;
        }

        return preferFlat ? FindNearestWalkableCell(origin, maxRadius, preferFlat: false) : null;
    }

    /// <summary>
    /// Chooses the cleanest open standing point around a tree at (treeXPx, treeYPx).
    /// </summary>
    public Point2D ChooseTreeApproachPoint(double treeXPx, double treeYPx, double standRadiusPx = 36.0)
    {
        Point2D bestPt = new(treeXPx, treeYPx + standRadiusPx);
        double bestScore = double.PositiveInfinity;

        const int samples = 16;
        for (int i = 0; i < samples; i++)
        {
            double angle = i * (2.0 * Math.PI / samples);
            // Slight preference for standing south (+Y) of the tree so the 3D camera sees the trunk cleanly.
            double cx = treeXPx + Math.Cos(angle) * standRadiusPx;
            double cy = treeYPx + Math.Sin(angle) * standRadiusPx;
            var cell = PixelToCell(cx, cy);
            var k = Kinds[cell.Row, cell.Col];
            if (k is not (TerrainCellKind.Flat or TerrainCellKind.Bridge))
                continue;

            double southBonus = Math.Sin(angle) > 0 ? -0.15 : 0.0;
            double score = TraversalCost[cell.Row, cell.Col] + southBonus;
            if (score < bestScore)
            {
                bestScore = score;
                bestPt = CellToPixelCenter(cell);
            }
        }

        return bestPt;
    }

    private void ComputeBaseCosts()
    {
        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Cols; c++)
            {
                TraversalCost[r, c] = Kinds[r, c] switch
                {
                    TerrainCellKind.Flat => 1.0f,
                    TerrainCellKind.Bridge => 0.95f,
                    TerrainCellKind.CliffOneStep => 1.8f,
                    TerrainCellKind.ShallowWater => 2.8f,
                    _ => float.PositiveInfinity
                };
            }
        }
    }

    private void ApplyHazardSoftBuffer()
    {
        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Cols; c++)
            {
                if (Kinds[r, c] is not (TerrainCellKind.Flat or TerrainCellKind.Bridge))
                    continue;

                bool nearHazard = false;
                for (int i = 0; i < Neighbors8.Length; i++)
                {
                    int nr = r + Neighbors8[i].Dr;
                    int nc = c + Neighbors8[i].Dc;
                    if (!InBounds(nr, nc)) continue;
                    var nk = Kinds[nr, nc];
                    if (nk is TerrainCellKind.DeepWater or TerrainCellKind.CliffSteep or TerrainCellKind.Building or TerrainCellKind.TreeTrunk)
                    {
                        nearHazard = true;
                        break;
                    }
                }

                if (nearHazard)
                    TraversalCost[r, c] += 0.45f;
            }
        }
    }

    private static bool InBounds(int r, int c, int rows, int cols) =>
        r >= 0 && r < rows && c >= 0 && c < cols;
}
