using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

/// <summary>
/// Detects the 16x16 region-load chunk lattice on a stitched map canvas
/// and rectifies each chunk piecewise-linearly into an exact square.
/// </summary>
public static class MapChunkGridDetector
{
    public const int ChunkSize = 16;
    public const int MaxWorldChunksX = 13;
    public const int MaxWorldChunksY = 9;
    public const int MaxRectifiedEdgePx = 4096;

    public static Mat DetectGreenGridMask(Mat bgr)
    {
        int h = bgr.Rows, w = bgr.Cols;
        using var green = new Mat(h, w, MatType.CV_32FC1);
        unsafe
        {
            byte* sPtr = bgr.DataPointer;
            float* gPtr = (float*)green.DataPointer;
            long sStep = bgr.Step();
            long gStep = green.Step() / sizeof(float);
            for (int y = 0; y < h; y++)
            {
                byte* sRow = sPtr + y * sStep;
                float* gRow = gPtr + y * gStep;
                for (int x = 0; x < w; x++)
                {
                    int o = x * 3;
                    gRow[x] = sRow[o + 1] + 0.45f * sRow[o + 2] - 1.45f * sRow[o];
                }
            }
        }

        using var blurred = new Mat();
        Cv2.GaussianBlur(green, blurred, new Size(0, 0), 9.0);
        var mask = new Mat(h, w, MatType.CV_8UC1);
        unsafe
        {
            byte* sPtr = bgr.DataPointer;
            float* gPtr = (float*)green.DataPointer;
            float* bPtr = (float*)blurred.DataPointer;
            byte* mPtr = mask.DataPointer;
            long sStep = bgr.Step();
            long gStep = green.Step() / sizeof(float);
            long bStep = blurred.Step() / sizeof(float);
            long mStep = mask.Step();
            for (int y = 0; y < h; y++)
            {
                byte* sRow = sPtr + y * sStep;
                float* gRow = gPtr + y * gStep;
                float* bRow = bPtr + y * bStep;
                byte* mRow = mPtr + y * mStep;
                for (int x = 0; x < w; x++)
                {
                    int o = x * 3;
                    byte bv = sRow[o], gv = sRow[o + 1], rv = sRow[o + 2];
                    mRow[x] = (gRow[x] - bRow[x] > 10.0f && gv > bv + 8 && gv > rv + 6) ? (byte)255 : (byte)0;
                }
            }
        }
        return mask;
    }

    private static List<(double Pos, double Val)> FindProminentPeaks(double[] profile, int minDist, double minStrength = 0.12)
    {
        int n = profile.Length;
        var smooth = new double[n];
        for (int i = 0; i < n; i++)
        {
            double l = i > 0 ? profile[i - 1] : 0.0;
            double c = profile[i];
            double r = i + 1 < n ? profile[i + 1] : 0.0;
            smooth[i] = 0.2 * l + 0.6 * c + 0.2 * r;
        }

        double maxVal = smooth.Max();
        if (maxVal < minStrength) return [];
        double thr = Math.Max(minStrength, maxVal * 0.30);

        var work = (double[])smooth.Clone();
        var peaks = new List<(double Pos, double Val)>();
        while (true)
        {
            int idx = 0;
            double val = work[0];
            for (int i = 1; i < n; i++)
            {
                if (work[i] > val)
                {
                    val = work[i];
                    idx = i;
                }
            }
            if (val < thr) break;

            double pos = idx;
            if (idx > 0 && idx < n - 1)
            {
                double lVal = smooth[idx - 1], cVal = smooth[idx], rVal = smooth[idx + 1];
                double denom = lVal + rVal - 2.0 * cVal;
                if (denom < -1e-9) pos += 0.5 * (lVal - rVal) / denom;
            }
            peaks.Add((pos, val));

            int lo = Math.Max(0, idx - minDist);
            int hi = Math.Min(n, idx + minDist + 1);
            for (int i = lo; i < hi; i++) work[i] = 0.0;
        }

        peaks.Sort((a, b) => a.Pos.CompareTo(b.Pos));
        return peaks;
    }

