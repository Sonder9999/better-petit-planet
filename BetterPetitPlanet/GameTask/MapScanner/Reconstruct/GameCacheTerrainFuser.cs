using System;
using System.Collections.Generic;
using System.IO;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

public sealed record GameCacheFusionResult(
    TerrainModel Model,
    GameCacheSnapshot Snapshot,
    WorldGrid Grid,
    NavGrid Nav,
    IReadOnlyDictionary<string, bool[,]> Layers,
    byte[,] CoastGround,
    bool[,] InlandWaterMask,
    int[,] WaterElevationGrid,
    int[,] LandElevationGrid,
    string Uid,
    string NavmeshName,
    int BeachCells,
    int FishingCells,
    int InlandWaterCells,
    int CliffCells,
    int FarmlandCells,
    int GrassCells,
    UblkTerrainData? Ublk = null,
    bool[,]? WaterfallSpoutMask = null,
    byte[,]? RoadGrid = null,
    bool[,]? PhysicalColliderMask = null,
    bool[,]? PassableFlowerMask = null,
    bool[,]? FlowerBufferMask = null,
    int PhysicalColliderCells = 0,
    int PassableFlowerCells = 0,
    int RoadCells = 0);

/// <summary>
/// Fuses read-only BTID (BlockTerrainInfo) and NVDB (Navmesh) game cache data
/// into an exact, snow/shadow-immune 2.5D TerrainModel (aligned to the 208x192 13x12 island grid),
/// preserving all inland water bodies (RiverBank enclosed holes + waterfall drop beds + Fishing spawns)
/// and exact multi-tier land &amp; water elevations (0..9, 0.6m per tier).
/// </summary>
public static class GameCacheTerrainFuser
{
    public const byte ZoneSea = 0;
    public const byte ZoneBeach = 1;
    public const byte ZoneGrass = 2;

    private const double MetersPerTier = 0.6;
    private const float SubmergedWaterfallBedMeters = -0.35f;

