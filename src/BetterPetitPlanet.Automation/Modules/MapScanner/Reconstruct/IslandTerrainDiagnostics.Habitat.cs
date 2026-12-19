using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner.Reconstruct;

public static partial class IslandTerrainDiagnostics
{
    private static List<DetectedBuildingFootprint> DetectBuildings(
        GameCacheFusionResult fused,
        bool[,] plazaMask,
        bool[,] slopeMask,
        bool isHexia)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        int minRow = isHexia ? HexiaOffsetY : 0;
        int maxRow = isHexia ? Math.Min(rows, HexiaOffsetY + HexiaHeight) : Math.Min(rows, 160);
        int minCol = isHexia ? HexiaOffsetX : 0;
        int maxCol = isHexia ? Math.Min(cols, HexiaOffsetX + HexiaWidth) : cols;

        using var waterMat = BoolToMat(fused.InlandWaterMask);
        using var box3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var waterDil = new Mat();
        Cv2.Dilate(waterMat, waterDil, box3);

        var nvHole = new bool[rows, cols];
        for (int r = minRow; r < maxRow; r++)
        {
            for (int c = minCol; c < maxCol; c++)
            {
                if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass) continue;
                if (fused.InlandWaterMask[r, c] || waterDil.Get<byte>(r, c) > 0 || plazaMask[r, c] || slopeMask[r, c]) continue;
                if (float.IsNaN(fused.Nav.Height[r, c]) || fused.Nav.Coverage[r, c] < 0.35f)
                    nvHole[r, c] = true;
            }
        }

        string[] cabins5x4 =
        [
            "building-myhouse",
            "building-forest-cabin",
            "building-orchard-cabin",
            "building-peach-cabin",
            "building-pine-cabin",
            "building-starbay-cabin",
            "building-sunset-cabin",
            "building-wave-cabin",
            "building-boat-cabin",
            "building-fluorite-cabin",
        ];
        string[] cabins5x5 = ["building-bamboo-cabin", "building-plush-cabin"];
        string[] pavilions6x5 = ["facility-pavilion"];
        int i54 = 0, i55 = 0, i65 = 0;

        using var holeMat = BoolToMat(nvHole);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int num = Cv2.ConnectedComponentsWithStats(holeMat, labels, stats, centroids, PixelConnectivity.Connectivity4);

        var candidates = new List<(int Row, int Col, int W, int H, int Area)>();
        for (int lbl = 1; lbl < num; lbl++)
        {
            int x0 = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Left);
            int y0 = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Top);
            int bw = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Width);
            int bh = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Height);
            int area = stats.Get<int>(lbl, (int)ConnectedComponentsTypes.Area);
            if (area >= 8 && bw >= 3 && bh >= 3)
                candidates.Add((y0, x0, bw, bh, area));
        }

        candidates.Sort((a, b) => a.Row != b.Row ? a.Row.CompareTo(b.Row) : a.Col.CompareTo(b.Col));

        var result = new List<DetectedBuildingFootprint>();
        foreach (var cand in candidates)
        {
            int fw, fh;
            if ((cand.W >= 6 || cand.Area >= 21) && i65 < pavilions6x5.Length)
                (fw, fh) = (6, 5);
            else if ((cand.W >= 5 || cand.Area >= 17) && i55 < cabins5x5.Length)
                (fw, fh) = (5, 5);
            else if (i54 < cabins5x4.Length)
                (fw, fh) = (5, 4);
            else
                continue;

            if (cols < fw || rows < fh + 2) continue;
            int ax = Math.Clamp((int)Math.Round(cand.Col + (cand.W - fw) / 2.0), 0, cols - fw);
            int ay = Math.Clamp(cand.Row + cand.H - fh, 0, rows - fh);
            if (ay + fh + 2 > rows) continue;

            // Require uniform grass & no water under footprint and 2-cell south door strip
            int baseElev = fused.LandElevationGrid[ay, ax];
            bool ok = true;
            for (int r = ay; r < ay + fh && ok; r++)
                for (int c = ax; c < ax + fw; c++)
                    if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass ||
                        fused.InlandWaterMask[r, c] ||
                        fused.LandElevationGrid[r, c] != baseElev)
                    { ok = false; break; }

            if (!ok) continue;
            for (int r = ay + fh; r < ay + fh + 2 && ok; r++)
                for (int c = ax; c < ax + fw; c++)
                    if (fused.InlandWaterMask[r, c] || fused.LandElevationGrid[r, c] != baseElev)
                    { ok = false; break; }

            if (!ok) continue;

            string cid = (fw, fh) switch
            {
                (6, 5) => pavilions6x5[i65++],
                (5, 5) => cabins5x5[i55++],
                _ => cabins5x4[i54++],
            };
            result.Add(new DetectedBuildingFootprint(
                Id: $"cache_bldg_{result.Count + 1:D2}",
                SuggestedCatalogId: cid,
                WorldRow: ay,
                WorldCol: ax,
                Width: fw,
                Height: fh,
                ElevationTier: baseElev,
                ChunkLabel: FormatChunkLabel(ay + fh / 2, ax + fw / 2)));
        }

        return result;
    }

    private static BugHabitatSummary AnalyzeBugHabitat(
        GameCacheFusionResult fused,
        bool[,] openArea,
        bool[,] riverBank,
        bool[,] beach,
        bool[,] catching,
        bool[,] plazaMask,
        bool[,] slopeMask,
        IReadOnlyList<DetectedBuildingFootprint> buildings)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);

        var bldgCover = new bool[rows, cols];
        foreach (var b in buildings)
        {
            int r0 = Math.Max(0, b.WorldRow - 1), r1 = Math.Min(rows, b.WorldRow + b.Height + 2);
            int c0 = Math.Max(0, b.WorldCol - 1), c1 = Math.Min(cols, b.WorldCol + b.Width + 1);
            for (int r = r0; r < r1; r++)
                for (int c = c0; c < c1; c++)
                    bldgCover[r, c] = true;
        }

        var flag16Mask = new bool[rows, cols];
        var flowers = fused.PassableFlowerMask;
        var flowerBuf = fused.FlowerBufferMask;
        var colliders = fused.PhysicalColliderMask;
        var roads = fused.RoadGrid;
        var spouts = fused.WaterfallSpoutMask;

        int plantCells = 0, openGrassCells = 0, totalGrassCells = 0, rbCells = 0, beachCells = 0, catchCells = 0;
        int colliderCells = 0, flowerBufCells = 0, roadCells = 0;
        int minR16 = int.MaxValue, maxR16 = int.MinValue, minC16 = int.MaxValue, maxC16 = int.MinValue;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (beach[r, c]) beachCells++;
                if (catching[r, c]) catchCells++;
                if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass) continue;
                totalGrassCells++;
                if (riverBank[r, c]) rbCells++;
                if (roads is not null && roads[r, c] != 0) roadCells++;
                if (fused.InlandWaterMask[r, c] || (spouts is not null && spouts[r, c]) ||
                    plazaMask[r, c] || slopeMask[r, c] || bldgCover[r, c]) continue;

                bool isFlower = flowers is not null ? flowers[r, c] : (fused.Nav.Flags[r, c] == 16 && fused.Nav.Coverage[r, c] >= 0.35f);
                bool isCollider = colliders is not null
                    ? colliders[r, c]
                    : (float.IsNaN(fused.Nav.Height[r, c]) || fused.Nav.Coverage[r, c] < 0.35f);
                bool isFlowerBuf = flowerBuf is not null ? flowerBuf[r, c] : (!isCollider && fused.Nav.Flags[r, c] == 8);

                if (isFlower)
                {
                    flag16Mask[r, c] = true;
                    plantCells++;
                    if (r < minR16) minR16 = r;
                    if (r > maxR16) maxR16 = r;
                    if (c < minC16) minC16 = c;
                    if (c > maxC16) maxC16 = c;
                }
                else if (isCollider)
                {
                    colliderCells++;
                }
                else if (isFlowerBuf)
                {
                    flowerBufCells++;
                }
                else if (openArea[r, c])
                {
                    openGrassCells++;
                }
            }
        }

        int zoneCount = 0;
        if (plantCells > 0)
        {
            using var f16Mat = BoolToMat(flag16Mask);
            using var k = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            using var closed = new Mat();
            Cv2.MorphologyEx(f16Mat, closed, MorphTypes.Close, k);
            using var labels = new Mat();
            zoneCount = Math.Max(0, Cv2.ConnectedComponents(closed, labels, PixelConnectivity.Connectivity8) - 1);
        }

        string chunkSpan = plantCells > 0
            ? $"{FormatChunkLabel(minR16, minC16)}~{FormatChunkLabel(maxR16, maxC16)}"
            : string.Empty;
        double openPct = totalGrassCells > 0 ? (openGrassCells * 100.0 / totalGrassCells) : 0.0;

        return new BugHabitatSummary(
            PlantArrayCells: plantCells,
            PlantArrayZoneCount: zoneCount,
            PlantArrayChunks: chunkSpan,
            OpenGrassCells: openGrassCells,
            OpenGrassPercent: Math.Round(openPct, 1),
            RiverBankCells: rbCells,
            BeachCells: beachCells,
            SeaCatchingCells: catchCells,
            ObstacleFenceCells: colliderCells,
            PhysicalColliderCells: colliderCells,
            PassableFlowerBufferCells: flowerBufCells,
            RoadCells: roadCells);
    }

    public static bool CheckHexiaAlignment(GameCacheFusionResult fused)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        if (rows < HexiaOffsetY + HexiaHeight || cols < HexiaOffsetX + HexiaWidth)
            return false;

        // Verify plaza pedestal (~0.60m => tier 1) exists at Hexia's __plaza__ coordinates
        int plazaSamples = 0, plazaTier1 = 0;
        for (int hy = PlazaHexiaY + 2; hy < PlazaHexiaY + PlazaHeight - 2; hy++)
        {
            for (int hx = PlazaHexiaX + 2; hx < PlazaHexiaX + PlazaWidth - 2; hx++)
            {
                int r = HexiaOffsetY + hy;
                int c = HexiaOffsetX + hx;
                if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass) continue;
                plazaSamples++;
                if (fused.LandElevationGrid[r, c] == 1) plazaTier1++;
            }
        }
        if (plazaSamples < 100 || plazaTier1 < plazaSamples * 0.75)
            return false;

        // Verify no inland water or elevated mountain falls outside the 169x140 Hexia frame (excluding southern dock)
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                bool insideHexia = r >= HexiaOffsetY && r < HexiaOffsetY + HexiaHeight &&
                                   c >= HexiaOffsetX && c < HexiaOffsetX + HexiaWidth;
                if (insideHexia) continue;
                if (fused.InlandWaterMask[r, c]) return false;
                // Ignore dock area south of island (r >= 160)
                if (r < 160 && fused.CoastGround[r, c] == GameCacheTerrainFuser.ZoneGrass && fused.LandElevationGrid[r, c] > 0)
                    return false;
            }
        }
        return true;
    }

    internal static bool[,] BuildPlazaMask(int rows, int cols, bool isHexia)
    {
        var mask = new bool[rows, cols];
        if (!isHexia) return mask;
        int r0 = Math.Max(0, HexiaOffsetY + PlazaHexiaY - 1);
        int r1 = Math.Min(rows, HexiaOffsetY + PlazaHexiaY + PlazaHeight + 2);
        int c0 = Math.Max(0, HexiaOffsetX + PlazaHexiaX - 1);
        int c1 = Math.Min(cols, HexiaOffsetX + PlazaHexiaX + PlazaWidth + 2);
        for (int r = r0; r < r1; r++)
            for (int c = c0; c < c1; c++)
                mask[r, c] = true;
        return mask;
    }

    internal static bool[,] BuildSlopeMask(int[,] landElev, bool[,] cliff)
    {
        int rows = landElev.GetLength(0);
        int cols = landElev.GetLength(1);
        using var mat = new Mat(rows, cols, MatType.CV_8UC1);
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                mat.Set(r, c, (byte)Math.Clamp(landElev[r, c], 0, 255));

        using var box3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var dil = new Mat();
        using var ero = new Mat();
        Cv2.Dilate(mat, dil, box3);
        Cv2.Erode(mat, ero, box3);

        var slope = new bool[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                slope[r, c] = cliff[r, c] || dil.Get<byte>(r, c) != ero.Get<byte>(r, c);
        return slope;
    }

    private static bool[,] GetLayer(IReadOnlyDictionary<string, bool[,]> layers, string name, int rows, int cols) =>
        layers.TryGetValue(name, out var m) ? m : new bool[rows, cols];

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