    private static (double[] Lines, double Period) DetectAxisLines(
        double[] profile,
        double periodMin,
        double periodMax,
        double marginExtendRatio = 0.45)
    {
        int n = profile.Length;
        var peaks = FindProminentPeaks(profile, (int)Math.Round(periodMin * 0.75));
        if (peaks.Count < 3) return ([], 0.0);

        var validDiffs = new List<double>();
        for (int i = 1; i < peaks.Count; i++)
        {
            double diff = peaks[i].Pos - peaks[i - 1].Pos;
            if (diff >= periodMin && diff <= periodMax) validDiffs.Add(diff);
        }
        if (validDiffs.Count == 0) return ([], 0.0);
        double period = MapSeamCompositor.Median([.. validDiffs]);

        double anchorPos = peaks.OrderByDescending(p => p.Val).First().Pos;
        var indexed = new Dictionary<int, (double Pos, double Val)>();
        foreach (var (pos, val) in peaks)
        {
            int k = (int)Math.Round((pos - anchorPos) / period);
            if (Math.Abs((pos - anchorPos) - k * period) <= period * 0.12)
            {
                if (!indexed.TryGetValue(k, out var prev) || val > prev.Val)
                    indexed[k] = (pos, val);
            }
        }
        if (indexed.Count < 3) return ([], 0.0);

        // Linear fit pos = slope * k + intercept
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        int cnt = indexed.Count;
        foreach (var kv in indexed)
        {
            double x = kv.Key, y = kv.Value.Pos;
            sx += x; sy += y; sxx += x * x; sxy += x * y;
        }
        double slope = (cnt * sxy - sx * sy) / Math.Max(1e-12, cnt * sxx - sx * sx);
        double intercept = (sy - slope * sx) / cnt;
        period = slope;

        int kMin = (int)Math.Floor((0.0 - intercept) / period);
        int kMax = (int)Math.Ceiling(((n - 1) - intercept) / period);
        var lines = new List<double>();
        for (int k = kMin; k <= kMax; k++)
        {
            double pred = slope * k + intercept;
            if (pred < -period * (1.0 - marginExtendRatio) || pred > (n - 1) + period * (1.0 - marginExtendRatio))
                continue;
            if (indexed.TryGetValue(k, out var measured) && Math.Abs(measured.Pos - pred) <= period * 0.08)
                lines.Add(measured.Pos);
            else
                lines.Add(pred);
        }
        return ([.. lines], period);
    }

    public static ChunkGrid? DetectChunkGrid(
        Mat stitchedBgr,
        double periodMin = 220.0,
        double periodMax = 750.0,
        ILogger? logger = null)
    {
        int h = stitchedBgr.Rows, w = stitchedBgr.Cols;
        if (h < periodMin * 2 || w < periodMin * 2) return null;

        using var mask = DetectGreenGridMask(stitchedBgr);
        var profX = new double[w];
        var profY = new double[h];

        unsafe
        {
            byte* mPtr = mask.DataPointer;
            long step = mask.Step();
            for (int y = 0; y < h; y++)
            {
                byte* row = mPtr + y * step;
                long rowSum = 0;
                for (int x = 0; x < w; x++)
                {
                    if (row[x] > 0)
                    {
                        profX[x] += 1.0;
                        rowSum++;
                    }
                }
                profY[y] = rowSum / (double)w;
            }
        }
        for (int x = 0; x < w; x++) profX[x] /= h;

        var (xLines, dx) = DetectAxisLines(profX, periodMin, periodMax);
        var (yLines, dy) = DetectAxisLines(profY, periodMin, periodMax);
        if (xLines.Length < 3 || yLines.Length < 3 || dx <= 0 || dy <= 0)
            return null;

        double ratio = dy / Math.Max(dx, 1e-6);
        if (ratio < 0.65 || ratio > 1.35)
        {
            logger?.LogWarning("Rejected implausible chunk aspect ratio: dx={Dx:F1}, dy={Dy:F1}", dx, dy);
            return null;
        }

        var grid = new ChunkGrid(xLines, yLines, dx, dy, ChunkSize);
        if (grid.ChunksX > MaxWorldChunksX || grid.ChunksY > MaxWorldChunksY)
        {
            logger?.LogWarning(
                "Rejected oversized chunk grid {Cx}x{Cy} (exceeds max world layout {MaxX}x{MaxY}).",
                grid.ChunksX, grid.ChunksY, MaxWorldChunksX, MaxWorldChunksY);
            return null;
        }

        logger?.LogInformation(
            "Detected region-load chunk grid: {Cx}x{Cy} chunks ({CellsX}x{CellsY} cells), pitch={Dx:F1}x{Dy:F1} px (Y/X={Ratio:F3})",
            grid.ChunksX, grid.ChunksY, grid.CellsX, grid.CellsY, dx, dy, grid.AspectRatioYOverX);
        return grid;
    }

