using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;

namespace BetterPetitPlanet.Perception.Fishing;

internal static class FishingAimRingDetector
{
    public static Signal<AimRingResult> Detect(CaptureFrameRef frame, VisionThresholds thresholds, bool initial,
        System.Drawing.Rectangle previous)
    {
        var client = frame.Info.ClientScreenRect.Size;
        double lenScale = FishingRegions.LengthScale(client);
        double scale = Math.Min(1, 0.50 / lenScale);
        var roi = CoordinateMapper.ToClientPixels(initial ? FishingRegions.InitialAimRing : FishingRegions.AimRing, client);
        if (!initial && !previous.IsEmpty)
        {
            // A previous detection only narrows the search. Require fresh pixels
            // and reacquire across the viewport if the ring moved out of bounds.
            previous.Inflate((int)(client.Width * .13), (int)(client.Height * .14));
            var local = System.Drawing.Rectangle.Intersect(roi, previous);
            if (local.Width > 1 && local.Height > 1)
            {
                var tracked = Scan(frame, thresholds, local, lenScale, scale);
                if (!tracked.IsValid || tracked.Value.State != AimRingState.None &&
                    local.Contains(System.Drawing.Rectangle.Inflate(tracked.Value.Bounds, 1, 1)))
                    return tracked;
            }
        }
        return Scan(frame, thresholds, roi, lenScale, scale);
    }

    private static Signal<AimRingResult> Scan(CaptureFrameRef frame, VisionThresholds thresholds,
        System.Drawing.Rectangle roi, double lenScale, double scale)
    {
        var sample = scale == 1 ? frame.CaptureROI(roi) : frame.CaptureROI(roi,
            new System.Drawing.Size((int)Math.Round(roi.Width * scale), (int)Math.Round(roi.Height * scale)));
        if (sample is null)
            return Signal<AimRingResult>.Unavailable;
        lenScale *= scale;
        using var hsv = VisionPixels.HSV(sample);
        var ring = DetectWhiteRing(sample, hsv, lenScale, thresholds);
        if (ring.State != AimRingState.None)
            return Signal<AimRingResult>.Available(ring);

        var invalid = DetectInvalidTerrainRing(sample, hsv, lenScale, thresholds);
        if (invalid.State != AimRingState.None)
            return Signal<AimRingResult>.Available(invalid);

        // A translucent cyan dash over seawater can be much dimmer than a lock.
        // Allow it to guide steering only. Never lower the release threshold.
        using var dashes = new Mat();
        VisionPixels.Mask(hsv, dashes, thresholds, "fishing.aim.cyanDashes", new(72, 15, 195), new(110, 140, 255));
        return Signal<AimRingResult>.Available(FindRing(sample, dashes, lenScale, double.PositiveInfinity));
    }

    private static AimRingResult DetectWhiteRing(CaptureFrame sample, Mat hsv, double lenScale, VisionThresholds thresholds)
    {
        using var whiteMask = new Mat();
        VisionPixels.Mask(hsv, whiteMask, thresholds, "fishing.aim.white", new(0, 0, 230), new(180, 35, 255));
        using var coolWhite = new Mat();
        VisionPixels.Mask(hsv, coolWhite, thresholds, "fishing.aim.coolWhite", new(73, 35, 230), new(111, 90, 255));
        Cv2.BitwiseOr(whiteMask, coolWhite, whiteMask);
        double minSolid = thresholds.Number("fishing.aim.solidArea", 250, 1, 10_000);
        return FindRing(sample, whiteMask, lenScale, minSolid);
    }

