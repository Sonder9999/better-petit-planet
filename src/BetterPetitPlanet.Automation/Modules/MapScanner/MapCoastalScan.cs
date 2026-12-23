using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

internal static class MapCoastalScan
{
    // At the north edge the last pan can yield just one ocean tile. The map
    // vignette changes brightness across the tile, even on featureless water.
    internal static bool IsOceanCap(Mat tile, Mat valid)
    {
        int count = Cv2.CountNonZero(valid);
        if (count < tile.Total() * .85) return false;
        using var hsv = new Mat();
        Cv2.CvtColor(tile, hsv, ColorConversionCodes.BGR2HSV);
        using var blue = new Mat();
        Cv2.InRange(hsv, new Scalar(91, 64, 24), new Scalar(115, 255, 255), blue);
        Cv2.BitwiseAnd(blue, valid, blue);
        if (Cv2.CountNonZero(blue) < .97 * count) return false;

        // Allow green grid dashes. Other colours must be confined to the
        // clipped player label and arrow in the lower right corner.
        using var other = new Mat();
        Cv2.InRange(hsv, new Scalar(63, 50, 16), new Scalar(117, 255, 255), other);
        Cv2.BitwiseNot(other, other);
        Cv2.BitwiseAnd(other, valid, other);
        int outliers = Cv2.CountNonZero(other);
        if (outliers == 0) return true;
        if (outliers > .003 * count) return false;
        var box = Cv2.BoundingRect(other);
        return box.X >= tile.Width * .90 && box.Y >= tile.Height * .84;
    }

    internal static bool IsUniformCoast(Mat image, Mat? valid, VisionThresholds thresholds, bool waterOnly = false)
    {
        Scalar color, deviation;
        if (valid is null) Cv2.MeanStdDev(image, out color, out deviation);
        else Cv2.MeanStdDev(image, out color, out deviation, valid);
        double limit = thresholds.Number("map.coastalDeviation", 15, 0, 40);
        if (Math.Max(deviation.Val0, Math.Max(deviation.Val1, deviation.Val2)) > limit) return false;
        using var pixel = new Mat(1, 1, MatType.CV_8UC3, color);
        using var hsv = new Mat();
        Cv2.CvtColor(pixel, hsv, ColorConversionCodes.BGR2HSV);
        var tone = hsv.At<Vec3b>(0, 0);
        bool water = tone.Item0 is >= 68 and <= 125 && tone.Item1 >= 32 && tone.Item2 >= 40;
        bool sand = tone.Item0 is >= 12 and <= 32 && tone.Item1 is >= 28 and <= 155 && tone.Item2 >= 145;
        if (!water && (waterOnly || !sand)) return false;
        // Green grass and dusk water share a hue range. Unrecoverable row trimming requires stronger blue evidence.
        if (waterOnly && (color.Val0 < .78 * color.Val1 || color.Val0 - color.Val2 < .28 * color.Val1))
            return false;

        // Preserve small docks and rocks even when the average colour looks like water.
        using var outliers = new Mat();
        Cv2.InRange(image, new Scalar(color.Val0 - 40, color.Val1 - 40, color.Val2 - 40),
            new Scalar(color.Val0 + 40, color.Val1 + 40, color.Val2 + 40), outliers);
        Cv2.BitwiseNot(outliers, outliers);
        if (valid is not null) Cv2.BitwiseAnd(outliers, valid, outliers);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        Cv2.Erode(outliers, outliers, kernel);
        return Cv2.CountNonZero(outliers) == 0;
    }

    internal static Mat Thumbnail(Mat tile)
    {
        using var area = new Mat(tile, MapUIInspector.MotionArea(tile.Size()));
        using var small = new Mat();
        double ratio = Math.Min(1, 400.0 / area.Width);
        Cv2.Resize(area, small, new Size(), ratio, ratio, InterpolationFlags.Area);
        return small.CvtColor(ColorConversionCodes.BGR2GRAY);
    }

    // Verify A -> B -> C against A -> C. Ambiguous grid repeats and featureless water are not evidence.
    internal static bool CanSkip(Mat previous, Mat middle, Mat next, bool right, VisionThresholds thresholds)
    {
        using var b = Thumbnail(middle);
        using var c = Thumbnail(next);
        if (previous.Size() != b.Size() || c.Size() != b.Size() || b.Width < 96 || b.Height < 48) return false;
        double minimum = thresholds.Number("map.coastalMatchMin", .78);
        int max = (int)(b.Width * .37);
        int ac = Shift(previous, c);
        if (ac < 4 || ac >= max) return false;
        int ab = Shift(previous, b);
        if (ab <= 1 || ab >= ac) return false;
        int bc = Shift(b, c);
        return bc > 1 && bc < ac && Math.Abs(ab + bc - ac) <= 2;

        int Shift(Mat from, Mat to)
        {
            int pad = b.Width / 16;
            var rect = new Rect(pad + (right ? 0 : max), 4, b.Width - max - 2 * pad, b.Height - 8);
            using var template = new Mat(to, rect);
            Cv2.MeanStdDev(template, out _, out var contrast);
            if (contrast.Val0 < 1.2) return -1;
            using var strip = new Mat(from, new Rect(pad, rect.Y, b.Width - 2 * pad, rect.Height));
            using var scores = new Mat();
            Cv2.MatchTemplate(strip, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point peak);
            if (score < minimum) return -1;
            Cv2.Rectangle(scores, new Rect(peak.X - 2, 0, 5, 1), Scalar.All(-1), -1);
            Cv2.MinMaxLoc(scores, out _, out double runnerUp);
            if (score - runnerUp < .07) return -1;
            return right ? peak.X : max - peak.X;
        }
    }
}
