using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

/// <summary>
/// Center-biased dynamic-programming seam routing and viewport shading correction
/// for registered map tiles.
/// </summary>
public static class MapSeamCompositor
{
    private static readonly int[] SeamOffsets = [0, -1, 1, -2, 2];

    private static void ComputeShadingBasis(float x, float y, int w, int h, Span<double> basis)
    {
        double xn = (2.0 * x + 1.0) / w - 1.0;
        double yn = (2.0 * y + 1.0) / h - 1.0;
        double x2 = xn * xn;
        double y2 = yn * yn;
        basis[0] = xn;
        basis[1] = yn;
        basis[2] = x2;
        basis[3] = y2;
        basis[4] = x2 * x2;
        basis[5] = y2 * y2;
        basis[6] = x2 * x2 * x2;
        basis[7] = x2 * y2;
    }

    private static float[,]? FitViewportShading(
        IReadOnlyList<Mat> images,
        (int X, int Y)[] origins,
        IReadOnlyList<(int I, int J)> pairs,
        ILogger? logger)
    {
        int h = images[0].Rows;
        int w = images[0].Cols;
        int stride = Math.Max(8, Math.Min(h, w) / 30);

        var smoothed = new Mat[images.Count];
        try
        {
            for (int k = 0; k < images.Count; k++)
            {
                smoothed[k] = new Mat();
                Cv2.Blur(images[k], smoothed[k], new Size(9, 9));
            }

            var designList = new List<double[]>(4096);
            var responseList = new List<double>(4096);
            Span<double> bA = stackalloc double[8];
            Span<double> bB = stackalloc double[8];

            foreach (var (i, j) in pairs)
            {
                int dx = origins[j].X - origins[i].X;
                int dy = origins[j].Y - origins[i].Y;
                int x1 = Math.Max(5, dx + 5);
                int x2 = Math.Min(w - 5, w + dx - 5);
                int y1 = Math.Max(5, dy + 5);
                int y2 = Math.Min(h - 5, h + dy - 5);
                if (x1 >= x2 || y1 >= y2) continue;

                var smI = smoothed[i];
                var smJ = smoothed[j];
                var rawI = images[i];
                var rawJ = images[j];

                unsafe
                {
                    byte* smIPtr = smI.DataPointer;
                    byte* smJPtr = smJ.DataPointer;
                    byte* rawIPtr = rawI.DataPointer;
                    byte* rawJPtr = rawJ.DataPointer;
                    long smIStep = smI.Step();
                    long smJStep = smJ.Step();
                    long rawIStep = rawI.Step();
                    long rawJStep = rawJ.Step();

                    for (int y = y1; y < y2; y += stride)
                    {
                        int yj = y - dy;
                        byte* smIRow = smIPtr + y * smIStep;
                        byte* smJRow = smJPtr + yj * smJStep;
                        byte* rawIRow = rawIPtr + y * rawIStep;
                        byte* rawJRow = rawJPtr + yj * rawJStep;

                        for (int x = x1; x < x2; x += stride)
                        {
                            int xj = x - dx;
                            int offI = x * 3;
                            int offJ = xj * 3;

                            double a0 = smIRow[offI], a1 = smIRow[offI + 1], a2 = smIRow[offI + 2];
                            double b0 = smJRow[offJ], b1 = smJRow[offJ + 1], b2 = smJRow[offJ + 2];
                            double aLevel = a0 + a1 + a2;
                            double bLevel = b0 + b1 + b2;
                            if (aLevel <= 45 || bLevel <= 45) continue;
                            if (Math.Max(a0, Math.Max(a1, a2)) >= 250 || Math.Max(b0, Math.Max(b1, b2)) >= 250) continue;

                            double colorDiff = Math.Max(
                                Math.Abs(a0 * bLevel - b0 * aLevel),
                                Math.Max(Math.Abs(a1 * bLevel - b1 * aLevel), Math.Abs(a2 * bLevel - b2 * aLevel)));
                            if (colorDiff > 0.017 * aLevel * bLevel) continue;

                            double flatA = Math.Max(
                                Math.Abs(a0 - rawIRow[offI]),
                                Math.Max(Math.Abs(a1 - rawIRow[offI + 1]), Math.Abs(a2 - rawIRow[offI + 2])));
                            if (flatA >= 7.0) continue;

                            double flatB = Math.Max(
                                Math.Abs(b0 - rawJRow[offJ]),
                                Math.Max(Math.Abs(b1 - rawJRow[offJ + 1]), Math.Abs(b2 - rawJRow[offJ + 2])));
                            if (flatB >= 7.0) continue;

                            ComputeShadingBasis(x, y, w, h, bA);
                            ComputeShadingBasis(xj, yj, w, h, bB);
                            var row = new double[8];
                            for (int d = 0; d < 8; d++) row[d] = bA[d] - bB[d];
                            designList.Add(row);
                            responseList.Add(Math.Log(aLevel / bLevel));
                        }
                    }
                }
            }

            int n = responseList.Count;
            if (n < 200) return null;

            var weights = new double[n];
            Array.Fill(weights, 1.0);
            var paramVec = new double[8];
            var residuals = new double[n];
            double reg = Math.Max(0.01, n * 1e-6);

            using var normalMat = new Mat(8, 8, MatType.CV_64FC1);
            using var rhsMat = new Mat(8, 1, MatType.CV_64FC1);
            using var solMat = new Mat(8, 1, MatType.CV_64FC1);

            for (int iter = 0; iter < 5; iter++)
            {
                normalMat.SetTo(Scalar.All(0));
                rhsMat.SetTo(Scalar.All(0));

                var nArr = new double[8, 8];
                var rArr = new double[8];
                for (int s = 0; s < n; s++)
                {
                    double wt = weights[s];
                    double[] dRow = designList[s];
                    double obs = responseList[s];
                    for (int p = 0; p < 8; p++)
                    {
                        double wd = wt * dRow[p];
                        rArr[p] += wd * obs;
                        for (int q = p; q < 8; q++)
                            nArr[p, q] += wd * dRow[q];
                    }
                }
                for (int p = 0; p < 8; p++)
                {
                    nArr[p, p] += reg;
                    rhsMat.Set(p, 0, rArr[p]);
                    for (int q = 0; q < 8; q++)
                        normalMat.Set(p, q, q >= p ? nArr[p, q] : nArr[q, p]);
                }

                if (!Cv2.Solve(normalMat, rhsMat, solMat, DecompTypes.LU))
                    return null;

                for (int p = 0; p < 8; p++) paramVec[p] = solMat.Get<double>(p, 0);

                for (int s = 0; s < n; s++)
                {
                    double pred = 0;
                    double[] dRow = designList[s];
                    for (int p = 0; p < 8; p++) pred += dRow[p] * paramVec[p];
                    double res = responseList[s] - pred;
                    residuals[s] = Math.Abs(res);
                    weights[s] = Math.Min(1.0, 0.022 / Math.Max(Math.Abs(res), 1e-6));
                }
            }

            double medObs = Median(responseList.Select(Math.Abs).ToArray());
            double medRes = Median(residuals);
            logger?.LogInformation(
                "Viewport shading: {Samples} overlap samples, median level mismatch {Before:F2}% -> {After:F2}%",
                n, 100 * medObs, 100 * medRes);

            var gain = new float[h, w];
            Span<double> b = stackalloc double[8];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    ComputeShadingBasis(x, y, w, h, b);
                    double dot = 0;
                    for (int p = 0; p < 8; p++) dot += b[p] * paramVec[p];
                    gain[y, x] = (float)Math.Clamp(Math.Exp(-dot), 0.84, 1.70);
                }
            }
            return gain;
        }
        finally
        {
            foreach (var m in smoothed) m?.Dispose();
        }
    }

    private static Mat CanopyMask(Mat image)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
        var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(26, 97, 80), new Scalar(46, 255, 255), mask);
        return mask;
    }

    private static int[] MinimumSeam(float[,] cost)
    {
        int h = cost.GetLength(0);
        int w = cost.GetLength(1);
        var previous = new float[w];
        var next = new float[w];
        for (int x = 0; x < w; x++) previous[x] = cost[0, x];

        var parents = new sbyte[h, w];
        for (int y = 1; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float bestVal = float.PositiveInfinity;
                sbyte bestStep = 0;
                foreach (int d in SeamOffsets)
                {
                    int px = x + d;
                    if ((uint)px >= (uint)w) continue;
                    float cand = previous[px] + Math.Abs(d) * 0.8f;
                    if (cand < bestVal)
                    {
                        bestVal = cand;
                        bestStep = (sbyte)d;
                    }
                }
                next[x] = cost[y, x] + bestVal;
                parents[y, x] = bestStep;
            }
            (previous, next) = (next, previous);
        }

        var seam = new int[h];
        int bestEnd = 0;
        float bestEndVal = previous[0];
        for (int x = 1; x < w; x++)
        {
            if (previous[x] < bestEndVal)
            {
                bestEndVal = previous[x];
                bestEnd = x;
            }
        }
        seam[h - 1] = bestEnd;
        for (int y = h - 1; y > 0; y--)
            seam[y - 1] = seam[y] + parents[y, seam[y]];
        return seam;
    }

    private static float[] FindSeam(Mat a, Mat b)
    {
        int h = a.Rows;
        int w = a.Cols;
        int sw = (w + 1) / 2;
        int sh = (h + 1) / 2;

        using var aSmall = new Mat();
        using var bSmall = new Mat();
        Cv2.Resize(a, aSmall, new Size(sw, sh), 0, 0, InterpolationFlags.Area);
        Cv2.Resize(b, bSmall, new Size(sw, sh), 0, 0, InterpolationFlags.Area);

        using var diff = new Mat();
        Cv2.Absdiff(aSmall, bSmall, diff);

        using var kernel3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var gradA = new Mat();
        using var gradB = new Mat();
        Cv2.MorphologyEx(aSmall, gradA, MorphTypes.Gradient, kernel3);
        Cv2.MorphologyEx(bSmall, gradB, MorphTypes.Gradient, kernel3);

        using var rawCost = new Mat(sh, sw, MatType.CV_32FC1);
        unsafe
        {
            byte* dPtr = diff.DataPointer;
            byte* gaPtr = gradA.DataPointer;
            byte* gbPtr = gradB.DataPointer;
            float* cPtr = (float*)rawCost.DataPointer;
            long dStep = diff.Step();
            long gaStep = gradA.Step();
            long gbStep = gradB.Step();
            long cStep = rawCost.Step() / sizeof(float);

            for (int y = 0; y < sh; y++)
            {
                byte* dRow = dPtr + y * dStep;
                byte* gaRow = gaPtr + y * gaStep;
                byte* gbRow = gbPtr + y * gbStep;
                float* cRow = cPtr + y * cStep;
                for (int x = 0; x < sw; x++)
                {
                    int o = x * 3;
                    byte dMax = Math.Max(dRow[o], Math.Max(dRow[o + 1], dRow[o + 2]));
                    byte gaMax = Math.Max(gaRow[o], Math.Max(gaRow[o + 1], gaRow[o + 2]));
                    byte gbMax = Math.Max(gbRow[o], Math.Max(gbRow[o + 1], gbRow[o + 2]));
                    cRow[x] = dMax + 0.6f * Math.Max(gaMax, gbMax);
                }
            }
        }

        using var objectCost = new Mat();
        Cv2.GaussianBlur(rawCost, objectCost, new Size(0, 0), 1.4);

        using var canopyA = CanopyMask(aSmall);
        using var canopyB = CanopyMask(bSmall);
        using var canopyUnion = new Mat();
        Cv2.BitwiseOr(canopyA, canopyB, canopyUnion);
        using var kernel5 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        using var crowns = new Mat();
        Cv2.Dilate(canopyUnion, crowns, kernel5);

        var centerCost = new float[sw];
        for (int x = 0; x < sw; x++)
        {
            float t = sw > 1 ? -1f + 2f * x / (sw - 1) : 0f;
            centerCost[x] = 22f * t * t;
        }

        var totalCost = new float[sh, sw];
        unsafe
        {
            float* ocPtr = (float*)objectCost.DataPointer;
            byte* crPtr = crowns.DataPointer;
            long ocStep = objectCost.Step() / sizeof(float);
            long crStep = crowns.Step();
            for (int y = 0; y < sh; y++)
            {
                float* ocRow = ocPtr + y * ocStep;
                byte* crRow = crPtr + y * crStep;
                for (int x = 0; x < sw; x++)
                    totalCost[y, x] = ocRow[x] + centerCost[x] + (crRow[x] > 0 ? 95f : 0f);
            }
        }

        int[] seamSmall = MinimumSeam(totalCost);
        var result = new float[h];
        for (int y = 0; y < h; y++)
        {
            double fy = (y + 0.5) * sh / h - 0.5;
            if (fy <= 0)
            {
                result[y] = (float)((seamSmall[0] + 0.5) * w / sw - 0.5);
            }
            else if (fy >= sh - 1)
            {
                result[y] = (float)((seamSmall[sh - 1] + 0.5) * w / sw - 0.5);
            }
            else
            {
                int i0 = (int)Math.Floor(fy);
                int i1 = i0 + 1;
                double frac = fy - i0;
                double val = seamSmall[i0] * (1.0 - frac) + seamSmall[i1] * frac;
                result[y] = (float)((val + 0.5) * w / sw - 0.5);
            }
        }
        return result;
    }

    private static (Mat Canvas, Mat Coverage) JoinStrips(
        IReadOnlyList<Mat> strips,
        IReadOnlyList<int> starts,
        IReadOnlyList<(int Y1, int Y2)> spans)
    {
        int h = strips[0].Rows;
        int tileW = strips[0].Cols;
        int w = starts.Max() + tileW;

        var canvas = new Mat(h, w, MatType.CV_8UC3, Scalar.All(0));
        var coverage = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));

        {
            var (y1, y2) = spans[0];
            var srcRect = new Rect(0, y1, tileW, y2 - y1);
            var dstRect = new Rect(starts[0], y1, tileW, y2 - y1);
            strips[0][srcRect].CopyTo(canvas[dstRect]);
            coverage[dstRect].SetTo(Scalar.All(255));
        }

        using var kernel7 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(7, 7));

        for (int i = 1; i < strips.Count; i++)
        {
            var a = strips[i - 1];
            var b = strips[i];
            int startA = starts[i - 1];
            int startB = starts[i];
            var (y1, y2) = spans[i];
            int commonY1 = Math.Max(y1, spans[i - 1].Y1);
            int commonY2 = Math.Min(y2, spans[i - 1].Y2);

            int left = Math.Max(startB, startA + tileW / 2);
            int right = Math.Min(startA + tileW, startB + (tileW + 1) / 2);
            var seam = new float[y2 - y1];
            Array.Fill(seam, (left + right) * 0.5f);

            if (left < right && commonY1 < commonY2)
            {
                using var subA = new Mat(a, new Rect(left - startA, commonY1, right - left, commonY2 - commonY1));
                using var subB = new Mat(b, new Rect(left - startB, commonY1, right - left, commonY2 - commonY1));
                float[] localSeam = FindSeam(subA, subB);
                for (int y = commonY1; y < commonY2; y++)
                    seam[y - y1] = left + localSeam[y - commonY1];
            }

            // Copy B pixels where x >= seam[y] or coverage == 0
            unsafe
            {
                byte* cPtr = canvas.DataPointer;
                byte* vPtr = coverage.DataPointer;
                byte* bPtr = b.DataPointer;
                long cStep = canvas.Step();
                long vStep = coverage.Step();
                long bStep = b.Step();

                for (int y = y1; y < y2; y++)
                {
                    float s = seam[y - y1];
                    byte* cRow = cPtr + y * cStep;
                    byte* vRow = vPtr + y * vStep;
                    byte* bRow = bPtr + y * bStep;

                    for (int lx = 0; lx < tileW; lx++)
                    {
                        int gx = startB + lx;
                        if (gx >= s || vRow[gx] == 0)
                        {
                            int go = gx * 3;
                            int lo = lx * 3;
                            cRow[go] = bRow[lo];
                            cRow[go + 1] = bRow[lo + 1];
                            cRow[go + 2] = bRow[lo + 2];
                        }
                        vRow[gx] = 255;
                    }
                }
            }

            // Feather on smooth, compatible material
            int radius = Math.Min(70, (startB - startA) / 3);
            if (radius < 2 || commonY1 >= commonY2) continue;

            float minSeam = float.PositiveInfinity;
            float maxSeam = float.NegativeInfinity;
            for (int k = 0; k < seam.Length; k++)
            {
                if (seam[k] < minSeam) minSeam = seam[k];
                if (seam[k] > maxSeam) maxSeam = seam[k];
            }

            int loX = Math.Max(startB, (int)minSeam - radius);
            int hiX = Math.Min(startA + tileW, (int)maxSeam + radius + 1);
            if (loX >= hiX) continue;

            int fw = hiX - loX;
            int fh = commonY2 - commonY1;
            using var aa = new Mat(a, new Rect(loX - startA, commonY1, fw, fh));
            using var bb = new Mat(b, new Rect(loX - startB, commonY1, fw, fh));
            using var diffMat = new Mat();
            Cv2.Absdiff(aa, bb, diffMat);

            using var compatRaw = new Mat(fh, fw, MatType.CV_32FC1);
            unsafe
            {
                byte* dPtr = diffMat.DataPointer;
                float* cmPtr = (float*)compatRaw.DataPointer;
                long dStep = diffMat.Step();
                long cmStep = compatRaw.Step() / sizeof(float);
                for (int y = 0; y < fh; y++)
                {
                    byte* dRow = dPtr + y * dStep;
                    float* cmRow = cmPtr + y * cmStep;
                    for (int x = 0; x < fw; x++)
                    {
                        int o = x * 3;
                        byte dMax = Math.Max(dRow[o], Math.Max(dRow[o + 1], dRow[o + 2]));
                        cmRow[x] = Math.Clamp((33f - dMax) / 19f, 0f, 1f);
                    }
                }
            }

            using var compat = new Mat();
            Cv2.Erode(compatRaw, compat, kernel7);

            using var canA = CanopyMask(aa);
            using var canB = CanopyMask(bb);
            using var canUnion = new Mat();
            Cv2.BitwiseOr(canA, canB, canUnion);

            unsafe
            {
                byte* cPtr = canvas.DataPointer;
                byte* aPtr = aa.DataPointer;
                byte* bPtr = bb.DataPointer;
                float* cmPtr = (float*)compat.DataPointer;
                byte* cnPtr = canUnion.DataPointer;
                long cStep = canvas.Step();
                long aStep = aa.Step();
                long bStep = bb.Step();
                long cmStep = compat.Step() / sizeof(float);
                long cnStep = canUnion.Step();

                for (int ly = 0; ly < fh; ly++)
                {
                    int gy = commonY1 + ly;
                    float s = seam[gy - y1];
                    byte* cRow = cPtr + gy * cStep;
                    byte* aRow = aPtr + ly * aStep;
                    byte* bRow = bPtr + ly * bStep;
                    float* cmRow = cmPtr + ly * cmStep;
                    byte* cnRow = cnPtr + ly * cnStep;

                    for (int lx = 0; lx < fw; lx++)
                    {
                        int gx = loX + lx;
                        float dist = gx - s;
                        float t = Math.Clamp((dist + radius) / (2f * radius), 0f, 1f);
                        float smooth = t * t * (3f - 2f * t);
                        float comp = cnRow[lx] != 0 ? 0f : cmRow[lx];
                        float mix = (dist >= 0f ? 1f : 0f) * (1f - comp) + smooth * comp;

                        int go = gx * 3;
                        int lo = lx * 3;
                        cRow[go] = (byte)Math.Clamp((int)Math.Round(aRow[lo] + mix * (bRow[lo] - aRow[lo])), 0, 255);
                        cRow[go + 1] = (byte)Math.Clamp((int)Math.Round(aRow[lo + 1] + mix * (bRow[lo + 1] - aRow[lo + 1])), 0, 255);
                        cRow[go + 2] = (byte)Math.Clamp((int)Math.Round(aRow[lo + 2] + mix * (bRow[lo + 2] - aRow[lo + 2])), 0, 255);
                    }
                }
            }
        }

        return (canvas, coverage);
    }

    public static (Mat Canvas, Mat Coverage) CompositeRows(
        IReadOnlyList<Mat> images,
        (int X, int Y)[] origins,
        IReadOnlyList<int[]> rowIds,
        IReadOnlyList<(int I, int J)> pairs,
        ILogger? logger = null)
    {
        int h = images[0].Rows;
        int w = images[0].Cols;
        float[,]? gain = FitViewportShading(images, origins, pairs, logger);
        int width = origins.Max(o => o.X) + w;

        var sortedRows = rowIds.OrderBy(ids => origins[ids[0]].Y).ToList();
        var strips = new List<Mat>(sortedRows.Count);
        var starts = new List<int>(sortedRows.Count);
        var spans = new List<(int Y1, int Y2)>(sortedRows.Count);

        try
        {
            foreach (var ids in sortedRows)
            {
                var ordered = ids.OrderBy(i => origins[i].X).ToArray();
                int left = origins[ordered[0]].X;
                int right = origins[ordered[^1]].X + w;

                var rowTiles = new List<Mat>(ordered.Length);
                var rowStarts = new int[ordered.Length];
                var rowSpans = new (int, int)[ordered.Length];
                try
                {
                    for (int k = 0; k < ordered.Length; k++)
                    {
                        int idx = ordered[k];
                        rowStarts[k] = origins[idx].X - left;
                        rowSpans[k] = (0, h);
                        if (gain is not null)
                            rowTiles.Add(ApplyGain(images[idx], gain));
                        else
                            rowTiles.Add(images[idx]);
                    }

                    var (strip, stripCov) = JoinStrips(rowTiles, rowStarts, rowSpans);
                    using (strip)
                    using (stripCov)
                    {
                        var padded = new Mat(width, h, MatType.CV_8UC3, Scalar.All(0));
                        using var transposed = new Mat();
                        Cv2.Transpose(strip, transposed);
                        transposed.CopyTo(padded[new Rect(0, left, h, right - left)]);
                        strips.Add(padded);
                        starts.Add(origins[ids[0]].Y);
                        spans.Add((left, right));
                    }
                }
                finally
                {
                    if (gain is not null)
                    {
                        foreach (var t in rowTiles) t.Dispose();
                    }
                }
            }

            var (vCanvas, vCoverage) = JoinStrips(strips, starts, spans);
            using (vCanvas)
            using (vCoverage)
            {
                var outCanvas = new Mat();
                var outCov = new Mat();
                Cv2.Transpose(vCanvas, outCanvas);
                Cv2.Transpose(vCoverage, outCov);
                return (outCanvas.Clone(), outCov.Clone());
            }
        }
        finally
        {
            foreach (var s in strips) s.Dispose();
        }
    }

    private static Mat ApplyGain(Mat image, float[,] gain)
    {
        int h = image.Rows;
        int w = image.Cols;
        var dst = new Mat(h, w, MatType.CV_8UC3);
        unsafe
        {
            byte* sPtr = image.DataPointer;
            byte* dPtr = dst.DataPointer;
            long sStep = image.Step();
            long dStep = dst.Step();
            for (int y = 0; y < h; y++)
            {
                byte* sRow = sPtr + y * sStep;
                byte* dRow = dPtr + y * dStep;
                for (int x = 0; x < w; x++)
                {
                    float g = gain[y, x];
                    int o = x * 3;
                    dRow[o] = (byte)Math.Clamp((int)Math.Round(sRow[o] * g), 0, 255);
                    dRow[o + 1] = (byte)Math.Clamp((int)Math.Round(sRow[o + 1] * g), 0, 255);
                    dRow[o + 2] = (byte)Math.Clamp((int)Math.Round(sRow[o + 2] * g), 0, 255);
                }
            }
        }
        return dst;
    }

    internal static double Median(double[] values)
    {
        if (values.Length == 0) return 0.0;
        Array.Sort(values);
        int mid = values.Length / 2;
        return (values.Length & 1) == 1 ? values[mid] : 0.5 * (values[mid - 1] + values[mid]);
    }
}
