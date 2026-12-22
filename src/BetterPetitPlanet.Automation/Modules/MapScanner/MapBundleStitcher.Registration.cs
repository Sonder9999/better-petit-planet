using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapBundleStitcher
{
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
                    votes.Add(scores);
                    Cv2.MatchTemplate(roi, patch, scores, TemplateMatchModes.CCoeffNormed);
                    double strength = Math.Pow(Math.Min(10.0, texture), 1.5);
                    if (preferUniquePatches && !preferConsistentPatches)
                    {
                        double uniqueness = ComputeHorizontalUniqueness(scores, Math.Max(8, 24 / scale));
                        strength *= uniqueness * uniqueness + 0.0025;
                    }
                    strengths.Add(strength);
                }
            }

            if (votes.Count == 0) return new TileMatch(0, 0, 0);

            int sh = votes[0].Rows;
            int sw = votes[0].Cols;
            using var scoreMap = new Mat(sh, sw, MatType.CV_32FC1);

            if (preferConsistentPatches && votes.Count >= 3)
            {
                // Ignore drifting clouds by scoring the best 40% of ground patches.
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
    /// near-zero margin and are downweighted in favor of unique landmarks.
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
                    if (c >= exclLo && c <= exclHi)
                        continue;
                    double v = row[c];
                    if (v > secondary)
                        secondary = v;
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

    private static double? InferCameraIncrement(IReadOnlyList<TileMatch> matches, double minScore)
    {
        var shifts = matches.Where(m => m.Score >= minScore && Math.Abs(m.Dx) > 4.0)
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
}
