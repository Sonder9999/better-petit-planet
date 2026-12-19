using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;

namespace BetterPetitPlanet.Perception.Fishing;

internal sealed partial class FishingTensionDetector
{
    private (int Sum1080, LineSegmentGeometry? BestSeg) StrictRed(
        Mat bgr, PixelRect roi, PixelRect locked, double scale, VisionThresholds thresholds, double minPixels)
    {
        double area = scale * scale;
        Cv2.CvtColor(bgr, _hsv, ColorConversionCodes.BGR2HSV);
        VisionPixels.Mask(_hsv, _low, thresholds, "fishing.line.redLow", new(0, 165, 185), new(6, 255, 255));
        VisionPixels.Mask(_hsv, _high, thresholds, "fishing.line.redHigh", new(170, 165, 185), new(180, 255, 255));
        Cv2.BitwiseOr(_low, _high, _low);
        if (Cv2.CountNonZero(_low) < Math.Max(18, (int)(25 * area))) return (0, null);
        Cv2.Dilate(_low, _dilated, _ellipse3x3);
        var full = MeasureLinePixels(_dilated, _low, roi, area, scale, 85);
        if (full.Sum1080 >= minPixels || locked.IsEmpty || locked == roi || !roi.Contains(locked)) return full;

        // Preserve the legacy cropped contour test without converting or thresholding twice.
        var rect = new Rect(locked.X - roi.X, locked.Y - roi.Y, locked.Width, locked.Height);
        using var raw = new Mat(_low, rect);
        if (Cv2.CountNonZero(raw) < Math.Max(18, (int)(25 * area))) return full;
        using var dilated = new Mat(_dilated, rect);
        Cv2.Dilate(raw, dilated, _ellipse3x3, borderType: BorderTypes.Isolated);
        var local = MeasureLinePixels(dilated, raw, locked, area, scale, 85);
        return local.Sum1080 > full.Sum1080 ? local : full;
    }

