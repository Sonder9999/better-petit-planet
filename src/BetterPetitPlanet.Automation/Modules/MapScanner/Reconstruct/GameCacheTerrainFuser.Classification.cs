using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner.Reconstruct;

public static partial class GameCacheTerrainFuser
{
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
