using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapSeamCompositor
{
    private static readonly int[] SeamOffsets = [0, -1, 1, -2, 2];

    private static Mat CanopyMask(Mat image, (Scalar Lower, Scalar Upper) colors)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
        var mask = new Mat();
        try
        {
            Cv2.InRange(hsv, colors.Lower, colors.Upper, mask);
            return mask;
        }
        catch
        {
            mask.Dispose();
            throw;
        }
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

    private static float[] FindSeam(Mat a, Mat b, (Scalar Lower, Scalar Upper) canopyColors)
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

        using var canopyA = CanopyMask(aSmall, canopyColors);
        using var canopyB = CanopyMask(bSmall, canopyColors);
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
}
