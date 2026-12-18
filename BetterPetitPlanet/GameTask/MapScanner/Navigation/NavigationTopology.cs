using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

/// <summary>Zero-based raster coordinates, NOT world coordinates. Row increases south/down.</summary>
public readonly record struct GridCell(int Col, int Row)
{
    public int ManhattanDistance(GridCell other) => Math.Abs(Col - other.Col) + Math.Abs(Row - other.Row);
}

/// <summary>Identity of both the island and the coordinate transform used to rasterize it.</summary>
public sealed record NavigationScope(string Uid, int Scene, int MapId, WorldGrid Grid)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Uid);
        ArgumentNullException.ThrowIfNull(Grid);
        if (Scene < 0 || MapId < 0 || Grid.Width <= 0 || Grid.Height <= 0 ||
            !double.IsFinite(Grid.MetersPerCell) || Grid.MetersPerCell <= 0 ||
            !double.IsFinite(Grid.OriginGx) || !double.IsFinite(Grid.OriginGz))
            throw new ArgumentException("Invalid map identity or world-grid transform.");
    }

    public GridCell FromWorld(double x, double z)
    {
        if (!double.IsFinite(x) || !double.IsFinite(z)) throw new ArgumentOutOfRangeException(nameof(x));
        var (col, row) = Grid.WorldPosition(x, z);
        return new GridCell(checked((int)Math.Round(col)), checked((int)Math.Round(row)));
    }
}

public enum StairDirection { Both, BottomToTop, TopToBottom }
public enum NavigationEdgeKind { Ground, Stair, Jump }
public sealed record NavigationEdge(GridCell From, GridCell To, double Cost, NavigationEdgeKind Kind, string? EvidenceId = null);
public sealed record NavigationCell(GridCell Cell, int Layer, float HeightMeters, float Coverage, ushort RawFlags);

/// <summary>
/// Evidenced, cardinal, contiguous bottom-to-top path including both landings.
/// Never derive this from nearby elevations. Source identifies verified cache/entity/manual evidence.
/// </summary>
public sealed record StairConnection(string Id, IReadOnlyList<GridCell> BottomToTopPath,
    StairDirection Direction, string Source);

/// <summary>Exact occupied cells from a verified building/tree/object source; no guessed bounds.</summary>
public sealed record StaticObstacleFootprint(string Id, IReadOnlyList<GridCell> Cells, string Source);

public sealed record NavigationBuildOptions
{
    // Deliberately stricter than the visualization fuser's 0.35 threshold.
    public float MinimumCoverage { get; init; } = 0.75f;
    public float MaximumGroundHeightDeltaMeters { get; init; } = 0.20f;
    public float MaximumJumpMeters { get; init; } = NavigationTopology.MaximumJumpMeters;
    /// <summary>
    /// When enabled, admits NVDB-evidenced walkable shallow shoals
    /// (BTID SeaCatchingArea, TerrainGrid == 1, !InlandWater) with a gentle soft cost (0.25 -> edge cost 1.25).
    /// </summary>
    public bool[,]? WalkableShallowShoals { get; init; }
    public IReadOnlyList<StairConnection> Stairs { get; init; } = Array.Empty<StairConnection>();
    public IReadOnlyList<StaticObstacleFootprint> Obstacles { get; init; } = Array.Empty<StaticObstacleFootprint>();
}

/// <summary>
/// Immutable conservative 2.5D topology retaining raw height/flags/coverage, including unknowns.
/// Fused TerrainModel interpolates buildings/unknowns; it is never sufficient walking evidence.
/// No diagonal/corner cutting, generic cross-layer edges, or undocumented flag interpretation.
/// </summary>
public sealed class NavigationTopology
{
    private readonly Dictionary<GridCell, NavigationCell> _cells = new();
    private readonly Dictionary<GridCell, List<NavigationEdge>> _edges = new();
    private readonly HashSet<GridCell> _protected = new();
    private readonly List<StairConnection> _stairs = new();
    private readonly List<StaticObstacleFootprint> _obstacles = new();
    private readonly float[,] _height;
    private readonly float[,] _coverage;
    private readonly ushort[,] _flags;
    private readonly float[,] _softCosts;
    private static readonly (int Col, int Row)[] Directions = [(0, -1), (1, 0), (0, 1), (-1, 0)];

