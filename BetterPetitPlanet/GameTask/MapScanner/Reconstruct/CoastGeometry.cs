using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

public sealed record CoastGeometry(bool[,] Ocean, IReadOnlySet<GridCell> DockMask, bool[,]? ShallowShoal = null)
{
    public bool IsShallowShoal(GridCell cell) =>
        ShallowShoal is not null &&
        (uint)cell.Row < (uint)ShallowShoal.GetLength(0) &&
        (uint)cell.Col < (uint)ShallowShoal.GetLength(1) &&
        ShallowShoal[cell.Row, cell.Col];

    // A raised connected NVDB surface over exterior water is a deck prior, not an object ID.
    // Include its beach ramp and a clearance margin on every side.
    // Walkable shallow shoals (BTID SeaCatchingArea backed by NVDB Surface_0 navmesh, TerrainGrid == 1)
    // remain traversable out to the deep-ocean drop-off where sea fish actually spawn.
    public static CoastGeometry Extract(TerrainModel terrain, NavGrid nav, RichCachePerception perception, double metersPerCell)
    {
        int rows = terrain.Rows, cols = terrain.Cols;
        var shallowShoal = new bool[rows, cols];
        var ocean = new bool[rows, cols];
        var exteriorWater = new bool[rows, cols];
        var queue = new Queue<GridCell>();
        bool Inside(GridCell p) => (uint)p.Row < rows && (uint)p.Col < cols;
        IEnumerable<GridCell> Neighbors(GridCell p)
        {
            yield return new(p.Col - 1, p.Row);
            yield return new(p.Col + 1, p.Row);
            yield return new(p.Col, p.Row - 1);
            yield return new(p.Col, p.Row + 1);
        }

        // Flood exterior water (includes both SeaCatchingArea and regular beach wading water)
        // from map borders first so interior tg==0 gaps are never treated as coastal shoals.
        void FloodExterior(GridCell p)
        {
            int x = p.Col, y = p.Row;
            if (!Inside(p) || exteriorWater[y, x] || terrain.TerrainGrid[y, x] > 1 || perception.InlandWater[y, x]) return;
            exteriorWater[y, x] = true;
            queue.Enqueue(p);
        }
        for (int x = 0; x < cols; x++) { FloodExterior(new(x, 0)); FloodExterior(new(x, rows - 1)); }
        for (int y = 0; y < rows; y++) { FloodExterior(new(0, y)); FloodExterior(new(cols - 1, y)); }
        while (queue.TryDequeue(out var wet))
            foreach (var p in Neighbors(wet)) FloodExterior(p);

        // Mark walkable coastal shallow shoals across exterior coastal water:
        // - BTID SeaCatchingArea (TerrainGrid == 1) with clear NVDB Surface_0 & Surface_1 navmesh, OR
        // - Non-SeaCatching beach wading water (TerrainGrid == 0) backed by explicit dual-surface NVDB
        //   navmesh (Surface1Coverage >= 0.55 and Flags != 0).
        // Checking Surface1Coverage >= 0.55 gives every submerged reef rock automatic clearance so routes never graze rocks.
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < cols; x++)
            {
                bool isSeaCatching = terrain.TerrainGrid[y, x] == 1 &&
                    (nav.Surface1Coverage is null || nav.Surface1Coverage[y, x] >= 0.55f);
                bool isWadingWater = terrain.TerrainGrid[y, x] == 0 &&
                    nav.Surface1Coverage is not null &&
                    nav.Surface1Coverage[y, x] >= 0.55f &&
                    nav.Flags[y, x] != 0;
                if (exteriorWater[y, x] &&
                    (isSeaCatching || isWadingWater) &&
                    !perception.InlandWater[y, x] &&
                    !perception.HardColliders[y, x] &&
                    float.IsFinite(nav.Height[y, x]) &&
                    nav.Coverage[y, x] >= 0.75f &&
                    nav.Height[y, x] <= 0.02f)
                {
                    shallowShoal[y, x] = true;
                }
            }
        }

        // Flood TRUE DEEP OCEAN from map borders, stopping at both dry beaches AND walkable shallow shoals!
        // Thus Ocean[,] marks the deep fish-spawning water beyond the wading reef edge.
        void FloodDeepOcean(GridCell p)
        {
            int x = p.Col, y = p.Row;
            if (!Inside(p) || ocean[y, x] || terrain.TerrainGrid[y, x] > 1 ||
                perception.InlandWater[y, x] || shallowShoal[y, x]) return;
            ocean[y, x] = true;
            queue.Enqueue(p);
        }
        for (int x = 0; x < cols; x++) { FloodDeepOcean(new(x, 0)); FloodDeepOcean(new(x, rows - 1)); }
        for (int y = 0; y < rows; y++) { FloodDeepOcean(new(0, y)); FloodDeepOcean(new(cols - 1, y)); }
        while (queue.TryDequeue(out var wet))
            foreach (var p in Neighbors(wet)) FloodDeepOcean(p);

        var raised = new HashSet<GridCell>();
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < cols; x++)
                if ((exteriorWater[y, x] || terrain.TerrainGrid[y, x] == 2) && nav.Coverage[y, x] >= .35f &&
                    float.IsFinite(nav.Height[y, x]) && nav.Height[y, x] > .02f)
                    raised.Add(new(x, y));

        var mask = new HashSet<GridCell>();
        int radius = (int)Math.Ceiling(1.8 / metersPerCell);
        while (raised.Count != 0)
        {
            var component = new List<GridCell> { raised.First() };
            raised.Remove(component[0]);
            for (int i = 0; i < component.Count; i++)
                foreach (var p in Neighbors(component[i]))
                    if (raised.Remove(p)) component.Add(p);
            if (component.Count(p => exteriorWater[p.Row, p.Col] && nav.Height[p.Row, p.Col] >= .1f)
                * metersPerCell * metersPerCell < 1.4) continue;
            foreach (var p in component)
                for (int dy = -radius; dy <= radius; dy++)
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        var cell = new GridCell(p.Col + dx, p.Row + dy);
                        if (Inside(cell)) mask.Add(cell);
                    }
        }

        // Remove DockMask cells from walkable shallow shoals so stops never appear under/beside the pier.
        foreach (var d in mask)
            shallowShoal[d.Row, d.Col] = false;

        return new(ocean, mask, shallowShoal);
    }
}
