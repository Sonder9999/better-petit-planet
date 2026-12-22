using BetterPetitPlanet.Automation.Navigation.Contracts;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Localization;

public sealed partial class AtlasRegistration
{
    public static bool TryCalibrateProjectionFromGridDiff(
        Mat noGridBGR,
        Mat gridBGR,
        MapKey mapKey,
        Atlas atlasMeta,
        out MaxZoomProjection? projection)
    {
        projection = null;
        if (!double.IsFinite(atlasMeta.PixelsPerCell) || atlasMeta.PixelsPerCell <= 0)
            return false;
        if (!TryExtractGridDiffLines(noGridBGR, gridBGR, out var lines))
            return false;

        double midY = (lines.Y0Norm + lines.Y1Norm) * 0.5;
        double x0AtMid = lines.X0InterceptNorm + lines.X0SlopePerYNorm * midY;
        double x1AtMid = lines.X1InterceptNorm + lines.X1SlopePerYNorm * midY;
        double deltaX = x1AtMid - x0AtMid;
        double deltaY = lines.Y1Norm - lines.Y0Norm;
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY) || deltaX <= 0.04 || deltaY <= 0.04)
            return false;

        double atlasPxPerScreenWidth = (ChunkCells / deltaX) * atlasMeta.PixelsPerCell;
        double atlasPxPerScreenHeight = (ChunkCells / deltaY) * atlasMeta.PixelsPerCell;
        projection = new MaxZoomProjection(
            mapKey,
            noGridBGR.Width,
            noGridBGR.Height,
            "grid-diff-calibrated",
            atlasPxPerScreenWidth,
            atlasPxPerScreenHeight,
            ScaleYRatio: 1.0);
        return true;
    }

    public static bool TryFitGridDiff(
        Mat noGridBGR,
        Mat gridBGR,
        Func<Uv, GridPoint> coarseProjector,
        out PerspectiveGridFit? fit)
    {
        fit = null;
        if (!TryExtractGridDiffLines(noGridBGR, gridBGR, out var lines))
            return false;

        double midY = (lines.Y0Norm + lines.Y1Norm) * 0.5;
        double x0AtMid = lines.X0InterceptNorm + lines.X0SlopePerYNorm * midY;

        double col0 = Math.Round(coarseProjector(new Uv(x0AtMid, midY)).Col / ChunkCells) * ChunkCells;
        double row0 = Math.Round(coarseProjector(new Uv(0.5, lines.Y0Norm)).Row / ChunkCells) * ChunkCells;
        double row1 = Math.Round(coarseProjector(new Uv(0.5, lines.Y1Norm)).Row / ChunkCells) * ChunkCells;
        if (Math.Abs(row1 - row0 - ChunkCells) > 1e-6) return false;

        fit = new PerspectiveGridFit(
            col0, ChunkCells,
            lines.X0InterceptNorm, lines.X0SlopePerYNorm,
            lines.X1InterceptNorm, lines.X1SlopePerYNorm,
            row0, row1, lines.Y0Norm, lines.Y1Norm);
        return true;
    }

    private readonly record struct GridDiffLines(
        double X0InterceptNorm,
        double X0SlopePerYNorm,
        double X1InterceptNorm,
        double X1SlopePerYNorm,
        double Y0Norm,
        double Y1Norm);

    private static bool TryExtractGridDiffLines(Mat noGridBGR, Mat gridBGR, out GridDiffLines lines)
    {
        lines = default;
        if (noGridBGR is null || gridBGR is null || noGridBGR.Empty() || gridBGR.Empty() ||
            noGridBGR.Size() != gridBGR.Size())
            return false;

        int w = noGridBGR.Width;
        int h = noGridBGR.Height;
        using var absDiff = new Mat();
        Cv2.Absdiff(gridBGR, noGridBGR, absDiff);
        using var diffFloat = new Mat();
        absDiff.ConvertTo(diffFloat, MatType.CV_32FC3);
        Cv2.Split(diffFloat, out Mat[] channels);
        using var meanDiff = new Mat();
        try
        {
            Cv2.Add(channels[0], channels[1], meanDiff);
            Cv2.Add(meanDiff, channels[2], meanDiff);
            meanDiff.ConvertTo(meanDiff, MatType.CV_32FC1, 1.0 / 3.0, -7.0);
            Cv2.Threshold(meanDiff, meanDiff, 0, 0, ThresholdTypes.Tozero);
            Cv2.Min(meanDiff, 50.0, meanDiff);
        }
        finally
        {
            foreach (var ch in channels) ch.Dispose();
        }

        if (!NavMath.TryPixelRect(w, h, new UvRect(0.165, 0.119, 0.849, 0.731), out var yROI)) return false;
        using var ySub = new Mat(meanDiff, yROI);
        double[] yProfile = ReduceMean1D(ySub, horizontal: false);
        var yPeaks = FindPeaks(yProfile, 5, Math.Max(4, (int)Math.Round(h * 0.10)))
            .Where(p => p.Value > 2.5)
            .OrderBy(p => p.Index)
            .ToArray();
        if (yPeaks.Length < 2) return false;

        double[] rowLines = yPeaks.Select(p => RefineCentroid(yProfile, p.Index, Math.Max(2, (int)Math.Round(h * 0.009))) + yROI.Y).ToArray();

        if (!NavMath.TryPixelRect(w, h, new UvRect(0.285, 0.125, 0.730, 0.674), out var xROI)) return false;
        using var xField = new Mat(meanDiff, xROI).Clone();
        int band = Math.Max(2, (int)Math.Round(h * 0.011));
        foreach (double ry in rowLines)
        {
            int r0 = Math.Clamp((int)Math.Round(ry - xROI.Y - band), 0, xField.Rows);
            int r1 = Math.Clamp((int)Math.Round(ry - xROI.Y + band), 0, xField.Rows);
            if (r1 > r0) xField[new Rect(0, r0, xField.Cols, r1 - r0)].SetTo(0);
        }

        double[] xProfile = ReduceMean1D(xField, horizontal: true);
        var xPeaks = FindPeaks(xProfile, 2, Math.Max(4, (int)Math.Round(w * 0.088)))
            .Where(p => p.Value > 1.0)
            .OrderBy(p => p.Index)
            .ToArray();
        if (xPeaks.Length < 2) return false;

        var fittedCols = new List<(double InterceptNorm, double SlopePerYNorm)>(2);
        int segH = Math.Max(4, (int)Math.Round(h * 0.052));
        int stepH = Math.Max(4, (int)Math.Round(h * 0.046));
        int rad = Math.Max(3, (int)Math.Round(w * 0.014));

        foreach (var xp in xPeaks)
        {
            var pts = new List<(double YNorm, double XNorm)>();
            for (int k = 0; k <= xField.Rows - segH; k += stepH)
            {
                using var seg = new Mat(xField, new Rect(0, k, xField.Cols, segH));
                double[] segProf = ReduceMean1D(seg, horizontal: true);
                int lo = Math.Max(0, xp.Index - rad);
                int hi = Math.Min(segProf.Length - 1, xp.Index + rad);
                double localMax = 0;
                for (int i = lo; i <= hi; i++) if (segProf[i] > localMax) localMax = segProf[i];
                if (localMax > 2.0)
                {
                    double xPos = RefineCentroid(segProf, xp.Index, rad) + xROI.X;
                    double yPos = xROI.Y + k + segH * 0.5;
                    pts.Add((yPos / h, xPos / w));
                }
            }
            if (pts.Count < 2) return false;
            fittedCols.Add(FitLine(pts));
        }

        lines = new GridDiffLines(
            fittedCols[0].InterceptNorm, fittedCols[0].SlopePerYNorm,
            fittedCols[1].InterceptNorm, fittedCols[1].SlopePerYNorm,
            rowLines[0] / h, rowLines[1] / h);
        return true;
    }

    private static double[] ReduceMean1D(Mat mat, bool horizontal)
    {
        using var reduced = new Mat();
        Cv2.Reduce(mat, reduced, horizontal ? ReduceDimension.Row : ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_32FC1.Value);
        int len = horizontal ? reduced.Cols : reduced.Rows;
        var arr = new double[len];
        for (int i = 0; i < len; i++)
            arr[i] = horizontal ? reduced.At<float>(0, i) : reduced.At<float>(i, 0);
        return arr;
    }

    private static List<(int Index, double Value)> FindPeaks(double[] profile, int count, int span)
    {
        var copy = (double[])profile.Clone();
        var peaks = new List<(int, double)>(count);
        for (int k = 0; k < count; k++)
        {
            int bestIdx = 0;
            double bestVal = double.NegativeInfinity;
            for (int i = 0; i < copy.Length; i++)
                if (copy[i] > bestVal) { bestVal = copy[i]; bestIdx = i; }
            if (bestVal <= 0) break;
            peaks.Add((bestIdx, bestVal));
            int lo = Math.Max(0, bestIdx - span);
            int hi = Math.Min(copy.Length - 1, bestIdx + span);
            for (int i = lo; i <= hi; i++) copy[i] = 0;
        }
        return peaks;
    }

    private static double RefineCentroid(double[] profile, int center, int radius)
    {
        int lo = Math.Max(0, center - radius);
        int hi = Math.Min(profile.Length - 1, center + radius);
        var slice = new double[hi - lo + 1];
        Array.Copy(profile, lo, slice, 0, slice.Length);
        var sorted = (double[])slice.Clone();
        Array.Sort(sorted);
        double median = sorted[sorted.Length / 2];

        double wSum = 0, pSum = 0;
        for (int i = 0; i < slice.Length; i++)
        {
            double w = Math.Max(0, slice[i] - median);
            double w2 = w * w;
            wSum += w2;
            pSum += (lo + i) * w2;
        }
        return wSum > 1e-12 ? pSum / wSum + 0.5 : center + 0.5;
    }

    private static (double Intercept, double Slope) FitLine(List<(double Y, double X)> pts)
    {
        double meanY = pts.Average(p => p.Y);
        double meanX = pts.Average(p => p.X);
        double num = 0, den = 0;
        foreach (var (y, x) in pts)
        {
            num += (y - meanY) * (x - meanX);
            den += (y - meanY) * (y - meanY);
        }
        double slope = Math.Abs(den) > 1e-12 ? num / den : 0;
        double intercept = meanX - slope * meanY;
        return (intercept, slope);
    }
}
