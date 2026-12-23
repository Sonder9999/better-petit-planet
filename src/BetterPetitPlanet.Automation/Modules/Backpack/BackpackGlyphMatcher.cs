using OpenCvSharp;
using Drawing = System.Drawing;

namespace BetterPetitPlanet.Automation.Modules.Backpack;

internal static class BackpackGlyphMatcher
{
    public static string? Match(Mat line, IReadOnlyList<string> candidates)
    {
        if (candidates.Count is < 2 or > 64) return null;
        using var gray = line.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var ink = gray.Threshold(143, 255, ThresholdTypes.BinaryInv);
        var box = Cv2.BoundingRect(ink);
        if (box.Height < 12 || box.Width < box.Height * 1.7 || box.Width > box.Height * 2.4) return null;
        using var first = new Mat(ink, box with { Width = box.Width / 2 });
        using var sample = Normalize(first);
        using var font = new Drawing.Font("Microsoft YaHei", 48, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
        using var canvas = new Mat(80, 80, MatType.CV_8UC4);
        using var bitmap = new Drawing.Bitmap(canvas.Width, canvas.Height, (int)canvas.Step(),
            Drawing.Imaging.PixelFormat.Format32bppRgb, canvas.Data);
        using var graphics = Drawing.Graphics.FromImage(bitmap);
        using var scores = new Mat();
        double best = 0, runnerUp = 0;
        string? winner = null;
        foreach (var name in candidates)
        {
            graphics.Clear(Drawing.Color.Black);
            graphics.DrawString(name[..1], font, Drawing.Brushes.White, 0, 0);
            graphics.Flush();
            using var glyph = canvas.CvtColor(ColorConversionCodes.BGRA2GRAY);
            using var reference = Normalize(glyph);
            Cv2.MatchTemplate(sample, reference, scores, TemplateMatchModes.CCoeffNormed);
            double score = scores.At<float>(0, 0);
            if (score > best) (best, runnerUp, winner) = (score, best, name);
            else runnerUp = Math.Max(runnerUp, score);
        }
        return best >= .65 && best - runnerUp >= .14 ? winner : null;
    }

    private static Mat Normalize(Mat image)
    {
        var bounds = Cv2.BoundingRect(image);
        using var tight = new Mat(image, bounds.Width == 0 ? new Rect(0, 0, image.Width, image.Height) : bounds);
        using var resized = tight.Resize(new Size(32, 32), interpolation: InterpolationFlags.Area);
        return resized.GaussianBlur(new Size(5, 5), 1.1);
    }
}
