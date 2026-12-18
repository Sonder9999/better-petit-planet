using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

public sealed record ShoreStand(GridCell Cell, GridCell Water)
{
    public GridCell Facing => new(Math.Sign(Water.Col - Cell.Col), Math.Sign(Water.Row - Cell.Row));
}

public sealed record WaterBody(int Id, IReadOnlyList<GridCell> Water, IReadOnlyList<ShoreStand> Stands);
public sealed record PondLeg(int BodyId, ShoreStand Stand, NavigationPathResult Path);

public static class PondPlanner
{
    // Diagonally touching wet pixels belong to the same body. Walking and facing stay cardinal.
    public static IReadOnlyList<WaterBody> Cluster(OfflineNavigationMap map)
    {
        var terrain = map.Topology;
        var perception = map.Perception ?? throw new ArgumentException("Fused water mask required.");
        var model = map.Terrain;
        var seen = new HashSet<GridCell>();
        var bodies = new List<WaterBody>();
        bool Wet(GridCell cell) => terrain.Contains(cell) && perception.InlandWater[cell.Row, cell.Col];

        bool IsClearBankRim(GridCell rim) => terrain.Contains(rim) &&
            !terrain.IsWalkable(rim) && !Wet(rim) &&
            !perception.HardColliders[rim.Row, rim.Col] &&
            (model is null || model.CliffMaskGrid[rim.Row, rim.Col] == 0);

        bool ClearStrict(GridCell stand)
        {
            if (!terrain.IsWalkable(stand) || Wet(stand) || terrain.IsStairProtected(stand) ||
                terrain.GetSoftCost(stand) >= 1.5f ||
                !terrain.GetEdges(stand).Any(e => e.Kind == NavigationEdgeKind.Ground)) return false;
            for (int y = stand.Row - 1; y <= stand.Row + 1; y++)
                for (int x = stand.Col - 1; x <= stand.Col + 1; x++)
                    if (!terrain.Contains(new(x, y)) || perception.HardColliders[y, x] ||
                        perception.FurniturePriors[y, x] || terrain.GetSoftCost(new(x, y)) >= 6) return false;
            return true;
        }

        for (int r = 0; r < terrain.Rows; r++)
            for (int c = 0; c < terrain.Cols; c++)
            {
                var seed = new GridCell(c, r);
                if (!Wet(seed) || !seen.Add(seed)) continue;
                var water = new List<GridCell> { seed };
                var strictStands = new List<ShoreStand>();
                var apronStands = new List<ShoreStand>();
                var seenStrict = new HashSet<GridCell>();
                var seenApron = new HashSet<GridCell>();

                bool MatchesWaterElevation(GridCell candidate, GridCell targetWater)
                {
                    if (terrain.GetCell(candidate) is not { } standNode) return false;
                    float waterH = terrain.GetRawEvidence(targetWater).HeightMeters;
                    // On Petit Planet, pond beds sit ~0.56m below bank level; a +0.6m waterfall ledge
                    // sits ~1.16m above the bed and is too high for a bank stop.
                    if (float.IsFinite(waterH) && standNode.HeightMeters - waterH > 0.85f)
                        return false;
                    return true;
                }

                void TryAddStand(GridCell candidate, GridCell targetWater)
                {
                    if (!MatchesWaterElevation(candidate, targetWater)) return;
                    if (ClearStrict(candidate))
                    {
                        if (seenStrict.Add(candidate)) strictStands.Add(new(candidate, targetWater));
                    }
                    else if (ClearPavedApron(map, candidate))
                    {
                        if (seenApron.Add(candidate)) apronStands.Add(new(candidate, targetWater));
                    }
                }

                for (int i = 0; i < water.Count; i++)
                {
                    var cell = water[i];
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            var next = new GridCell(cell.Col + dx, cell.Row + dy);
                            if (Wet(next))
                            {
                                if (seen.Add(next)) water.Add(next);
                            }
                            else if (cell.ManhattanDistance(next) == 1)
                            {
                                if (terrain.IsWalkable(next))
                                {
                                    TryAddStand(next, cell);
                                }
                                else if (IsClearBankRim(next))
                                {
                                    // Sloped RiverBank cell (0.6m rim) sits between water and walkable dry ground;
                                    // check the dry stand one cell beyond that rim.
                                    var outer = new GridCell(next.Col + dx, next.Row + dy);
                                    if (terrain.Contains(outer) && terrain.IsWalkable(outer))
                                        TryAddStand(outer, cell);
                                }
                            }
                        }
                }
                // Reject any standpoints sitting on a higher terrace/waterfall ledge above the pond's true bank tier.
                float minStandH = float.PositiveInfinity;
                foreach (var s in strictStands)
                    minStandH = Math.Min(minStandH, terrain.GetCell(s.Cell)!.HeightMeters);
                foreach (var s in apronStands)
                    minStandH = Math.Min(minStandH, terrain.GetCell(s.Cell)!.HeightMeters);
                if (float.IsFinite(minStandH))
                {
                    strictStands.RemoveAll(s => terrain.GetCell(s.Cell)!.HeightMeters > minStandH + 0.25f);
                    apronStands.RemoveAll(s => terrain.GetCell(s.Cell)!.HeightMeters > minStandH + 0.25f);
                }

                var chosen = strictStands.Count > 0 ? strictStands : apronStands;
                bodies.Add(new(bodies.Count + 1, water, chosen));
            }
        return bodies;
    }

    // Missing road IDs can give flat paving the same soft penalty as furniture.
    internal static bool ClearPavedApron(OfflineNavigationMap map, GridCell stand)
    {
        var terrain = map.Topology;
        if (map.Perception is not { } mask || !terrain.IsWalkable(stand) || mask.InlandWater[stand.Row, stand.Col] ||
            terrain.IsStairProtected(stand) || !terrain.GetEdges(stand).Any(e => e.Kind == NavigationEdgeKind.Ground) ||
            terrain.GetRawEvidence(stand).Coverage < .90f || map.Surface1Coverage?[stand.Row, stand.Col] < .85f) return false;
        for (int y = stand.Row - 1; y <= stand.Row + 1; y++)
            for (int x = stand.Col - 1; x <= stand.Col + 1; x++)
                if (!terrain.Contains(new(x, y)) || mask.HardColliders[y, x]) return false;
        return true;
    }

    // Validate the complete itinerary before moving. A closer shore must not shorten a pinned leg.
    public static IReadOnlyList<PondLeg> OrderedTour(NavigationPlanner planner, GridCell start,
        IReadOnlyList<WaterBody> bodies, IReadOnlyList<GridCell> stops, CancellationToken ct = default)
    {
        var legs = new List<PondLeg>();
        var visited = new HashSet<int>();
        foreach (var stop in stops)
        {
            var body = bodies.SingleOrDefault(b => b.Stands.Any(s => s.Cell == stop));
            if (body == null || !visited.Add(body.Id) || stop == start) return Array.Empty<PondLeg>();
            var path = planner.FindPath(start, stop, ct);
            if (!path.Success) return Array.Empty<PondLeg>();
            legs.Add(new(body.Id, body.Stands.First(s => s.Cell == stop), path));
            start = stop;
        }
        return legs;
    }

    // When already on a shore, visit the other bodies first and return to this one.
    // Keep the offline shortest-tour and single-destination semantics unchanged.
    public static IReadOnlyList<PondLeg> RoundTrip(NavigationPlanner planner, GridCell start,
        IReadOnlyList<WaterBody> bodies, CancellationToken ct = default)
    {
        if (bodies.Count < 2) return Array.Empty<PondLeg>();
        var home = bodies.FirstOrDefault(b => b.Stands.Any(s => s.Cell == start));
        if (home is null) return Tour(planner, start, bodies, bodies.Count, ct);
        var away = Tour(planner, start, bodies.Where(b => b.Id != home.Id), bodies.Count - 1, ct);
        if (away.Count != bodies.Count - 1) return away;
        return away.Concat(Tour(planner, away[^1].Stand.Cell, [home], 1, ct)).ToArray();
    }

    // Greedy by actual reachable cost, with a Manhattan lower bound to skip unnecessary A* calls.
    public static IReadOnlyList<PondLeg> Tour(NavigationPlanner planner, GridCell start,
        IEnumerable<WaterBody> bodies, int count, CancellationToken ct = default)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        var pending = bodies.ToDictionary(b => b.Id);
        var legs = new List<PondLeg>();
        while (legs.Count < count)
        {
            ct.ThrowIfCancellationRequested();
            PondLeg? best = null;
            foreach (var (id, stand) in pending.Values.SelectMany(b => b.Stands.Select(s => (b.Id, s)))
                         .OrderBy(x => start.ManhattanDistance(x.s.Cell)))
            {
                if (best != null && start.ManhattanDistance(stand.Cell) >= best.Path.Cost) break;
                var path = planner.FindPath(start, stand.Cell, ct);
                if (path.Success && (best is null || path.Cost < best.Path.Cost)) best = new(id, stand, path);
            }
            if (best is null) break;
            legs.Add(best);
            pending.Remove(best.BodyId);
            start = best.Stand.Cell;
        }
        return legs;
    }
}
