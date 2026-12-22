using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using Drawing = System.Drawing;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

public readonly record struct Quantity(bool HasBadge, int? Count, bool LowerBound = false, bool UsedOcr = false);

public static class BackpackNumbers
{
    private static readonly Lazy<List<(char Digit, byte[] Pixels)>> Templates = new(BuildTemplates);

    public static async Task<Quantity> ReadAsync(Mat roi, bool coins, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var gray = new Mat();
        using var ink = new Mat();
        Cv2.CvtColor(roi, gray, ColorConversionCodes.BGR2GRAY);
        if (coins) Cv2.Threshold(gray, ink, 155, 255, ThresholdTypes.Binary);
        else
        {
            Cv2.AdaptiveThreshold(gray, ink, 255, AdaptiveThresholdTypes.MeanC, ThresholdTypes.BinaryInv,
                Math.Max(3, (int)(gray.Height * .45) | 1), 45);
            using var dark = new Mat();
            Cv2.Threshold(gray, dark, 131, 255, ThresholdTypes.BinaryInv);
            Cv2.BitwiseAnd(ink, dark, ink);
        }
        if (coins && Cv2.CountNonZero(ink) > .85 * ink.Total()) return new(false, null);
        Cv2.FindContours(ink, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var boxes = contours.Select(c => Cv2.BoundingRect(c)).Where(r => coins
            ? r.Height >= gray.Height * .38
            : r.Height >= gray.Height * .24 && r.Height <= gray.Height * .55 && r.Width >= gray.Width * .095
                && r.X > 0 && r.Y > 0 && r.Width <= gray.Width * .82
                && Math.Abs((r.Y + .5 * r.Height) / gray.Height - .43) < .2)
            .OrderBy(r => r.X).ToList();
        if (!coins)
        {
            // The rightmost digit sits outside the illustration, even for single digits.
            if (boxes.Count == 0 || boxes[^1].Right < .56 * gray.Width) return new(false, 1);
            var last = boxes[^1];
            using var background = new Mat(gray, last);
            // Bright backing separates dark digits from the underlying artwork.
            if (Cv2.Mean(background).Val0 < 100) return new(false, 1);
            // Walk backwards along the baseline, ignoring fragments of the artwork.
            for (int i = boxes.Count - 2; i >= 0; i--)
            {
                var r = boxes[i];
                if (Math.Abs(r.Bottom - last.Bottom) > .12 * gray.Height ||
                    boxes[i + 1].X - r.Right > .22 * gray.Width || r.Right > boxes[i + 1].X + 1)
                    boxes.RemoveAt(i);
            }
        }
        if (boxes.Count == 0) return new(false, null);
        string digits = "";
        double confidence = 1;
        foreach (var box in boxes)
        {
            using var glyph = new Mat(ink, box);
            var best = Classify(glyph);
            if (!coins && best.Error > .18)
            {
                // Thin strokes can break up under adaptive thresholding. Retry just
                // the candidate glyph with a fixed threshold on the original crop.
                using var original = new Mat(gray, box);
                using var solid = new Mat();
                Cv2.Threshold(original, solid, 149, 255, ThresholdTypes.BinaryInv);
                var retry = Classify(solid);
                if (retry.Error < best.Error) best = retry;
            }
            confidence = Math.Min(confidence, 1 - best.Error);
            digits += best.Digit;
        }
        if (confidence >= .76 && Parse(digits, coins) is int number)
            return new(true, number, digits.EndsWith('+'));

        // Stems and other dark artwork can merge with a digit under adaptive
        // thresholding. Retry the brown foreground inside the cream outline.
        if (!coins)
        {
            using var brown = new Mat();
            Cv2.InRange(roi, new Scalar(26, 52, 74), new Scalar(86, 112, 137), brown);
            Cv2.FindContours(brown, out Point[][] parts, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            var digitsOnly = parts.Select(p => Cv2.BoundingRect(p))
                .Where(r => r.Height >= roi.Height * .32 && r.Height <= roi.Height * .5 &&
                    r.Width >= roi.Width * .09 && r.Width <= roi.Width * .32 && Math.Abs(r.Bottom - boxes[^1].Bottom) <= 2)
                .OrderBy(r => r.Left).ToArray();
            if (digitsOnly.Length is > 0 and <= 3 && Math.Abs(digitsOnly[^1].Right - boxes[^1].Right) <= 2)
            {
                string retry = "";
                foreach (var box in digitsOnly)
                {
                    using var glyph = new Mat(brown, box);
                    var best = Classify(glyph);
                    if (best.Error > .24) break;
                    retry += best.Digit;
                }
                if (retry.Length == digitsOnly.Length && Parse(retry, false) is int count)
                    return new(true, count, retry.EndsWith('+'));
            }
        }

        using var span = new Mat(ink, new Rect(boxes[0].X, 0, boxes[^1].Right - boxes[0].X, ink.Height));
        digits = await NumericOcrAsync(span, token).ConfigureAwait(false);
        return new(true, Parse(digits, coins), digits.EndsWith('+'), true);
    }

    private static int? Parse(string digits, bool coins) =>
        !coins && digits == "99+" ? 99 : digits.All(char.IsAsciiDigit) && int.TryParse(digits, out int n)
            && (coins || n is >= 1 and <= 999) ? n : null;

    private static (char Digit, double Error) Classify(Mat glyph)
    {
        var pixels = Standardize(glyph);
        return Templates.Value.Select(t => (t.Digit, Error: Error(pixels, t.Pixels))).MinBy(p => p.Error);
    }

    private static double Error(byte[] a, byte[] b)
    {
        int sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum / (255.0 * a.Length);
    }

    private static byte[] Standardize(Mat glyph)
    {
        using var output = new Mat();
        Cv2.Resize(glyph, output, new Size(16, 24), interpolation: InterpolationFlags.Area);
        output.GetArray(out byte[] pixels);
        return pixels;
    }

    private static List<(char, byte[])> BuildTemplates()
    {
        var templates = new List<(char, byte[])>();
        foreach (string face in new[] { "Arial", "Segoe UI", "Microsoft YaHei", "Calibri" })
        foreach (int size in new[] { 17, 20 })
        {
            using var font = new Drawing.Font(face, size, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var canvas = new Drawing.Bitmap(40, 40, Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var graphics = Drawing.Graphics.FromImage(canvas);
            graphics.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            foreach (char digit in "0123456789+")
            {
                graphics.Clear(Drawing.Color.Black);
                graphics.DrawString(digit.ToString(), font, Drawing.Brushes.White, 0, 0);
                using var ink = new Mat();
                var bits = canvas.LockBits(new Drawing.Rectangle(0, 0, canvas.Width, canvas.Height),
                    Drawing.Imaging.ImageLockMode.ReadOnly, canvas.PixelFormat);
                try
                {
                    using var rendered = Mat.FromPixelData(bits.Height, bits.Width, MatType.CV_8UC3, bits.Scan0, bits.Stride);
                    Cv2.CvtColor(rendered, ink, ColorConversionCodes.BGR2GRAY);
                }
                finally { canvas.UnlockBits(bits); }
                Cv2.Threshold(ink, ink, 120, 255, ThresholdTypes.Binary);
                using var glyph = new Mat(ink, Cv2.BoundingRect(ink));
                templates.Add((digit, Standardize(glyph)));
            }
        }
        return templates;
    }

    private static async Task<string> NumericOcrAsync(Mat ink, CancellationToken token)
    {
        var engine = OcrEngine.TryCreateFromLanguage(new Language("en-US"));
        if (engine == null) return "";
        using var large = new Mat();
        Cv2.Resize(ink, large, new Size(), 3, 3, InterpolationFlags.Cubic);
        Cv2.BitwiseNot(large, large);
        large.GetArray(out byte[] pixels);
        using var writer = new DataWriter();
        writer.WriteBytes(pixels);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Gray8,
            large.Width, large.Height);
        var result = await engine.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
        return result.Text.Replace(" ", "").Trim();
    }
}