    private static AimRingResult FindRing(CaptureFrame sample, Mat mask, double lenScale, double minSolid)
    {
        double scale = lenScale * lenScale;
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        using var dilated = new Mat();
        Cv2.Dilate(mask, dilated, kernel);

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
            int area1080 = (int)Math.Round(rawArea / scale);
            double w1080 = w / lenScale;
            double h1080 = h / lenScale;
            double fillRatio = rawArea / (double)Math.Max(1, w * h);

            if (area1080 >= minSolid && fillRatio <= 0.30 && w1080 is >= 105 and <= 260 &&
                h1080 is >= 52 and <= 200 && w1080 / h1080 is >= 1.05 and <= 3.2)
            {
                if (area1080 > maxRingArc1080 &&
                    HasCurvature(labels, componentMask, stats, i, w, h, 0.06))
                {
                    maxRingArc1080 = area1080;
                    bestSolidBox = new Rect(left, top, w, h);
                }
            }
            else if (area1080 is >= 10 and <= 135 && Math.Max(w1080, h1080) <= 28)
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
                    if (dx >= 0 && dx <= 260 && Math.Abs(dy) <= 160)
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
                    int bx = (int)Math.Round(minX * lenScale);
                    int by = (int)Math.Round(minY * lenScale);
                    int bw = Math.Max(1, (int)Math.Round(spanX * lenScale));
                    int bh = Math.Max(1, (int)Math.Round(spanY * lenScale));
                    bestDashedBox = new Rect(
                        Math.Clamp(bx, 0, sample.Width - 1),
                        Math.Clamp(by, 0, sample.Height - 1),
                        Math.Clamp(bw, 1, sample.Width - Math.Clamp(bx, 0, sample.Width - 1)),
                        Math.Clamp(bh, 1, sample.Height - Math.Clamp(by, 0, sample.Height - 1)));
                }
            }
        }

        if (maxRingArc1080 >= minSolid)
            return MapRing(sample, AimRingState.SolidLocked, bestSolidBox);
        return bestRingDashCount >= 14 ? MapRing(sample, AimRingState.DashedNotLocked, bestDashedBox) : default;
    }

    private static AimRingResult DetectInvalidTerrainRing(CaptureFrame sample, Mat hsv, double lenScale, VisionThresholds thresholds)
    {
        double areaScale = lenScale * lenScale;
        using var redLow = new Mat();
        using var redHigh = new Mat();
        using var redMask = new Mat();
        VisionPixels.Mask(hsv, redLow, thresholds, "fishing.aim.invalidLow", new(0, 110, 145), new(12, 255, 255));
        VisionPixels.Mask(hsv, redHigh, thresholds, "fishing.aim.invalidHigh", new(168, 110, 145), new(180, 255, 255));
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
        var validRegion = CoordinateMapper.ToClientPixels(FishingRegions.InvalidRing, sample.ClientScreenRect.Size);

        for (int i = 1; i < n; i++)
        {
            int rawArea = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            int left = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int top = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            int area1080 = (int)Math.Round(rawArea / areaScale);
            double w1080 = w / lenScale;
            double h1080 = h / lenScale;
            double fillRatio = rawArea / (double)Math.Max(1, w * h);

            if (area1080 >= 180 && fillRatio <= 0.36 &&
                w1080 is >= 60 and <= 280 &&
                h1080 is >= 35 and <= 210 &&
                area1080 > bestArea1080 &&
                validRegion.Contains(VisionPixels.ToClientBounds(sample, new Rect(left, top, w, h))) &&
                HasCurvature(labels, compMask, stats, i, w, h, 0.012))
            {
                bestArea1080 = area1080;
                bestBox = new Rect(left, top, w, h);
            }
        }

        return bestArea1080 >= 180 ? MapRing(sample, AimRingState.InvalidTerrain, bestBox) : default;
    }

    private static AimRingResult MapRing(CaptureFrame sample, AimRingState state, Rect box)
    {
        var bounds = VisionPixels.ToClientBounds(sample, box);
        return new(state, bounds, VisionPixels.ToClientPoint(bounds.X + bounds.Width / 2.0,
            bounds.Y + bounds.Height / 2.0, sample.Info.ClientScreenRect.Size));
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
