using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

public enum ItemQuality { Unknown = -1, White = 0, Green = 1, Purple = 2, Gold = 3, Prismatic = 4 }

public sealed class IconPreprocessor
{
    public const int Side = 72;
    private readonly float[] _lab, _histogram, _center;
    private readonly Vec3b[] _masked;
    public ItemQuality Quality { get; }
    internal byte[] Png
    {
        get
        {
            using var image = Mat.FromPixelData(Side, Side, MatType.CV_8UC3, _masked);
            return image.ToBytes(".png");
        }
    }

    public IconPreprocessor(Mat slot) : this(slot, false, null, null) { }

    internal IconPreprocessor(Mat slot, bool normalized, byte[]? coreSafeMask = null, byte[]? qualityRingMask = null)
    {
        bool useExternalMask = coreSafeMask is { Length: Side * Side };
        using var crop = normalized
            ? slot.Clone()
            : (useExternalMask
                ? new RelativeRegion(.04, .04, .92, .92).Crop(slot)
                : new RelativeRegion(.0814, .0814, .8372, .8372).Crop(slot));
        using var icon = new Mat();
        Cv2.Resize(crop, icon, new Size(Side, Side), interpolation: InterpolationFlags.Area);
        using var lab = new Mat();
        using var hsv = new Mat();
        Cv2.CvtColor(icon, hsv, ColorConversionCodes.BGR2HSV);
        var hues = hsv.GetGenericIndexer<Vec3b>();
        var output = icon.GetGenericIndexer<Vec3b>();
        Quality = QualityRingClassifier.Classify(output, hues, qualityRingMask);
        var full = new List<Vec3b>();
        var center = new List<Vec3b>();
        var included = new List<(int Y, int X, bool Center)>();
        _histogram = new float[18 * 8 * 4];
        for (int y = 0; y < Side; y++)
        for (int x = 0; x < Side; x++)
        {
            int dx = x - Side / 2, dy = y - Side / 2;
            int radius2 = dx * dx + dy * dy;
            bool excluded = useExternalMask
                ? coreSafeMask![y * Side + x] < 128
                : (radius2 > 36 * 36 || (dx > 6 && dy > 12));
            if (excluded)
            {
                output[y, x] = default;
                continue;
            }
            included.Add((y, x, radius2 <= 22 * 22));
            var h = hues[y, x];
            _histogram[(h.Item0 / 10 * 8 + h.Item1 / 32) * 4 + h.Item2 / 64]++;
        }
        // Smooth subpixel rounding after masking, so badge pixels cannot bleed into NCC.
        using var smooth = new Mat();
        Cv2.GaussianBlur(icon, smooth, new Size(3, 3), .85);
        Cv2.CvtColor(smooth, lab, ColorConversionCodes.BGR2Lab);
        var colors = lab.GetGenericIndexer<Vec3b>();
        foreach (var (y, x, inCenter) in included)
        {
            full.Add(colors[y, x]);
            if (inCenter) center.Add(colors[y, x]);
        }
        Normalize(_histogram, _histogram.Average());
        _lab = Features(full);
        _center = Features(center);
        icon.GetArray(out _masked);
    }

    // Channel-wise centering over included pixels only. A dot product of unit
    // vectors then gives NCC without including the black padding of the PNG.
    private static float[] Features(List<Vec3b> pixels)
    {
        if (pixels.Count == 0) return [1f];
        var mean = new float[3];
        foreach (var p in pixels)
            for (int i = 0; i < 3; i++) mean[i] += p[i];
        // A uniform patch has no NCC denominator. Reserve a separate dimension
        // for constant patches so two identical flat centers still correlate.
        var values = new float[pixels.Count * 3 + 1];
        for (int i = 0; i < values.Length - 1; i++)
            values[i] = pixels[i / 3][i % 3] - mean[i % 3] / pixels.Count;
        if (values.All(v => v == 0)) values[^1] = 1;
        Normalize(values, 0);
        return values;
    }

    private static void Normalize(float[] values, float mean)
    {
        for (int i = 0; i < values.Length; i++) values[i] -= mean;
        float norm = MathF.Sqrt(Dot(values, values));
        if (norm > 0)
            for (int i = 0; i < values.Length; i++) values[i] /= norm;
    }

