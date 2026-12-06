using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Multi-dimensional fishing line tension detector (WhiteSafe / YellowCaution / RedDanger).
/// Combines 4 geometric anti-interference filters (span + fill, undilated core width,
/// second-moment principal-axis linearity, 9-station normal cross-section thickness &amp; 40-station continuity)
/// to reject sunset red shores (#82), warm docks, corals, and golden star decorations (#85).
/// </summary>
public sealed class FishingTensionDetector : IDisposable
{
    private readonly Mat _ellipse3x3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
    private static readonly double[] Fracs9 = BuildLinspace(0.10, 0.90, 9);
    private static readonly double[] Fracs40 = BuildLinspace(0.0, 1.0, 40);

    private static double[] BuildLinspace(double start, double end, int count)
    {
        var arr = new double[count];
        double step = count > 1 ? (end - start) / (count - 1) : 0.0;
        for (int i = 0; i < count; i++) arr[i] = start + i * step;
        return arr;
    }

    public TensionResult Detect(
        Mat bgr,
        long nowMs = 0,
        RoundLineRegionTracker? regionTracker = null,
        Mat? sharedHsv = null)
    {
        if (bgr is null || bgr.Empty())
            return new TensionResult();

        int hImg = bgr.Height;
        int wImg = bgr.Width;
        double areaScale = FishingNormalizedRect.AreaScaleFrom1080p(wImg, hImg);
        double lenScale = Math.Sqrt(areaScale);

        bool isReelIcon = DetectReelWheelIcon(bgr, areaScale, sharedHsv);

        FishingPixelRect roiRect = regionTracker is not null
            ? regionTracker.GetActiveRoi(wImg, hImg)
            : RoundLineRegionTracker.LineBaseRoi.ToPixelRect(wImg, hImg);

        Mat? ownedHsv = null;
        Mat hsv;
        if (sharedHsv is not null)
        {
            hsv = roiRect.CropView(sharedHsv);
        }
        else
        {
            using Mat sub = roiRect.CropView(bgr);
            ownedHsv = new Mat();
            Cv2.CvtColor(sub, ownedHsv, ColorConversionCodes.BGR2HSV);
            hsv = ownedHsv;
        }

        try
        {
            // 1. Red danger line: H in [0,6] U [170,180], S >= 165, V >= 185
            int redPx1080 = 0;
            LineSegmentGeometry? redSeg = null;
            using (Mat r1 = new())
            using (Mat r2 = new())
            using (Mat redMask = new())
            {
                Cv2.InRange(hsv, new Scalar(0, 165, 185), new Scalar(6, 255, 255), r1);
                Cv2.InRange(hsv, new Scalar(170, 165, 185), new Scalar(180, 255, 255), r2);
                Cv2.BitwiseOr(r1, r2, redMask);
                if (Cv2.CountNonZero(redMask) >= Math.Max(20, (int)(35 * areaScale)))
                {
                    using Mat redDilated = new();
                    Cv2.Dilate(redMask, redDilated, _ellipse3x3);
                    (redPx1080, redSeg) = MeasureLinePixels(redDilated, redMask, roiRect, areaScale, lenScale, 85.0);
                }
            }

            // 2. Yellow caution line: H in [22,38], S >= 60, V >= 215
            int yellowPx1080 = 0;
            LineSegmentGeometry? yellowSeg = null;
            using (Mat yellowMask = new())
            {
                Cv2.InRange(hsv, new Scalar(22, 60, 215), new Scalar(38, 255, 255), yellowMask);
                if (Cv2.CountNonZero(yellowMask) >= Math.Max(25, (int)(45 * areaScale)))
                {
                    using Mat yelDilated = new();
                    Cv2.Dilate(yellowMask, yelDilated, _ellipse3x3);
                    (yellowPx1080, yellowSeg) = MeasureLinePixels(yelDilated, yellowMask, roiRect, areaScale, lenScale, 95.0);
                }
            }

            // 3. White safe line geometry (extracted when reel icon active and neither red/yellow dominates)
            int whitePx1080 = 0;
            LineSegmentGeometry? whiteSeg = null;
            if (isReelIcon && redPx1080 < 150 && yellowPx1080 < 220)
            {
                using Mat whiteMask = new();
                Cv2.InRange(hsv, new Scalar(0, 0, 215), new Scalar(180, 45, 255), whiteMask);
                if (Cv2.CountNonZero(whiteMask) >= Math.Max(25, (int)(45 * areaScale)))
                {
                    using Mat whiteDilated = new();
                    Cv2.Dilate(whiteMask, whiteDilated, _ellipse3x3);
                    (whitePx1080, whiteSeg) = MeasureLinePixels(whiteDilated, whiteMask, roiRect, areaScale, lenScale, 95.0);
                }
            }

            TensionLevel level;
            LineSegmentGeometry? primarySeg;
            if (redPx1080 >= 150)
            {
                level = TensionLevel.RedDanger;
                primarySeg = redSeg;
            }
            else if (yellowPx1080 >= 220)
            {
                level = TensionLevel.YellowCaution;
                primarySeg = yellowSeg;
            }
            else
            {
                level = TensionLevel.WhiteSafe;
                primarySeg = whiteSeg ?? yellowSeg ?? redSeg;
            }

            FishingPixelRect? lockedRoi = regionTracker?.Update(
                nowMs: nowMs,
                frameW: wImg,
                frameH: hImg,
                isReelIconPresent: isReelIcon,
                detectedLine: primarySeg);

            return new TensionResult(
                Level: level,
                RedLinePx1080p: redPx1080,
                YellowLinePx1080p: yellowPx1080,
                WhiteLinePx1080p: whitePx1080,
                IsReelIconPresent: isReelIcon,
                LockedRoi: lockedRoi,
                PrimaryLine: primarySeg);
        }
        finally
        {
            if (ownedHsv is not null) ownedHsv.Dispose();
            else hsv.Dispose();
        }
    }

