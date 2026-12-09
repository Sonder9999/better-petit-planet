using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

public sealed record GameCacheFusionResult(
    TerrainModel Model,
    string Uid,
    string NavmeshName,
    int BeachCells,
    int FishingCells,
    int CliffCells,
    int FarmlandCells,
    int GrassCells);

/// <summary>
/// Fuses read-only BTID (BlockTerrainInfo) and NVDB (Navmesh) game cache data
/// into an exact, snow/shadow-immune 2.5D TerrainModel (aligned to the 208x144 island grid).
/// </summary>
public static class GameCacheTerrainFuser
{
    private const byte ZoneSea = 0;
    private const byte ZoneBeach = 1;
    private const byte ZoneGrass = 2;

    public static byte[,] ComputeCoastGround(NavGrid nav, IReadOnlyDictionary<string, bool[,]> layers)
    {
        int rows = nav.Height.GetLength(0);
        int cols = nav.Height.GetLength(1);

        var catching = layers["SeaCatchingArea"];
        var rawBeach = layers["Beach"];
        var openArea = layers["OpenArea"];
        var riverBank = layers["RiverBank"];
        var cliff = layers["Cliff"];
        var farmland = layers["Farmland"];
        var fishing = layers["Fishing"];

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

    public static GameCacheFusionResult FuseToTerrainModel(
        GameCacheSnapshot snapshot,
        NavGrid nav,
        IReadOnlyDictionary<string, bool[,]> layers,
        int cellPx = 32)
    {
        int rows = nav.Height.GetLength(0);
        int cols = nav.Height.GetLength(1);
        var ground = ComputeCoastGround(nav, layers);

        var fishing = layers["Fishing"];
        var cliffLayer = layers["Cliff"];
        var farmlandLayer = layers["Farmland"];
        var riverBank = layers["RiverBank"];
        var catching = layers["SeaCatchingArea"];

        // 1. Quantize NVDB heights into tiers 0..3 (matching thresholds [0.30, 1.00, 1.50] m)
        //    In TerrainModel convention: Layer 1 = base grass (elev=1), Layer 2 = elev=2, Layer 3 = elev=3
        var level = new int[rows, cols];
        var known = new bool[rows, cols];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (ground[r, c] != ZoneGrass) continue;
                float h = nav.Height[r, c];
                bool isKnown = !float.IsNaN(h) && h >= -0.05f && nav.Coverage[r, c] >= 0.35f && !fishing[r, c];
                if (isKnown)
                {
                    known[r, c] = true;
                    int tier = h >= 1.50f ? 3 : h >= 1.00f ? 2 : h >= 0.30f ? 2 : 1;
                    // Align to PetitMaker mountain tiers:
                    // <0.30m -> Layer 1 (base), 0.30..1.00m -> Layer 2 (t1:1), 1.00..1.50m -> Layer 3 (t1:2), >=1.50m -> Layer 4 (t1:3)
                    level[r, c] = h >= 1.50f ? 4 : h >= 1.00f ? 3 : h >= 0.30f ? 2 : 1;
                    _ = tier;
                }
            }
        }

        // Fill small interior height gaps (under buildings/trees) via nearest known neighbor within 4 cells
        FillHeightGaps(level, known, ground, fishing, maxDistance: 4.0);

        // Build TerrainModel grids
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

        int beachCount = 0, fishingCount = 0, cliffCount = 0, farmlandCount = 0, grassCount = 0;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                byte z = ground[r, c];
                if (z == ZoneSea)
                {
                    terrain[r, c] = catching[r, c] ? 1 : 0; // shallow catching sea vs deep ocean
                    elevation[r, c] = 0;
                }
                else if (z == ZoneBeach)
                {
                    terrain[r, c] = 2; // sand
                    elevation[r, c] = 0;
                    walkable[r, c] = 1;
                    beachCount++;
                }
                else
                {
                    grassCount++;
                    int elev = Math.Clamp(level[r, c] > 0 ? level[r, c] : 1, 1, 3);
                    if (fishing[r, c])
                    {
                        terrain[r, c] = 1; // inland shallow water
                        elevation[r, c] = 0;
                        walkable[r, c] = 1;
                        fishingCount++;
                    }
                    else if (cliffLayer[r, c])
                    {
                        terrain[r, c] = 5; // cliff_wall
                        elevation[r, c] = Math.Max(2, elev);
                        cliffMask[r, c] = 1;
                        cliffCount++;
                    }
                    else
                    {
                        terrain[r, c] = 3; // grass
                        elevation[r, c] = elev;
                        walkable[r, c] = 1;
                    }
                    if (farmlandLayer[r, c]) farmlandCount++;
                }