    public static byte[,] ComputeCoastGround(NavGrid nav, IReadOnlyDictionary<string, bool[,]> layers)
    {
        int rows = nav.Height.GetLength(0);
        int cols = nav.Height.GetLength(1);

        var catching = GetLayerOrEmpty(layers, "SeaCatchingArea", rows, cols);
        var rawBeach = GetLayerOrEmpty(layers, "Beach", rows, cols);
        var openArea = GetLayerOrEmpty(layers, "OpenArea", rows, cols);
        var riverBank = GetLayerOrEmpty(layers, "RiverBank", rows, cols);
        var cliff = GetLayerOrEmpty(layers, "Cliff", rows, cols);
        var farmland = GetLayerOrEmpty(layers, "Farmland", rows, cols);
        var fishing = GetLayerOrEmpty(layers, "Fishing", rows, cols);

        var beach = new bool[rows, cols];
        var coast = new bool[rows, cols];
        var landEvidence = new bool[rows, cols];
        var land = new bool[rows, cols];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                float h = nav.Height[r, c];
                bool submergedCatching = catching[r, c] && !float.IsNaN(h) && h < -0.22f;
                beach[r, c] = rawBeach[r, c] && !submergedCatching;
                coast[r, c] = beach[r, c] || catching[r, c];

                bool aboveShore = nav.Coverage[r, c] >= 0.35f && !float.IsNaN(h) && h >= -0.05f;
                bool ev = (openArea[r, c] || riverBank[r, c] || cliff[r, c] || farmland[r, c] || fishing[r, c]) && !coast[r, c];
                landEvidence[r, c] = ev;
                land[r, c] = (aboveShore || ev) && !coast[r, c];
            }
        }

        // Morphological close on land to bridge narrow navmesh gaps
        using var landMat = BoolToMat(land);
        using var cross = Cv2.GetStructuringElement(MorphShapes.Cross, new Size(3, 3));
        using var closed = new Mat();
        Cv2.MorphologyEx(landMat, closed, MorphTypes.Close, cross);

        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                if (closed.Get<byte>(r, c) > 0 && !coast[r, c])
                    land[r, c] = true;

        // Keep only connected land components backed by BTID land evidence (drops detached dock decks)
        using var landMat2 = BoolToMat(land);
        using var labels = new Mat();
        Cv2.ConnectedComponents(landMat2, labels, PixelConnectivity.Connectivity4);
        var validLabels = new HashSet<int>();
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                if (landEvidence[r, c])
                {
                    int lbl = labels.Get<int>(r, c);
                    if (lbl > 0) validLabels.Add(lbl);
                }

        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                land[r, c] = land[r, c] && validLabels.Contains(labels.Get<int>(r, c));

        // Flood-fill outer sea to fill enclosed interior holes (buildings / river bed)
        using var padded = new Mat(rows + 2, cols + 2, MatType.CV_8UC1, Scalar.All(1));
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                padded.Set(r + 1, c + 1, land[r, c] ? (byte)0 : (byte)1);
        Cv2.FloodFill(padded, new Point(0, 0), Scalar.All(0), out _, Scalar.All(0), Scalar.All(0), FloodFillFlags.Link4);

        var ground = new byte[rows, cols];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (padded.Get<byte>(r + 1, c + 1) != 0 && !coast[r, c])
                    land[r, c] = true;

                if (beach[r, c]) ground[r, c] = ZoneBeach;
                else if (land[r, c]) ground[r, c] = ZoneGrass;
                else ground[r, c] = ZoneSea;
            }
        }
        return ground;
    }

    /// <summary>
    /// Reconstructs all inland water cells from BTID RiverBank enclosed holes,
    /// adjacent submerged waterfall drop beds (NVDB Y &lt;= -0.35m), and BTID Fishing cells.
    /// </summary>
    public static bool[,] DetectInlandWater(
        byte[,] ground,
        NavGrid nav,
        IReadOnlyDictionary<string, bool[,]> layers)
    {
        return DetectInlandWaterDetailed(ground, nav, layers, alignBtidWaterToVertexLattice: false).Water;
    }

    /// <summary>
    /// Separates BTID cell-lattice inland water (RiverBank holes + Fishing) from already vertex-aligned
    /// NVDB submerged waterfall drop beds (Y &lt;= -0.35m). When <paramref name="alignBtidWaterToVertexLattice"/>
    /// is true, only BTID cell-lattice water is expanded 2x2 onto PetitMaker's vertex lattice, preventing
    /// 2-cell waterfalls from erroneously expanding to 3 cells.
    /// </summary>
    public static (bool[,] Water, bool[,] WaterfallDropBeds) DetectInlandWaterDetailed(
        byte[,] ground,
        NavGrid nav,
        IReadOnlyDictionary<string, bool[,]> layers,
        bool alignBtidWaterToVertexLattice = false)
    {
        int rows = ground.GetLength(0);
        int cols = ground.GetLength(1);
        var riverBank = GetLayerOrEmpty(layers, "RiverBank", rows, cols);
        var openArea = GetLayerOrEmpty(layers, "OpenArea", rows, cols);
        var fishing = GetLayerOrEmpty(layers, "Fishing", rows, cols);

        // 1. Enclosed holes inside BTID RiverBank + BTID Fishing cells (both on BTID cell lattice)
        using var padded = new Mat(rows + 2, cols + 2, MatType.CV_8UC1, Scalar.All(1));
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                padded.Set(r + 1, c + 1, riverBank[r, c] ? (byte)0 : (byte)1);
        Cv2.FloodFill(padded, new Point(0, 0), Scalar.All(0), out _, Scalar.All(0), Scalar.All(0), FloodFillFlags.Link4);

        var btidWater = new bool[rows, cols];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (ground[r, c] != ZoneGrass) continue;
                if ((padded.Get<byte>(r + 1, c + 1) != 0 && !openArea[r, c]) || fishing[r, c])
                    btidWater[r, c] = true;
            }
        }

        // Expand ONLY BTID cell-lattice water to vertex lattice before merging vertex-aligned NVDB waterfalls
        bool[,] water = alignBtidWaterToVertexLattice
            ? ExpandBtidWaterToVertexLattice(btidWater, ground)
            : btidWater;

        // 2. Grow into directly adjacent submerged waterfall drop beds (NVDB Y <= -0.35m)
        //    NVDB is already rasterized on the target lattice, so do NOT apply 2x2 expansion to these cells.
        var waterfallDropBeds = new bool[rows, cols];
        using var waterMat = BoolToMat(water);
        using var cross3 = Cv2.GetStructuringElement(MorphShapes.Cross, new Size(3, 3));
        using var waterDil = new Mat();
        Cv2.Dilate(waterMat, waterDil, cross3);

        var submerged = new bool[rows, cols];
        bool anySubmerged = false;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                float h = nav.Height[r, c];
                if (ground[r, c] == ZoneGrass && !water[r, c] && !float.IsNaN(h) && h <= SubmergedWaterfallBedMeters)
                {
                    submerged[r, c] = true;
                    anySubmerged = true;
                }
            }
        }

        if (anySubmerged)
        {
            using var subMat = BoolToMat(submerged);
            using var subLabels = new Mat();
            Cv2.ConnectedComponents(subMat, subLabels, PixelConnectivity.Connectivity4);
            var validSub = new HashSet<int>();
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    if (submerged[r, c] && waterDil.Get<byte>(r, c) > 0)
                        validSub.Add(subLabels.Get<int>(r, c));

            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    if (submerged[r, c] && validSub.Contains(subLabels.Get<int>(r, c)))
                    {
                        water[r, c] = true;
                        waterfallDropBeds[r, c] = true;
                    }
        }

        return (water, waterfallDropBeds);
    }

    /// <summary>
    /// Expands BTID cell-lattice water cells (c, r) to their 4 corner vertices on PetitMaker's
    /// 5x5-per-chunk vertex lattice ((r, c), (r, c+1), (r+1, c), (r+1, c+1)), matching UBLK pond footprints.
    /// </summary>
    public static bool[,] ExpandBtidWaterToVertexLattice(bool[,] btidWater, byte[,] ground)
    {
        int rows = btidWater.GetLength(0);
        int cols = btidWater.GetLength(1);
        var expanded = new bool[rows, cols];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!btidWater[r, c]) continue;
                for (int dr = 0; dr <= 1; dr++)
                {
                    int nr = r + dr;
                    if ((uint)nr >= (uint)rows) continue;
                    for (int dc = 0; dc <= 1; dc++)
                    {
                        int nc = c + dc;
                        if ((uint)nc >= (uint)cols) continue;
                        if (ground[nr, nc] == ZoneGrass)
                            expanded[nr, nc] = true;
                    }
                }
            }
        }
        return expanded;
    }

    public static GameCacheFusionResult FuseToTerrainModel(
        GameCacheSnapshot snapshot,
        NavGrid nav,
        IReadOnlyDictionary<string, bool[,]> layers,
        int cellPx = 32,
        WorldGrid? grid = null,
        UblkTerrainData? ublk = null,
        bool alignBtidWaterToVertexLattice = false)
    {
        int rows = nav.Height.GetLength(0);
        int cols = nav.Height.GetLength(1);
        grid ??= new WorldGrid(Width: cols, Height: rows);

        var ground = ComputeCoastGround(nav, layers);
        var fishing = GetLayerOrEmpty(layers, "Fishing", rows, cols);
        var cliffLayer = GetLayerOrEmpty(layers, "Cliff", rows, cols);
        var farmlandLayer = GetLayerOrEmpty(layers, "Farmland", rows, cols);
        var catching = GetLayerOrEmpty(layers, "SeaCatchingArea", rows, cols);

        bool[,] inlandWater;
        bool[,] waterfallSpouts;
        int[,] landElev;
        int[,] waterElev;
        byte[,] roadGrid = ublk?.CellRoad ?? new byte[rows, cols];

        if (ublk is not null && ublk.ChunkCount > 0)
        {
            var (ublkPools, ublkSpouts) = UblkTerrainParser.SeparateWaterAndWaterfalls(ublk);
            inlandWater = new bool[rows, cols];
            waterfallSpouts = new bool[rows, cols];
            landElev = new int[rows, cols];
            waterElev = new int[rows, cols];
            var known = new bool[rows, cols];

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (ground[r, c] != ZoneGrass) continue;
                    if (ublk.VertexCovered[r, c])
                    {
                        if (ublkPools[r, c])
                        {
                            inlandWater[r, c] = true;
                            waterElev[r, c] = Math.Clamp((int)ublk.VertexElevation[r, c], 0, 9);
                        }
                        else if (ublkSpouts[r, c])
                        {
                            waterfallSpouts[r, c] = true;
                            landElev[r, c] = Math.Clamp((int)ublk.VertexElevation[r, c], 0, 9);
                            known[r, c] = true;
                        }
                        else
                        {
                            landElev[r, c] = Math.Clamp((int)ublk.VertexElevation[r, c], 0, 9);
                            known[r, c] = true;
                        }
                    }
                    else
                    {
                        float h = nav.Height[r, c];
                        if (!float.IsNaN(h) && h >= -0.15f && nav.Coverage[r, c] >= 0.35f)
                        {
                            known[r, c] = true;
                            landElev[r, c] = Math.Clamp((int)Math.Floor(h / MetersPerTier + 0.5), 0, 9);
                        }
                    }
                }
            }
            FillHeightGaps(landElev, known, ground, inlandWater, maxDistance: 10);
        }
        else
        {
            var (detectedWater, detectedWaterfallDrops) = DetectInlandWaterDetailed(
                ground, nav, layers, alignBtidWaterToVertexLattice);
            inlandWater = detectedWater;
            waterfallSpouts = detectedWaterfallDrops;
            landElev = new int[rows, cols];
            var known = new bool[rows, cols];

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (ground[r, c] != ZoneGrass || inlandWater[r, c]) continue;
                    float h = nav.Height[r, c];
                    if (!float.IsNaN(h) && h >= -0.15f && nav.Coverage[r, c] >= 0.35f)
                    {
                        known[r, c] = true;
                        landElev[r, c] = Math.Clamp((int)Math.Floor(h / MetersPerTier + 0.5), 0, 9);
                    }
                }
            }

            FillHeightGaps(landElev, known, ground, inlandWater, maxDistance: 10);
            waterElev = ComputeWaterElevations(inlandWater, landElev, known, ground, detectedWaterfallDrops);
        }

        // 2. Separate true physical colliders (5cm cutouts + S0/S1 differential erosion) from passable flowers
        var (physicalCollider, passableFlower, flowerBuffer, colliderCount, flowerCount) =
            ClassifyCollidersAndFlowers(ground, inlandWater, waterfallSpouts, cliffLayer, nav);

        // 3. Build TerrainModel grids (keeping legacy TerrainModel layer_0..layer_3 compatibility)
        var terrain = new int[rows, cols];
        var elevation = new int[rows, cols];
        var cliffMask = new int[rows, cols];
        var walkable = new int[rows, cols];

        var classCounts = new Dictionary<string, int>();
        foreach (var kv in MapTerrainModeler.ClassLegend) classCounts[kv.Value] = 0;
        var elevCounts = new Dictionary<string, int>
        {
            ["layer_0"] = 0, ["layer_1"] = 0, ["layer_2"] = 0, ["layer_3"] = 0
        };

        int beachCount = 0, fishingCount = 0, inlandWaterCount = 0, cliffCount = 0, farmlandCount = 0, grassCount = 0, roadCount = 0;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                byte z = ground[r, c];
                if (z == ZoneSea)
                {
                    terrain[r, c] = catching[r, c] ? 1 : 0;
                    elevation[r, c] = 0;
                }
                else if (z == ZoneBeach)
                {
                    terrain[r, c] = 2;
                    elevation[r, c] = 0;
                    walkable[r, c] = 1;
                    beachCount++;
                }
                else
                {
                    grassCount++;
                    if (fishing[r, c]) fishingCount++;
                    if (farmlandLayer[r, c]) farmlandCount++;
                    if (roadGrid[r, c] != 0) roadCount++;

                    if (inlandWater[r, c])
                    {
                        terrain[r, c] = 1; // inland water
                        elevation[r, c] = Math.Clamp(waterElev[r, c], 0, 3);
                        walkable[r, c] = 0;
                        inlandWaterCount++;
                    }
                    else if (waterfallSpouts[r, c] || cliffLayer[r, c])
                    {
                        terrain[r, c] = 5; // cliff_wall / waterfall cascade
                        elevation[r, c] = Math.Clamp(Math.Max(2, landElev[r, c] + 1), 1, 3);
                        cliffMask[r, c] = 1;
                        cliffCount++;
                    }
                    else
                    {
                        terrain[r, c] = 3; // grass
                        elevation[r, c] = Math.Clamp(landElev[r, c] + 1, 1, 3);
                        // Walkable keeps passable flowers (flag=16) and clean flower buffers (flag=8) open,
                        // while blocking both full holes and 5cm sub-cell physical colliders (trees/fences/props).
                        walkable[r, c] = !physicalCollider[r, c] && nav.Coverage[r, c] >= 0.35f ? 1 : 0;
                    }
                }

                int cls = terrain[r, c];
                if (MapTerrainModeler.ClassLegend.TryGetValue(cls, out var name)) classCounts[name]++;
                int eClamped = Math.Clamp(elevation[r, c], 0, 3);
                elevCounts[$"layer_{eClamped}"]++;
            }
        }

        var stats = new Dictionary<string, object>
        {
            ["source"] = ublk is not null ? "ublk_btid_nvdb_fusion" : "btid_nvdb_fusion",
            ["uid"] = snapshot.Uid,
            ["map_key"] = snapshot.MapKey.Prefix,
            ["navmesh"] = Path.GetFileName(snapshot.NavmeshPath),
            ["ublk_enabled"] = ublk is not null,
            ["class_counts"] = classCounts,
            ["elevation_counts"] = elevCounts,
            ["inland_water_cells"] = inlandWaterCount,
            ["fishing_spawn_cells"] = fishingCount,
            ["farmland_cells"] = farmlandCount,
            ["cliff_cells"] = cliffCount,
            ["physical_collider_cells"] = colliderCount,
            ["passable_flower_cells"] = flowerCount,
            ["road_cells"] = roadCount,
        };

        var model = new TerrainModel(
            cellPx, rows, cols,
            MapTerrainModeler.ClassLegend,
            terrain, elevation, cliffMask, walkable, stats);

        return new GameCacheFusionResult(
            model,
            snapshot,
            grid,
            nav,
            layers,
            ground,
            inlandWater,
            waterElev,
            landElev,
            snapshot.Uid,
            Path.GetFileName(snapshot.NavmeshPath),
            beachCount,
            fishingCount,
            inlandWaterCount,
            cliffCount,
            farmlandCount,
            grassCount,
            Ublk: ublk,
            WaterfallSpoutMask: waterfallSpouts,
            RoadGrid: roadGrid,
            PhysicalColliderMask: physicalCollider,
            PassableFlowerMask: passableFlower,
            FlowerBufferMask: flowerBuffer,
            PhysicalColliderCells: colliderCount,
            PassableFlowerCells: flowerCount,
            RoadCells: roadCount);
    }

    /// <summary>
    /// Distinguishes true physical collision obstacles (buildings, tree trunks, fence posts, props)
    /// from passable flowers (flag=16, cov>=0.70) and clean soft-avoid buffers (flag=8, cov>=0.95)
    /// using 0.05m dual-surface Navmesh coverage (Surface_0 r=0.13m vs Surface_1 r=0.20m).
    /// </summary>
    private static (bool[,] PhysicalCollider, bool[,] PassableFlower, bool[,] FlowerBuffer, int ColliderCount, int FlowerCount)
        ClassifyCollidersAndFlowers(
            byte[,] ground,
            bool[,] inlandWater,
            bool[,] waterfallSpouts,
            bool[,] cliffLayer,
            NavGrid nav)
    {
        int rows = ground.GetLength(0);
        int cols = ground.GetLength(1);
        var collider = new bool[rows, cols];
        var flower = new bool[rows, cols];
        var buffer = new bool[rows, cols];
        var cov1 = nav.Surface1Coverage;
        int colliderCount = 0;
        int flowerCount = 0;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (ground[r, c] != ZoneGrass || inlandWater[r, c] || waterfallSpouts[r, c] || cliffLayer[r, c])
                    continue;

                float c0 = nav.Coverage[r, c];
                float c1 = cov1 is not null ? cov1[r, c] : c0;
                ushort flag = nav.Flags[r, c];
                bool isFullHole = float.IsNaN(nav.Height[r, c]) || c0 < 0.35f;

                if (flag == 16 && !isFullHole)
                {
                    // Walkable flower / planted tile (any minor edge dip >=0.70 is bleed from an adjacent solid prop)
                    flower[r, c] = true;
                    flowerCount++;
                    continue;
                }

                bool hasSubcellCutout = !isFullHole && (c0 < 0.95f || (cov1 is not null && (c0 - c1) >= 0.06f));
                if (isFullHole || hasSubcellCutout)
                {
                    collider[r, c] = true;
                    colliderCount++;
                }
                else if (flag == 8)
                {
                    // Clean 100%-covered flag=8 cell: NPC soft-avoid buffer (e.g. flower gap), 100% passable
                    buffer[r, c] = true;
                }
            }
        }

        return (collider, flower, buffer, colliderCount, flowerCount);
    }

    private static int[,] ComputeWaterElevations(
        bool[,] water,
        int[,] landElev,
        bool[,] known,
        byte[,] ground,
        bool[,]? waterfallDropBeds = null)
    {
        int rows = water.GetLength(0);
        int cols = water.GetLength(1);
        var result = new int[rows, cols];

        using var waterMat = BoolToMat(water);
        using var labels = new Mat();
        int numLabels = Cv2.ConnectedComponents(waterMat, labels, PixelConnectivity.Connectivity4);
        if (numLabels <= 1) return result;

        var ringHist = new Dictionary<int, int>[numLabels];
        for (int i = 1; i < numLabels; i++) ringHist[i] = new Dictionary<int, int>();

        ReadOnlySpan<(int Dy, int Dx)> dirs8 =
            [(-1, -1), (-1, 0), (-1, 1), (0, -1), (0, 1), (1, -1), (1, 0), (1, 1)];
        ReadOnlySpan<(int Dy, int Dx)> dirs4 = [(-1, 0), (1, 0), (0, -1), (0, 1)];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int lbl = labels.Get<int>(r, c);
                if (lbl <= 0) continue;
                var hist = ringHist[lbl];
                foreach (var (dy, dx) in dirs8)
                {
                    int ny = r + dy, nx = c + dx;
                    if ((uint)ny >= (uint)rows || (uint)nx >= (uint)cols) continue;
                    if (ground[ny, nx] != ZoneGrass || water[ny, nx] || !known[ny, nx]) continue;
                    int lv = landElev[ny, nx];
                    hist[lv] = hist.GetValueOrDefault(lv) + 1;
                }
            }
        }

        var modeElev = new int[numLabels];
        for (int i = 1; i < numLabels; i++)
        {
            int bestLv = 0, bestCnt = -1;
            foreach (var kv in ringHist[i])
            {
                if (kv.Value > bestCnt) { bestCnt = kv.Value; bestLv = kv.Key; }
            }
            modeElev[i] = bestLv;
        }

        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                int lbl = labels.Get<int>(r, c);
                if (lbl > 0) result[r, c] = modeElev[lbl];
            }

        // Waterfall drop beds (NVDB submerged notches carved into a cliff ledge) are 4-connected to the
        // lower basin, so they inherit the basin's base elevation above. Re-infer their true ledge tier
        // (e.g., t2:1 on a 1-layer ledge) from directly flanking higher land cells.
        if (waterfallDropBeds is not null)
        {
            var resolved = new bool[rows, cols];
            var queue = new Queue<(int R, int C)>();

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (!waterfallDropBeds[r, c] || !water[r, c]) continue;
                    int baseElev = result[r, c];

                    // Prefer 4-connected flanking ledge cells so diagonal higher cliffs do not skew the tier.
                    int minHigher = int.MaxValue;
                    var higherHist = new Dictionary<int, int>();
                    foreach (var (dy, dx) in dirs4)
                    {
                        int ny = r + dy, nx = c + dx;
                        if ((uint)ny >= (uint)rows || (uint)nx >= (uint)cols) continue;
                        if (ground[ny, nx] != ZoneGrass || water[ny, nx]) continue;
                        int lv = landElev[ny, nx];
                        if (lv > baseElev)
                        {
                            if (lv < minHigher) minHigher = lv;
                            higherHist[lv] = higherHist.GetValueOrDefault(lv) + 1;
                        }
                    }

                    if (higherHist.Count > 0)
                    {
                        // Mode of flanking higher ledge cells (tie-break toward lower ledge tier)
                        int bestLv = minHigher, bestCnt = -1;
                        foreach (var kv in higherHist)
                        {
                            if (kv.Value > bestCnt || (kv.Value == bestCnt && kv.Key < bestLv))
                            {
                                bestCnt = kv.Value;
                                bestLv = kv.Key;
                            }
                        }
                        result[r, c] = bestLv;
                        resolved[r, c] = true;
                        queue.Enqueue((r, c));
                    }
                }
            }

            // Propagate ledge tier across wider (3+ cell) waterfall spouts whose interior cells only touch water
            while (queue.Count > 0)
            {
                var (r, c) = queue.Dequeue();
                int tier = result[r, c];
                foreach (var (dy, dx) in dirs4)
                {
                    int ny = r + dy, nx = c + dx;
                    if ((uint)ny >= (uint)rows || (uint)nx >= (uint)cols) continue;
                    if (!waterfallDropBeds[ny, nx] || !water[ny, nx] || resolved[ny, nx]) continue;
                    result[ny, nx] = tier;
                    resolved[ny, nx] = true;
                    queue.Enqueue((ny, nx));
                }
            }
        }

        return result;
    }

    private static void FillHeightGaps(int[,] level, bool[,] known, byte[,] ground, bool[,] water, int maxDistance)
    {
        int rows = level.GetLength(0);
        int cols = level.GetLength(1);
        var queue = new Queue<(int R, int C, int Dist, int Tier)>();
        var visited = new bool[rows, cols];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (known[r, c])
                {
                    visited[r, c] = true;
                    queue.Enqueue((r, c, 0, level[r, c]));
                }
            }
        }

        ReadOnlySpan<(int Dy, int Dx)> dirs = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        while (queue.Count > 0)
        {
            var (r, c, dist, tier) = queue.Dequeue();
            if (dist >= maxDistance) continue;
            foreach (var (dy, dx) in dirs)
            {
                int ny = r + dy, nx = c + dx;
                if ((uint)ny >= (uint)rows || (uint)nx >= (uint)cols || visited[ny, nx]) continue;
                if (ground[ny, nx] != ZoneGrass || water[ny, nx]) continue;
                visited[ny, nx] = true;
                level[ny, nx] = tier;
                queue.Enqueue((ny, nx, dist + 1, tier));
            }
        }
    }

    private static bool[,] GetLayerOrEmpty(IReadOnlyDictionary<string, bool[,]> layers, string name, int rows, int cols) =>
        layers.TryGetValue(name, out var mask) ? mask : new bool[rows, cols];

    private static Mat BoolToMat(bool[,] mask)
    {
        int rows = mask.GetLength(0);
        int cols = mask.GetLength(1);
        var mat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                mat.Set(r, c, mask[r, c] ? (byte)1 : (byte)0);
        return mat;
    }
}
