using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

/// <summary>
/// Perspective-corrected 2D bundle-adjustment registration and compositing for serpentine map scans.
/// </summary>
public static class MapBundleStitcher
{
    public static (int X1, int Y1, int X2, int Y2) LargestValidRect(Mat validMask)
    {
        int h = validMask.Rows;
        int w = validMask.Cols;
        var heights = new int[w];
        var stackStart = new int[w + 1];
        var stackHeight = new int[w + 1];

        int bestArea = 0;
        (int X1, int Y1, int X2, int Y2) bestBox = (0, 0, w, h);

        unsafe
        {
            byte* ptr = validMask.DataPointer;
            long step = validMask.Step();

            for (int y = 0; y < h; y++)
            {
                byte* row = ptr + y * step;
                for (int x = 0; x < w; x++)
                    heights[x] = row[x] > 0 ? heights[x] + 1 : 0;

                int sp = 0;
                for (int x = 0; x <= w; x++)
                {
                    int curH = x < w ? heights[x] : 0;
                    int start = x;
                    while (sp > 0 && stackHeight[sp - 1] > curH)
                    {
                        sp--;
                        start = stackStart[sp];
                        int prevH = stackHeight[sp];
                        int area = prevH * (x - start);
                        if (area > bestArea)
                        {
                            bestArea = area;
                            bestBox = (start, y + 1 - prevH, x, y + 1);
                        }
                    }
                    if (sp == 0 || curH > stackHeight[sp - 1])
                    {
                        stackStart[sp] = start;
                        stackHeight[sp] = curH;
                        sp++;
                    }
                }
            }
        }
        return bestBox;
    }

    private static (double Cx, double K) EstimateGridProjection(IReadOnlyList<Mat> tiles)
    {
        int h = tiles[0].Rows;
        int w = tiles[0].Cols;
        double cy = (h - 1) / 2.0;
        var lines = new List<(double MidX, double Slope)>();

        int sampleCount = Math.Min(8, tiles.Count);
        for (int t = 0; t < sampleCount; t++)
        {
            var image = tiles[t];
            using var green = new Mat(h, w, MatType.CV_32FC1);
            unsafe
            {
                byte* sPtr = image.DataPointer;
                float* gPtr = (float*)green.DataPointer;
                long sStep = image.Step();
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
            using var mask = new Mat(h, w, MatType.CV_8UC1);
            unsafe
            {
                byte* sPtr = image.DataPointer;
                float* gPtr = (float*)green.DataPointer;
                float* bPtr = (float*)blurred.DataPointer;
                byte* mPtr = mask.DataPointer;
                long sStep = image.Step();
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
                        mRow[x] = (gRow[x] - bRow[x] > 12f && gv > bv + 10 && gv > rv + 9) ? (byte)255 : (byte)0;
                    }
                }
            }

            var found = Cv2.HoughLinesP(mask, 1.0, Math.PI / 1800.0, 50, h * 0.46, h * 0.09);
            foreach (var seg in found)
            {
                double dy = seg.P2.Y - seg.P1.Y;
                if (Math.Abs(dy) < h * 0.46) continue;
                double slope = (seg.P2.X - seg.P1.X) / dy;
                if (Math.Abs(slope) < 0.18)
                {
                    double midX = (seg.P1.X + seg.P2.X) * 0.5 - slope * ((seg.P1.Y + seg.P2.Y) * 0.5 - cy);
                    lines.Add((midX, slope));
                }
            }
        }

        if (lines.Count < 6) return ((w - 1) / 2.0, 0.0);
        double minX = lines.Min(l => l.MidX);
        double maxX = lines.Max(l => l.MidX);
        if (maxX - minX < w * 0.36) return ((w - 1) / 2.0, 0.0);

        var keep = new bool[lines.Count];
        Array.Fill(keep, true);
        double k = 0, intercept = 0;
        double[] limits = [0.015, 0.007, 0.005];
        foreach (double limit in limits)
        {
            (k, intercept) = FitLine(lines, keep);
            int keptCount = 0;
            double kMinX = double.PositiveInfinity, kMaxX = double.NegativeInfinity;
            for (int i = 0; i < lines.Count; i++)
            {
                keep[i] = Math.Abs(lines[i].Slope - (k * lines[i].MidX + intercept)) < limit;
                if (keep[i])
                {
                    keptCount++;
                    if (lines[i].MidX < kMinX) kMinX = lines[i].MidX;
                    if (lines[i].MidX > kMaxX) kMaxX = lines[i].MidX;
                }
            }
            if (keptCount < 6 || (kMaxX - kMinX) < w * 0.36)
                return ((w - 1) / 2.0, 0.0);
        }

        if (k <= 0 || !(k * h > 0.025 && k * h < 0.15) || Math.Abs(-intercept / k - w / 2.0) > w * 0.12)
            return ((w - 1) / 2.0, 0.0);

