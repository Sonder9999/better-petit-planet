using System.Collections.Immutable;
using BetterPetitPlanet.Capture;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;

namespace BetterPetitPlanet.Perception;

internal static class DbNetPostProcessor
{
    public static ImmutableArray<PixelRect> Process(Mat map, CaptureFrame image, VisionThresholds tuning)
    {
        using var threshold = new Mat();
        using var bitmap = new Mat();
        Cv2.Threshold(map, threshold, tuning.Number("ocr.detBinary", 0.30), 255, ThresholdTypes.Binary);
        threshold.ConvertTo(bitmap, MatType.CV_8UC1);
        Cv2.FindContours(bitmap, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);

        var boxes = ImmutableArray.CreateBuilder<PixelRect>();
        foreach (var contour in contours.Take(1_000))
        {
            var rectangle = Cv2.MinAreaRect(contour);
            float width = rectangle.Size.Width, height = rectangle.Size.Height;
            if (Math.Min(width, height) < 3)
                continue;

            double confidence = Score(map, rectangle.Points());
            if (!double.IsFinite(confidence) || confidence < tuning.Number("ocr.detBox", 0.50))
                continue;

            float delta = (float)(width * height * tuning.Number("ocr.detUnclip", 1.5, 0.1, 10) / (width + height));
            var expanded = new RotatedRect(rectangle.Center, new Size2f(width + delta, height + delta), rectangle.Angle).BoundingRect();
            var clipped = new Rect(0, 0, map.Width, map.Height).Intersect(expanded);
            if (clipped.Width > 3 && clipped.Height > 3)
            {
                var bounds = image.SourceROI;
                double sx = bounds.Width / (double)map.Width, sy = bounds.Height / (double)map.Height;
                boxes.Add(PixelRect.FromLTRB(bounds.X + (int)Math.Floor(clipped.X * sx), bounds.Y + (int)Math.Floor(clipped.Y * sy),
                    bounds.X + (int)Math.Ceiling(clipped.Right * sx), bounds.Y + (int)Math.Ceiling(clipped.Bottom * sy)));
            }
        }
        return boxes.ToImmutable();
    }

    private static double Score(Mat map, Point2f[] points)
    {
        int left = Math.Clamp((int)Math.Floor(points.Min(p => p.X)), 0, map.Cols - 1);
        int top = Math.Clamp((int)Math.Floor(points.Min(p => p.Y)), 0, map.Rows - 1);
        int right = Math.Clamp((int)Math.Ceiling(points.Max(p => p.X)), 0, map.Cols - 1);
        int bottom = Math.Clamp((int)Math.Ceiling(points.Max(p => p.Y)), 0, map.Rows - 1);
        using var mask = new Mat(bottom - top + 1, right - left + 1, MatType.CV_8UC1, Scalar.All(0));
        Point[] polygon = points.Select(p => new Point((int)(p.X - left), (int)(p.Y - top))).ToArray();
        Cv2.FillPoly(mask, [polygon], Scalar.All(1));
        using var region = new Mat(map, new Rect(left, top, mask.Cols, mask.Rows));
        return Cv2.Mean(region, mask).Val0;
    }
}