    private static float[] PiecewiseAxisMap(double[] lines, int chunkPx)
    {
        int chunks = lines.Length - 1;
        int outLen = chunks * chunkPx;
        var map = new float[outLen];
        for (int i = 0; i < outLen; i++)
        {
            int idx = Math.Clamp(i / chunkPx, 0, chunks - 1);
            double frac = (i - idx * chunkPx) / (double)chunkPx;
            map[i] = (float)(lines[idx] + frac * (lines[idx + 1] - lines[idx]));
        }
        return map;
    }

    public static int ComputeBoundedCellPx(ChunkGrid grid, int requestedCellPx, int maxEdgePx = MaxRectifiedEdgePx)
    {
        int maxCells = Math.Max(1, Math.Max(grid.CellsX, grid.CellsY));
        int cap = Math.Max(256, maxEdgePx);
        int maxAllowedCellPx = Math.Max(8, cap / maxCells);
        return Math.Clamp(requestedCellPx, 8, maxAllowedCellPx);
    }

    public static (Mat SquareBgr, Mat SquareValid, Mat GridLineMask) RectifyToSquareChunks(
        Mat stitchedBgr,
        ChunkGrid grid,
        int cellPx = 32,
        Mat? validMask = null)
    {
        int effectiveCellPx = ComputeBoundedCellPx(grid, cellPx);
        int chunkPx = grid.ChunkSize * effectiveCellPx;
        float[] srcX = PiecewiseAxisMap(grid.XLines, chunkPx);
        float[] srcY = PiecewiseAxisMap(grid.YLines, chunkPx);
        int outW = srcX.Length;
        int outH = srcY.Length;

        using var mapX = new Mat(outH, outW, MatType.CV_32FC1);
        using var mapY = new Mat(outH, outW, MatType.CV_32FC1);
        unsafe
        {
            float* mxPtr = (float*)mapX.DataPointer;
            float* myPtr = (float*)mapY.DataPointer;
            long mxStep = mapX.Step() / sizeof(float);
            long myStep = mapY.Step() / sizeof(float);
            for (int y = 0; y < outH; y++)
            {
                float sy = srcY[y];
                float* mxRow = mxPtr + y * mxStep;
                float* myRow = myPtr + y * myStep;
                for (int x = 0; x < outW; x++)
                {
                    mxRow[x] = srcX[x];
                    myRow[x] = sy;
                }
            }
        }

        var squareBgr = new Mat();
        Cv2.Remap(stitchedBgr, squareBgr, mapX, mapY, InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.All(0));

        int h = stitchedBgr.Rows, w = stitchedBgr.Cols;
        using var baseValid = validMask is not null ? validMask.Clone() : new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        var squareValid = new Mat();
        Cv2.Remap(baseValid, squareValid, mapX, mapY, InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        unsafe
        {
            byte* vPtr = squareValid.DataPointer;
            long vStep = squareValid.Step();
            for (int y = 0; y < outH; y++)
            {
                bool yIn = srcY[y] >= 0f && srcY[y] <= h - 1f;
                byte* vRow = vPtr + y * vStep;
                for (int x = 0; x < outW; x++)
                {
                    bool xIn = srcX[x] >= 0f && srcX[x] <= w - 1f;
                    vRow[x] = (yIn && xIn && vRow[x] > 0) ? (byte)255 : (byte)0;
                }
            }
        }

        using var rawGridMask = DetectGreenGridMask(stitchedBgr);
        var gridLineMask = new Mat();
        Cv2.Remap(rawGridMask, gridLineMask, mapX, mapY, InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));

        int borderHalf = Math.Max(3, effectiveCellPx / 8);
        for (int k = 0; k <= grid.ChunksX; k++)
        {
            int x = k * chunkPx;
            int x1 = Math.Max(0, x - borderHalf);
            int x2 = Math.Min(outW, x + borderHalf + 1);
            if (x2 > x1) gridLineMask[new Rect(x1, 0, x2 - x1, outH)].SetTo(Scalar.All(255));
        }
        for (int k = 0; k <= grid.ChunksY; k++)
        {
            int y = k * chunkPx;
            int y1 = Math.Max(0, y - borderHalf);
            int y2 = Math.Min(outH, y + borderHalf + 1);
            if (y2 > y1) gridLineMask[new Rect(0, y1, outW, y2 - y1)].SetTo(Scalar.All(255));
        }

        return (squareBgr, squareValid, gridLineMask);
    }
}
