using System;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Two-tier HSV + 4D geometric fishing line tension detector (WhiteSafe / YellowCaution / RedDanger).
/// Tier 1 uses strict high-purity HSV cores (preventing bright-scene halo bloat), and Tier 2 provides
/// a dusk/evening fallback when Tier 1 misses. Reel icon detection uses V >= 170 for dim scenes.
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
            // 1. Red danger line: Tier 1 strict -> Tier 2 dusk fallback
            (int redPx1080, LineSegmentGeometry? redSeg) = DetectRedBand(
                hsv, roiRect, areaScale, lenScale,
                hLowMax: 6, hHighMin: 170, sMin: 165, vMin: 185);
            if (redPx1080 < 120)
            {
                var (redPx2, redSeg2) = DetectRedBand(
                    hsv, roiRect, areaScale, lenScale,
                    hLowMax: 8, hHighMin: 165, sMin: 125, vMin: 145);
                if (redPx2 > redPx1080)
                {
                    redPx1080 = redPx2;
                    redSeg = redSeg2;
                }
            }

            // 2. Yellow caution line: Tier 1 strict -> Tier 2 dusk fallback
            (int yellowPx1080, LineSegmentGeometry? yellowSeg) = DetectSingleBand(
                hsv, roiRect, areaScale, lenScale,
                new Scalar(22, 60, 215), new Scalar(38, 255, 255), 95.0);
            if (yellowPx1080 < 180 && redPx1080 < 120)
            {
                var (yelPx2, yelSeg2) = DetectSingleBand(
                    hsv, roiRect, areaScale, lenScale,
                    new Scalar(20, 50, 165), new Scalar(42, 255, 255), 95.0);
                if (yelPx2 > yellowPx1080)
                {
                    yellowPx1080 = yelPx2;
                    yellowSeg = yelSeg2;
                }
            }

            // 3. White safe line: Tier 1 strict -> Tier 2 dusk fallback
            int whitePx1080 = 0;
            LineSegmentGeometry? whiteSeg = null;
            if (isReelIcon && redPx1080 < 120 && yellowPx1080 < 180)
            {
                (whitePx1080, whiteSeg) = DetectSingleBand(
                    hsv, roiRect, areaScale, lenScale,
                    new Scalar(0, 0, 215), new Scalar(180, 45, 255), 95.0);
                if (whitePx1080 < 150)
                {
                    var (whtPx2, whtSeg2) = DetectSingleBand(
                        hsv, roiRect, areaScale, lenScale,
                        new Scalar(0, 0, 175), new Scalar(180, 50, 255), 95.0);
                    if (whtPx2 > whitePx1080)
                    {
                        whitePx1080 = whtPx2;
                        whiteSeg = whtSeg2;
                    }
                }
            }

            TensionLevel level;
            LineSegmentGeometry? primarySeg;
            if (redPx1080 >= 120)
            {
                level = TensionLevel.RedDanger;
                primarySeg = redSeg;
            }
            else if (yellowPx1080 >= 180)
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

    private (int Sum1080, LineSegmentGeometry? BestSeg) DetectRedBand(
        Mat hsv,
        FishingPixelRect roiRect,
        double areaScale,
        double lenScale,
        int hLowMax,
        int hHighMin,
        int sMin,
        int vMin)
    {
        using Mat r1 = new();
        using Mat r2 = new();
        using Mat redMask = new();
        Cv2.InRange(hsv, new Scalar(0, sMin, vMin), new Scalar(hLowMax, 255, 255), r1);
        Cv2.InRange(hsv, new Scalar(hHighMin, sMin, vMin), new Scalar(180, 255, 255), r2);
        Cv2.BitwiseOr(r1, r2, redMask);
        if (Cv2.CountNonZero(redMask) < Math.Max(18, (int)(25 * areaScale)))
            return (0, null);
        using Mat redDilated = new();
        Cv2.Dilate(redMask, redDilated, _ellipse3x3);
        return MeasureLinePixels(redDilated, redMask, roiRect, areaScale, lenScale, 85.0);
    }

    private (int Sum1080, LineSegmentGeometry? BestSeg) DetectSingleBand(
        Mat hsv,
        FishingPixelRect roiRect,
        double areaScale,
        double lenScale,
        Scalar lower,
        Scalar upper,
        double minSpan1080)
    {
        using Mat mask = new();
        Cv2.InRange(hsv, lower, upper, mask);
        if (Cv2.CountNonZero(mask) < Math.Max(20, (int)(30 * areaScale)))
            return (0, null);
        using Mat dilated = new();
        Cv2.Dilate(mask, dilated, _ellipse3x3);
        return MeasureLinePixels(dilated, mask, roiRect, areaScale, lenScale, minSpan1080);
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
            // V >= 170, S <= 60 reliably detects the reel wheel in dim/evening scenes too
            using Mat whiteMask = new();
            Cv2.InRange(hsv, new Scalar(0, 0, 170), new Scalar(180, 60, 255), whiteMask);
            int whitePx = (int)Math.Round(Cv2.CountNonZero(whiteMask) / areaScale);
            return whitePx >= 2000 && whitePx <= 7000;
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

    public void Dispose() => _ellipse3x3.Dispose();
}
