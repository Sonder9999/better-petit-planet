using System;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Reconstruct;

/// <summary>
/// Renders the chunk-labeled ecological diagnostics PNG map from fused UBLK/BTID/NVDB data,
/// visually separating 3 paved road types, exact waterfall spouts, passable flowers (flag=16/8),
/// 5cm dual-surface physical colliders (trees/fences/props), buildings, and Fishing.bin spawn centers.
/// </summary>
public static class IslandDiagnosticsRenderer
{
    public static Mat RenderDiagnosticsMap(GameCacheFusionResult fused, IslandDiagnosticsReport report, int scale = 6)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        int headerH = 48;
        int mapH = rows * scale;
        int mapW = cols * scale;
        var img = new Mat(headerH + mapH, mapW, MatType.CV_8UC3, new Scalar(26, 28, 34));

        var fishing = GetLayer(fused.Layers, "Fishing", rows, cols);
        var openArea = GetLayer(fused.Layers, "OpenArea", rows, cols);
        var cliff = GetLayer(fused.Layers, "Cliff", rows, cols);
        var spouts = fused.WaterfallSpoutMask;
        var roads = fused.RoadGrid;
        var flowers = fused.PassableFlowerMask;
        var flowerBuf = fused.FlowerBufferMask;
        var colliders = fused.PhysicalColliderMask;

        // 1. Base terrain, UBLK roads, waterfall spouts, and passable flower overlay
        for (int r = 0; r < rows; r++)
        {
            int y1 = headerH + r * scale;
            for (int c = 0; c < cols; c++)
            {
                int x1 = c * scale;
                byte z = fused.CoastGround[r, c];
                Scalar col;
                if (z == GameCacheTerrainFuser.ZoneSea)
                {
                    col = new Scalar(150, 108, 42);
                }
                else if (z == GameCacheTerrainFuser.ZoneBeach)
                {
                    col = new Scalar(154, 218, 240);
                }
                else if (spouts is not null && spouts[r, c])
                {
                    col = new Scalar(255, 250, 95); // bright cyan: UBLK waterfall spout / cascade
                }
                else if (fused.InlandWaterMask[r, c])
                {
                    int wt = fused.WaterElevationGrid[r, c];
                    col = wt > 0 ? new Scalar(235, 165, 58) : new Scalar(205, 130, 44);
                }
                else
                {
                    int lv = fused.LandElevationGrid[r, c];
                    byte roadId = roads is not null ? roads[r, c] : (byte)0;
                    if (roadId == 10)
                    {
                        col = new Scalar(212, 188, 166); // blue-gray stone brick path
                    }
                    else if (roadId == 9)
                    {
                        col = new Scalar(166, 192, 212); // warm avenue stone path
                    }
                    else if (roadId != 0)
                    {
                        col = new Scalar(176, 178, 186); // secondary paved path (e.g. 19)
                    }
                    else if (flowers is not null && flowers[r, c])
                    {
                        col = new Scalar(224, 118, 232); // bright orchid: passable flowers (flag=16)
                    }
                    else if (flowerBuf is not null && flowerBuf[r, c])
                    {
                        col = new Scalar(188, 156, 198); // soft lavender: passable flower buffer (flag=8)
                    }
                    else
                    {
                        col = lv switch
                        {
                            0 => openArea[r, c] ? new Scalar(112, 176, 106) : new Scalar(92, 152, 96),
                            1 => new Scalar(94, 164, 86),
                            2 => new Scalar(72, 150, 70),
                            3 => new Scalar(54, 134, 60),
                            _ => new Scalar(42, 112, 50),
                        };
                    }
                }

                img[new Rect(x1, y1, scale, scale)].SetTo(col);
            }
        }

        // 2. Overlay true physical colliders at 5cm sub-cell precision on flat dry land
        var slopeMask = IslandTerrainDiagnostics.BuildSlopeMask(fused.LandElevationGrid, cliff);
        OverlayPhysicalColliders(img, fused, slopeMask, headerH, scale);

        // 3. 16x16 chunk grid and A1..L13 coordinates
        int chunkStep = 16 * scale;
        for (int cx = 0; cx <= cols / 16; cx++)
        {
            int x = Math.Min(cx * chunkStep, mapW - 1);
            Cv2.Line(img, new Point(x, headerH), new Point(x, headerH + mapH - 1), new Scalar(68, 76, 86), 1);
            if (cx < cols / 16)
            {
                Cv2.PutText(img, (cx + 1).ToString(), new Point(x + 4, headerH + 14),
                    HersheyFonts.HersheySimplex, 0.40, new Scalar(220, 230, 240), 1, LineTypes.AntiAlias);
            }
        }
        for (int cy = 0; cy <= rows / 16; cy++)
        {
            int y = headerH + Math.Min(cy * chunkStep, mapH - 1);
            Cv2.Line(img, new Point(0, y), new Point(mapW - 1, y), new Scalar(68, 76, 86), 1);
            if (cy < rows / 16)
            {
                char rowChar = (char)('A' + (cy % 26));
                Cv2.PutText(img, rowChar.ToString(), new Point(4, y + 26),
                    HersheyFonts.HersheySimplex, 0.42, new Scalar(220, 230, 240), 1, LineTypes.AntiAlias);
            }
        }

        // 4. Highlight detected building footprints in warm orange
        foreach (var b in report.Buildings)
        {
            var rect = new Rect(b.WorldCol * scale, headerH + b.WorldRow * scale, b.Width * scale, b.Height * scale);
            Cv2.Rectangle(img, rect, new Scalar(48, 156, 255), 2);
        }

