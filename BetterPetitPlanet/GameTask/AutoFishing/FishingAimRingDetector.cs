using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

public enum AimRingState
{
    None = 0,
    SolidLocked,
    DashedNotLocked,
    InvalidTerrain
}

public readonly record struct AimRingResult(
    AimRingState State,
    int SolidArcArea1080p,
    int DashedSegmentCount,
    Rect RingBox = default,
    FishingPoint2f NormalizedCenter = default);

/// <summary>
/// Fishing cast aim-ring detector distinguishing SolidLocked vs DashedNotLocked (ported from lab SDD #15),
/// plus frame-space bounding box and normalized center for live preview & future aim-servo integration.
/// </summary>
public static class FishingAimRingDetector
{
    public static readonly FishingNormalizedRect WaterAimRoi = new(0.080, 0.120, 0.900, 0.880);

    public static AimRingResult Detect(Mat bgr, bool requireFullPreview = false)
    {
        if (bgr is null || bgr.Empty())
            return default;

        double scale = FishingNormalizedRect.AreaScaleFrom1080p(bgr.Width, bgr.Height);
        double lenScale = Math.Sqrt(scale);
        var roiPx = WaterAimRoi.ToPixelRect(bgr.Width, bgr.Height);
        var roiRect = new Rect(roiPx.X, roiPx.Y, roiPx.Width, roiPx.Height);

        using var roi = new Mat(bgr, roiRect);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        using var whiteMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 230), new Scalar(180, 35, 255), whiteMask);
        if (requireFullPreview)
        {
            using var coolWhite = new Mat();
            Cv2.InRange(hsv, new Scalar(73, 35, 230), new Scalar(111, 90, 255), coolWhite);
            Cv2.BitwiseOr(whiteMask, coolWhite, whiteMask);
        }

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        using var dilated = new Mat();
        Cv2.Dilate(whiteMask, dilated, kernel);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int n = Cv2.ConnectedComponentsWithStats(dilated, labels, stats, centroids);

        int maxRingArc1080 = 0;
        Rect bestSolidBox = default;
        using var componentMask = new Mat();
        var smallDashes = new List<(double X, double Y)>(64);

        for (int i = 1; i < n; i++)
        {
            int rawArea = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            int left = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int top = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            double frameNormX = (roiRect.X + left + w * 0.5) / bgr.Width;
            double frameNormY = (roiRect.Y + top + h * 0.5) / bgr.Height;
            // Exclude bottom-right HUD cluster (Z food pouch, Tab rod icon, mouse prompts).
            if (frameNormX > 0.78 && frameNormY > 0.74)
                continue;
            int area1080 = (int)Math.Round(rawArea / scale);
            double w1080 = w / lenScale;
            double h1080 = h / lenScale;
            double fillRatio = rawArea / (double)Math.Max(1, w * h);

            if (area1080 >= 250 && fillRatio <= 0.30 && w1080 <= 260 && h1080 <= 200)
            {
                bool previewSize = w1080 >= 125 && h1080 >= 65 && w1080 / h1080 is >= 1.18 and <= 2.4;
                if (area1080 > maxRingArc1080 && (!requireFullPreview || previewSize) &&
                    HasCurvature(labels, componentMask, stats, i, w, h, requireFullPreview ? 0.10 : 0.012))
                {
                    maxRingArc1080 = area1080;
                    bestSolidBox = new Rect(roiRect.X + left, roiRect.Y + top, w, h);
                }
            }
            else if (area1080 is >= 10 and <= 85 && Math.Max(w1080, h1080) <= 28)
            {
                double cx = centroids.At<double>(i, 0) / lenScale;
                double cy = centroids.At<double>(i, 1) / lenScale;
                smallDashes.Add((cx, cy));
            }
        }

        int bestRingDashCount = 0;
        Rect bestDashedBox = default;
        if (smallDashes.Count >= 14)
        {
            var cluster = new List<(double X, double Y)>(64);
            for (int i = 0; i < smallDashes.Count; i++)
            {
                var p = smallDashes[i];
                cluster.Clear();
                double minX = double.MaxValue, maxX = double.MinValue;
                double minY = double.MaxValue, maxY = double.MinValue;
                double sumX = 0, sumY = 0;

                for (int j = 0; j < smallDashes.Count; j++)
                {
                    var q = smallDashes[j];
                    double dx = q.X - p.X;
                    double dy = q.Y - p.Y;
                    if (dx >= 0 && dx <= 280 && Math.Abs(dy) <= 110)
                    {
                        cluster.Add(q);
                        sumX += q.X;
                        sumY += q.Y;
                        if (q.X < minX) minX = q.X;
                        if (q.X > maxX) maxX = q.X;
                        if (q.Y < minY) minY = q.Y;
                        if (q.Y > maxY) maxY = q.Y;
                    }
                }

                if (cluster.Count < 14) continue;

                double spanX = maxX - minX;
                double spanY = maxY - minY;
                if (spanX < 100 || spanY < 55) continue;

                double cx = sumX / cluster.Count;
                double cy = sumY / cluster.Count;
                double rx = spanX / 2.0;
                double ry = spanY / 2.0;

                int ringBand = 0;
                int sectorMask = 0;
                for (int k = 0; k < cluster.Count; k++)
                {
                    double nx = (cluster[k].X - cx) / rx;
                    double ny = (cluster[k].Y - cy) / ry;
                    double rNorm = Math.Sqrt(nx * nx + ny * ny);
                    if (rNorm is >= 0.70 and <= 1.25)
                    {
                        ringBand++;
                        double ang = Math.Atan2(ny, nx);
                        int sec = (int)Math.Floor((ang + Math.PI) / (2.0 * Math.PI) * 8.0) & 7;
                        sectorMask |= 1 << sec;
                    }
                }

                int coveredSectors = System.Numerics.BitOperations.PopCount((uint)sectorMask);
                double ringRatio = ringBand / (double)cluster.Count;

                if (ringBand >= 14 && ringRatio >= 0.75 && coveredSectors >= 7 && ringBand > bestRingDashCount)
                {
                    bestRingDashCount = ringBand;
                    int bx = roiRect.X + (int)Math.Round(minX * lenScale);
                    int by = roiRect.Y + (int)Math.Round(minY * lenScale);
                    int bw = Math.Max(1, (int)Math.Round(spanX * lenScale));
                    int bh = Math.Max(1, (int)Math.Round(spanY * lenScale));
                    bestDashedBox = new Rect(
                        Math.Clamp(bx, 0, bgr.Width - 1),
                        Math.Clamp(by, 0, bgr.Height - 1),
                        Math.Clamp(bw, 1, bgr.Width - Math.Clamp(bx, 0, bgr.Width - 1)),
                        Math.Clamp(bh, 1, bgr.Height - Math.Clamp(by, 0, bgr.Height - 1)));
                }
            }
        }

        if (maxRingArc1080 >= 250)
        {
            var center = new FishingPoint2f(
                (float)((bestSolidBox.X + bestSolidBox.Width * 0.5) / bgr.Width),
                (float)((bestSolidBox.Y + bestSolidBox.Height * 0.5) / bgr.Height));
            return new AimRingResult(AimRingState.SolidLocked, maxRingArc1080, bestRingDashCount, bestSolidBox, center);
        }

        if (bestRingDashCount >= 14)
        {
            var center = new FishingPoint2f(
                (float)((bestDashedBox.X + bestDashedBox.Width * 0.5) / bgr.Width),
                (float)((bestDashedBox.Y + bestDashedBox.Height * 0.5) / bgr.Height));
            return new AimRingResult(AimRingState.DashedNotLocked, maxRingArc1080, bestRingDashCount, bestDashedBox, center);
        }

        // Fallback: check for a red invalid-terrain cast ring (e.g. when dragging the ring onto shore to cancel).
        var invalidRing = DetectInvalidTerrainRing(bgr, scale, lenScale);
        if (invalidRing.State == AimRingState.InvalidTerrain)
            return invalidRing;

        return new AimRingResult(AimRingState.None, maxRingArc1080, bestRingDashCount);
    }

    private static readonly FishingNormalizedRect InvalidRingRoi = new(0.080, 0.120, 0.900, 0.880);

    private static AimRingResult DetectInvalidTerrainRing(Mat bgr, double areaScale, double lenScale)
    {
        var roiPx = InvalidRingRoi.ToPixelRect(bgr.Width, bgr.Height);
        var roiRect = new Rect(roiPx.X, roiPx.Y, roiPx.Width, roiPx.Height);
        using var roi = new Mat(bgr, roiRect);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        using var redLow = new Mat();
        using var redHigh = new Mat();
        using var redMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 90, 115), new Scalar(14, 255, 255), redLow);
        Cv2.InRange(hsv, new Scalar(166, 90, 115), new Scalar(180, 255, 255), redHigh);
        Cv2.BitwiseOr(redLow, redHigh, redMask);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        using var dilated = new Mat();
        Cv2.Dilate(redMask, dilated, kernel);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int n = Cv2.ConnectedComponentsWithStats(dilated, labels, stats, centroids);

        int bestArea1080 = 0;
        Rect bestBox = default;
        using var compMask = new Mat();
        var redDashes = new List<(double X, double Y)>(64);

        for (int i = 1; i < n; i++)
        {
            int rawArea = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            int left = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int top = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            double frameNormX = (roiRect.X + left + w * 0.5) / bgr.Width;
            double frameNormY = (roiRect.Y + top + h * 0.5) / bgr.Height;
            if (frameNormX > 0.78 && frameNormY > 0.74)
                continue;

            int area1080 = (int)Math.Round(rawArea / areaScale);
            double w1080 = w / lenScale;
            double h1080 = h / lenScale;
            double fillRatio = rawArea / (double)Math.Max(1, w * h);

            if (area1080 >= 180 && fillRatio <= 0.36 &&
                w1080 is >= 60 and <= 280 &&
                h1080 is >= 35 and <= 210 &&
                area1080 > bestArea1080 &&
                HasCurvature(labels, compMask, stats, i, w, h, 0.012))
            {
                bestArea1080 = area1080;
                bestBox = new Rect(roiRect.X + left, roiRect.Y + top, w, h);
            }
            else if (area1080 is >= 6 and <= 130 && Math.Max(w1080, h1080) <= 38)
            {
                double cx = centroids.At<double>(i, 0) / lenScale;
                double cy = centroids.At<double>(i, 1) / lenScale;
                redDashes.Add((cx, cy));
            }
        }

        if (bestArea1080 >= 180)
        {
            var center = new FishingPoint2f(
                (float)((bestBox.X + bestBox.Width * 0.5) / bgr.Width),
                (float)((bestBox.Y + bestBox.Height * 0.5) / bgr.Height));
            return new AimRingResult(AimRingState.InvalidTerrain, bestArea1080, 0, bestBox, center);
        }

        // In-game invalid-terrain indicator is a dashed red ring (plus a small central X).
        int bestRedDashCount = 0;
        Rect bestRedDashedBox = default;
        if (redDashes.Count >= 8)
        {
            var cluster = new List<(double X, double Y)>(64);
            for (int i = 0; i < redDashes.Count; i++)
            {
                var p = redDashes[i];
                cluster.Clear();
                double minX = double.MaxValue, maxX = double.MinValue;
                double minY = double.MaxValue, maxY = double.MinValue;
                double sumX = 0, sumY = 0;

                for (int j = 0; j < redDashes.Count; j++)
                {
                    var q = redDashes[j];
                    double dx = q.X - p.X;
                    double dy = q.Y - p.Y;
                    if (dx >= 0 && dx <= 280 && Math.Abs(dy) <= 130)
                    {
                        cluster.Add(q);
                        sumX += q.X;
                        sumY += q.Y;
                        if (q.X < minX) minX = q.X;
                        if (q.X > maxX) maxX = q.X;
                        if (q.Y < minY) minY = q.Y;
                        if (q.Y > maxY) maxY = q.Y;
                    }
                }

                if (cluster.Count < 8) continue;

                double spanX = maxX - minX;
                double spanY = maxY - minY;
                if (spanX < 75 || spanY < 40) continue;

                double cx = sumX / cluster.Count;
                double cy = sumY / cluster.Count;
                double rx = spanX / 2.0;
                double ry = spanY / 2.0;

                int ringBand = 0;
                int sectorMask = 0;
                for (int k = 0; k < cluster.Count; k++)
                {
                    double nx = (cluster[k].X - cx) / rx;
                    double ny = (cluster[k].Y - cy) / ry;
                    double rNorm = Math.Sqrt(nx * nx + ny * ny);
                    if (rNorm is >= 0.65 and <= 1.30)
                    {
                        ringBand++;
                        double ang = Math.Atan2(ny, nx);
                        int sec = (int)Math.Floor((ang + Math.PI) / (2.0 * Math.PI) * 8.0) & 7;
                        sectorMask |= 1 << sec;
                    }
                }

                int coveredSectors = System.Numerics.BitOperations.PopCount((uint)sectorMask);
                if (ringBand >= 8 && coveredSectors >= 5 && ringBand > bestRedDashCount)
                {
                    bestRedDashCount = ringBand;
                    int bx = roiRect.X + (int)Math.Round(minX * lenScale);
                    int by = roiRect.Y + (int)Math.Round(minY * lenScale);
                    int bw = Math.Max(1, (int)Math.Round(spanX * lenScale));
                    int bh = Math.Max(1, (int)Math.Round(spanY * lenScale));
                    bestRedDashedBox = new Rect(
                        Math.Clamp(bx, 0, bgr.Width - 1),
                        Math.Clamp(by, 0, bgr.Height - 1),
                        Math.Clamp(bw, 1, bgr.Width - Math.Clamp(bx, 0, bgr.Width - 1)),
                        Math.Clamp(bh, 1, bgr.Height - Math.Clamp(by, 0, bgr.Height - 1)));
                }
            }
        }

        if (bestRedDashCount >= 8)
        {
            var center = new FishingPoint2f(
                (float)((bestRedDashedBox.X + bestRedDashedBox.Width * 0.5) / bgr.Width),
                (float)((bestRedDashedBox.Y + bestRedDashedBox.Height * 0.5) / bgr.Height));
            return new AimRingResult(AimRingState.InvalidTerrain, 0, bestRedDashCount, bestRedDashedBox, center);
        }

        return default;
    }

    private static bool HasCurvature(Mat labels, Mat mask, Mat stats, int label, int width, int height, double minimum)
    {
        int x = stats.At<int>(label, (int)ConnectedComponentsTypes.Left);
        int y = stats.At<int>(label, (int)ConnectedComponentsTypes.Top);
        using var component = new Mat(labels, new Rect(x, y, width, height));
        Cv2.Compare(component, Scalar.All(label), mask, CmpType.EQ);
        Moments moments = Cv2.Moments(mask, binaryImage: true);
        double trace = moments.Mu20 + moments.Mu02;
        double determinant = moments.Mu20 * moments.Mu02 - moments.Mu11 * moments.Mu11;
        return trace > 0 && determinant >= minimum * trace * trace;
    }
}