    public NavigationScope Scope { get; }
    // Experimental one-tier limit, in meters. A candidate still needs a live jump prompt.
    public const float MaximumJumpMeters = .62f;
    public const float MinimumJumpMeters = .20f;
    public const double JumpPenalty = 5;
    public int Rows => Scope.Grid.Height;
    public int Cols => Scope.Grid.Width;
    public int WalkableCellCount => _cells.Count;
    public int ProtectedCellCount => _protected.Count;
    public IReadOnlyList<StairConnection> Stairs => _stairs.AsReadOnly();
    public IReadOnlyList<StaticObstacleFootprint> Obstacles => _obstacles.AsReadOnly();
    public bool Contains(GridCell cell) => (uint)cell.Col < (uint)Cols && (uint)cell.Row < (uint)Rows;
    public float GetSoftCost(GridCell cell) => Contains(cell) ? _softCosts[cell.Row, cell.Col] : throw new ArgumentOutOfRangeException(nameof(cell));
    public bool IsWalkable(GridCell cell) => _cells.ContainsKey(cell);
    public bool IsStairProtected(GridCell cell) => _protected.Contains(cell);
    public NavigationCell? GetCell(GridCell cell) => _cells.GetValueOrDefault(cell);
    public IEnumerable<NavigationEdge> GetEdges(GridCell cell) => _edges.TryGetValue(cell, out var edges)
        ? edges.AsReadOnly() : Array.Empty<NavigationEdge>();

    public (float HeightMeters, float Coverage, ushort Flags) GetRawEvidence(GridCell cell)
    {
        if (!Contains(cell)) throw new ArgumentOutOfRangeException(nameof(cell));
        return (_height[cell.Row, cell.Col], _coverage[cell.Row, cell.Col], _flags[cell.Row, cell.Col]);
    }

    private NavigationTopology(NavigationScope scope, NavGrid nav, RichCachePerception? perception)
    {
        Scope = scope;
        _height = (float[,])nav.Height.Clone();
        _coverage = (float[,])nav.Coverage.Clone();
        _flags = (ushort[,])nav.Flags.Clone();
        _softCosts = perception is null ? new float[Rows, Cols] : (float[,])perception.SoftCosts.Clone();
        if (_softCosts.GetLength(0) != Rows || _softCosts.GetLength(1) != Cols)
            throw new ArgumentException("Soft-cost raster dimensions differ.");
        foreach (float cost in _softCosts)
            if (!float.IsFinite(cost) || cost < 0) throw new ArgumentException("Soft costs must be finite and nonnegative.");
    }

    public static NavigationTopology Build(TerrainModel model, NavGrid nav, NavigationScope scope,
        NavigationBuildOptions? options = null, RichCachePerception? perception = null, bool enableStepJumps = false)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(nav);
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        options ??= new NavigationBuildOptions();
        if (!float.IsFinite(options.MinimumCoverage) || options.MinimumCoverage <= 0 || options.MinimumCoverage > 1 ||
            !float.IsFinite(options.MaximumGroundHeightDeltaMeters) || options.MaximumGroundHeightDeltaMeters < 0 ||
            !float.IsFinite(options.MaximumJumpMeters) || options.MaximumJumpMeters <= MinimumJumpMeters)
            throw new ArgumentOutOfRangeException(nameof(options));
        ArgumentNullException.ThrowIfNull(options.Stairs);
        ArgumentNullException.ThrowIfNull(options.Obstacles);
        int rows = scope.Grid.Height, cols = scope.Grid.Width;
        if (model.Rows != rows || model.Cols != cols) throw new ArgumentException("Terrain/grid dimensions differ.");
        foreach (Array grid in new Array[] { model.TerrainGrid, model.ElevationGrid, model.CliffMaskGrid,
                     model.WalkableGrid, nav.Height, nav.Coverage, nav.Flags })
            if (grid.Rank != 2 || grid.GetLength(0) != rows || grid.GetLength(1) != cols)
                throw new ArgumentException("Terrain/nav raster dimensions differ.");