        // 5. Outline each water body (green = valid fish spawn, bright red = 0 spawn warning)
        foreach (var wb in report.WaterBodies)
        {
            var rect = new Rect(wb.WorldCol * scale - 1, headerH + wb.WorldRow * scale - 1, wb.Width * scale + 2, wb.Height * scale + 2);
            Scalar borderCol = wb.IsFishingValid
                ? (wb.Kind == WaterBodyKind.HighlandPond ? new Scalar(120, 245, 130) : new Scalar(90, 235, 195))
                : new Scalar(55, 65, 255);
            Cv2.Rectangle(img, rect, borderCol, 2);

            string tag = wb.IsFishingValid ? wb.Id : $"{wb.Id}!";
            int ty = Math.Max(headerH + 12, rect.Y - 3);
            Cv2.PutText(img, tag, new Point(rect.X, ty),
                HersheyFonts.HersheySimplex, 0.36, borderCol, 1, LineTypes.AntiAlias);
        }

        // 6. Mark exact Fishing.bin spawn centers with bright yellow crosshairs
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (!fishing[r, c]) continue;
                int px = c * scale + scale / 2;
                int py = headerH + r * scale + scale / 2;
                Cv2.DrawMarker(img, new Point(px, py), new Scalar(40, 245, 255), MarkerTypes.Cross, Math.Max(7, scale + 2), 2);
            }
        }

        // 7. Header summary & ASCII legend
        string ublkTag = report.HasUblkTerrain ? "UBLK+BTID+NVDB" : "BTID+NVDB";
        string headerText =
            $"{ublkTag} {report.MapKeyPrefix} (UID {report.Uid}) | Ponds: {report.ValidFishingBodies}/{report.TotalWaterBodies} OK " +
            $"(Invalid: {report.InvalidFishingBodies}, FishPts: {report.TotalFishingSpawnCells}) | Flowers(f16): {report.BugHabitat.PlantArrayCells} | Colliders: {report.PhysicalColliderCells} | Roads: {report.RoadCells}";
        Cv2.PutText(img, headerText, new Point(12, 18),
            HersheyFonts.HersheySimplex, 0.44, new Scalar(240, 244, 248), 1, LineTypes.AntiAlias);
        Cv2.PutText(img,
            "Legend: [Green]=Valid Pond  [Red !]=0-Spawn  [Cyan]=Waterfall  [Yellow +]=Fishing.bin  [Pink]=Flowers(Passable)  [RedDot]=5cm Collider  [Gray/Tan]=Road",
            new Point(12, 38),
            HersheyFonts.HersheySimplex, 0.38, new Scalar(192, 202, 214), 1, LineTypes.AntiAlias);

        return img;
    }

    private static unsafe void OverlayPhysicalColliders(
        Mat img,
        GameCacheFusionResult fused,
        bool[,] slopeMask,
        int headerH,
        int scale)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        var spouts = fused.WaterfallSpoutMask;
        var subMap = fused.Nav.SubcellColliderMap;
        int subScale = fused.Nav.SubcellScale;
        var colliders = fused.PhysicalColliderMask;

        if (subMap is not null && subScale > 0)
        {
            byte* basePtr = img.DataPointer;
            long step = img.Step();

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (fused.CoastGround[r, c] != GameCacheTerrainFuser.ZoneGrass ||
                        fused.InlandWaterMask[r, c] ||
                        (spouts is not null && spouts[r, c]) ||
                        slopeMask[r, c])
                        continue;

                    // Skip passable flower cells so edge bleed does not paint hard red over flowers
                    if (fused.PassableFlowerMask is not null && fused.PassableFlowerMask[r, c])
                        continue;

                    bool isHardCell = colliders is not null && colliders[r, c];
                    bool isS1MarginCell = fused.Perception?.Surface1Clearance is not null &&
                                          fused.Perception.Surface1Clearance[r, c];
                    if (colliders is not null && !isHardCell && !isS1MarginCell)
                        continue;

                    int y0 = headerH + r * scale;
                    int x0 = c * scale;
                    int sr0 = r * subScale;
                    int sc0 = c * subScale;

                    for (int py = 0; py < scale; py++)
                    {
                        int sy = sr0 + (py * subScale) / scale;
                        byte* rowPtr = basePtr + (y0 + py) * step;
                        for (int px = 0; px < scale; px++)
                        {
                            int sx = sc0 + (px * subScale) / scale;
                            byte code = subMap[sy, sx];
                            if (code == 2 && isHardCell)
                            {
                                int off = (x0 + px) * 3;
                                rowPtr[off] = 42;
                                rowPtr[off + 1] = 42;
                                rowPtr[off + 2] = 242; // bright red = Surface_0 physical collider
                            }
                            else if (code == 1 || (code == 0 && isS1MarginCell))
                            {
                                int off = (x0 + px) * 3;
                                rowPtr[off] = 204;
                                rowPtr[off + 1] = 120;
                                rowPtr[off + 2] = 255; // pink = Surface_1 7cm soft clearance margin
                            }
                        }
                    }
                }
            }
        }
        else if (colliders is not null)
        {
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    if (colliders[r, c] && !slopeMask[r, c])
                    {
                        img[new Rect(c * scale + 1, headerH + r * scale + 1, Math.Max(1, scale - 2), Math.Max(1, scale - 2))]
                            .SetTo(new Scalar(42, 42, 242));
                    }
                }
            }
        }
    }

    private static bool[,] GetLayer(System.Collections.Generic.IReadOnlyDictionary<string, bool[,]> layers, string name, int rows, int cols) =>
        layers.TryGetValue(name, out var m) ? m : new bool[rows, cols];
}
