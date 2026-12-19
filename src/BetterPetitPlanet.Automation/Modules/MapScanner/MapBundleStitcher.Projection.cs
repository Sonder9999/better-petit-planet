using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapBundleStitcher
{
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

    private static (List<Mat> Rectified, double Projection) RectifyTiles(IReadOnlyList<Mat> tiles, CancellationToken stop, Mat? valid, Mat projected)
    {
        int h = tiles[0].Rows;
        int w = tiles[0].Cols;
        var (cx, k) = EstimateGridProjection(tiles);
        if (k == 0.0)
            return (CloneTiles(tiles, stop), 0.0);

        double cy = (h - 1) / 2.0;
        int marginX = (int)Math.Ceiling(Math.Max(cx, w - cx) * k * cy) + 2;
        int marginY = (int)Math.Ceiling(cy * cy * k) + 2;
        int outW = ((w - 2 * marginX) / 2) * 2;
        int outH = ((h - 2 * marginY) / 2) * 2;

        if (outW <= 0 || outH <= 0)
            return (CloneTiles(tiles, stop), 0.0);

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

        if (valid is not null)
        {
            Cv2.Remap(valid, projected, mapX, mapY, InterpolationFlags.Nearest);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            Cv2.Erode(projected, projected, kernel);
        }
        var output = new List<Mat>(tiles.Count);
        try
        {
            foreach (var image in tiles)
            {
                stop.ThrowIfCancellationRequested();
                var remapped = new Mat();
                output.Add(remapped);
                Cv2.Remap(image, remapped, mapX, mapY, InterpolationFlags.Cubic);
            }
            return (output, k);
        }
        catch
        {
            foreach (var image in output)
                image.Dispose();
            throw;
        }
    }

    private static List<Mat> CloneTiles(IReadOnlyList<Mat> tiles, CancellationToken stop)
    {
        var copies = new List<Mat>(tiles.Count);
        try
        {
            foreach (var tile in tiles)
            {
                stop.ThrowIfCancellationRequested();
                copies.Add(tile.Clone());
            }
            return copies;
        }
        catch
        {
            foreach (var copy in copies)
                copy.Dispose();
            throw;
        }
    }
}
