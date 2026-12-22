namespace BetterPetitPlanet.App.Pages;

public static partial class BlueprintDiffRenderer
{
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