        if (nav.Surface1Coverage is { } secondSurface &&
            (secondSurface.GetLength(0) != rows || secondSurface.GetLength(1) != cols))
            throw new ArgumentException("Second-surface raster dimensions differ.");
        if (perception is not null)
            foreach (Array grid in new Array[] { perception.InlandWater, perception.HardColliders,
                         perception.Flowers, perception.SoftBuffers, perception.FurniturePriors, perception.SoftCosts })
                if (grid.GetLength(0) != rows || grid.GetLength(1) != cols)
                    throw new ArgumentException("Perception raster dimensions differ.");

        var topology = new NavigationTopology(scope, nav, perception);
        var occupied = new HashSet<GridCell>();
        foreach (var obstacle in options.Obstacles)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(obstacle.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(obstacle.Source);
            ArgumentNullException.ThrowIfNull(obstacle.Cells);
            if (obstacle.Cells.Count == 0) throw new ArgumentException("Obstacle footprint is empty.");
            foreach (var cell in obstacle.Cells)
            {
                if (!topology.Contains(cell)) throw new ArgumentException($"Obstacle {obstacle.Id} is out of grid.");
                occupied.Add(cell);
            }
            topology._obstacles.Add(obstacle with { Cells = Array.AsReadOnly(obstacle.Cells.ToArray()) });
        }
        bool HasRawEvidence(GridCell cell) => topology.Contains(cell) &&
            float.IsFinite(topology._height[cell.Row, cell.Col]) &&
            float.IsFinite(topology._coverage[cell.Row, cell.Col]) &&
            topology._coverage[cell.Row, cell.Col] >= options.MinimumCoverage &&
            topology._coverage[cell.Row, cell.Col] <= 1;
        bool IsShallowShoal(GridCell cell) =>
            options.WalkableShallowShoals is { } shoal &&
            shoal.GetLength(0) == rows && shoal.GetLength(1) == cols &&
            shoal[cell.Row, cell.Col] &&
            HasRawEvidence(cell) && !occupied.Contains(cell) &&
            perception?.InlandWater[cell.Row, cell.Col] != true &&
            perception?.HardColliders[cell.Row, cell.Col] != true &&
            model.CliffMaskGrid[cell.Row, cell.Col] == 0;
        bool IsGround(GridCell cell) =>
            (HasRawEvidence(cell) && !occupied.Contains(cell) &&
             perception?.InlandWater[cell.Row, cell.Col] != true &&
             perception?.HardColliders[cell.Row, cell.Col] != true &&
             model.WalkableGrid[cell.Row, cell.Col] == 1 && model.CliffMaskGrid[cell.Row, cell.Col] == 0 &&
             model.TerrainGrid[cell.Row, cell.Col] is 2 or 3 or 4)
            || IsShallowShoal(cell);
        void AddCell(GridCell cell)
        {
            float h = topology._height[cell.Row, cell.Col];
            // Quantize all 9 Petit Planet elevation tiers (0.6m step) without clamping tiers >= 3.
            int layer = h < 0.30f ? 0 : (int)Math.Floor((h + 0.30f) / 0.60f);
            topology._cells.TryAdd(cell, new NavigationCell(cell, layer, h,
                topology._coverage[cell.Row, cell.Col], topology._flags[cell.Row, cell.Col]));
            // SDD §6.3: walkable coastal shallow shoals carry soft cost 0.25 (total step cost 1.25)
            // so routes prefer firm beach on long crossings while keeping shoal stops reachable.
            if (IsShallowShoal(cell) && topology._softCosts[cell.Row, cell.Col] < 0.25f)
                topology._softCosts[cell.Row, cell.Col] = 0.25f;
        }
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                var cell = new GridCell(c, r);
                if (IsGround(cell)) AddCell(cell);
            }

        var stairInteriors = new HashSet<GridCell>();
        var stairIds = new HashSet<string>(StringComparer.Ordinal);
        var stairPaths = new List<(StairConnection Stair, GridCell[] Path)>();
        foreach (var stair in options.Stairs)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(stair.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(stair.Source);
            ArgumentNullException.ThrowIfNull(stair.BottomToTopPath);
            if (!stairIds.Add(stair.Id) || !Enum.IsDefined(stair.Direction))
                throw new ArgumentException("Duplicate stair ID or invalid direction.");
            GridCell[] path = stair.BottomToTopPath.ToArray();
            if (path.Length < 2 || path.Distinct().Count() != path.Length ||
                !IsGround(path[0]) || !IsGround(path[^1]))
                throw new ArgumentException($"Stair {stair.Id} needs distinct, walkable landings.");
            for (int i = 0; i < path.Length; i++)
            {
                var cell = path[i];
                // Explicit stairs may admit cliff faces, never unknown, water or occupied cells.
                if (!HasRawEvidence(cell) || occupied.Contains(cell) ||
                    perception?.InlandWater[cell.Row, cell.Col] == true ||
                    perception?.HardColliders[cell.Row, cell.Col] == true ||
                    model.TerrainGrid[cell.Row, cell.Col] is not (2 or 3 or 4 or 5) ||
                    (i > 0 && cell.ManhattanDistance(path[i - 1]) != 1))
                    throw new ArgumentException($"Stair {stair.Id} has invalid or unobserved path cells.");
                if (i > 0 && i < path.Length - 1 && !stairInteriors.Add(cell))
                    throw new ArgumentException("Stair interiors must not overlap.");
                AddCell(cell);
            }
            if (topology._height[path[^1].Row, path[^1].Col] <= topology._height[path[0].Row, path[0].Col] ||
                topology._cells[path[^1]].Layer == topology._cells[path[0]].Layer)
                throw new ArgumentException($"Stair {stair.Id} must go bottom-to-top across layers.");
            stairPaths.Add((stair, path));
            topology._stairs.Add(stair with { BottomToTopPath = Array.AsReadOnly(path) });
        }
        foreach (var (_, path) in stairPaths)
            if (stairInteriors.Contains(path[0]) || stairInteriors.Contains(path[^1]))
                throw new ArgumentException("Stair landings must not be another stair interior.");

        bool ClearLanding(GridCell p)
        {
            if (!IsGround(p) || stairInteriors.Contains(p) ||
                topology._coverage[p.Row, p.Col] < .75f ||
                nav.Surface1Coverage is not { } second || second[p.Row, p.Col] is not (>= .35f and <= 1f) ||
                perception?.InlandWater[p.Row, p.Col] == true ||
                perception?.HardColliders[p.Row, p.Col] == true ||
                perception?.Surface1Clearance?[p.Row, p.Col] == true ||
                perception?.BuildingPerimeter?[p.Row, p.Col] == true)
                return false;

            if (topology.GetSoftCost(p) < 1.5f) return true;

            // Soft-only costs (~OpenArea paving or 1-cell prop clearance rings) must not close
            // evidenced open corridors or paved terrace steps when both NVDB surfaces are clear.
            return topology._coverage[p.Row, p.Col] >= .90f &&
                second[p.Row, p.Col] >= .85f;
        }

        bool LevelSupport(GridCell p, int dx, int dy)
        {
            var back = new GridCell(p.Col + dx, p.Row + dy);
            return ClearLanding(back) && topology._cells[back].Layer == topology._cells[p].Layer &&
                Math.Abs(topology._height[back.Row, back.Col] - topology._height[p.Row, p.Col]) <= .10f;
        }

        // A terrace can be one walkable cell deep. Require full support to both sides
        // and a dry, partially covered apron behind it (at most half a step down). Never route on the apron.
        bool SeamSupport(GridCell p, int dx, int dy)
        {
            if (LevelSupport(p, dx, dy)) return true;
            var back = new GridCell(p.Col + dx, p.Row + dy);
            return IsStepSeam(back) && topology._coverage[back.Row, back.Col] >= .40f &&
                nav.Surface1Coverage?[back.Row, back.Col] is >= .25f and <= 1f &&
                perception?.BuildingPerimeter?[back.Row, back.Col] != true &&
                perception?.Surface1Clearance?[back.Row, back.Col] != true &&
                topology._height[p.Row, p.Col] - topology._height[back.Row, back.Col] is >= -.10f and <= .31f &&
                LevelSupport(p, dy, -dx) && LevelSupport(p, -dy, dx);
        }

        bool IsStepSeam(GridCell mid) => topology.Contains(mid) &&
            !topology._cells.ContainsKey(mid) && !occupied.Contains(mid) && !stairInteriors.Contains(mid) &&
            perception?.InlandWater[mid.Row, mid.Col] != true &&
            perception?.HardColliders[mid.Row, mid.Col] != true &&
            model.CliffMaskGrid[mid.Row, mid.Col] == 0 &&
            model.TerrainGrid[mid.Row, mid.Col] is 2 or 3 or 4 &&
            float.IsFinite(topology._coverage[mid.Row, mid.Col]) &&
            topology._coverage[mid.Row, mid.Col] >= 0.15f;

        foreach (var (cell, node) in topology._cells)
        {
            if (stairInteriors.Contains(cell)) continue;
            foreach (var (dc, dr) in Directions)
            {
                var next = new GridCell(cell.Col + dc, cell.Row + dr);
                if (stairInteriors.Contains(next)) continue;

                if (topology._cells.TryGetValue(next, out var other))
                {
                    float delta = Math.Abs(node.HeightMeters - other.HeightMeters);
                    if (node.Layer == other.Layer && delta <= options.MaximumGroundHeightDeltaMeters)
                        topology.AddEdge(cell, next, NavigationEdgeKind.Ground);
                    else if (enableStepJumps && delta > MinimumJumpMeters && delta <= options.MaximumJumpMeters &&
                             Math.Abs(node.Layer - other.Layer) <= 1 && ClearLanding(cell) && ClearLanding(next) &&
                             LevelSupport(cell, -dc, -dr) && LevelSupport(next, dc, dr))
                        topology.AddEdge(cell, next, NavigationEdgeKind.Jump, "NVDB dual-surface step candidate");
                }
                else if (enableStepJumps && IsStepSeam(next) && ClearLanding(cell) && SeamSupport(cell, -dc, -dr))
                {
                    // On cell-edge-aligned NVDB, a 0.6m vertical step face induces ~0.26m dual-sided agentRadius pullback,
                    // turning the 1-cell boundary seam into a partial-coverage gap (0.15 <= c0 < MinimumCoverage).
                    var landing = new GridCell(cell.Col + 2 * dc, cell.Row + 2 * dr);
                    if (!stairInteriors.Contains(landing) && topology._cells.TryGetValue(landing, out var far))
                    {
                        float delta = Math.Abs(node.HeightMeters - far.HeightMeters);
                        if (delta > MinimumJumpMeters && delta <= options.MaximumJumpMeters &&
                            Math.Abs(node.Layer - far.Layer) == 1 && ClearLanding(landing) &&
                            SeamSupport(landing, dc, dr))
                        {
                            topology.AddEdge(cell, landing, NavigationEdgeKind.Jump, "NVDB dual-surface seam step candidate");
                        }
                    }
                }
            }
        }
        foreach (var (stair, path) in stairPaths)
        {
            for (int i = 1; i < path.Length; i++)
            {
                if (stair.Direction != StairDirection.TopToBottom)
                    topology.AddEdge(path[i - 1], path[i], NavigationEdgeKind.Stair, stair.Id);
                if (stair.Direction != StairDirection.BottomToTop)
                    topology.AddEdge(path[i], path[i - 1], NavigationEdgeKind.Stair, stair.Id);
            }
            foreach (var landing in new[] { path[0], path[^1] })
                for (int dr = -1; dr <= 1; dr++)
                    for (int dc = -1; dc <= 1; dc++)
                    {
                        var cell = new GridCell(landing.Col + dc, landing.Row + dr);
                        if (topology.Contains(cell)) topology._protected.Add(cell);
                    }
            // Protect traversal too: inflation must never sever an evidenced staircase.
            foreach (var cell in path) topology._protected.Add(cell);
        }
        return topology;
    }

    private void AddEdge(GridCell from, GridCell to, NavigationEdgeKind kind, string? evidence = null)
    {
        if (!_edges.TryGetValue(from, out var edges)) _edges[from] = edges = new List<NavigationEdge>();
        int steps = from.ManhattanDistance(to);
        edges.Add(new NavigationEdge(from, to, steps + _softCosts[to.Row, to.Col] +
            (kind == NavigationEdgeKind.Jump ? JumpPenalty : 0), kind, evidence));
    }
}
