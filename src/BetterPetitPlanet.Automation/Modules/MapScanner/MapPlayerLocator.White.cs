using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapPlayerLocator
{
    private static MapWhiteArrowInfo? FindLocalWhiteArrow(Mat frame, Mat valid, Rect plate, double scale,
        VisionThresholds thresholds)
    {
        var bounds = plate;
        bounds.Inflate((int)Math.Round(38 * scale), (int)Math.Round(42 * scale));
        bounds = bounds.Intersect(new Rect(0, 0, frame.Width, frame.Height));
        using var patch = new Mat(frame, bounds);
        using var allowed = new Mat(valid, bounds);
        using var hsv = new Mat();
        using var white = new Mat();
        using var dark = new Mat();
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
        var (lower, upper) = thresholds.Color("map.whiteArrow", new(0, 0, 168), new(179, 78, 255));
        Cv2.InRange(hsv, lower, upper, white);
        Cv2.BitwiseAnd(white, allowed, white);
        var exclude = new Rect(plate.X - bounds.X, plate.Y - bounds.Y, plate.Width, plate.Height);
        int pad = Math.Max(1, (int)Math.Round(2 * scale));
        exclude.Inflate(pad, pad);
        Cv2.Rectangle(white, exclude, Scalar.All(0), -1);
        Cv2.CvtColor(patch, dark, ColorConversionCodes.BGR2GRAY);
        Cv2.Threshold(dark, dark, 152, 255, ThresholdTypes.BinaryInv);
        Cv2.BitwiseAnd(dark, allowed, dark);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * pad + 1, 2 * pad + 1));
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(white, labels, stats, centers);
        MapWhiteArrowInfo? best = null;
        for (int i = 1; i < count; i++)
        {
            int area = stats.At<int>(i, 4);
            int w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            if (area < Math.Max(8, 24 * scale * scale) || area > 230 * scale * scale ||
                Math.Min(w, h) < 3 || Math.Max(w, h) > 24 * scale ||
                (double)w / h is < .43 or > 2.3 || (double)area / (w * h) is < .35 or > .88)
                continue;

            using var component = new Mat();
            using var ring = new Mat();
            Cv2.Compare(labels, new Scalar(i), component, CmpType.EQ);
            Cv2.Dilate(component, ring, kernel);
            Cv2.Subtract(ring, component, ring);
            double stroke = Cv2.Mean(dark, ring).Val0 / 255;
            if (stroke < thresholds.Number("map.whiteStrokeMin", .4)) continue;
            Cv2.FindContours(component, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            if (contours.Length != 1) continue;
            double solidity = Cv2.ContourArea(contours[0]) / Math.Max(1, Cv2.ContourArea(Cv2.ConvexHull(contours[0])));
            if (solidity < .72) continue;

            var box = new Rect(bounds.X + stats.At<int>(i, 0), bounds.Y + stats.At<int>(i, 1), w, h);
            var center = new Point2d(bounds.X + centers.At<double>(i, 0), bounds.Y + centers.At<double>(i, 1));
            double dx = center.X - plate.X - plate.Width * .5, dy = center.Y - plate.Y - plate.Height * .5;
            if (Math.Abs(dx) > plate.Width * .5 && Math.Abs(dy) <= plate.Height * .95) dy = 0;
            else if (Math.Abs(dy) > plate.Height * .5 && Math.Abs(dx) <= plate.Width * .65) dx = 0;
            double length = double.Hypot(dx, dy);
            if (length < 1) continue;
            double angle = Math.Atan2(dy, dx) * 180 / Math.PI;
            double confidence = .55 * stroke + .45 * solidity;
            if (best is null || confidence > best.Confidence)
                best = new(box, center, new(dx / length, dy / length), angle, AngleToCardinal8(angle),
                    area, solidity, stroke, confidence);
        }
        return best;
    }
}
