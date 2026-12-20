using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Automation.Modules.BlueprintGuide;

namespace BetterPetitPlanet.App.Pages;

/// <summary>
/// Renders the full fused island cache (WorldGrid, uncropped) with deep ocean, wooden dock,
/// dynamic elevation tiers, paved roads, passable flowers, buffer zones, 5cm sub-cell physical
/// obstacles, coastal/inland fishing shoreline spots, and sub-cell tree trunk anchors.
/// </summary>
public static class IslandCacheMapRenderer
{
    public const int DefaultCellPx = 6;
    private const byte ZoneSea = 0;
    private const byte ZoneBeach = 1;
    private const byte ZoneGrass = 2;

    // BGRA byte order (refined dark-mode palette matching MinimapRenderer clarity)
    private static readonly (byte B, byte G, byte R, byte A) ColOcean = (96, 62, 36, 255);          // #243E60 deep ocean
    private static readonly (byte B, byte G, byte R, byte A) ColInlandWater0 = (128, 82, 42, 255);  // #2A5280 inland pond
    private static readonly (byte B, byte G, byte R, byte A) ColInlandWaterHigh = (162, 114, 52, 255); // elevated lake
    private static readonly (byte B, byte G, byte R, byte A) ColWaterfall = (240, 224, 128, 255);   // waterfall cascade
    private static readonly (byte B, byte G, byte R, byte A) ColDock = (74, 86, 108, 255);          // #6C564A wooden dock
    private static readonly (byte B, byte G, byte R, byte A) ColBeach = (62, 74, 68, 255);          // #444A3E coastal beach
    private static readonly (byte B, byte G, byte R, byte A) ColClearGrass0 = (54, 62, 56, 255);    // #383E36 L0 walkable grass
    private static readonly (byte B, byte G, byte R, byte A) ColBuffer = (54, 72, 76, 255);         // #4C4836 flag=8 buffer
    private static readonly (byte B, byte G, byte R, byte A) ColFlower = (60, 92, 104, 255);        // #685C3C passable flowers
    private static readonly (byte B, byte G, byte R, byte A) ColRoad = (74, 80, 86, 255);           // #56504A paved stone path
    private static readonly (byte B, byte G, byte R, byte A) ColFarmland = (62, 82, 98, 255);       // #62523E tilled soil
    private static readonly (byte B, byte G, byte R, byte A) ColCliff = (44, 48, 52, 255);          // cliff/step wall
    private static readonly (byte B, byte G, byte R, byte A) ColBlocked = (36, 36, 40, 255);        // #282424 physical obstacle
    private static readonly (byte B, byte G, byte R, byte A) ColFishingCoast = (255, 220, 96, 255); // #60DCFF sky-cyan coast
    private static readonly (byte B, byte G, byte R, byte A) ColFishingInland = (248, 214, 108, 255); // #6CD6F8 lake bank
    private static readonly (byte B, byte G, byte R, byte A) ColTreeDot = (145, 240, 130, 255);     // #82F091 lime tree dot
    private static readonly (byte B, byte G, byte R, byte A) ColTreeOutline = (24, 34, 24, 255);    // dark outline
    private static readonly (byte B, byte G, byte R, byte A) ColBoxGroundPond = (200, 214, 66, 255);    // #42D6C8 teal
    private static readonly (byte B, byte G, byte R, byte A) ColBoxHighlandPond = (120, 232, 86, 255);  // #56E878 emerald
    private static readonly (byte B, byte G, byte R, byte A) ColBoxWaterfallPool = (66, 197, 245, 255); // #F5C542 amber
    private static readonly (byte B, byte G, byte R, byte A) ColBoxNoSpawn = (82, 82, 255, 255);        // #FF5252 coral-red
    private static readonly (byte B, byte G, byte R, byte A) ColBoxSelected = (93, 200, 244, 255);      // #F4C85D highlight
    private static readonly (byte B, byte G, byte R, byte A) ColTagBg = (22, 20, 18, 255);
    private static readonly (byte B, byte G, byte R, byte A) ColTagFg = (248, 245, 238, 255);