                int cls = terrain[r, c];
                if (MapTerrainModeler.ClassLegend.TryGetValue(cls, out var name)) classCounts[name]++;
                int eClamped = Math.Clamp(elevation[r, c], 0, 3);
                elevCounts[$"layer_{eClamped}"]++;
            }
        }

        var stats = new Dictionary<string, object>
        {
            ["source"] = "btid_nvdb_fusion",
            ["uid"] = snapshot.Uid,
            ["navmesh"] = System.IO.Path.GetFileName(snapshot.NavmeshPath),
            ["class_counts"] = classCounts,
            ["elevation_counts"] = elevCounts,
            ["inland_water_cells"] = fishingCount,
            ["farmland_cells"] = farmlandCount,
            ["cliff_cells"] = cliffCount,
        };

        var model = new TerrainModel(
            cellPx, rows, cols,
            MapTerrainModeler.ClassLegend,
            terrain, elevation, cliffMask, walkable, stats);

        return new GameCacheFusionResult(
            model,
            snapshot.Uid,
            System.IO.Path.GetFileName(snapshot.NavmeshPath),
            beachCount,
            fishingCount,
            cliffCount,
            farmlandCount,
            grassCount);
    }

    private static void FillHeightGaps(int[,] level, bool[,] known, byte[,] ground, bool[,] fishing, double maxDistance)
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

        int maxSteps = (int)Math.Floor(maxDistance);
        ReadOnlySpan<(int Dy, int Dx)> dirs = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        while (queue.Count > 0)
        {
            var (r, c, dist, tier) = queue.Dequeue();
            if (dist >= maxSteps) continue;
            foreach (var (dy, dx) in dirs)
            {
                int ny = r + dy, nx = c + dx;
                if ((uint)ny >= (uint)rows || (uint)nx >= (uint)cols || visited[ny, nx]) continue;
                if (ground[ny, nx] != ZoneGrass || fishing[ny, nx]) continue;
                visited[ny, nx] = true;
                level[ny, nx] = tier;
                queue.Enqueue((ny, nx, dist + 1, tier));
            }
        }
    }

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

    /// <summary>
    /// Renders a standalone terrain-only world-grid minimap directly from BTID/NVDB cache data
    /// (zero M-map scan required), with navmesh coverage tinting and 16-cell chunk gridlines.
    /// Automatically clamps cell pixel size so the rendered canvas never exceeds <paramref name="maxEdgePx"/>.
    /// </summary>
    public static (Mat ImageBgr, int EffectiveCellPx) RenderTerrainGridMap(
        NavGrid nav,
        IReadOnlyDictionary<string, bool[,]> layers,
        int cellPx = 16,
        int maxEdgePx = 4096)
    {
        int rows = nav.Height.GetLength(0);
        int cols = nav.Height.GetLength(1);
        int maxDim = Math.Max(1, Math.Max(rows, cols));
        int boundedCap = Math.Max(256, maxEdgePx);
        int px = Math.Clamp(cellPx, 2, Math.Max(2, boundedCap / maxDim));

        int width = cols * px;
        int height = rows * px;
        var image = new Mat(height, width, MatType.CV_8UC3, new Scalar(62, 58, 50));

        // Paint from broad base terrain to narrow coastal/elevation features.
        (string Name, Scalar Bgr)[] palette =
        [
            ("OpenArea", new Scalar(86, 138, 86)),
            ("Farmland", new Scalar(112, 152, 92)),
            ("Beach", new Scalar(150, 205, 225)),
            ("Cliff", new Scalar(112, 112, 122)),
            ("RiverBank", new Scalar(166, 142, 102)),
            ("Fishing", new Scalar(150, 130, 90)),
            ("SeaCatchingArea", new Scalar(180, 190, 126))
        ];

        foreach (var (name, color) in palette)
        {
            if (!layers.TryGetValue(name, out var mask)) continue;
            int mr = Math.Min(rows, mask.GetLength(0));
            int mc = Math.Min(cols, mask.GetLength(1));
            for (int r = 0; r < mr; r++)
            {
                for (int c = 0; c < mc; c++)
                {
                    if (mask[r, c])
                        Cv2.Rectangle(image, new Rect(c * px, r * px, px, px), color, -1);
                }
            }
        }

        // Subtle brightness lift where NVDB navmesh coverage > 0 so walkable zones stand out.
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (nav.Coverage[r, c] > 0.0f)
                {
                    var cellRect = new Rect(c * px, r * px, px, px);
                    using var roi = new Mat(image, cellRect);
                    Cv2.Add(roi, new Scalar(18, 18, 18), roi);
                }
            }
        }

        // Draw 16-cell chunk gridlines (isomorphic with MapChunkGridDetector.ChunkSize).
        int chunkStepPx = MapChunkGridDetector.ChunkSize * px;
        var gridColor = new Scalar(92, 118, 92);
        for (int x = 0; x < width; x += chunkStepPx)
            Cv2.Line(image, new Point(x, 0), new Point(x, height - 1), gridColor, 1);
        for (int y = 0; y < height; y += chunkStepPx)
            Cv2.Line(image, new Point(0, y), new Point(width - 1, y), gridColor, 1);

        return (image, px);
    }
}
