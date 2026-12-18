using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

/// <summary>
/// Dual-surface 5cm NVDB + BTID cache perception.
/// Cache priors are geometry evidence, not object identity. Area flags (flag=16 flowers, flag=8 buffers)
/// never imply hard collision; Surface_0 holes are hard colliders while Surface_1-only expansion is soft clearance.
/// </summary>
public sealed record RichCachePerception(
    bool[,] InlandWater,
    bool[,] HardColliders,
    bool[,] Flowers,
    bool[,] SoftBuffers,
    bool[,] FurniturePriors,
    float[,] SoftCosts)
{
    /// <summary>
    /// Walkable cells whose Surface_1 (r=0.20m) recedes significantly beyond Surface_0 (r=0.13m),
    /// representing pink soft-clearance buffer margins rather than red hard collision geometry.
    /// </summary>
    public bool[,]? Surface1Clearance { get; init; }

    /// <summary>
    /// 1-cell perimeter ring immediately surrounding large building footprints (>= 8 connected HardColliders cells).
    /// Buildings have roof overhangs and porch colliders that occlude the M-map arrow and trap movement,
    /// so planners enforce high avoidance cost here and reject jump landings on this ring.
    /// </summary>
    public bool[,]? BuildingPerimeter { get; init; }

    public static RichCachePerception Build(
        byte[,] ground,
        bool[,] fallbackWater,
        NavGrid nav,
        IReadOnlyDictionary<string, bool[,]> layers,
        UblkTerrainData? ublk = null,
        UblkTerrainData? roadUblk = null,
        bool[,]? waterfallSpouts = null)
    {
        int rows = ground.GetLength(0), cols = ground.GetLength(1);
        var water = (bool[,])fallbackWater.Clone();
        var hard = new bool[rows, cols];
        var surface1Clearance = new bool[rows, cols];
        var flowers = new bool[rows, cols];
        var buffers = new bool[rows, cols];
        var furniture = new bool[rows, cols];
        var costs = new float[rows, cols];

        layers.TryGetValue("Cliff", out var cliffLayer);
        layers.TryGetValue("OpenArea", out var openAreaLayer);
        var roadSource = roadUblk ?? ublk;

        // UBLK vertices sit on cell corners, half a cell from BTID centers. Require all
        // four corners before replacing fallback evidence; partial chunks retain fallback.
        if (ublk is not null)
        {
            var (ublkPools, _) = UblkTerrainParser.SeparateWaterAndWaterfalls(ublk);
            var waterCovered = ublk.WaterCovered ?? ublk.VertexCovered;
            for (int r = 0; r + 1 < rows; r++)
            {
                for (int c = 0; c + 1 < cols; c++)
                {
                    bool covered = true, wet = false;
                    for (int dy = 0; dy <= 1; dy++)
                    {
                        for (int dx = 0; dx <= 1; dx++)
                        {
                            covered &= waterCovered[r + dy, c + dx];
                            wet |= ublkPools[r + dy, c + dx];
                        }
                    }
                    if (covered && ground[r, c] == GameCacheTerrainFuser.ZoneGrass)
                        water[r, c] = wet;
                }
            }
        }

        bool IsCliff(int r, int c) => cliffLayer is not null && cliffLayer[r, c];
        bool IsOpenArea(int r, int c) => openAreaLayer is not null && openAreaLayer[r, c];

        bool FlatInterior(int r, int c)
        {
            if (ground[r, c] != GameCacheTerrainFuser.ZoneGrass || water[r, c]) return false;
            float low = float.PositiveInfinity, high = float.NegativeInfinity;
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int y = r + dy, x = c + dx;
                    if ((uint)y >= (uint)rows || (uint)x >= (uint)cols) continue;
                    if (Math.Abs(dy) <= 1 && Math.Abs(dx) <= 1 &&
                        (water[y, x] || IsCliff(y, x)))
                        return false;
                    float h = nav.Height[y, x];
                    if (float.IsFinite(h))
                    {
                        low = Math.Min(low, h);
                        high = Math.Max(high, h);
                    }
                }
            }
            return high - low <= 0.20f;
        }

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (ground[r, c] != GameCacheTerrainFuser.ZoneGrass || water[r, c] || IsCliff(r, c) ||
                    (waterfallSpouts is not null && waterfallSpouts[r, c]))
                    continue;

                float c0 = nav.Coverage[r, c];
                float c1 = nav.Surface1Coverage?[r, c] ?? c0;

                // Native 5cm Surface_0 holes catch sub-cell trunks missed by the old 0.35 cutoff.
                // Surface_1 expands clearance around these; a Surface_1-only hole is a soft margin, never a hard wall.
                bool fullHole = !float.IsFinite(nav.Height[r, c]) || c0 < 0.35f;
                bool subcellHole = false;
                bool subcellMargin = false;
                if (nav.SubcellColliderMap is { } sub && nav.SubcellScale > 0)
                {
                    int sr0 = r * nav.SubcellScale;
                    int sc0 = c * nav.SubcellScale;
                    for (int dy = 0; dy < nav.SubcellScale; dy++)
                    {
                        for (int dx = 0; dx < nav.SubcellScale; dx++)
                        {
                            byte code = sub[sr0 + dy, sc0 + dx];
                            if (code == 2) subcellHole = true;
                            else if (code == 1) subcellMargin = true;
                        }
                    }
                }

                bool cutout = (c0 < 0.95f || subcellHole) && c1 <= c0 + 0.02f;
                bool flatInterior = FlatInterior(r, c);

                // A modal flower tile (flag=16) can inherit a partial edge cutout from its neighbor.
                // Keep flowers passable unless the cell is a genuine full hole.
                bool flower = nav.Flags[r, c] == 16 && !fullHole;
                hard[r, c] = !flower && flatInterior && (fullHole || cutout);
                flowers[r, c] = flower;
                buffers[r, c] = nav.Flags[r, c] == 8 && !hard[r, c] && !fullHole;

                bool paved = roadSource is not null && roadSource.CellCovered[r, c] && roadSource.CellRoad[r, c] != 0;
                furniture[r, c] = flatInterior && !hard[r, c] && !flowers[r, c] &&
                    !IsOpenArea(r, c) && !paved;

                costs[r, c] = furniture[r, c] ? 6f : buffers[r, c] ? 0.15f : 0f;

                if (!hard[r, c] && !flower && c0 >= 0.95f && (c0 - c1 >= 0.06f || subcellMargin))
                {
                    surface1Clearance[r, c] = true;
                    costs[r, c] = Math.Max(costs[r, c], 1.5f);
                }
            }
        }

        // A soft one-cell clearance discourages approximate steering from scraping props.
        // This does not inflate hard footprints or close narrow evidenced corridors.
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!hard[r, c] && !furniture[r, c]) continue;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int y = r + dy, x = c + dx;
                        if ((uint)y < (uint)rows && (uint)x < (uint)cols && !hard[y, x] && !flowers[y, x])
                            costs[y, x] = Math.Max(costs[y, x], 1.5f);
                    }
                }
            }
        }

        // Building exclusion buffer: large connected HardColliders clusters (>= 8 cells) represent houses/buildings
        // whose roof eaves occlude the M-map orange arrow and whose porch/walls must never be grazed by patrol routes.
        // Assign a strong 1-cell no-graze ring (cost=24) + 2-cell outer shoulder (cost=5) while preserving walkability
        // so a player starting near their front door can still escape cleanly away from the building.
        var buildingPerimeter = new bool[rows, cols];
        var visitedHard = new bool[rows, cols];
        var queue = new Queue<(int R, int C)>();
        var component = new List<(int R, int C)>();
        ReadOnlySpan<(int Dr, int Dc)> dirs = [(-1, 0), (1, 0), (0, -1), (0, 1)];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!hard[r, c] || visitedHard[r, c]) continue;
                component.Clear();
                visitedHard[r, c] = true;
                queue.Enqueue((r, c));
                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    component.Add(cur);
                    foreach (var (dr, dc) in dirs)
                    {
                        int nr = cur.R + dr, nc = cur.C + dc;
                        if ((uint)nr < (uint)rows && (uint)nc < (uint)cols && hard[nr, nc] && !visitedHard[nr, nc])
                        {
                            visitedHard[nr, nc] = true;
                            queue.Enqueue((nr, nc));
                        }
                    }
                }

                if (component.Count < 8) continue;

                foreach (var (br, bc) in component)
                {
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            int y = br + dy, x = bc + dx;
                            if ((uint)y >= (uint)rows || (uint)x >= (uint)cols || hard[y, x]) continue;
                            int cheb = Math.Max(Math.Abs(dy), Math.Abs(dx));
                            if (cheb == 1)
                            {
                                buildingPerimeter[y, x] = true;
                                costs[y, x] = Math.Max(costs[y, x], 24.0f);
                            }
                            else if (cheb == 2 && !flowers[y, x])
                            {
                                costs[y, x] = Math.Max(costs[y, x], 5.0f);
                            }
                        }
                    }
                }
            }
        }

        return new RichCachePerception(water, hard, flowers, buffers, furniture, costs)
        {
            Surface1Clearance = surface1Clearance,
            BuildingPerimeter = buildingPerimeter,
        };
    }
}