    private static bool DetectReelWheelIcon(Mat bgr, double areaScale, Mat? sharedHsv)
    {
        Mat? ownedHsv = null;
        Mat hsv;
        if (sharedHsv is not null)
        {
            hsv = FishingBiteDetector.BiteButtonRoi.CropView(sharedHsv, out _);
        }
        else
        {
            using Mat btnCrop = FishingBiteDetector.BiteButtonRoi.CropView(bgr, out _);
            ownedHsv = new Mat();
            Cv2.CvtColor(btnCrop, ownedHsv, ColorConversionCodes.BGR2HSV);
            hsv = ownedHsv;
        }

        try
        {
            using Mat whiteMask = new();
            Cv2.InRange(hsv, new Scalar(0, 0, 200), new Scalar(180, 50, 255), whiteMask);
            int whitePx = (int)Math.Round(Cv2.CountNonZero(whiteMask) / areaScale);
            return whitePx >= 2400 && whitePx <= 6500;
        }
        finally
        {
            if (ownedHsv is not null) ownedHsv.Dispose();
            else hsv.Dispose();
        }
    }

    private static (int Sum1080, LineSegmentGeometry? BestSeg) MeasureLinePixels(
        Mat dilatedMask,
        Mat rawColorMask,
        FishingPixelRect roiRect,
        double areaScale,
        double lenScale,
        double minSpan1080)
    {
        Cv2.FindContours(dilatedMask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int sum1080 = 0;
        LineSegmentGeometry? bestSeg = null;
        double bestLen = 0.0;

        foreach (var c in contours)
        {
            Rect box = Cv2.BoundingRect(c);
            double span1080 = Math.Max(box.Width, box.Height) / lenScale;
            if (span1080 < minSpan1080)
                continue;

            using Mat compU8 = new(box.Height, box.Width, MatType.CV_8UC1, Scalar.All(0));
            Cv2.DrawContours(compU8, new[] { c }, 0, Scalar.All(255), -1, LineTypes.Link8, null, int.MaxValue, new Point(-box.X, -box.Y));
            using Mat dilatedSub = new(dilatedMask, box);
            Cv2.BitwiseAnd(compU8, dilatedSub, compU8);

            int rawArea = Cv2.CountNonZero(compU8);
            double fill = rawArea / (double)Math.Max(1, box.Width * box.Height);
            if (fill > 0.22)
                continue;

            using Mat rawSub = new(rawColorMask, box);
            using Mat compCore = new();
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

        return (sum1080, bestSeg);
    }

    private static LineSegmentGeometry? VerifySectionAndContinuity(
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

        compCoreU8.GetArray(out byte[] coreBytes);
        compDilatedU8.GetArray(out byte[] dilBytes);

        for (int y = 0; y < hBox; y++)
        {
            int rowOff = y * wBox;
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

        // 9-station normal cross-section thickness on undilated core
        int maxS = Math.Max(4, (int)Math.Round(10.0 * lenScale));
        Span<int> hits9 = stackalloc int[9];
        int validCount = 0;
        for (int i = 0; i < 9; i++)
        {
            double tk = tMin + Fracs9[i] * segLenPx;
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
                    if (coreBytes[sy * wBox + sx] != 0)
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

        // 40-station along-line continuity on dilated component
        int tolS = Math.Max(2, (int)Math.Round(3.5 * lenScale));
        int stationHits = 0;
        for (int i = 0; i < 40; i++)
        {
            double tk = tMin + Fracs40[i] * segLenPx;
            double bx0 = cx + tk * ux;
            double by0 = cy + tk * uy;
            bool hit = false;
            for (int s = -tolS; s <= tolS; s++)
            {
                int sx = (int)Math.Round(bx0 + s * nx);
                int sy = (int)Math.Round(by0 + s * ny);
                if ((uint)sx < (uint)wBox && (uint)sy < (uint)hBox && dilBytes[sy * wBox + sx] != 0)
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
        double angleDeg = ((theta * 180.0 / Math.PI) % 180.0 + 180.0) % 180.0;

        return new LineSegmentGeometry(
            x1, y1, x2, y2,
            angleDeg,
            segLen1080,
            coreWidth1080,
            medianThick1080,
            continuity);
    }

    public void Dispose() => _ellipse3x3.Dispose();
}
