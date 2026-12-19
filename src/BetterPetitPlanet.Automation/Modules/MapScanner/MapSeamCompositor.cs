using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

/// <summary>
/// Center-biased dynamic-programming seam routing and viewport shading correction
/// for registered map tiles.
/// </summary>
public static partial class MapSeamCompositor
{
    private static (Mat Canvas, Mat Coverage) JoinStrips(
        IReadOnlyList<Mat> strips,
        IReadOnlyList<int> starts,
        IReadOnlyList<(int Y1, int Y2)> spans,
        (Scalar Lower, Scalar Upper) canopyColors)
    {
        int h = strips[0].Rows;
        int tileW = strips[0].Cols;
        int w = starts.Max() + tileW;

        var canvas = new Mat(h, w, MatType.CV_8UC3, Scalar.All(0));
        Mat? coverage = null;
        try
        {
            coverage = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
            PaintStrips(strips, starts, spans, canopyColors, canvas, coverage);
            return (canvas, coverage);
        }
        catch
        {
            coverage?.Dispose();
            canvas.Dispose();
            throw;
        }
    }

    private static void PaintStrips(
        IReadOnlyList<Mat> strips,
        IReadOnlyList<int> starts,
        IReadOnlyList<(int Y1, int Y2)> spans,
        (Scalar Lower, Scalar Upper) canopyColors,
        Mat canvas,
        Mat coverage)
    {
        int tileW = strips[0].Cols;
        {
            var (y1, y2) = spans[0];
            var srcRect = new Rect(0, y1, tileW, y2 - y1);
            var dstRect = new Rect(starts[0], y1, tileW, y2 - y1);
            using var source = new Mat(strips[0], srcRect);
            using var destination = new Mat(canvas, dstRect);
            using var covered = new Mat(coverage, dstRect);
            source.CopyTo(destination);
            covered.SetTo(Scalar.All(255));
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
                float[] localSeam = FindSeam(subA, subB, canopyColors);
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

            using var canA = CanopyMask(aa, canopyColors);
            using var canB = CanopyMask(bb, canopyColors);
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
    }

    public static (Mat Canvas, Mat Coverage) CompositeRows(
        IReadOnlyList<Mat> images,
        (int X, int Y)[] origins,
        IReadOnlyList<int[]> rowIds,
        IReadOnlyList<(int I, int J)> pairs,
        CancellationToken stop = default,
        VisionThresholds? thresholds = null)
    {
        int h = images[0].Rows;
        int w = images[0].Cols;
        float[,]? gain = FitViewportShading(images, origins, pairs, stop);
        int width = origins.Max(o => o.X) + w;
        var canopyColors = (thresholds ?? VisionThresholds.Empty)
            .Color("map.seamCanopy", new(26, 97, 80), new(46, 255, 255));

        var sortedRows = rowIds.OrderBy(ids => origins[ids[0]].Y).ToList();
        var strips = new List<Mat>(sortedRows.Count);
        var starts = new List<int>(sortedRows.Count);
        var spans = new List<(int Y1, int Y2)>(sortedRows.Count);

        try
        {
            foreach (var ids in sortedRows)
            {
                stop.ThrowIfCancellationRequested();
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

                    var (strip, stripCov) = JoinStrips(rowTiles, rowStarts, rowSpans, canopyColors);
                    using (strip)
                    using (stripCov)
                    {
                        var padded = new Mat(width, h, MatType.CV_8UC3, Scalar.All(0));
                        strips.Add(padded);
                        using var transposed = new Mat();
                        using var destination = new Mat(padded, new Rect(0, left, h, right - left));
                        Cv2.Transpose(strip, transposed);
                        transposed.CopyTo(destination);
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

            var (vCanvas, vCoverage) = JoinStrips(strips, starts, spans, canopyColors);
            using (vCanvas)
            using (vCoverage)
            {
                var outCanvas = new Mat();
                Mat? outCoverage = null;
                try
                {
                    outCoverage = new Mat();
                    Cv2.Transpose(vCanvas, outCanvas);
                    Cv2.Transpose(vCoverage, outCoverage);
                    return (outCanvas, outCoverage);
                }
                catch
                {
                    outCoverage?.Dispose();
                    outCanvas.Dispose();
                    throw;
                }
            }
        }
        finally
        {
            foreach (var s in strips) s.Dispose();
        }
    }
}