    private static readonly (byte B, byte G, byte R, byte A)[] ElevationTints =
    [
        (54, 62, 56, 255),   // L0
        (58, 72, 60, 255),   // L1
        (60, 82, 68, 255),   // L2
        (64, 90, 80, 255),   // L3
        (72, 94, 96, 255),   // L4
        (86, 94, 112, 255),  // L5+
    ];

    public static WriteableBitmap Render(
        GameCacheFusionResult fused,
        IslandDiagnosticsReport? report,
        BlueprintLayerFilter filter,
        IslandCacheOverlayOptions overlays,
        WaterBodyDiagnostic? selectedWater = null,
        int cellPx = DefaultCellPx)
    {
        int rows = fused.InlandWaterMask.GetLength(0);
        int cols = fused.InlandWaterMask.GetLength(1);
        int imgW = cols * cellPx;
        int imgH = rows * cellPx;
        int stride = imgW * 4;
        var pixels = new byte[imgH * stride];

        var features = report?.Features;
        var coast = features?.Coast;
        var nav = fused.Nav;
        fused.Layers.TryGetValue("Cliff", out var cliffMask);
        fused.Layers.TryGetValue("Farmland", out var farmlandMask);
        var roads = fused.RoadGrid;
        var flowers = fused.PassableFlowerMask;
        var flowerBuf = fused.FlowerBufferMask;
        var spouts = fused.WaterfallSpoutMask;
        var colliders = fused.PhysicalColliderMask;

        // 1. Base full-island terrain raster (ocean, dock, beaches, elevation tiers, roads, flowers, obstacles).
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                bool isOcean = coast is not null ? coast.Ocean[r, c] : fused.CoastGround[r, c] == ZoneSea;
                bool isDock = coast is not null && coast.DockMask[r, c];
                bool isInlandWater = fused.InlandWaterMask[r, c];
                bool isSpout = spouts is not null && spouts[r, c];
                bool isCliff = cliffMask is not null && cliffMask[r, c];
                int tier = isInlandWater ? fused.WaterElevationGrid[r, c] : fused.LandElevationGrid[r, c];

                bool active = filter.IsOverview
                    || (filter.IsWater ? (isOcean || isInlandWater || isSpout) : (!isOcean && !isInlandWater && tier == filter.LayerNumber));

                (byte B, byte G, byte R, byte A) col;
                if (isDock)
                {
                    col = ColDock;
                }
                else if (isOcean)
                {
                    col = ColOcean;
                }
                else if (isSpout)
                {
                    col = ColWaterfall;
                }
                else if (isInlandWater)
                {
                    col = fused.WaterElevationGrid[r, c] > 0 ? ColInlandWaterHigh : ColInlandWater0;
                }
                else if (isCliff)
                {
                    col = ColCliff;
                }
                else if (colliders is not null && colliders[r, c] && (flowers is null || !flowers[r, c]))
                {
                    col = ColBlocked;
                }
                else if (nav.Coverage[r, c] < 0.35f)
                {
                    col = ColBlocked;
                }
                else if (flowers is not null && flowers[r, c])
                {
                    col = ColFlower;
                }
                else if (roads is not null && roads[r, c] != 0)
                {
                    col = ColRoad;
                }
                else if (farmlandMask is not null && farmlandMask[r, c])
                {
                    col = ColFarmland;
                }
                else if ((flowerBuf is not null && flowerBuf[r, c]) || nav.Flags[r, c] == 8)
                {
                    col = ColBuffer;
                }
                else if (fused.CoastGround[r, c] == ZoneBeach || (coast is not null && coast.ShallowShoal[r, c]))
                {
                    col = ColBeach;
                }
                else
                {
                    col = GetLandTint(tier);
                }

                if (!active)
                    col = Dim(col, 0.25);

                FillRect(pixels, imgW, imgH, stride, c * cellPx, r * cellPx, cellPx, cellPx, col);
            }
        }

        // 2. Sub-cell 5cm physical obstacle detail (buildings, fences, props, walls) on flat dry land.
        if (nav.SubcellColliderMap is { } subMap && nav.SubcellScale > 0 && !filter.IsWater)
        {
            int subScale = nav.SubcellScale;
            if (subMap.GetLength(0) >= rows * subScale && subMap.GetLength(1) >= cols * subScale)
            {
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        if (fused.CoastGround[r, c] != ZoneGrass ||
                            fused.InlandWaterMask[r, c] ||
                            (coast is not null && (coast.Ocean[r, c] || coast.DockMask[r, c])) ||
                            (cliffMask is not null && cliffMask[r, c]) ||
                            (flowers is not null && flowers[r, c]))
                            continue;

                        if (!filter.IsOverview && fused.LandElevationGrid[r, c] != filter.LayerNumber)
                            continue;

                        int y0 = r * cellPx;
                        int x0 = c * cellPx;
                        int sr0 = r * subScale;
                        int sc0 = c * subScale;

                        for (int py = 0; py < cellPx; py++)
                        {
                            int sr = sr0 + (py * subScale) / cellPx;
                            int rowOff = (y0 + py) * stride;
                            for (int px = 0; px < cellPx; px++)
                            {
                                int sc = sc0 + (px * subScale) / cellPx;
                                byte sv = subMap[sr, sc];
                                if (sv == 2)
                                {
                                    int off = rowOff + (x0 + px) * 4;
                                    pixels[off] = ColBlocked.B;
                                    pixels[off + 1] = ColBlocked.G;
                                    pixels[off + 2] = ColBlocked.R;
                                    pixels[off + 3] = 255;
                                }
                            }
                        }
                    }
                }
            }
        }

        // 3. Fishing shoreline overlay (continuous coast contour + radius-2 inland lake banks).
        if (features is not null && overlays.ShowFishingSpots)
        {
            int dotR = Math.Max(2, (int)Math.Round(cellPx * 0.56));
            foreach (var spot in features.CoastalFishingSpots)
            {
                if (!filter.IsOverview && !filter.IsWater && spot.ElevationTier != filter.LayerNumber)
                    continue;
                int cx = spot.Col * cellPx + cellPx / 2;
                int cy = spot.Row * cellPx + cellPx / 2;
                DrawCircle(pixels, imgW, imgH, stride, cx, cy, dotR, ColFishingCoast);
            }

            foreach (var spot in features.InlandFishingSpots)
            {
                if (!filter.IsOverview && !filter.IsWater && spot.ElevationTier != filter.LayerNumber)
                    continue;
                int cx = spot.Col * cellPx + cellPx / 2;
                int cy = spot.Row * cellPx + cellPx / 2;
                DrawCircle(pixels, imgW, imgH, stride, cx, cy, dotR, ColFishingInland);
            }
        }

        // 4. Tree trunk anchors overlay (crisp outlined lime-green dots).
        if (features is not null && overlays.ShowTrees && !filter.IsWater)
        {
            int outerR = Math.Max(3, (int)Math.Round(cellPx * 0.68));
            int innerR = Math.Max(2, outerR - 1);
            foreach (var tree in features.Trees)
            {
                if (!filter.IsOverview && tree.ElevationTier != filter.LayerNumber)
                    continue;
                int cx = (int)Math.Round(tree.CenterCol * cellPx);
                int cy = (int)Math.Round(tree.CenterRow * cellPx);
                DrawCircle(pixels, imgW, imgH, stride, cx, cy, outerR, ColTreeOutline);
                DrawCircle(pixels, imgW, imgH, stride, cx, cy, innerR, ColTreeDot);
            }
        }

        // 5. Classified water-body bounding boxes with crisp ID tags (GroundPond / HighlandPond / WaterfallPool / 0-spawn).
        if (report is not null && overlays.ShowWaterBodyBoxes && report.WaterBodies.Count > 0)
        {
            foreach (var wb in report.WaterBodies)
            {
                if (!filter.IsOverview && !filter.IsWater && wb.ElevationTier != filter.LayerNumber)
                    continue;

                bool isSelected = selectedWater is not null &&
                    string.Equals(selectedWater.Id, wb.Id, StringComparison.OrdinalIgnoreCase);
                bool isInvalid = report.HasFishingLayer && !wb.IsFishingValid;

                var borderCol = isInvalid
                    ? ColBoxNoSpawn
                    : wb.Kind switch
                    {
                        WaterBodyKind.HighlandPond => ColBoxHighlandPond,
                        WaterBodyKind.WaterfallPool => ColBoxWaterfallPool,
                        _ => ColBoxGroundPond
                    };

                int rx = wb.WorldCol * cellPx - 1;
                int ry = wb.WorldRow * cellPx - 1;
                int rw = wb.Width * cellPx + 2;
                int rh = wb.Height * cellPx + 2;

                if (isSelected)
                {
                    DrawRectOutline(pixels, imgW, imgH, stride, rx - 2, ry - 2, rw + 4, rh + 4, 2, ColBoxSelected);
                }
                DrawRectOutline(pixels, imgW, imgH, stride, rx, ry, rw, rh, 2, borderCol);

                string tag = isInvalid ? $"{wb.Id}!" : wb.Id;
                DrawMicroTag(pixels, imgW, imgH, stride, rx, Math.Max(0, ry - 9), tag, borderCol);
            }
        }

        var wbBitmap = new WriteableBitmap(imgW, imgH, 96, 96, PixelFormats.Bgra32, null);
        wbBitmap.WritePixels(new Int32Rect(0, 0, imgW, imgH), pixels, stride, 0);
        wbBitmap.Freeze();
        return wbBitmap;
    }

    private static (byte B, byte G, byte R, byte A) GetLandTint(int tier)
    {
        if (tier <= 0) return ColClearGrass0;
        if (tier < ElevationTints.Length) return ElevationTints[tier];
        int extra = tier - ElevationTints.Length;
        byte b = (byte)Math.Min(155, 92 + extra * 12);
        byte g = (byte)Math.Min(145, 98 + extra * 8);
        byte r = (byte)Math.Min(165, 118 + extra * 10);
        return (b, g, r, 255);
    }

    private static (byte B, byte G, byte R, byte A) Dim((byte B, byte G, byte R, byte A) c, double factor)
    {
        const double bgB = 30, bgG = 28, bgR = 26;
        return (
            (byte)Math.Clamp(bgB + (c.B - bgB) * factor, 0, 255),
            (byte)Math.Clamp(bgG + (c.G - bgG) * factor, 0, 255),
            (byte)Math.Clamp(bgR + (c.R - bgR) * factor, 0, 255),
            255);
    }

    private static void FillRect(byte[] pixels, int imgW, int imgH, int stride, int x0, int y0, int w, int h,
        (byte B, byte G, byte R, byte A) col)
    {
        int xMax = Math.Min(imgW, x0 + w);
        int yMax = Math.Min(imgH, y0 + h);
        for (int y = Math.Max(0, y0); y < yMax; y++)
        {
            int rowOff = y * stride;
            for (int x = Math.Max(0, x0); x < xMax; x++)
            {
                int off = rowOff + x * 4;
                pixels[off] = col.B;
                pixels[off + 1] = col.G;
                pixels[off + 2] = col.R;
                pixels[off + 3] = col.A;
            }
        }
    }

    private static void DrawRectOutline(
        byte[] pixels, int imgW, int imgH, int stride,
        int x0, int y0, int w, int h, int thickness,
        (byte B, byte G, byte R, byte A) col)
    {
        FillRect(pixels, imgW, imgH, stride, x0, y0, w, thickness, col);
        FillRect(pixels, imgW, imgH, stride, x0, y0 + h - thickness, w, thickness, col);
        FillRect(pixels, imgW, imgH, stride, x0, y0, thickness, h, col);
        FillRect(pixels, imgW, imgH, stride, x0 + w - thickness, y0, thickness, h, col);
    }

    private static void DrawMicroTag(
        byte[] pixels, int imgW, int imgH, int stride,
        int x0, int y0, string text, (byte B, byte G, byte R, byte A) accent)
    {
        int totalW = 3;
        foreach (char ch in text)
            totalW += GlyphWidth(ch) + 1;
        int tagH = 8;
        int px = Math.Clamp(x0, 0, Math.Max(0, imgW - totalW));
        int py = Math.Clamp(y0, 0, Math.Max(0, imgH - tagH));

        FillRect(pixels, imgW, imgH, stride, px, py, totalW, tagH, ColTagBg);
        FillRect(pixels, imgW, imgH, stride, px, py, 2, tagH, accent);

        int cursorX = px + 3;
        foreach (char ch in text)
        {
            byte[] rows = GetMicroGlyph(ch);
            int gw = GlyphWidth(ch);
            for (int r = 0; r < rows.Length; r++)
            {
                int yy = py + 1 + r;
                if ((uint)yy >= (uint)imgH) continue;
                int rowOff = yy * stride;
                byte mask = rows[r];
                for (int c = 0; c < gw; c++)
                {
                    if ((mask & (1 << (gw - 1 - c))) == 0) continue;
                    int xx = cursorX + c;
                    if ((uint)xx >= (uint)imgW) continue;
                    int off = rowOff + xx * 4;
                    pixels[off] = ColTagFg.B;
                    pixels[off + 1] = ColTagFg.G;
                    pixels[off + 2] = ColTagFg.R;
                    pixels[off + 3] = 255;
                }
            }
            cursorX += gw + 1;
        }
    }

    private static int GlyphWidth(char ch) => ch switch
    {
        'W' or 'w' => 5,
        '!' => 1,
        _ => 3
    };

    private static byte[] GetMicroGlyph(char ch) => ch switch
    {
        'W' or 'w' => [0b10001, 0b10001, 0b10101, 0b10101, 0b01010],
        '0' => [0b111, 0b101, 0b101, 0b101, 0b111],
        '1' => [0b010, 0b110, 0b010, 0b010, 0b111],
        '2' => [0b111, 0b001, 0b111, 0b100, 0b111],
        '3' => [0b111, 0b001, 0b111, 0b001, 0b111],
        '4' => [0b101, 0b101, 0b111, 0b001, 0b001],
        '5' => [0b111, 0b100, 0b111, 0b001, 0b111],
        '6' => [0b111, 0b100, 0b111, 0b101, 0b111],
        '7' => [0b111, 0b001, 0b010, 0b010, 0b010],
        '8' => [0b111, 0b101, 0b111, 0b101, 0b111],
        '9' => [0b111, 0b101, 0b111, 0b001, 0b111],
        '!' => [0b1, 0b1, 0b1, 0b0, 0b1],
        _ => [0, 0, 0, 0, 0]
    };

    private static void DrawCircle(byte[] pixels, int imgW, int imgH, int stride, int cx, int cy, int radius,
        (byte B, byte G, byte R, byte A) col)
    {
        int r2 = radius * radius;
        int yMin = Math.Max(0, cy - radius);
        int yMax = Math.Min(imgH - 1, cy + radius);
        int xMin = Math.Max(0, cx - radius);
        int xMax = Math.Min(imgW - 1, cx + radius);
        for (int y = yMin; y <= yMax; y++)
        {
            int dy = y - cy;
            int dy2 = dy * dy;
            int rowOff = y * stride;
            for (int x = xMin; x <= xMax; x++)
            {
                int dx = x - cx;
                if (dx * dx + dy2 > r2) continue;
                int off = rowOff + x * 4;
                pixels[off] = col.B;
                pixels[off + 1] = col.G;
                pixels[off + 2] = col.R;
                pixels[off + 3] = col.A;
            }
        }
    }
}