    private (int Sum1080, LineSegmentGeometry? BestSeg) MeasureLinePixels(
        Mat dilatedMask,
        Mat rawColorMask,
        PixelRect roiRect,
        double areaScale,
        double lenScale,
        double minSpan1080)
    {
        var contours = Cv2.FindContoursAsMat(dilatedMask, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int sum1080 = 0;
        LineSegmentGeometry? bestSeg = null;
        double bestLen = 0.0;

        try
        {
            foreach (var c in contours)
            {
                Rect box = Cv2.BoundingRect(c);
                double span1080 = Math.Max(box.Width, box.Height) / lenScale;
                if (span1080 < minSpan1080)
                    continue;

                _component.Create(box.Height, box.Width, MatType.CV_8UC1);
                var compU8 = _component;
                compU8.SetTo(Scalar.Black);
                Cv2.DrawContours(compU8, new[] { c }, 0, Scalar.All(255), -1, LineTypes.Link8, null, int.MaxValue, new Point(-box.X, -box.Y));
                using Mat dilatedSub = new(dilatedMask, box);
                Cv2.BitwiseAnd(compU8, dilatedSub, compU8);

                int rawArea = Cv2.CountNonZero(compU8);
                double fill = rawArea / (double)Math.Max(1, box.Width * box.Height);
                if (fill > 0.22)
                    continue;

                using Mat rawSub = new(rawColorMask, box);
                var compCore = _core;
                Cv2.BitwiseAnd(compU8, rawSub, compCore);
                int coreCount = Cv2.CountNonZero(compCore);
                if (coreCount == 0)
                    continue;

                double coreWidth1080 = (coreCount / areaScale) / span1080;
                if (coreWidth1080 > 3.8)
                    continue;

                Moments m = Cv2.Moments(compCore, binaryImage: true);
                double spread = m.Mu20 + m.Mu02;
                double offAxis = m.Mu20 * m.Mu02 - m.Mu11 * m.Mu11;
                if (spread <= 0.0 || offAxis > 0.007 * spread * spread)
                    continue;

                var seg = VerifySectionAndContinuity(
                    compU8,
                    compCore,
                    m,
                    roiRect.X + box.X,
                    roiRect.Y + box.Y,
                    lenScale,
                    coreWidth1080);

                if (seg is null)
                    continue;

                sum1080 += (int)Math.Round(rawArea / areaScale);
                if (seg.Length1080p > bestLen)
                {
                    bestLen = seg.Length1080p;
                    bestSeg = seg;
                }
            }
        }
        finally
        {
            foreach (var contour in contours) contour.Dispose();
        }

        return (sum1080, bestSeg);
    }

    private static unsafe LineSegmentGeometry? VerifySectionAndContinuity(
        Mat compDilatedU8,
        Mat compCoreU8,
        Moments m,
        int offsetX,
        int offsetY,
        double lenScale,
        double coreWidth1080)
    {
        if (m.M00 <= 0.0)
            return null;

        double cx = m.M10 / m.M00;
        double cy = m.M01 / m.M00;
        double theta = 0.5 * Math.Atan2(2.0 * m.Mu11, m.Mu20 - m.Mu02);
        double ux = Math.Cos(theta);
        double uy = Math.Sin(theta);
        double nx = -uy;
        double ny = ux;

        int hBox = compCoreU8.Rows;
        int wBox = compCoreU8.Cols;

        double tMin = double.PositiveInfinity;
        double tMax = double.NegativeInfinity;
        int nzCount = 0;

        byte* coreBytes = compCoreU8.DataPointer;
        long coreStep = compCoreU8.Step();
        byte* dilBytes = compDilatedU8.DataPointer;
        long dilStep = compDilatedU8.Step();

        for (int y = 0; y < hBox; y++)
        {
            long rowOff = y * coreStep;
            double dy = y - cy;
            for (int x = 0; x < wBox; x++)
            {
                if (coreBytes[rowOff + x] != 0)
                {
                    nzCount++;
                    double t = (x - cx) * ux + dy * uy;
                    if (t < tMin) tMin = t;
                    if (t > tMax) tMax = t;
                }
            }
        }

        if (nzCount < 12)
            return null;

        double segLenPx = tMax - tMin;
        double segLen1080 = segLenPx / lenScale;
        if (segLen1080 < 80.0)
            return null;

        int maxS = Math.Max(4, (int)Math.Round(10.0 * lenScale));
        Span<int> hits9 = stackalloc int[9];
        int validCount = 0;
        for (int i = 0; i < 9; i++)
        {
            double tk = tMin + (0.1 + i * 0.1) * segLenPx;
            double bx0 = cx + tk * ux;
            double by0 = cy + tk * uy;
            int hits = 0;
            bool anyValid = false;
            for (int s = -maxS; s <= maxS; s++)
            {
                int sx = (int)Math.Round(bx0 + s * nx);
                int sy = (int)Math.Round(by0 + s * ny);
                if ((uint)sx < (uint)wBox && (uint)sy < (uint)hBox)
                {
                    anyValid = true;
                    if (coreBytes[sy * coreStep + sx] != 0)
                        hits++;
                }
            }
            if (anyValid)
                hits9[validCount++] = hits;
        }

        if (validCount == 0)
            return null;

        var validSpan = hits9[..validCount];
        validSpan.Sort();
        double medianHits = (validCount & 1) == 1
            ? validSpan[validCount / 2]
            : 0.5 * (validSpan[validCount / 2 - 1] + validSpan[validCount / 2]);
        double medianThick1080 = medianHits / lenScale;
        if (medianThick1080 > 8.0)
            return null;

        int tolS = Math.Max(2, (int)Math.Round(3.5 * lenScale));
        int stationHits = 0;
        for (int i = 0; i < 40; i++)
        {
            double tk = tMin + (i / 39.0) * segLenPx;
            double bx0 = cx + tk * ux;
            double by0 = cy + tk * uy;
            bool hit = false;
            for (int s = -tolS; s <= tolS; s++)
            {
                int sx = (int)Math.Round(bx0 + s * nx);
                int sy = (int)Math.Round(by0 + s * ny);
                if ((uint)sx < (uint)wBox && (uint)sy < (uint)hBox && dilBytes[sy * dilStep + sx] != 0)
                {
                    hit = true;
                    break;
                }
            }
            if (hit) stationHits++;
        }

        double continuity = stationHits / 40.0;
        if (continuity < 0.65)
            return null;

        int x1 = (int)Math.Round(offsetX + cx + tMin * ux);
        int y1 = (int)Math.Round(offsetY + cy + tMin * uy);
        int x2 = (int)Math.Round(offsetX + cx + tMax * ux);
        int y2 = (int)Math.Round(offsetY + cy + tMax * uy);
        // Orient top-to-bottom: (x1, y1) = rod tip, (x2, y2) = fish/bobber
        if (y1 > y2)
        {
            (x1, x2) = (x2, x1);
            (y1, y2) = (y2, y1);
        }
        double angleDeg = ((theta * 180.0 / Math.PI) % 180.0 + 180.0) % 180.0;

        return new LineSegmentGeometry(
            x1, y1, x2, y2,
            angleDeg,
            segLen1080,
            coreWidth1080,
            medianThick1080,
            continuity);
    }
}