        return (-intercept / k, k);
    }

    private static (double Slope, double Intercept) FitLine(IReadOnlyList<(double X, double Y)> pts, bool[] keep)
    {
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        int n = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            if (!keep[i]) continue;
            double x = pts[i].X, y = pts[i].Y;
            sx += x; sy += y; sxx += x * x; sxy += x * y; n++;
        }
        double denom = n * sxx - sx * sx;
        if (Math.Abs(denom) < 1e-12) return (0, n > 0 ? sy / n : 0);
        double slope = (n * sxy - sx * sy) / denom;
        double intercept = (sy - slope * sx) / n;
        return (slope, intercept);
    }

    private static (List<Mat> Rectified, double Projection) RectifyTiles(IReadOnlyList<Mat> tiles, ILogger? logger)
    {
        int h = tiles[0].Rows;
        int w = tiles[0].Cols;
        var (cx, k) = EstimateGridProjection(tiles);
        if (k == 0.0)
        {
            logger?.LogWarning("Region grid did not supply enough vanishing-point evidence for perspective correction.");
            return (tiles.Select(t => t.Clone()).ToList(), 0.0);
        }

        double cy = (h - 1) / 2.0;
        int marginX = (int)Math.Ceiling(Math.Max(cx, w - cx) * k * cy) + 2;
        int marginY = (int)Math.Ceiling(cy * cy * k) + 2;
        int outW = ((w - 2 * marginX) / 2) * 2;
        int outH = ((h - 2 * marginY) / 2) * 2;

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
                double yy = marginY + y;
                double invScale = 1.0 / (1.0 - k * (yy - cy));
                float fy = (float)(cy + (yy - cy) * invScale);
                float* mxRow = mxPtr + y * mxStep;
                float* myRow = myPtr + y * myStep;
                for (int x = 0; x < outW; x++)
                {
                    double xx = marginX + x;
                    mxRow[x] = (float)(cx + (xx - cx) * invScale);
                    myRow[x] = fy;
                }
            }
        }

        logger?.LogInformation("Map perspective: center_x={Cx:F1}, slope={K:F7}, rectified tile={W}x{H}", cx, k, outW, outH);
        var output = new List<Mat>(tiles.Count);
        foreach (var im in tiles)
        {
            var remapped = new Mat();
            Cv2.Remap(im, remapped, mapX, mapY, InterpolationFlags.Cubic);
            output.Add(remapped);
        }
        return (output, k);
    }

    private static Mat ExtractFeatures(Mat image)
    {
        int h = image.Rows;
        int w = image.Cols;
        using var signal = new Mat(h, w, MatType.CV_32FC1);
        unsafe
        {
            byte* sPtr = image.DataPointer;
            float* fPtr = (float*)signal.DataPointer;
            long sStep = image.Step();
            long fStep = signal.Step() / sizeof(float);
            for (int y = 0; y < h; y++)
            {
                byte* sRow = sPtr + y * sStep;
                float* fRow = fPtr + y * fStep;
                for (int x = 0; x < w; x++)
                {
                    int o = x * 3;
                    fRow[x] = 0.60f * sRow[o + 1] + 0.60f * sRow[o + 2] - 0.20f * sRow[o];
                }
            }
        }
        using var blurred = new Mat();
        Cv2.GaussianBlur(signal, blurred, new Size(0, 0), 11.0);
        var feat = new Mat();
        Cv2.Subtract(signal, blurred, feat);
        return feat;
    }

    private static TileMatch MatchOverlap(
        Mat previous,
        Mat current,
        (int MinX, int MaxX, int MinY, int MaxY) bounds,
        int scale,
        bool preferConsistentPatches = false,
        bool preferUniquePatches = false)
    {
        int minX = (int)Math.Round(bounds.MinX / (double)scale);
        int maxX = (int)Math.Round(bounds.MaxX / (double)scale);
        int minY = (int)Math.Round(bounds.MinY / (double)scale);
        int maxY = (int)Math.Round(bounds.MaxY / (double)scale);

        int h = current.Rows;
        int w = current.Cols;
        int pad = Math.Max(5, 24 / scale);
        int x1 = pad - Math.Min(0, minX);
        int x2 = w - pad - Math.Max(0, maxX);
        int y1 = pad - Math.Min(0, minY);
        int y2 = h - pad - Math.Max(0, maxY);
        int patchW = Math.Min(w / 4, (x2 - x1) / 2);
        int patchH = Math.Min(h / 3, (y2 - y1) / 2);
        if (patchW < 24 || patchH < 16) return new TileMatch(0, 0, 0);

        int[] ys = UniqueLinspace(y1, y2 - patchH, 3);
        int[] xs = UniqueLinspace(x1, x2 - patchW, 3);

        var votes = new List<Mat>(9);
        var strengths = new List<double>(9);
        try
        {
            foreach (int y in ys)
            {
                foreach (int x in xs)
                {
                    using var patch = new Mat(current, new Rect(x, y, patchW, patchH));
                    Cv2.MeanStdDev(patch, out _, out var stdDev);
                    double texture = stdDev.Val0;
                    if (texture < 0.85) continue;

                    int roiX = x + minX;
                    int roiY = y + minY;
                    int roiW = patchW + (maxX - minX);
                    int roiH = patchH + (maxY - minY);
                    if (roiX < 0 || roiY < 0 || roiX + roiW > previous.Cols || roiY + roiH > previous.Rows)
                        continue;

                    using var roi = new Mat(previous, new Rect(roiX, roiY, roiW, roiH));
                    var scores = new Mat();
                    Cv2.MatchTemplate(roi, patch, scores, TemplateMatchModes.CCoeffNormed);
                    double strength = Math.Pow(Math.Min(10.0, texture), 1.5);
                    if (preferUniquePatches && !preferConsistentPatches)
                    {
                        double uniqueness = ComputeHorizontalUniqueness(scores, Math.Max(8, 24 / scale));
                        strength *= uniqueness * uniqueness + 0.0025;
                    }
                    votes.Add(scores);
                    strengths.Add(strength);
                }
            }

            if (votes.Count == 0) return new TileMatch(0, 0, 0);

            int sh = votes[0].Rows;
            int sw = votes[0].Cols;
            using var scoreMap = new Mat(sh, sw, MatType.CV_32FC1);

            if (preferConsistentPatches && votes.Count >= 3)
            {
                // Use top ~40% of patches (at least 3) so drifting clouds covering up to ~55% of a tile
                // cannot corrupt the ground alignment peak.
                int countTop = Math.Min(votes.Count, Math.Max(3, (votes.Count * 2 + 2) / 5));
                int cut = votes.Count - countTop;
                var vals = new float[votes.Count];
                unsafe
                {
                    var ptrs = new nint[votes.Count];
                    var steps = new long[votes.Count];
                    for (int k = 0; k < votes.Count; k++)
                    {
                        ptrs[k] = votes[k].Data;
                        steps[k] = votes[k].Step() / sizeof(float);
                    }
                    float* dstPtr = (float*)scoreMap.DataPointer;
                    long dstStep = scoreMap.Step() / sizeof(float);
                    for (int r = 0; r < sh; r++)
                    {
                        float* dstRow = dstPtr + r * dstStep;
                        for (int c = 0; c < sw; c++)
                        {
                            for (int k = 0; k < votes.Count; k++)
                                vals[k] = ((float*)ptrs[k])[r * steps[k] + c];
                            Array.Sort(vals);
                            float sum = 0;
                            for (int k = cut; k < votes.Count; k++) sum += vals[k];
                            dstRow[c] = sum / countTop;
                        }
                    }
                }
            }
            else
            {
                double totalW = strengths.Sum();
                scoreMap.SetTo(Scalar.All(0));
                for (int k = 0; k < votes.Count; k++)
                {
                    float wNorm = (float)(strengths[k] / totalW);
                    Cv2.AddWeighted(scoreMap, 1.0, votes[k], wNorm, 0.0, scoreMap);
                }
            }

            Cv2.MinMaxLoc(scoreMap, out _, out double maxScore, out _, out Point maxLoc);
            double dx = maxLoc.X + minX;
            double dy = maxLoc.Y + minY;

            if (maxLoc.X > 0 && maxLoc.X < sw - 1)
            {
                double left = scoreMap.Get<float>(maxLoc.Y, maxLoc.X - 1);
                double center = scoreMap.Get<float>(maxLoc.Y, maxLoc.X);
                double right = scoreMap.Get<float>(maxLoc.Y, maxLoc.X + 1);
                if (left + right < 2.0 * center)
                    dx += 0.5 * (left - right) / (left + right - 2.0 * center);
            }
            if (maxLoc.Y > 0 && maxLoc.Y < sh - 1)
            {
                double left = scoreMap.Get<float>(maxLoc.Y - 1, maxLoc.X);
                double center = scoreMap.Get<float>(maxLoc.Y, maxLoc.X);
                double right = scoreMap.Get<float>(maxLoc.Y + 1, maxLoc.X);
                if (left + right < 2.0 * center)
                    dy += 0.5 * (left - right) / (left + right - 2.0 * center);
            }

            return new TileMatch(dx * scale, dy * scale, maxScore);
        }
        finally
        {
            foreach (var v in votes) v.Dispose();
        }
    }

    /// <summary>
    /// Measures how uniquely a patch localizes horizontally: the margin between its primary peak
    /// and its strongest competing peak at least <paramref name="excludeRadius"/> pixels away.
    /// Periodic textures (rows of identical trees, fences, pavers) and horizontal lines produce
    /// near-zero margin and are automatically downweighted in favor of unique landmarks.
    /// </summary>
    private static double ComputeHorizontalUniqueness(Mat scores, int excludeRadius)
    {
        int sh = scores.Rows;
        int sw = scores.Cols;
        if (sw < 2 * excludeRadius + 5)
            return 1.0;

        Cv2.MinMaxLoc(scores, out _, out double primary, out _, out Point primaryLoc);
        double secondary = double.NegativeInfinity;
        int exclLo = primaryLoc.X - excludeRadius;
        int exclHi = primaryLoc.X + excludeRadius;

        unsafe
        {
            float* ptr = (float*)scores.DataPointer;
            long step = scores.Step() / sizeof(float);
            for (int r = 0; r < sh; r++)
            {
                float* row = ptr + r * step;
                for (int c = 0; c < sw; c++)
                {
                    if (c >= exclLo && c <= exclHi) continue;
                    double v = row[c];
                    if (v > secondary) secondary = v;
                }
            }
        }

        if (double.IsNegativeInfinity(secondary))
            return 1.0;

        return Math.Max(0.0, primary - secondary);
    }

    private static int[] UniqueLinspace(int start, int stop, int num)
    {
        if (stop <= start) return [start];
        var list = new List<int>(num);
        for (int i = 0; i < num; i++)
        {
            int val = (int)(start + (stop - start) * (i / (double)(num - 1)));
            if (list.Count == 0 || list[^1] != val) list.Add(val);
        }
        return [.. list];
    }

    private static double? InferCameraIncrement(IReadOnlyList<TileMatch> matches)
    {
        var shifts = matches.Where(m => m.Score >= 0.63 && Math.Abs(m.Dx) > 4.0)
            .Select(m => Math.Abs(m.Dx)).ToArray();
        if (shifts.Length < 24) return null;

        double typical = MapSeamCompositor.Median((double[])shifts.Clone());
        double? best = null;
        double bestError = double.PositiveInfinity;

        for (int s = 0; s < 256; s++)
        {
            double step = (0.18 + 0.30 * s / 255.0) * typical;
            int agreeCount = 0;
            var agreedRatios = new List<double>(shifts.Length);
            var errors = new double[shifts.Length];
            var modeCounts = new Dictionary<int, int>();

            for (int i = 0; i < shifts.Length; i++)
            {
                int cnt = (int)Math.Round(shifts[i] / step);
                double err = Math.Abs(shifts[i] - cnt * step);
                errors[i] = err;
                if (cnt > 0 && err < 0.045 * step)
                {
                    agreeCount++;
                    agreedRatios.Add(shifts[i] / cnt);
                    modeCounts[cnt] = modeCounts.GetValueOrDefault(cnt) + 1;
                }
            }

            if (agreeCount / (double)shifts.Length < 0.88) continue;

            bool hasAdjacentModes = false;
            foreach (var kv in modeCounts)
            {
                if (kv.Key >= 1 && kv.Value >= 5 && modeCounts.GetValueOrDefault(kv.Key + 1) >= 5)
                {
                    hasAdjacentModes = true;
                    break;
                }
            }
            if (!hasAdjacentModes) continue;

            double medErr = MapSeamCompositor.Median(errors);
            if (medErr < bestError)
            {
                bestError = medErr;
                best = MapSeamCompositor.Median([.. agreedRatios]);
            }
        }
        return best;
    }

    private static (double[,] Positions, double[] Residuals) SolvePositions(
        int count,
        IReadOnlyList<(int I, int J, TileMatch Match, double Weight)> edges)
    {
        int m = edges.Count;
        var robust = new double[m];
        for (int e = 0; e < m; e++) robust[e] = edges[e].Weight;

        var positions = new double[count, 2];
        var residuals = new double[m];

        using var ata = new Mat(count, count, MatType.CV_64FC1);
        using var rhs = new Mat(count, 2, MatType.CV_64FC1);
        using var sol = new Mat(count, 2, MatType.CV_64FC1);

        for (int iter = 0; iter < 5; iter++)
        {
            ata.SetTo(Scalar.All(0));
            rhs.SetTo(Scalar.All(0));

            unsafe
            {
                double* aPtr = (double*)ata.DataPointer;
                double* rPtr = (double*)rhs.DataPointer;
                long aStep = ata.Step() / sizeof(double);
                long rStep = rhs.Step() / sizeof(double);

                // Anchor tile 0 at (0, 0) with weight 1.0
                aPtr[0] += 1.0;

                for (int e = 0; e < m; e++)
                {
                    var (i, j, match, _) = edges[e];
                    double w = robust[e];
                    aPtr[i * aStep + i] += w;
                    aPtr[j * aStep + j] += w;
                    aPtr[i * aStep + j] -= w;
                    aPtr[j * aStep + i] -= w;

                    rPtr[i * rStep + 0] -= w * match.Dx;
                    rPtr[j * rStep + 0] += w * match.Dx;
                    rPtr[i * rStep + 1] -= w * match.Dy;
                    rPtr[j * rStep + 1] += w * match.Dy;
                }
            }

            if (!Cv2.Solve(ata, rhs, sol, DecompTypes.Cholesky))
                Cv2.Solve(ata, rhs, sol, DecompTypes.SVD);

            unsafe
            {
                double* sPtr = (double*)sol.DataPointer;
                long sStep = sol.Step() / sizeof(double);
                for (int k = 0; k < count; k++)
                {
                    positions[k, 0] = sPtr[k * sStep + 0];
                    positions[k, 1] = sPtr[k * sStep + 1];
                }
            }

            for (int e = 0; e < m; e++)
            {
                var (i, j, match, baseW) = edges[e];
                double ex = (positions[j, 0] - positions[i, 0]) - match.Dx;
                double ey = (positions[j, 1] - positions[i, 1]) - match.Dy;
                double res = Math.Sqrt(ex * ex + ey * ey);
                residuals[e] = res;
                robust[e] = baseW * Math.Min(1.0, 2.5 / Math.Max(res, 0.01));
            }
        }

        return (positions, residuals);
    }

    public static (Mat Canvas, Mat ValidMask, RegistrationSummary Summary) StitchSerpentineRows(
        IReadOnlyDictionary<int, List<Mat>> rowsByIndex,
        double phaseResponseMin,
        ILogger? logger = null)
    {
        var rowIds = new List<int[]>();
        var originals = new List<Mat>();
        foreach (var kv in rowsByIndex.OrderBy(kv => kv.Key))
        {
            if (kv.Value.Count == 0)
                throw new InvalidOperationException("Map scan contains an empty row.");
            var ids = new int[kv.Value.Count];
            for (int k = 0; k < kv.Value.Count; k++)
            {
                ids[k] = originals.Count;
                originals.Add(kv.Value[k]);
            }
            rowIds.Add(ids);
        }

        if (originals.Count == 0)
            throw new InvalidOperationException("Cannot stitch empty serpentine rows.");
        var firstSize = originals[0].Size();
        if (originals.Any(t => t.Size() != firstSize))
            throw new InvalidOperationException("Game viewport size changed while capturing the map.");

        var (images, projection) = RectifyTiles(originals, logger);
        var features = new List<Mat>(images.Count);
        var half = new List<Mat>(images.Count);

        try
        {
            foreach (var im in images)
            {
                var f = ExtractFeatures(im);
                features.Add(f);
                var hf = new Mat();
                Cv2.PyrDown(f, hf);
                half.Add(hf);
            }

            int h = images[0].Rows;
            int w = images[0].Cols;
            var edges = new List<(int I, int J, TileMatch Match, double Weight)>();
            var links = new List<string>();

            TileMatch Measure(
                int i,
                int j,
                (int MinX, int MaxX, int MinY, int MaxY) bounds,
                bool preferConsistentPatches = false,
                bool preferUniquePatches = false)
            {
                var coarse = MatchOverlap(half[i], half[j], bounds, 2, preferConsistentPatches, preferUniquePatches);
                if (coarse.Score <= 0) return coarse;
                int rx = (int)Math.Round(coarse.Dx);
                int ry = (int)Math.Round(coarse.Dy);
                return MatchOverlap(
                    features[i], features[j],
                    (Math.Max(bounds.MinX, rx - 5), Math.Min(bounds.MaxX, rx + 5),
                     Math.Max(bounds.MinY, ry - 5), Math.Min(bounds.MaxY, ry + 5)),
                    1,
                    preferConsistentPatches);
            }

            void AddEdge(int i, int j, TileMatch m, double weight, string kind)
            {
                edges.Add((i, j, m, weight));
                links.Add(kind);
            }

            double minScore = Math.Min(0.48, phaseResponseMin);
            int maxX = (int)(w * 0.42);
            int maxY = (int)(h * 0.57);

            var measuredRows = new List<List<TileMatch>>(rowIds.Count);
            for (int r = 0; r < rowIds.Count; r++)
            {
                var ids = rowIds[r];
                var bounds = r % 2 == 0 ? (-3, maxX, -3, 3) : (-maxX, 3, -3, 3);
                var rowMatches = new List<TileMatch>(Math.Max(0, ids.Length - 1));
                for (int k = 0; k < ids.Length - 1; k++)
                    rowMatches.Add(Measure(ids[k], ids[k + 1], bounds, preferUniquePatches: true));
                measuredRows.Add(rowMatches);
            }

            double? increment = InferCameraIncrement(measuredRows.SelectMany(r => r).ToList());
            var interiorShifts = new List<double>();
            for (int r = 0; r < measuredRows.Count; r++)
            {
                var rowMatches = measuredRows[r];
                int interiorEnd = Math.Max(0, rowMatches.Count - 1);
                for (int k = 0; k < interiorEnd; k++)
                {
                    if (rowMatches[k].Score >= minScore && Math.Abs(rowMatches[k].Dx) > 4.0)
                        interiorShifts.Add(Math.Abs(rowMatches[k].Dx));
                }
            }
            double typicalStep = interiorShifts.Count >= 6
                ? MapSeamCompositor.Median([.. interiorShifts])
                : 0.0;

            // Learn which quantized camera-step multiples actually occur on interior moves
            // (fixed pan hold duration produces a tight mode, e.g. 3*inc or 4*inc; shorter steps
            // normally only occur at row endpoints).
            var interiorMultCounts = new Dictionary<int, int>();
            int totalInteriorOnGrid = 0;
            if (increment is double incForStats && interiorShifts.Count >= 6)
            {
                foreach (double s in interiorShifts)
                {
                    int m = (int)Math.Round(s / incForStats);
                    if (m > 0 && Math.Abs(s - m * incForStats) <= Math.Max(8.0, incForStats * 0.14))
                    {
                        interiorMultCounts[m] = interiorMultCounts.GetValueOrDefault(m) + 1;
                        totalInteriorOnGrid++;
                    }
                }
            }

            TileMatch EvaluateQuantizedCandidates(
                int i,
                int j,
                int dir,
                (int MinX, int MaxX, int MinY, int MaxY) rowBounds,
                double inc,
                bool isLastInRow,
                TileMatch fallback)
            {
                int maxMult = Math.Max(1, (int)Math.Floor(maxX / inc));
                var bestCand = fallback;
                double bestRank = double.NegativeInfinity;

                for (int mult = 1; mult <= maxMult; mult++)
                {
                    int rx = (int)Math.Round(dir * mult * inc);
                    if (rx < rowBounds.MinX || rx > rowBounds.MaxX) continue;

                    var narrowBounds = (Math.Max(rowBounds.MinX, rx - 6), Math.Min(rowBounds.MaxX, rx + 6), -3, 3);
                    var candStd = MatchOverlap(features[i], features[j], narrowBounds, 1, preferConsistentPatches: false);
                    var candCon = MatchOverlap(features[i], features[j], narrowBounds, 1, preferConsistentPatches: true);
                    var cand = candCon.Score > candStd.Score ? candCon : candStd;
                    if (cand.Score < minScore * 0.75) continue;

                    // Gentle camera-motion prior: interior moves strongly prefer the empirical step distribution
                    // when periodic features produce near-tied correlation scores across multiples.
                    double prior = 0.0;
                    if (!isLastInRow && totalInteriorOnGrid >= 10)
                    {
                        double freq = interiorMultCounts.GetValueOrDefault(mult) / (double)totalInteriorOnGrid;
                        prior = freq >= 0.10 ? 0.045 : (freq >= 0.03 ? 0.015 : -0.04);
                    }
                    double rank = cand.Score + prior;
                    if (rank > bestRank)
                    {
                        bestRank = rank;
                        bestCand = cand;
                    }
                }

                return bestCand;
            }

            var widths = new List<double>(rowIds.Count);
            var rowX = new double[images.Count];
            var horizEdgeIndex = new Dictionary<(int I, int J), int>();

            for (int r = 0; r < rowIds.Count; r++)
            {
                var ids = rowIds[r];
                var matches = measuredRows[r];
                int dir = r % 2 == 0 ? 1 : -1;
                var rowBounds = dir > 0 ? (-3, maxX, -3, 3) : (-maxX, 3, -3, 3);
                for (int k = 0; k < ids.Length - 1; k++)
                {
                    int i = ids[k], j = ids[k + 1];
                    bool isLastInRow = k == ids.Length - 2;
                    var result = matches[k];

                    if (increment is double inc)
                    {
                        int baseMult = (int)Math.Round(result.Dx / inc);
                        double nominal = baseMult * inc;
                        double drift = Math.Abs(result.Dx - nominal);
                        double gridTol = Math.Max(8.0, inc * 0.14);
                        bool offGrid = dir * result.Dx <= inc * 0.5 || baseMult == 0 || drift > gridTol;
                        bool suspiciousShortInterior = !isLastInRow && typicalStep > 0 && Math.Abs(result.Dx) < typicalStep * 0.55;

                        if (offGrid || suspiciousShortInterior)
                        {
                            // Unconditionally verify against valid nonzero camera-step multiples regardless of raw score:
                            // periodic patterns (e.g. trees/fences on uniform snow) can reach Score > 0.90 at an off-grid alias.
                            var bestCandidate = EvaluateQuantizedCandidates(i, j, dir, rowBounds, inc, isLastInRow, result);
                            if (bestCandidate.Score >= minScore)
                                result = bestCandidate;
                        }
                        else if (result.Score < 0.76)
                        {
                            if (nominal != 0 && drift < inc * 0.38 && (drift > 5.0 || result.Score < minScore))
                            {
                                int rx = (int)Math.Round(nominal);
                                var refined = MatchOverlap(features[i], features[j], (rx - 5, rx + 5, -3, 3), 1, preferConsistentPatches: true);
                                if (refined.Score >= minScore) result = refined;
                            }
                            if (result.Score < minScore)
                            {
                                var bestCandidate = EvaluateQuantizedCandidates(i, j, dir, rowBounds, inc, isLastInRow, result);
                                if (bestCandidate.Score >= minScore)
                                    result = bestCandidate;
                            }
                        }
                    }
                    else
                    {
                        bool suspiciousShortInterior = !isLastInRow && typicalStep > 0 && Math.Abs(result.Dx) < typicalStep * 0.55;
                        if (suspiciousShortInterior)
                        {
                            int loStep = (int)Math.Round(typicalStep * 0.55);
                            var motionBounds = dir > 0 ? (loStep, maxX, -3, 3) : (-maxX, -loStep, -3, 3);
                            var predMatch = Measure(i, j, motionBounds, preferUniquePatches: true);
                            if (predMatch.Score >= Math.Max(minScore, result.Score - 0.12))
                                result = predMatch;
                        }
                        if (result.Score < minScore)
                        {
                            var consistent = Measure(i, j, rowBounds, preferConsistentPatches: true);
                            if (consistent.Score > result.Score)
                                result = consistent;
                        }
                    }

                    double weight = result.Score >= minScore ? Math.Max(0.025, result.Score * result.Score) : 0.025;
                    horizEdgeIndex[(i, j)] = edges.Count;
                    AddEdge(i, j, new TileMatch(result.Dx, 0.0, result.Score), weight, "horizontal");
                    rowX[j] = rowX[i] + result.Dx;
                }

                double minRx = ids.Min(id => rowX[id]);
                double maxRx = ids.Max(id => rowX[id]);
                foreach (int id in ids) rowX[id] -= minRx;
                widths.Add(maxRx - minRx);
            }

            // Exclude trailing northern pure-ocean or narrow ocean-fringe rows
            var excluded = new List<int>();
            while (rowIds.Count >= 3)
            {
                var tail = rowIds[^1];
                double medPrevWidth = MapSeamCompositor.Median(widths.Take(widths.Count - 1).ToArray());
                bool isNarrow = widths[^1] < medPrevWidth * 0.85;
                bool isSingleTileTail = tail.Length <= 1;
                bool isPureOcean = tail.All(idx => IsPureOceanTile(images[idx]));
                bool isNarrowFringe = isNarrow && tail.All(idx => IsTopHalfOceanTile(images[idx]));
                if (!(isPureOcean || isNarrowFringe || isSingleTileTail)) break;
                excluded.InsertRange(0, tail);
                rowIds.RemoveAt(rowIds.Count - 1);
                widths.RemoveAt(widths.Count - 1);
            }

            int activeCount = images.Count;
            if (excluded.Count > 0)
            {
                activeCount = excluded[0];
                logger?.LogInformation("Excluded {Count} northern ocean-fringe tiles.", excluded.Count);
                for (int k = activeCount; k < images.Count; k++) images[k].Dispose();
                images.RemoveRange(activeCount, images.Count - activeCount);
                var keptEdges = new List<(int, int, TileMatch, double)>();
                var keptLinks = new List<string>();
                for (int e = 0; e < edges.Count; e++)
                {
                    if (edges[e].J < activeCount)
                    {
                        keptEdges.Add(edges[e]);
                        keptLinks.Add(links[e]);
                    }
                }
                edges = keptEdges;
                links = keptLinks;
                horizEdgeIndex.Clear();
                for (int e = 0; e < edges.Count; e++)
                {
                    if (links[e] == "horizontal")
                        horizEdgeIndex[(edges[e].I, edges[e].J)] = e;
                }
            }

            // Global geometric safety net: in a serpentine map scan every row spans the exact same
            // west-to-east width. If any row's summed horizontal span still deviates materially from
            // the median row width (e.g. a featureless or exact-period-matched region), localize its
            // tiles against an adjacent healthy row and close the gap across the slipped edges.
            RepairAnomalousRowWidths(
                rowIds, widths, rowX, edges, horizEdgeIndex, features,
                Measure, w, maxX, maxY, minScore, increment, typicalStep, logger);

            // Vertical row-to-row registration
            for (int r = 0; r < rowIds.Count - 1; r++)
            {
                var below = rowIds[r];
                var above = rowIds[r + 1];
                var yPairs = new List<(int I, int J, int X)>();
                double rowOffset = rowX[below[^1]] - rowX[above[0]];
                foreach (int j in above)
                {
                    int bestI = below.OrderBy(cand => Math.Abs(rowX[j] + rowOffset - rowX[cand])).First();
                    int rx = (int)Math.Round(rowX[j] + rowOffset - rowX[bestI]);
                    if (Math.Abs(rx) <= w * 0.42) yPairs.Add((bestI, j, rx));
                }
                if (yPairs.Count == 0)
                    throw new InvalidOperationException($"Rows {r} and {r + 1} have no overlap.");

                int sampleN = Math.Min(9, yPairs.Count);
                var sampled = UniqueLinspace(0, yPairs.Count - 1, sampleN);
                var trials = sampled.Select(idx =>
                {
                    var (i, j, rx) = yPairs[idx];
                    return Measure(i, j, (rx - 85, rx + 85, -maxY, 1));
                }).ToList();

                var candidates = trials.Where(m => m.Score >= 0.31 && m.Dy < -2.0).ToList();
                if (candidates.Count == 0)
                    throw new InvalidOperationException($"No measurable vertical overlap between rows {r} and {r + 1}.");

                var peak = candidates.OrderByDescending(c =>
                    candidates.Where(m => Math.Abs(m.Dy - c.Dy) <= 9.0).Sum(m => m.Score * m.Score)).First();
                var inliers = candidates.Where(m => Math.Abs(m.Dy - peak.Dy) <= 9.0).ToList();
                double dy = MapSeamCompositor.Median(inliers.Select(m => m.Dy).ToArray());

                if (inliers.Count < Math.Min(2, trials.Count))
                    throw new InvalidOperationException($"Vertical overlap in rows {r}/{r + 1} has no agreement.");

                double medScore = MapSeamCompositor.Median(inliers.Select(m => m.Score).ToArray());
                AddEdge(below[^1], above[0], new TileMatch(0.0, dy, medScore), 4.0, "turn");
                if (Math.Abs(widths[r] - widths[r + 1]) <= 25.0)
                    AddEdge(below[0], above[^1], new TileMatch(0.0, dy, 1.0), 0.5, "boundary");

                int ry = (int)Math.Round(dy);
                foreach (var (i, j, rx) in yPairs)
                {
                    var crossBounds = (rx - 75, rx + 75, ry - 9, ry + 9);
                    var res = Measure(i, j, crossBounds);
                    if (!(res.Score >= minScore && Math.Abs(res.Dy - dy) < 5.5))
                    {
                        var consistent = Measure(i, j, crossBounds, preferConsistentPatches: true);
                        if (consistent.Score >= minScore && Math.Abs(consistent.Dy - dy) < 5.5)
                            res = consistent;
                    }
                    if (res.Score >= minScore && Math.Abs(res.Dy - dy) < 5.5)
                        AddEdge(i, j, new TileMatch(res.Dx, dy, res.Score), res.Score * res.Score, "cross-row");
                }
            }

            var (positions, residuals) = SolvePositions(activeCount, edges);
            bool anyRejected = false;
            var filteredEdges = new List<(int, int, TileMatch, double)>(edges.Count);
            var filteredLinks = new List<string>(links.Count);

            // Count strong non-horizontal support per tile so we can safely drop/repair any
            // high-residual horizontal outlier without disconnecting the pose graph.
            var strongCrossCount = new int[activeCount];
            for (int e = 0; e < edges.Count; e++)
            {
                if (links[e] is "cross-row" or "turn" && residuals[e] <= 7.0)
                {
                    strongCrossCount[edges[e].I]++;
                    strongCrossCount[edges[e].J]++;
                }
            }

            for (int e = 0; e < edges.Count; e++)
            {
                if (links[e] == "cross-row" && residuals[e] > 7.0)
                {
                    anyRejected = true;
                    continue;
                }
                if (links[e] == "horizontal" && residuals[e] > 12.0 &&
                    strongCrossCount[edges[e].I] >= 1 && strongCrossCount[edges[e].J] >= 1)
                {
                    // Re-verify the horizontal edge around the globally solved separation; if it matches,
                    // replace the aliased edge; otherwise drop the outlier so cross-row constraints govern.
                    var (ei, ej, _, _) = edges[e];
                    int solvedDx = (int)Math.Round(positions[ej, 0] - positions[ei, 0]);
                    if (Math.Abs(solvedDx) <= maxX)
                    {
                        var recheck = MatchOverlap(
                            features[ei], features[ej],
                            (solvedDx - 8, solvedDx + 8, -3, 3), 1, preferConsistentPatches: true);
                        if (recheck.Score >= minScore)
                        {
                            filteredEdges.Add((ei, ej, new TileMatch(recheck.Dx, 0.0, recheck.Score), Math.Max(0.025, recheck.Score * recheck.Score)));
                            filteredLinks.Add(links[e]);
                            anyRejected = true;
                            continue;
                        }
                    }
                    anyRejected = true;
                    continue;
                }
                filteredEdges.Add(edges[e]);
                filteredLinks.Add(links[e]);
            }
            if (anyRejected)
            {
                edges = filteredEdges;
                links = filteredLinks;
                (positions, residuals) = SolvePositions(activeCount, edges);
            }

            // Verify connected graph over verified edges
            var verified = Enumerable.Range(0, activeCount).Select(_ => new HashSet<int>()).ToArray();
            for (int e = 0; e < edges.Count; e++)
            {
                var (i, j, m, _) = edges[e];
                if (links[e] != "boundary" && (m.Score >= minScore || links[e] == "turn") && residuals[e] <= 7.0)
                {
                    verified[i].Add(j);
                    verified[j].Add(i);
                }
            }

            var visited = new HashSet<int> { 0 };
            var pending = new Stack<int>();
            pending.Push(0);
            while (pending.Count > 0)
            {
                int cur = pending.Pop();
                foreach (int nb in verified[cur])
                {
                    if (visited.Add(nb)) pending.Push(nb);
                }
            }
            if (visited.Count != activeCount)
            {
                // Second-pass recovery for heavily cloud-occluded tiles:
                // Using the solved positions, test tight windows against already-verified neighbors
                // (same-row and adjacent rows) with consistent-patch matching.
                double recoveryMinScore = Math.Min(0.32, minScore * 0.7);
                var tileToRow = new int[activeCount];
                for (int r = 0; r < rowIds.Count; r++)
                    foreach (int id in rowIds[r]) tileToRow[id] = r;

                bool addedAny = false;
                var unvisitedList = Enumerable.Range(0, activeCount).Where(id => !visited.Contains(id)).ToList();
                foreach (int u in unvisitedList)
                {
                    int ur = tileToRow[u];
                    for (int dr = -1; dr <= 1; dr++)
                    {
                        int nr = ur + dr;
                        if (nr < 0 || nr >= rowIds.Count) continue;
                        foreach (int nb in rowIds[nr])
                        {
                            if (nb == u || !visited.Contains(nb)) continue;
                            double estDx = positions[u, 0] - positions[nb, 0];
                            double estDy = positions[u, 1] - positions[nb, 1];
                            if (Math.Abs(estDx) > w * 0.55 || Math.Abs(estDy) > h * 0.65)
                                continue;

                            int rx = (int)Math.Round(estDx);
                            int ry = (int)Math.Round(estDy);
                            int yWin = dr == 0 ? 3 : 6;
                            var rec = MatchOverlap(
                                features[nb], features[u],
                                (rx - 14, rx + 14, ry - yWin, ry + yWin),
                                1,
                                preferConsistentPatches: true);
                            double ex = rec.Dx - estDx;
                            double ey = rec.Dy - estDy;
                            double err = Math.Sqrt(ex * ex + ey * ey);
                            if (rec.Score >= recoveryMinScore && err <= 6.0)
                            {
                                string kind = dr == 0 ? "horizontal" : "cross-row";
                                AddEdge(nb, u, new TileMatch(rec.Dx, dr == 0 ? 0.0 : rec.Dy, rec.Score), Math.Max(0.05, rec.Score * rec.Score), kind);
                                addedAny = true;
                            }
                        }
                    }
                }

                if (addedAny)
                {
                    (positions, residuals) = SolvePositions(activeCount, edges);
                    for (int k = 0; k < activeCount; k++) verified[k].Clear();
                    for (int e = 0; e < edges.Count; e++)
                    {
                        var (i, j, m, _) = edges[e];
                        if (links[e] == "boundary" || residuals[e] > 7.0) continue;
                        if (m.Score >= minScore || links[e] == "turn" || (m.Score >= recoveryMinScore && residuals[e] <= 5.0))
                        {
                            verified[i].Add(j);
                            verified[j].Add(i);
                        }
                    }
                    visited.Clear();
                    visited.Add(0);
                    pending.Push(0);
                    while (pending.Count > 0)
                    {
                        int cur = pending.Pop();
                        foreach (int nb in verified[cur])
                            if (visited.Add(nb)) pending.Push(nb);
                    }
                    if (visited.Count == activeCount)
                    {
                        logger?.LogInformation(
                            "Recovered {Count} cloud-occluded tile(s) via second-pass consistent-patch alignment.",
                            unvisitedList.Count);
                    }
                }
            }

            if (visited.Count != activeCount)
            {
                var tileToRowCol = new Dictionary<int, (int Row, int Col)>(activeCount);
                for (int r = 0; r < rowIds.Count; r++)
                {
                    for (int c = 0; c < rowIds[r].Length; c++)
                        tileToRowCol[rowIds[r][c]] = (r, c);
                }

                var unvisited = Enumerable.Range(0, activeCount).Where(id => !visited.Contains(id)).ToList();
                var details = unvisited.Select(id =>
                {
                    var (r, c) = tileToRowCol[id];
                    var incEdges = edges
                        .Select((edge, idx) => (edge, link: links[idx], res: residuals[idx]))
                        .Where(x => x.edge.I == id || x.edge.J == id)
                        .Select(x => $"{x.link}({x.edge.I}->{x.edge.J},s={x.edge.Match.Score:F2},dx={x.edge.Match.Dx:F1},dy={x.edge.Match.Dy:F1},r={x.res:F1})");
                    return $"#{id}(r{r:D2}c{c:D2},pureOcean={IsPureOceanTile(images[id])},topOcean={IsTopHalfOceanTile(images[id])})[{string.Join("; ", incEdges)}]";
                });
                logger?.LogWarning(
                    "Map stitch connectivity failed: {Visited}/{Total} tiles connected. Unconnected ({Count}): {Details}",
                    visited.Count, activeCount, unvisited.Count, string.Join(" | ", details));
                throw new InvalidOperationException($"Only {visited.Count}/{activeCount} map tiles have a verified alignment path.");
            }

            // Release feature pyramids before compositing to save RAM
            foreach (var f in features) f.Dispose();
            foreach (var hf in half) hf.Dispose();
            features.Clear();
            half.Clear();

            var origins = new (int X, int Y)[activeCount];
            int minOx = int.MaxValue, minOy = int.MaxValue;
            for (int k = 0; k < activeCount; k++)
            {
                int ox = (int)Math.Round(positions[k, 0]);
                int oy = (int)Math.Round(positions[k, 1]);
                origins[k] = (ox, oy);
                if (ox < minOx) minOx = ox;
                if (oy < minOy) minOy = oy;
            }
            for (int k = 0; k < activeCount; k++)
                origins[k] = (origins[k].X - minOx, origins[k].Y - minOy);

            var pairs = new List<(int I, int J)>();
            for (int e = 0; e < edges.Count; e++)
            {
                if (links[e] != "boundary" && residuals[e] < 7.0)
                    pairs.Add((edges[e].I, edges[e].J));
            }

            var (canvas, mask) = MapSeamCompositor.CompositeRows(images, origins, rowIds, pairs, logger);
            using (canvas)
            using (mask)
            {
                var (x1, y1, x2, y2) = LargestValidRect(mask);
                var cropRect = new Rect(x1, y1, x2 - x1, y2 - y1);
                var croppedCanvas = new Mat(canvas, cropRect).Clone();
                var croppedMask = new Mat(mask, cropRect).Clone();

                double medRes = residuals.Length > 0 ? MapSeamCompositor.Median((double[])residuals.Clone()) : 0.0;
                var horiz = new List<double>();
                var vert = new List<double>();
                var regEdges = new List<RegistrationEdge>(edges.Count);
                for (int e = 0; e < edges.Count; e++)
                {
                    var (i, j, m, _) = edges[e];
                    if (links[e] == "horizontal") horiz.Add(Math.Abs(m.Dx));
                    else if (links[e] == "turn") vert.Add(Math.Abs(m.Dy));
                    regEdges.Add(new RegistrationEdge(i, j, links[e], m.Dx, m.Dy, m.Score, residuals[e]));
                }

                var posArray = new double[activeCount][];
                for (int k = 0; k < activeCount; k++) posArray[k] = [positions[k, 0], positions[k, 1]];

                logger?.LogInformation(
                    "Map registered: {Tiles} tiles, {Edges} constraints, median residual {Res:F2} px, valid crop {W}x{H}",
                    activeCount, edges.Count, medRes, croppedCanvas.Cols, croppedCanvas.Rows);

                var summary = new RegistrationSummary(
                    GlobalDx: horiz.Count > 0 ? Math.Round(MapSeamCompositor.Median([.. horiz]), 2) : 0.0,
                    GlobalDy: vert.Count > 0 ? Math.Round(MapSeamCompositor.Median([.. vert]), 2) : 0.0,
                    ProjectionSlope: projection,
                    MedianResidualPx: Math.Round(medRes, 3),
                    TileWidth: w,
                    TileHeight: h,
                    CropBox: [x1, y1, x2, y2],
                    Positions: posArray,
                    RowIds: [.. rowIds],
                    ExcludedOceanFringeTiles: [.. excluded],
                    CameraIncrementPx: increment,
                    Edges: regEdges);

                return (croppedCanvas, croppedMask, summary);
            }
        }
        finally
        {
            foreach (var im in images) im.Dispose();
            foreach (var f in features) f.Dispose();
            foreach (var hf in half) hf.Dispose();
        }
    }

    private static void RepairAnomalousRowWidths(
        IReadOnlyList<int[]> rowIds,
        List<double> widths,
        double[] rowX,
        List<(int I, int J, TileMatch Match, double Weight)> edges,
        Dictionary<(int I, int J), int> horizEdgeIndex,
        IReadOnlyList<Mat> features,
        Func<int, int, (int MinX, int MaxX, int MinY, int MaxY), bool, bool, TileMatch> measure,
        int tileW,
        int maxX,
        int maxY,
        double minScore,
        double? increment,
        double typicalStep,
        ILogger? logger)
    {
        if (rowIds.Count < 3) return;
        double medWidth = MapSeamCompositor.Median([.. widths]);
        if (medWidth < tileW * 0.5) return;

        double widthTol = increment is double incVal
            ? Math.Max(25.0, incVal * 0.45)
            : Math.Max(30.0, typicalStep > 0 ? typicalStep * 0.25 : 40.0);

        var healthy = new bool[rowIds.Count];
        int healthyCount = 0;
        for (int r = 0; r < rowIds.Count; r++)
        {
            healthy[r] = Math.Abs(widths[r] - medWidth) <= widthTol;
            if (healthy[r]) healthyCount++;
        }
        if (healthyCount < 2 || healthyCount == rowIds.Count) return;

        // Iteratively repair anomalous rows that border a healthy row.
        for (int pass = 0; pass < 3; pass++)
        {
            bool repairedAny = false;
            for (int r = 0; r < rowIds.Count; r++)
            {
                if (healthy[r]) continue;
                int refRow = r > 0 && healthy[r - 1] ? r - 1
                    : (r + 1 < rowIds.Count && healthy[r + 1] ? r + 1 : -1);
                if (refRow < 0) continue;

                var ids = rowIds[r];
                var refIds = rowIds[refRow];
                if (ids.Length < 3 || refIds.Length < 2) continue;

                bool refBelow = refRow < r;
                int dir = r % 2 == 0 ? 1 : -1;
                double startX = dir > 0 ? 0.0 : medWidth;
                double endX = dir > 0 ? medWidth : 0.0;

                // 1. Estimate vertical dy between r and refRow using the shared turn endpoint
                // (whose x position is anchored directly at the map edge before any mid-row drift).
                int anchorR = refBelow ? ids[0] : ids[^1];
                int anchorRef = refBelow ? refIds[^1] : refIds[0];
                var dyBounds = refBelow ? (-90, 90, -maxY, 1) : (-90, 90, -1, maxY);
                var dyTrials = new List<TileMatch>();
                var endSample = measure(anchorRef, anchorR, dyBounds, false, true);
                if (endSample.Score >= 0.31 && (refBelow ? endSample.Dy < -2.0 : endSample.Dy > 2.0))
                    dyTrials.Add(endSample);

                // Also test the opposite boundary endpoint (every row shares both west and east map boundaries).
                int oppR = refBelow ? ids[^1] : ids[0];
                int oppRef = refBelow ? refIds[0] : refIds[^1];
                var oppSample = measure(oppRef, oppR, dyBounds, false, true);
                if (oppSample.Score >= 0.31 && (refBelow ? oppSample.Dy < -2.0 : oppSample.Dy > 2.0))
                    dyTrials.Add(oppSample);

                if (dyTrials.Count == 0) continue;
                double dy = dyTrials.OrderByDescending(t => t.Score).First().Dy;
                int ry = (int)Math.Round(dy);

                // 2. Localize each tile of the anomalous row against refRow using odometry-predicted X
                // interpolated between the known west/east map boundaries.
                var anchoredX = new double?[ids.Length];
                anchoredX[0] = startX;
                anchoredX[^1] = endX;

                double avgStep = (endX - startX) / Math.Max(1, ids.Length - 1);
                int searchHalfX = Math.Clamp((int)Math.Round(Math.Max(140.0, Math.Abs(avgStep) * 0.95)), 120, maxX);

                for (int k = 1; k < ids.Length - 1; k++)
                {
                    // Predict tile k's X from monotonic camera motion between start and end boundaries
                    double predX = startX + avgStep * k;
                    int bestRef = refIds.OrderBy(cand => Math.Abs(predX - rowX[cand])).First();
                    int estDx = (int)Math.Round(predX - rowX[bestRef]);
                    int loX = Math.Max(-maxX, estDx - searchHalfX);
                    int hiX = Math.Min(maxX, estDx + searchHalfX);
                    if (hiX - loX < 16) continue;

                    var cross = measure(bestRef, ids[k], (loX, hiX, ry - 9, ry + 9), false, true);
                    if (!(cross.Score >= minScore && Math.Abs(cross.Dy - dy) < 5.5))
                    {
                        var con = measure(bestRef, ids[k], (loX, hiX, ry - 9, ry + 9), true, false);
                        if (con.Score >= minScore && Math.Abs(con.Dy - dy) < 5.5)
                            cross = con;
                    }
                    if (cross.Score >= minScore && Math.Abs(cross.Dy - dy) < 5.5)
                    {
                        double candidateX = rowX[bestRef] + cross.Dx;
                        if (candidateX >= -40.0 && candidateX <= medWidth + 40.0)
                            anchoredX[k] = candidateX;
                    }
                }

                // Enforce monotonicity along the scan direction so a stray cross-row false peak cannot invert order.
                var anchors = new List<int> { 0 };
                double lastA = startX;
                for (int k = 1; k < ids.Length - 1; k++)
                {
                    if (anchoredX[k] is not double ax) continue;
                    double deltaFromLast = dir * (ax - lastA);
                    double deltaToEnd = dir * (endX - ax);
                    if (deltaFromLast > 20.0 && deltaToEnd > 20.0)
                    {
                        anchors.Add(k);
                        lastA = ax;
                    }
                }
                anchors.Add(ids.Length - 1);

                // 3. For every interval [a..b] between consecutive reliable anchors whose current horizontal
                // edges fail to close the exact span (anchoredX[b] - anchoredX[a]), re-solve those edges.
                bool changedRow = false;
                for (int ai = 0; ai < anchors.Count - 1; ai++)
                {
                    int a = anchors[ai];
                    int b = anchors[ai + 1];
                    double targetSpan = anchoredX[b]!.Value - anchoredX[a]!.Value;
                    double curSpan = 0.0;
                    for (int k = a; k < b; k++)
                        curSpan += edges[horizEdgeIndex[(ids[k], ids[k + 1])]].Match.Dx;

                    if (Math.Abs(curSpan - targetSpan) <= 14.0) continue;

                    int segCount = b - a;
                    if (increment is double inc && segCount >= 1)
                    {
                        int totalMults = (int)Math.Round(Math.Abs(targetSpan) / inc);
                        int maxMult = Math.Max(1, (int)Math.Floor(maxX / inc));
                        if (totalMults >= segCount && totalMults <= segCount * maxMult)
                        {
                            // Tiny exact DP: choose integer multiples m_k in [1..maxMult] summing to totalMults
                            // that maximize the sum of actual image match scores across the interval.
                            var candMatches = new TileMatch[segCount, maxMult + 1];
                            var candValid = new bool[segCount, maxMult + 1];
                            for (int s = 0; s < segCount; s++)
                            {
                                int ei = ids[a + s], ej = ids[a + s + 1];
                                for (int m = 1; m <= maxMult; m++)
                                {
                                    int rx = (int)Math.Round(dir * m * inc);
                                    if (Math.Abs(rx) > maxX) continue;
                                    var nb = (Math.Max(-maxX, rx - 6), Math.Min(maxX, rx + 6), -3, 3);
                                    var c1 = MatchOverlap(features[ei], features[ej], nb, 1, preferConsistentPatches: false);
                                    var c2 = MatchOverlap(features[ei], features[ej], nb, 1, preferConsistentPatches: true);
                                    candMatches[s, m] = c2.Score > c1.Score ? c2 : c1;
                                    candValid[s, m] = true;
                                }
                            }

                            var dp = new double[segCount + 1, totalMults + 1];
                            var parent = new int[segCount + 1, totalMults + 1];
                            for (int s = 0; s <= segCount; s++)
                                for (int t = 0; t <= totalMults; t++)
                                    dp[s, t] = double.NegativeInfinity;
                            dp[0, 0] = 0.0;

                            for (int s = 0; s < segCount; s++)
                            {
                                for (int t = s; t <= totalMults; t++)
                                {
                                    if (double.IsNegativeInfinity(dp[s, t])) continue;
                                    for (int m = 1; m <= maxMult && t + m <= totalMults; m++)
                                    {
                                        if (!candValid[s, m]) continue;
                                        double score = dp[s, t] + candMatches[s, m].Score;
                                        if (score > dp[s + 1, t + m])
                                        {
                                            dp[s + 1, t + m] = score;
                                            parent[s + 1, t + m] = m;
                                        }
                                    }
                                }
                            }

                            if (!double.IsNegativeInfinity(dp[segCount, totalMults]))
                            {
                                var chosen = new int[segCount];
                                int rem = totalMults;
                                for (int s = segCount - 1; s >= 0; s--)
                                {
                                    chosen[s] = parent[s + 1, rem];
                                    rem -= chosen[s];
                                }

                                for (int s = 0; s < segCount; s++)
                                {
                                    int ei = ids[a + s], ej = ids[a + s + 1];
                                    int edgeIdx = horizEdgeIndex[(ei, ej)];
                                    var mMatch = candMatches[s, chosen[s]];
                                    double dx = mMatch.Score >= minScore * 0.5 ? mMatch.Dx : dir * chosen[s] * inc;
                                    double sc = Math.Max(mMatch.Score, minScore);
                                    edges[edgeIdx] = (ei, ej, new TileMatch(dx, 0.0, sc), Math.Max(0.025, sc * sc));
                                }
                                changedRow = true;
                            }
                        }
                    }
                    else
                    {
                        // Continuous fallback: search each edge around the exact gap share targetSpan / segCount.
                        double expectedDx = targetSpan / segCount;
                        int ex = (int)Math.Round(expectedDx);
                        int win = Math.Max(14, (int)Math.Round(Math.Abs(expectedDx) * 0.25));
                        for (int s = 0; s < segCount; s++)
                        {
                            int ei = ids[a + s], ej = ids[a + s + 1];
                            int edgeIdx = horizEdgeIndex[(ei, ej)];
                            var nb = (Math.Max(-maxX, ex - win), Math.Min(maxX, ex + win), -3, 3);
                            var rec = measure(ei, ej, nb, false, true);
                            if (rec.Score < minScore)
                            {
                                var con = measure(ei, ej, nb, true, false);
                                if (con.Score > rec.Score) rec = con;
                            }
                            double dx = rec.Score >= minScore * 0.5 ? rec.Dx : expectedDx;
                            double sc = Math.Max(rec.Score, minScore);
                            edges[edgeIdx] = (ei, ej, new TileMatch(dx, 0.0, sc), Math.Max(0.025, sc * sc));
                        }
                        changedRow = true;
                    }
                }

                if (changedRow)
                {
                    double oldWidth = widths[r];
                    rowX[ids[0]] = 0.0;
                    for (int k = 0; k < ids.Length - 1; k++)
                        rowX[ids[k + 1]] = rowX[ids[k]] + edges[horizEdgeIndex[(ids[k], ids[k + 1])]].Match.Dx;
                    double minRx = ids.Min(id => rowX[id]);
                    double maxRx = ids.Max(id => rowX[id]);
                    foreach (int id in ids) rowX[id] -= minRx;
                    widths[r] = maxRx - minRx;
                    healthy[r] = Math.Abs(widths[r] - medWidth) <= widthTol;
                    repairedAny = true;
                    logger?.LogInformation(
                        "Row-width safety net repaired row {Row} against ref row {RefRow}: width {OldW:F1} -> {NewW:F1} px (median {MedW:F1} px).",
                        r, refRow, oldWidth, widths[r], medWidth);
                }
            }
            if (!repairedAny) break;
        }
    }

    private static bool IsPureOceanTile(Mat im)
    {
        int h = im.Rows, w = im.Cols;
        int topH = (h * 3) / 4;
        long blueTop = 0, greenAll = 0;
        unsafe
        {
            byte* ptr = im.DataPointer;
            long step = im.Step();
            for (int y = 0; y < h; y++)
            {
                byte* row = ptr + y * step;
                for (int x = 0; x < w; x++)
                {
                    int o = x * 3;
                    int b = row[o], g = row[o + 1];
                    if (y < topH && b > g + 10) blueTop++;
                    if (g > b + 8) greenAll++;
                }
            }
        }
        return (blueTop / (double)Math.Max(1, topH * w)) >= 0.85 &&
               (greenAll / (double)Math.Max(1, h * w)) < 0.015;
    }

    private static bool IsTopHalfOceanTile(Mat im)
    {
        int halfH = im.Rows / 2, w = im.Cols;
        long blueTop = 0;
        unsafe
        {
            byte* ptr = im.DataPointer;
            long step = im.Step();
            for (int y = 0; y < halfH; y++)
            {
                byte* row = ptr + y * step;
                for (int x = 0; x < w; x++)
                {
                    int o = x * 3;
                    if (row[o] > row[o + 1] + 12) blueTop++;
                }
            }
        }
        return (blueTop / (double)Math.Max(1, halfH * w)) >= 0.85;
    }
}
