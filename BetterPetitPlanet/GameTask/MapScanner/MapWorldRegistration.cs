using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

internal static class MapWorldRegistration
{
    private const int Chunk = MapChunkGridDetector.ChunkSize;
    private const int Margin = 6;
    private const double LandAlignmentMin = 0.50;
    private const double SeaGradientMax = 0.35;

    internal static MapWorldAlignment? Align(
        Mat image,
        Mat valid,
        ChunkGrid measured,
        WorldGrid world,
        byte[,] ground,
        IReadOnlyDictionary<string, bool[,]> layers,
        CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        int width = world.Width, height = world.Height;
        if (measured.ChunkSize != Chunk || measured.ChunksX < 2 || measured.ChunksY < 2 ||
            width % Chunk != 0 || height % Chunk != 0 ||
            measured.ChunkWidthPx <= 0 || measured.ChunkHeightPx <= 0 ||
            width != ground.GetLength(1) || height != ground.GetLength(0))
        {
            Serilog.Log.Warning(
                "MapWorldRegistration rejected input: measured={Cx}x{Cy}(chunk={Cs},pitch={Px:F1}x{Py:F1}) world={W}x{H} ground={Gw}x{Gh}",
                measured.ChunksX, measured.ChunksY, measured.ChunkSize, measured.ChunkWidthPx, measured.ChunkHeightPx,
                width, height, ground.GetLength(1), ground.GetLength(0));
            return null;
        }

        var wide = measured with
        {
            XLines = Extend(measured.XLines, measured.ChunkWidthPx, width / Chunk),
            YLines = Extend(measured.YLines, measured.ChunkHeightPx, height / Chunk)
        };
        var (square, mask, lines) = MapChunkGridDetector.RectifyToSquareChunks(image, wide, cellPx: 4, validMask: valid);
        using var view = square;
        using var coverage = mask;
        using var gridMask = lines;
        var cells = Classify(view, coverage, wide);
        if (cells is null)
        {
            Serilog.Log.Warning(
                "MapWorldRegistration rejected scan: could not classify valid rim water mask (measured={Cx}x{Cy}, world={W}x{H})",
                measured.ChunksX, measured.ChunksY, width, height);
            return null;
        }
        var edges = Structure(ground, layers);
        var best = new Match(0, 0, -1, 0, 0);
        for (int y = -5; y <= 5; y++)
            for (int x = -6; x <= 6; x++)
                Evaluate((Margin + x) * Chunk, (Margin + y) * Chunk, includeCoverage: true, ref best);

        if (best.Score < 0)
        {
            Serilog.Log.Warning(
                "MapWorldRegistration found no valid overlap candidate (measured={Cx}x{Cy}, world={W}x{H})",
                measured.ChunksX, measured.ChunksY, width, height);
            return null;
        }
        // The measured lattice is authoritative. Sub-chunk offsets diagnose mismatched cache or bad scans.
        // Exclude the coverage bonus during local refinement so narrower scans (e.g. 12x12 vs 13x12)
        // are not pulled inward solely to increase seen-cell fraction.
        var coarse = best;
        var refined = new Match(coarse.X, coarse.Y, -1, coarse.IoU, coarse.Coverage);
        for (int y = -4; y <= 4; y++)
            for (int x = -4; x <= 4; x++)
                Evaluate(coarse.X + x, coarse.Y + y, includeCoverage: false, ref refined);

        int dx = refined.X - coarse.X, dy = refined.Y - coarse.Y;
        int maxResidual = coarse.IoU >= 0.60 ? 3 : 2;
        if (coarse.IoU < LandAlignmentMin || Math.Abs(dx) > maxResidual || Math.Abs(dy) > maxResidual)
        {
            Serilog.Log.Warning(
                "MapWorldRegistration rejected alignment: iou={IoU:F3}(min={Min:F2}) cov={Cov:F3} score={Score:F3} residual=({Dx},{Dy})(max={MaxRes}) measured={Cx}x{Cy} world={W}x{H}",
                coarse.IoU, LandAlignmentMin, coarse.Coverage, coarse.Score, dx, dy, maxResidual,
                measured.ChunksX, measured.ChunksY, width, height);
            return null;
        }

        int col = coarse.X / Chunk, row = coarse.Y / Chunk;
        var aligned = measured with
        {
            XLines = wide.XLines[col..(col + width / Chunk + 1)],
            YLines = wide.YLines[row..(row + height / Chunk + 1)]
        };
        return new(aligned, world.MetersPerCell, dx, dy, coarse.Score, coarse.IoU, coarse.Coverage);

        void Evaluate(int left, int top, bool includeCoverage, ref Match target)
        {
            stop.ThrowIfCancellationRequested();
            int seen = 0, union = 0, overlap = 0, edgeCount = 0;
            double on = 0, off = 0;
            for (int r = 0; r < height; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    var sample = cells[r + top, c + left];
                    if (sample.Valid) seen++;
                    // Never crop the reference island to the observed footprint.
                    bool land = ground[r, c] != GameCacheTerrainFuser.ZoneSea;
                    if (land || sample.Land) union++;
                    if (land && sample.Land) overlap++;
                    if (edges[r, c])
                    {
                        on += sample.Gradient;
                        edgeCount++;
                    }
                    else off += sample.Gradient;
                }
            }
            double area = width * height;
            double fraction = seen / area;
            if (fraction < 0.45 || overlap == 0 || edgeCount == 0 || edgeCount >= area) return;
            double iou = (double)overlap / union;
            double score = iou + 0.35 * (on / edgeCount - off / (area - edgeCount)) + (includeCoverage ? 0.15 * fraction : 0.0);
            if (score > target.Score) target = new(left, top, score, iou, fraction);
        }
    }

    private readonly record struct Match(int X, int Y, double Score, double IoU, double Coverage);
    private readonly record struct Sample(bool Valid, bool Land, double Gradient);

    private static double[] Extend(double[] measured, double period, int chunks)
    {
        int start = (int)Math.Round((measured.Length - 1 - chunks) / 2.0) - Margin;
        var extended = new double[chunks + 2 * Margin + 1];
        for (int i = 0; i < extended.Length; i++)
        {
            int k = start + i;
            int anchor = Math.Clamp(k, 0, measured.Length - 1);
            extended[i] = measured[anchor] + (k - anchor) * period;
        }
        return extended;
    }

    private static bool[,] Structure(byte[,] ground, IReadOnlyDictionary<string, bool[,]> layers)
    {
        int h = ground.GetLength(0), w = ground.GetLength(1);
        var result = new bool[h, w];
        foreach (string name in new[] { "Cliff", "Farmland", "Fishing", "RiverBank" })
            if (layers.TryGetValue(name, out var layer))
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++) result[y, x] |= layer[y, x];

        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
                for (int j = y - 1; j <= y + 1; j++)
                    for (int i = x - 1; i <= x + 1; i++)
                        result[y, x] |= (ground[j, i] == 0) != (ground[y, x] == 0);
        return result;
    }

    private static Sample[,]? Classify(Mat square, Mat mask, ChunkGrid wide)
    {
        int w = wide.CellsX, h = wide.CellsY;
        using var pixels = new Mat();
        using var valid = new Mat();
        using var lab = new Mat();
        using var gray = new Mat();
        using var gx = new Mat();
        using var gy = new Mat();
        using var gradient = new Mat();
        Cv2.MedianBlur(square, square, 5);
        Cv2.Resize(square, pixels, new Size(w, h), interpolation: InterpolationFlags.Area);
        Cv2.Resize(mask, valid, new Size(w, h), interpolation: InterpolationFlags.Area);
        Cv2.Threshold(valid, valid, 192, 255, ThresholdTypes.Binary);
        Cv2.CvtColor(pixels, lab, ColorConversionCodes.BGR2Lab);
        Cv2.CvtColor(pixels, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Sobel(gray, gx, MatType.CV_32FC1, 1, 0);
        Cv2.Sobel(gray, gy, MatType.CV_32FC1, 0, 1);
        Cv2.Magnitude(gx, gy, gradient);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(13, 13));
        using var inner = new Mat();
        Cv2.Erode(valid, inner, kernel, borderType: BorderTypes.Constant, borderValue: Scalar.All(0));

        var values = new List<double>();
        var rim = new List<(Vec3b Color, double Gradient)>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (valid.At<byte>(y, x) == 0) continue;
                double g = gradient.At<float>(y, x);
                values.Add(g);
                if (inner.At<byte>(y, x) == 0) rim.Add((lab.At<Vec3b>(y, x), g));
            }
        if (rim.Count < 32) return null;
        // Learn the local sea colour in Lab from the quiet outer rim, including dusk and night.
        double scale = Math.Max(1.0, Quantile(values, 0.95));
        double limit = Math.Max(0.18 * scale, Quantile(rim.Select(p => p.Gradient), 0.65));
        var water = rim.Where(p => p.Gradient <= limit).Select(p => p.Color).ToArray();
        double l = Quantile(water.Select(p => (double)p.Item0), 0.5);
        double a = Quantile(water.Select(p => (double)p.Item1), 0.5);
        double b = Quantile(water.Select(p => (double)p.Item2), 0.5);
        double radius = Math.Clamp(Quantile(water.Select(Distance), 0.75) * 1.45 + 6, 14, 30);
        var cells = new Sample[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (valid.At<byte>(y, x) == 0) continue;
                double g = Math.Min(1.5, gradient.At<float>(y, x) / scale);
                cells[y, x] = new(true, g > SeaGradientMax || Distance(lab.At<Vec3b>(y, x)) > radius, g);
            }
        return cells;

        double Distance(Vec3b p)
        {
            double dl = p.Item0 - l, da = p.Item1 - a, db = p.Item2 - b;
            return Math.Sqrt(dl * dl + da * da + db * db);
        }
    }

    private static double Quantile(IEnumerable<double> samples, double fraction)
    {
        double[] sorted = samples.Order().ToArray();
        return sorted[(int)Math.Round((sorted.Length - 1) * fraction)];
    }
}
