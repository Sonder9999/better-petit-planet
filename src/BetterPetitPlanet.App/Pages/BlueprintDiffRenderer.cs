using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Automation.IslandCache;

using BetterPetitPlanet.Automation.Modules.BlueprintGuide;

namespace BetterPetitPlanet.App.Pages;

public readonly record struct IslandCacheOverlayOptions(
    bool ShowFishingSpots = false,
    bool ShowTrees = false,
    bool ShowWaterBodyBoxes = false);

/// <summary>
/// Renders a BlueprintDiffResult onto a crisp BGRA32 WriteableBitmap (pixel-exact,
/// Litematica-style directional semantic colors, 5x5 major gridlines, Plaza border,
/// and optional focused zone highlight or cropped mini-overlay view).
/// </summary>
public static class BlueprintDiffRenderer
{
    public const int DefaultCellPx = 6;

    // BGRA byte order
    private static readonly (byte B, byte G, byte R, byte A) ColVoid = (40, 38, 35, 255);
    private static readonly (byte B, byte G, byte R, byte A) ColAlignedEmpty = (58, 63, 59, 255);
    private static readonly (byte B, byte G, byte R, byte A) ColAlignedFeature = (100, 148, 98, 255);
    private static readonly (byte B, byte G, byte R, byte A) ColAlignedWater = (118, 134, 92, 255);

    private static readonly (byte B, byte G, byte R, byte A) ColTooLow1 = (246, 152, 68, 255);    // #4498F6 sky blue (+1)
    private static readonly (byte B, byte G, byte R, byte A) ColTooLow2 = (224, 92, 34, 255);     // #225CE0 deep blue (+2+)
    private static readonly (byte B, byte G, byte R, byte A) ColTooHigh1 = (38, 128, 246, 255);   // #F68026 orange (-1)
    private static readonly (byte B, byte G, byte R, byte A) ColTooHigh2 = (46, 56, 226, 255);    // #E2382E red-orange (-2+)
    private static readonly (byte B, byte G, byte R, byte A) ColMissingWater = (218, 198, 24, 255); // #18C6DA cyan/teal
    private static readonly (byte B, byte G, byte R, byte A) ColExtraWater = (234, 72, 168, 255);   // #A848EA purple
    private static readonly (byte B, byte G, byte R, byte A) ColWaterMismatch = (220, 118, 136, 255);

    private static readonly (byte B, byte G, byte R, byte A) ColPlazaFill = (82, 80, 74, 255);
    private static readonly (byte B, byte G, byte R, byte A) ColPlazaBorder = (93, 200, 244, 255); // #F4C85D cream-yellow
    private static readonly (byte B, byte G, byte R, byte A) ColFocusBorder = (93, 200, 244, 255);
    private static readonly (byte B, byte G, byte R, byte A) ColGridMajor = (96, 92, 86, 255);
    private static readonly (byte B, byte G, byte R, byte A) ColGridMinor = (52, 50, 47, 255);