    private static float Dot(float[] a, float[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        int i = 0;
        var sum = Vector<float>.Zero;
        for (; i <= len - Vector<float>.Count; i += Vector<float>.Count)
            sum += new Vector<float>(a, i) * new Vector<float>(b, i);
        float result = Vector.Sum(sum);
        for (; i < len; i++) result += a[i] * b[i];
        return result;
    }

    public double Score(IconPreprocessor other) => Math.Clamp(.55 * Dot(_lab, other._lab)
        + .25 * Dot(_histogram, other._histogram) + .20 * Dot(_center, other._center), -1, 1);
}

public static class QualityRingClassifier
{
    // Verified 5-tier quality ring center RGB from uisprite_load_qualityspriteatlas.
    private static readonly (ItemQuality Quality, double R, double G, double B)[] References =
    [
        (ItemQuality.White, 203, 202, 198),
        (ItemQuality.Green, 131, 180, 186),
        (ItemQuality.Purple, 159, 132, 165),
        (ItemQuality.Gold, 211, 166, 60)
    ];

    internal static ItemQuality Classify(Mat.Indexer<Vec3b> bgr, Mat.Indexer<Vec3b> hsv, byte[]? ringMask)
    {
        if (ringMask is not { Length: IconPreprocessor.Side * IconPreprocessor.Side })
            return ItemQuality.Unknown;
        double sumR = 0, sumG = 0, sumB = 0;
        int count = 0, vivid = 0;
        var hueBuckets = new int[12];
        for (int y = 0; y < IconPreprocessor.Side; y++)
        for (int x = 0; x < IconPreprocessor.Side; x++)
        {
            if (ringMask[y * IconPreprocessor.Side + x] < 128) continue;
            var px = bgr[y, x];
            var h = hsv[y, x];
            sumB += px.Item0;
            sumG += px.Item1;
            sumR += px.Item2;
            count++;
            if (h.Item1 >= 65 && h.Item2 >= 110)
            {
                vivid++;
                hueBuckets[Math.Clamp(h.Item0 / 15, 0, 11)]++;
            }
        }
        if (count < 40) return ItemQuality.Unknown;
        int activeHueSpread = hueBuckets.Count(b => b > count * .06);
        if (vivid > count * .35 && activeHueSpread >= 4) return ItemQuality.Prismatic;

        double r = sumR / count, g = sumG / count, b = sumB / count;
        ItemQuality best = ItemQuality.Unknown;
        double bestDist = double.PositiveInfinity;
        foreach (var refItem in References)
        {
            double dr = r - refItem.R, dg = g - refItem.G, db = b - refItem.B;
            double dist = Math.Sqrt(dr * dr + dg * dg + db * db);
            if (dist < bestDist) (bestDist, best) = (dist, refItem.Quality);
        }
        return bestDist <= 58 ? best : ItemQuality.Unknown;
    }
}

public static class CreatureRating
{
    // Look for a horizontal run of small gold marks along the lower rim and
    // a separate cyan sparkle in the upper right. Unknown layouts require review.
    public static StarRating Read(Mat slot)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(slot, hsv, ColorConversionCodes.BGR2HSV);
        using var stars = new RelativeRegion(.04, .68, .65, .3).Crop(hsv);
        using var shine = new RelativeRegion(.67, .04, .3, .31).Crop(hsv);
        using var mask = new Mat();
        Cv2.InRange(stars, new Scalar(15, 130, 195), new Scalar(35, 255, 255), mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var marks = contours.Select(c => Cv2.BoundingRect(c)).Where(r => r.Height >= slot.Height * .07
            && r.Height <= slot.Height * .21 && r.Width >= r.Height * .65 && r.Width <= r.Height * 1.5).ToArray();
        if (marks.Length is < 1 or > 3 || marks.Max(r => r.Y) - marks.Min(r => r.Y) > slot.Height * .05)
            return StarRating.None;
        Cv2.InRange(shine, new Scalar(80, 95, 210), new Scalar(105, 255, 255), mask);
        return marks.Length == 3 && Cv2.CountNonZero(mask) > shine.Total() * .05
            ? StarRating.ThreeShiny : (StarRating)marks.Length;
    }
}