    public static WriteableBitmap RenderDiffBitmap(
        BlueprintDiffResult diff,
        BlueprintLayerFilter filter,
        BlueprintZoneItem? focusedZone = null,
        int cellPx = DefaultCellPx,
        GridRect? cropCells = null)
    {
        int x0 = cropCells is { } c ? Math.Clamp(c.X, 0, diff.Width - 1) : 0;
        int y0 = cropCells is { } c2 ? Math.Clamp(c2.Y, 0, diff.Height - 1) : 0;
        int viewW = cropCells is { } c3 ? Math.Clamp(c3.Width, 1, diff.Width - x0) : diff.Width;
        int viewH = cropCells is { } c4 ? Math.Clamp(c4.Height, 1, diff.Height - y0) : diff.Height;

        int imgW = viewW * cellPx;
        int imgH = viewH * cellPx;
        int stride = imgW * 4;
        var pixels = new byte[imgH * stride];

        for (int vy = 0; vy < viewH; vy++)
        {
            int gy = y0 + vy;
            for (int vx = 0; vx < viewW; vx++)
            {
                int gx = x0 + vx;
                var cell = diff.Cells[gy, gx];
                bool isPlaza = diff.PlazaRect is { } pr && pr.Contains(gx, gy);
                bool activeLayer = BlueprintDiffEngine.MatchesLayerFilter(cell, filter);
                bool inFocusedZone = focusedZone is not null && cell.ZoneId == focusedZone.Id;

                var col = ResolveCellColor(cell, isPlaza, activeLayer, inFocusedZone);
                FillCellPixels(pixels, stride, vx * cellPx, vy * cellPx, cellPx, col, gx, gy);
            }
        }

        // Draw Plaza anchor border (x=79..99, y=64..91 for Hexia)
        if (diff.PlazaRect is { } plaza)
        {
            DrawCellRectBorder(
                pixels, imgW, imgH, stride,
                plaza.X - x0, plaza.Y - y0, plaza.Width, plaza.Height,
                cellPx, thickness: 2, ColPlazaBorder);
        }

        // Draw focused zone bounding box
        if (focusedZone is not null)
        {
            DrawCellRectBorder(
                pixels, imgW, imgH, stride,
                focusedZone.MinX - x0, focusedZone.MinY - y0, focusedZone.Width, focusedZone.Height,
                cellPx, thickness: 2, ColFocusBorder);
        }

        var wb = new WriteableBitmap(imgW, imgH, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, imgW, imgH), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    public static WriteableBitmap RenderLiveOnlyBitmap(BlueprintGrid live, int cellPx = DefaultCellPx)
    {
        var emptyDiff = BlueprintDiffEngine.ComputeDiff(live, live);
        return RenderDiffBitmap(emptyDiff, BlueprintLayerFilter.DeltaOverview, null, cellPx);
    }

    // Topographic palette for LiveCache & BlueprintOnly views (BGRA byte order)
    private static readonly (byte B, byte G, byte R, byte A) ColTopoGround0 = (72, 102, 74, 255);    // 0 flat grass
    private static readonly (byte B, byte G, byte R, byte A)[] TopoLandPalette =
    [
        (84, 146, 104, 255),   // 1 meadow green      #689254
        (92, 174, 178, 255),   // 2 warm olive-gold   #B2AE5C
        (84, 144, 214, 255),   // 3 amber-ochre       #D69054
        (104, 106, 214, 255),  // 4 terracotta        #D66A68
        (146, 98, 196, 255),   // 5 muted rose-plum   #C46292
        (188, 114, 168, 255),  // 6 alpine lavender   #A872BC
        (210, 146, 142, 255),  // 7 slate periwinkle  #8E92D2
        (214, 184, 152, 255),  // 8 glacial sky-blue  #98B8D6
        (218, 210, 190, 255),  // 9 high-altitude frost #BED2DA
        (236, 232, 224, 255),  // 10 snowcap          #E0E8EC
    ];
    private static readonly (byte B, byte G, byte R, byte A) ColTopoWater0 = (196, 134, 44, 255);    // 0 water cerulean
    private static readonly (byte B, byte G, byte R, byte A) ColTopoWaterHigh = (232, 186, 66, 255); // 1+ water sky cyan
    private static readonly (byte B, byte G, byte R, byte A) ColTopoWaterfall = (248, 232, 148, 255);// waterfall spout
    private static readonly (byte B, byte G, byte R, byte A) ColTopoFarmland = (78, 118, 146, 255);  // farmland soil
    private static readonly (byte B, byte G, byte R, byte A) ColTopoCliff = (74, 86, 112, 255);      // cliff tint
    private static readonly (byte B, byte G, byte R, byte A) ColTopoCollider = (64, 62, 68, 255);    // solid obstacle
    private static readonly (byte B, byte G, byte R, byte A) ColWaterBoxBorder = (248, 234, 96, 255);// bright cyan-yellow
    private static readonly (byte B, byte G, byte R, byte A) ColFishingCoast = (255, 224, 96, 255);  // #60E0FF bright sky-cyan
    private static readonly (byte B, byte G, byte R, byte A) ColFishingInland = (242, 238, 128, 255);// #80EEF2 aqua-cyan
    private static readonly (byte B, byte G, byte R, byte A) ColTreeDot = (145, 245, 130, 255);      // #82F591 lime-green
    private static readonly (byte B, byte G, byte R, byte A) ColTreeOutline = (28, 42, 26, 255);     // dark outline for crisp dots

    /// <summary>
    /// Returns a distinct, graduated topographic color (BGRA) for any land elevation tier (0..N).
    /// Layers 1..10 use a curated hypsometric ramp; layers > 10 generate distinct pastel-alpine tints.
    /// </summary>
    public static (byte B, byte G, byte R, byte A) GetLandElevationColor(int elevation)
    {
        if (elevation <= 0)
            return ColTopoGround0;

        int idx = elevation - 1;
        if (idx < TopoLandPalette.Length)
            return TopoLandPalette[idx];

        // Smooth procedural distinct colors for extreme elevations (> 10)
        int extra = idx - TopoLandPalette.Length;
        double hueDeg = (210.0 + extra * 47.0) % 360.0;
        double sat = 0.34;
        double lum = Math.Min(0.92, 0.76 + (extra % 4) * 0.04);
        return HSLToBGRA(hueDeg, sat, lum);
    }

    public static string GetLandElevationHex(int elevation)
    {
        var (b, g, r, _) = GetLandElevationColor(elevation);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static (byte B, byte G, byte R, byte A) HSLToBGRA(double hDeg, double s, double l)
    {
        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double hPrime = (hDeg % 360.0) / 60.0;
        double x = c * (1.0 - Math.Abs(hPrime % 2.0 - 1.0));
        (double r1, double g1, double b1) = hPrime switch
        {
            < 1.0 => (c, x, 0.0),
            < 2.0 => (x, c, 0.0),
            < 3.0 => (0.0, c, x),
            < 4.0 => (0.0, x, c),
            < 5.0 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        double m = l - c * 0.5;
        byte r = (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255);
        return (b, g, r, 255);
    }

    /// <summary>
    /// Renders pure local cache terrain (dynamic 0..N elevation tiers, water bodies, waterfall spouts,
    /// farmland, cliffs, physical colliders, Plaza anchor, and optional highlighted water-body box).
    /// </summary>
    public static WriteableBitmap RenderLiveCacheBitmap(
        GameCacheFusionResult fused,
        IslandDiagnosticsReport? report,
        BlueprintGrid liveGrid,
        BlueprintLayerFilter filter,
        WaterBodyOverlayItem? highlightWater = null,
        int cellPx = DefaultCellPx,
        IslandCacheOverlayOptions overlays = default)
    {
        int w = liveGrid.Width;
        int h = liveGrid.Height;
        int srcH = fused.InlandWaterMask.GetLength(0);
        int srcW = fused.InlandWaterMask.GetLength(1);
        bool useHexia = report is not null
            && report.IsHexiaAligned
            && w == PetitMakerBlueprintParser.HexiaWidth
            && h == PetitMakerBlueprintParser.HexiaHeight
            && srcW >= IslandTerrainDiagnostics.HexiaOffsetX + w
            && srcH >= IslandTerrainDiagnostics.HexiaOffsetY + h;

        int ox = useHexia ? IslandTerrainDiagnostics.HexiaOffsetX : 0;
        int oy = useHexia ? IslandTerrainDiagnostics.HexiaOffsetY : 0;

        fused.Layers.TryGetValue("Cliff", out var cliffMask);
        fused.Layers.TryGetValue("Farmland", out var farmlandMask);
        var colliderMask = fused.PhysicalColliderMask;
        var spoutMask = fused.WaterfallSpoutMask;

        int imgW = w * cellPx;
        int imgH = h * cellPx;
        int stride = imgW * 4;
        var pixels = new byte[imgH * stride];

        for (int gy = 0; gy < h; gy++)
        {
            int sr = gy + oy;
            bool rowValid = (uint)sr < (uint)srcH;
            for (int gx = 0; gx < w; gx++)
            {
                var cell = liveGrid.Cells[gy, gx];
                bool isPlaza = liveGrid.PlazaRect is { } pr && pr.Contains(gx, gy);
                bool activeLayer = MatchesBlueprintCellFilter(cell, filter);

                int sc = gx + ox;
                bool srcValid = rowValid && (uint)sc < (uint)srcW;
                bool isSpout = srcValid && spoutMask is not null && spoutMask[sr, sc];
                bool isCliff = srcValid && cliffMask is not null && cliffMask[sr, sc];
                bool isFarmland = srcValid && farmlandMask is not null && farmlandMask[sr, sc];
                bool isCollider = srcValid && colliderMask is not null && colliderMask[sr, sc];

                var col = ResolveTopoColor(cell, isPlaza, isSpout, isCliff, isFarmland, isCollider, activeLayer);
                if (highlightWater is not null && highlightWater.ContainsCell(gx, gy))
                {
                    col = BrightenColor(col, 1.24);
                }

                FillCellPixels(pixels, stride, gx * cellPx, gy * cellPx, cellPx, col, gx, gy);
            }
        }

        if (liveGrid.PlazaRect is { } plaza)
        {
            DrawCellRectBorder(pixels, imgW, imgH, stride, plaza.X, plaza.Y, plaza.Width, plaza.Height, cellPx, 2, ColPlazaBorder);
        }

        if (highlightWater is not null)
        {
            DrawCellRectBorder(
                pixels, imgW, imgH, stride,
                highlightWater.MinX, highlightWater.MinY, highlightWater.Width, highlightWater.Height,
                cellPx, thickness: 2, ColWaterBoxBorder);
        }

        if (report?.Features is { } features)
        {
            bool matchesTier(int tier) => filter.IsOverview || filter.IsWater || tier == filter.LayerNumber;

            if (overlays.ShowFishingSpots)
            {
                foreach (var spot in features.CoastalFishingSpots)
                {
                    int gx = spot.Col - ox;
                    int gy = spot.Row - oy;
                    if ((uint)gx < (uint)w && (uint)gy < (uint)h && matchesTier(spot.ElevationTier))
                        DrawFishingSpotMarker(pixels, imgW, imgH, stride, gx, gy, cellPx, ColFishingCoast);
                }

                foreach (var spot in features.InlandFishingSpots)
                {
                    int gx = spot.Col - ox;
                    int gy = spot.Row - oy;
                    if ((uint)gx < (uint)w && (uint)gy < (uint)h && matchesTier(spot.ElevationTier))
                        DrawFishingSpotMarker(pixels, imgW, imgH, stride, gx, gy, cellPx, ColFishingInland);
                }
            }

            if (overlays.ShowTrees && !filter.IsWater)
            {
                int outerR = Math.Max(3, (int)Math.Round(cellPx * 0.68));
                int innerR = Math.Max(2, outerR - 1);
                foreach (var tree in features.Trees)
                {
                    if (!filter.IsOverview && tree.ElevationTier != filter.LayerNumber)
                        continue;
                    double gx = tree.CenterCol - ox;
                    double gy = tree.CenterRow - oy;
                    if (gx < 0 || gy < 0 || gx >= w || gy >= h)
                        continue;
                    int cx = (int)Math.Round(gx * cellPx);
                    int cy = (int)Math.Round(gy * cellPx);
                    DrawFilledCircle(pixels, imgW, imgH, stride, cx, cy, outerR, ColTreeOutline);
                    DrawFilledCircle(pixels, imgW, imgH, stride, cx, cy, innerR, ColTreeDot);
                }
            }
        }

        var wb = new WriteableBitmap(imgW, imgH, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, imgW, imgH), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    /// <summary>
    /// Renders pure imported PetitMaker blueprint preview (elevation layers, water layers,
    /// Plaza border, and optional focused zone highlight).
    /// </summary>
    public static WriteableBitmap RenderBlueprintOnlyBitmap(
        BlueprintGrid blueprint,
        BlueprintLayerFilter filter,
        BlueprintZoneItem? focusedZone = null,
        int cellPx = DefaultCellPx)
    {
        int w = blueprint.Width;
        int h = blueprint.Height;
        int imgW = w * cellPx;
        int imgH = h * cellPx;
        int stride = imgW * 4;
        var pixels = new byte[imgH * stride];

        for (int gy = 0; gy < h; gy++)
        {
            for (int gx = 0; gx < w; gx++)
            {
                var cell = blueprint.Cells[gy, gx];
                bool isPlaza = blueprint.PlazaRect is { } pr && pr.Contains(gx, gy);
                bool activeLayer = MatchesBlueprintCellFilter(cell, filter);
                var col = ResolveTopoColor(cell, isPlaza, false, false, false, false, activeLayer);
                FillCellPixels(pixels, stride, gx * cellPx, gy * cellPx, cellPx, col, gx, gy);
            }
        }

        if (blueprint.PlazaRect is { } plaza)
        {
            DrawCellRectBorder(pixels, imgW, imgH, stride, plaza.X, plaza.Y, plaza.Width, plaza.Height, cellPx, 2, ColPlazaBorder);
        }

        if (focusedZone is not null)
        {
            DrawCellRectBorder(
                pixels, imgW, imgH, stride,
                focusedZone.MinX, focusedZone.MinY, focusedZone.Width, focusedZone.Height,
                cellPx, thickness: 2, ColFocusBorder);
        }

        var wb = new WriteableBitmap(imgW, imgH, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, imgW, imgH), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    private static bool MatchesBlueprintCellFilter(BlueprintCell cell, BlueprintLayerFilter filter)
    {
        if (!cell.IsBuildable) return false;
        if (filter.IsOverview) return true;
        if (filter.IsWater) return cell.IsWater;
        return cell.IsMountain && cell.Elevation == filter.LayerNumber;
    }

    private static (byte B, byte G, byte R, byte A) ResolveTopoColor(
        BlueprintCell cell,
        bool isPlaza,
        bool isSpout,
        bool isCliff,
        bool isFarmland,
        bool isCollider,
        bool activeLayer)
    {
        if (isPlaza) return ColPlazaFill;
        if (!cell.IsBuildable) return ColVoid;

        (byte B, byte G, byte R, byte A) baseCol;
        if (cell.IsWater)
        {
            baseCol = isSpout
                ? ColTopoWaterfall
                : (cell.Elevation > 0 ? ColTopoWaterHigh : ColTopoWater0);
        }
        else if (cell.IsMountain)
        {
            baseCol = GetLandElevationColor(cell.Elevation);
        }
        else if (isFarmland)
        {
            baseCol = ColTopoFarmland;
        }
        else
        {
            baseCol = ColTopoGround0;
        }

        if (!cell.IsWater && isCliff)
        {
            baseCol = BlendColor(baseCol, ColTopoCliff, 0.32);
        }
        else if (!cell.IsWater && isCollider)
        {
            baseCol = BlendColor(baseCol, ColTopoCollider, 0.42);
        }

        return activeLayer ? baseCol : DimAndDesaturate(baseCol, 0.16);
    }

    private static (byte B, byte G, byte R, byte A) BlendColor(
        (byte B, byte G, byte R, byte A) a,
        (byte B, byte G, byte R, byte A) b,
        double t)
    {
        byte lerp(byte x, byte y) => (byte)Math.Clamp((int)Math.Round(x * (1.0 - t) + y * t), 0, 255);
        return (lerp(a.B, b.B), lerp(a.G, b.G), lerp(a.R, b.R), 255);
    }

    public static GridRect ComputeZoneCropRect(BlueprintDiffResult diff, BlueprintZoneItem zone, int paddingCells = 6)
    {
        int x0 = Math.Max(0, zone.MinX - paddingCells);
        int y0 = Math.Max(0, zone.MinY - paddingCells);
        int x1 = Math.Min(diff.Width - 1, zone.MaxX + paddingCells);
        int y1 = Math.Min(diff.Height - 1, zone.MaxY + paddingCells);
        return new GridRect(x0, y0, Math.Max(1, x1 - x0 + 1), Math.Max(1, y1 - y0 + 1));
    }

    private static (byte B, byte G, byte R, byte A) ResolveCellColor(
        DiffCell cell,
        bool isPlaza,
        bool activeLayer,
        bool inFocusedZone)
    {
        if (isPlaza) return ColPlazaFill;

        var baseCol = cell.Kind switch
        {
            DiffCellKind.OutOfBounds => ColVoid,
            DiffCellKind.AlignedEmpty => ColAlignedEmpty,
            DiffCellKind.AlignedFeature => cell.Target.IsWater ? ColAlignedWater : ColAlignedFeature,
            DiffCellKind.TooLow => cell.ElevationDelta >= 2 ? ColTooLow2 : ColTooLow1,
            DiffCellKind.TooHigh => cell.ElevationDelta <= -2 ? ColTooHigh2 : ColTooHigh1,
            DiffCellKind.MissingWater => ColMissingWater,
            DiffCellKind.ExtraWater => ColExtraWater,
            DiffCellKind.WaterElevationMismatch => ColWaterMismatch,
            _ => ColVoid,
        };

        if (!activeLayer && cell.Kind != DiffCellKind.OutOfBounds)
        {
            return DimAndDesaturate(baseCol, 0.14);
        }

        if (inFocusedZone && cell.IsMismatch)
        {
            return BrightenColor(baseCol, 1.12);
        }

        return baseCol;
    }

    private static void FillCellPixels(
        byte[] pixels,
        int stride,
        int px0,
        int py0,
        int cellPx,
        (byte B, byte G, byte R, byte A) col,
        int gx,
        int gy)
    {
        bool majorX = (gx % 5) == 0;
        bool majorY = (gy % 5) == 0;

        for (int dy = 0; dy < cellPx; dy++)
        {
            int rowOff = (py0 + dy) * stride;
            bool isTopEdge = dy == 0;
            for (int dx = 0; dx < cellPx; dx++)
            {
                bool isLeftEdge = dx == 0;
                var pxCol = col;
                if (cellPx >= 5)
                {
                    if ((isTopEdge && majorY) || (isLeftEdge && majorX))
                        pxCol = Blend(col, ColGridMajor, 0.45);
                    else if (isTopEdge || isLeftEdge)
                        pxCol = Blend(col, ColGridMinor, 0.22);
                }

                int off = rowOff + (px0 + dx) * 4;
                pixels[off] = pxCol.B;
                pixels[off + 1] = pxCol.G;
                pixels[off + 2] = pxCol.R;
                pixels[off + 3] = pxCol.A;
            }
        }
    }

    private static void DrawCellRectBorder(
        byte[] pixels,
        int imgW,
        int imgH,
        int stride,
        int cellX,
        int cellY,
        int cellW,
        int cellH,
        int cellPx,
        int thickness,
        (byte B, byte G, byte R, byte A) col)
    {
        int x0 = cellX * cellPx;
        int y0 = cellY * cellPx;
        int x1 = (cellX + cellW) * cellPx - 1;
        int y1 = (cellY + cellH) * cellPx - 1;

        for (int t = 0; t < thickness; t++)
        {
            DrawHLine(pixels, imgW, imgH, stride, x0, x1, y0 + t, col);
            DrawHLine(pixels, imgW, imgH, stride, x0, x1, y1 - t, col);
            DrawVLine(pixels, imgW, imgH, stride, x0 + t, y0, y1, col);
            DrawVLine(pixels, imgW, imgH, stride, x1 - t, y0, y1, col);
        }
    }

    private static void DrawHLine(byte[] pixels, int w, int h, int stride, int x0, int x1, int y, (byte B, byte G, byte R, byte A) col)
    {
        if ((uint)y >= (uint)h) return;
        int left = Math.Max(0, x0);
        int right = Math.Min(w - 1, x1);
        int rowOff = y * stride;
        for (int x = left; x <= right; x++)
        {
            int off = rowOff + x * 4;
            pixels[off] = col.B;
            pixels[off + 1] = col.G;
            pixels[off + 2] = col.R;
            pixels[off + 3] = col.A;
        }
    }

    private static void DrawFishingSpotMarker(
        byte[] pixels, int imgW, int imgH, int stride,
        int gx, int gy, int cellPx, (byte B, byte G, byte R, byte A) col)
    {
        int x0 = gx * cellPx;
        int y0 = gy * cellPx;
        int inset = cellPx >= 6 ? 1 : 0;
        for (int dy = inset; dy < cellPx - inset; dy++)
        {
            int py = y0 + dy;
            if ((uint)py >= (uint)imgH) continue;
            int rowOff = py * stride;
            for (int dx = inset; dx < cellPx - inset; dx++)
            {
                int px = x0 + dx;
                if ((uint)px >= (uint)imgW) continue;
                int off = rowOff + px * 4;
                pixels[off] = col.B;
                pixels[off + 1] = col.G;
                pixels[off + 2] = col.R;
                pixels[off + 3] = col.A;
            }
        }
    }

    private static void DrawFilledCircle(
        byte[] pixels, int imgW, int imgH, int stride,
        int cx, int cy, int radius, (byte B, byte G, byte R, byte A) col)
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

    private static void DrawVLine(byte[] pixels, int w, int h, int stride, int x, int y0, int y1, (byte B, byte G, byte R, byte A) col)
    {
        if ((uint)x >= (uint)w) return;
        int top = Math.Max(0, y0);
        int bottom = Math.Min(h - 1, y1);
        for (int y = top; y <= bottom; y++)
        {
            int off = y * stride + x * 4;
            pixels[off] = col.B;
            pixels[off + 1] = col.G;
            pixels[off + 2] = col.R;
            pixels[off + 3] = col.A;
        }
    }

    private static (byte B, byte G, byte R, byte A) DimAndDesaturate((byte B, byte G, byte R, byte A) c, double factor)
    {
        const double bgB = 42, bgG = 40, bgR = 37;
        double lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
        return (
            (byte)Math.Clamp(bgB + (lum - bgB) * factor, 0, 255),
            (byte)Math.Clamp(bgG + (lum - bgG) * factor, 0, 255),
            (byte)Math.Clamp(bgR + (lum - bgR) * factor, 0, 255),
            c.A);
    }

    private static (byte B, byte G, byte R, byte A) BrightenColor((byte B, byte G, byte R, byte A) c, double factor) => (
        (byte)Math.Clamp(c.B * factor, 0, 255),
        (byte)Math.Clamp(c.G * factor, 0, 255),
        (byte)Math.Clamp(c.R * factor, 0, 255),
        c.A);

    private static (byte B, byte G, byte R, byte A) Blend(
        (byte B, byte G, byte R, byte A) a,
        (byte B, byte G, byte R, byte A) b,
        double alpha) => (
        (byte)Math.Clamp(a.B * (1 - alpha) + b.B * alpha, 0, 255),
        (byte)Math.Clamp(a.G * (1 - alpha) + b.G * alpha, 0, 255),
        (byte)Math.Clamp(a.R * (1 - alpha) + b.R * alpha, 0, 255),
        255);
}
