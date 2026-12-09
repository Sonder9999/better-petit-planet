using System;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

public sealed record BeaconDetectionResult(
    bool Found,
    double CenterX,
    double CenterY,
    double NormalizedX,
    double NormalizedY,
    double AreaPx,
    double LocalStdDev,
    double Confidence,
    bool IsBehindCamera)
{
    public static BeaconDetectionResult NotFound { get; } = new(false, 0, 0, 0.5, 0.5, 0, 0, 0, false);
}

public sealed record SprintGlowResult(bool IsGlowing, double GoldRatio);

public sealed record JumpPromptResult(bool Detected, double YellowRatio);

public sealed record InteractPromptResult(bool Detected, string? OcrText, bool TargetMatched);

public sealed record NearshoreWaterResult(bool Detected, double WaterRatio);

/// <summary>
/// Vision detector bank for 3D cyan-beacon servoing and nearshore coast recognition.
/// All ROIs are defined against a 1280x720 logical baseline and scaled proportionally at runtime.
/// </summary>
public static class NavigationVisionHelper
{
    public const double BaseWidth = 1280.0;
    public const double BaseHeight = 720.0;
    public const double BeaconMinLocalStdDev = 32.0;
    public const double BehindCameraYRatio = 0.80;
    public const double NearshoreTopYRatio = 0.48;

    /// <summary>
    /// Scales a 1280x720 baseline ROI rectangle proportionally to any target frame size (16:9, 16:10, etc.).
    /// </summary>
    public static Rect ScaleRoi(int frameWidth, int frameHeight, double baseX, double baseY, double baseW, double baseH)
    {
        if (frameWidth <= 0 || frameHeight <= 0)
            return new Rect(0, 0, 0, 0);

        double sx = frameWidth / BaseWidth;
        double sy = frameHeight / BaseHeight;

        int x = Math.Clamp((int)Math.Round(baseX * sx), 0, Math.Max(0, frameWidth - 1));
        int y = Math.Clamp((int)Math.Round(baseY * sy), 0, Math.Max(0, frameHeight - 1));
        int w = Math.Clamp((int)Math.Round(baseW * sx), 1, frameWidth - x);
        int h = Math.Clamp((int)Math.Round(baseH * sy), 1, frameHeight - y);
        return new Rect(x, y, w, h);
    }

    /// <summary>
    /// Detects the 3D cyan bullseye tracking beacon inside the main viewport.
    /// Applies HSV cyan filtering, concentric shape checks, and a local grayscale std-dev floor (&gt;= 32)
    /// to reject uniform blue sky false positives.
    /// </summary>
    public static BeaconDetectionResult DetectCyanBeacon(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty() || frameBgr.Width < 64 || frameBgr.Height < 64)
            return BeaconDetectionResult.NotFound;

        int fw = frameBgr.Width;
        int fh = frameBgr.Height;
        var roiRect = ScaleRoi(fw, fh, 32, 36, 1216, 660);
        if (roiRect.Width < 16 || roiRect.Height < 16)
            return BeaconDetectionResult.NotFound;

        using var roi = new Mat(frameBgr, roiRect);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        using var cyanMask = new Mat();
        Cv2.InRange(hsv, new Scalar(82, 115, 135), new Scalar(106, 255, 255), cyanMask);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.MorphologyEx(cyanMask, cyanMask, MorphTypes.Open, kernel);
        Cv2.MorphologyEx(cyanMask, cyanMask, MorphTypes.Close, kernel);

        Cv2.FindContours(cyanMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0)
            return BeaconDetectionResult.NotFound;

        double areaScale = (fw / BaseWidth) * (fh / BaseHeight);
        double minArea = Math.Max(18.0, 48.0 * areaScale);
        double maxArea = Math.Max(2400.0, 14000.0 * areaScale);

        using var roiGray = new Mat();
        Cv2.CvtColor(roi, roiGray, ColorConversionCodes.BGR2GRAY);

        BeaconDetectionResult? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (var cnt in contours)
        {
            double area = Cv2.ContourArea(cnt);
            if (area < minArea || area > maxArea)
                continue;

            var bbox = Cv2.BoundingRect(cnt);
            if (bbox.Width < 5 || bbox.Height < 5)
                continue;

            double aspect = bbox.Width / (double)bbox.Height;
            if (aspect < 0.45 || aspect > 2.2)
                continue;

            double perimeter = Cv2.ArcLength(cnt, true);
            if (perimeter <= 1e-3)
                continue;

            double circularity = 4.0 * Math.PI * area / (perimeter * perimeter);
            if (circularity < 0.35)
                continue;

            // Expand patch slightly around candidate to evaluate local texture contrast against uniform sky.
            int padX = Math.Max(4, bbox.Width / 2);
            int padY = Math.Max(4, bbox.Height / 2);
            int px = Math.Max(0, bbox.X - padX);
            int py = Math.Max(0, bbox.Y - padY);
            int pw = Math.Min(roi.Width - px, bbox.Width + padX * 2);
            int ph = Math.Min(roi.Height - py, bbox.Height + padY * 2);
            if (pw < 6 || ph < 6)
                continue;

            using var localPatch = new Mat(roiGray, new Rect(px, py, pw, ph));
            Cv2.MeanStdDev(localPatch, out _, out var stdScalar);
            double localStd = stdScalar.Val0;
            if (localStd < BeaconMinLocalStdDev)
                continue;

            // Concentric structure check: real beacon has a high-contrast inner core or ring transition.
            double concentricBonus = ComputeConcentricContrastBonus(roiGray, bbox);

            var moments = Cv2.Moments(cnt);
            if (Math.Abs(moments.M00) < 1e-6)
                continue;

            double cx = roiRect.X + moments.M10 / moments.M00;
            double cy = roiRect.Y + moments.M01 / moments.M00;
            double normX = Math.Clamp(cx / fw, 0.0, 1.0);
            double normY = Math.Clamp(cy / fh, 0.0, 1.0);
            bool isBehind = normY >= BehindCameraYRatio;

            double circScore = Math.Clamp(circularity, 0.0, 1.0);
            double stdScore = Math.Clamp((localStd - BeaconMinLocalStdDev) / 48.0, 0.0, 1.0);
            double conf = Math.Clamp(0.45 * circScore + 0.35 * stdScore + 0.20 * concentricBonus, 0.1, 0.99);
            double rankScore = conf * 100.0 + Math.Min(area / Math.Max(1.0, areaScale), 600.0) * 0.02;

            if (rankScore > bestScore)
            {
                bestScore = rankScore;
                best = new BeaconDetectionResult(true, cx, cy, normX, normY, area, localStd, conf, isBehind);
            }
        }

        return best ?? BeaconDetectionResult.NotFound;
    }

    /// <summary>
    /// Detects golden sprint highlight glow on the bottom-right sprint icon.
    /// </summary>
    public static SprintGlowResult DetectSprintGlow(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty() || frameBgr.Width < 64 || frameBgr.Height < 64)
            return new SprintGlowResult(false, 0.0);

        var rect = ScaleRoi(frameBgr.Width, frameBgr.Height, 1080, 545, 165, 140);
        using var roi = new Mat(frameBgr, rect);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        using var goldMask = new Mat();
        Cv2.InRange(hsv, new Scalar(15, 120, 175), new Scalar(36, 255, 255), goldMask);

        double ratio = Cv2.CountNonZero(goldMask) / (double)Math.Max(1, rect.Width * rect.Height);
        return new SprintGlowResult(ratio >= 0.035, ratio);
    }

    /// <summary>
    /// Detects the right-side yellow jump prompt indicator for low ledges or fences.
    /// </summary>
    public static JumpPromptResult DetectJumpPrompt(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty() || frameBgr.Width < 64 || frameBgr.Height < 64)
            return new JumpPromptResult(false, 0.0);

        var rect = ScaleRoi(frameBgr.Width, frameBgr.Height, 920, 340, 260, 200);
        using var roi = new Mat(frameBgr, rect);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        using var yellowMask = new Mat();
        Cv2.InRange(hsv, new Scalar(18, 145, 185), new Scalar(35, 255, 255), yellowMask);

        double ratio = Cv2.CountNonZero(yellowMask) / (double)Math.Max(1, rect.Width * rect.Height);
        return new JumpPromptResult(ratio >= 0.018, ratio);
    }

    /// <summary>
    /// Detects the right-side [F] interact prompt bar, optionally verifying target text via OCR.
    /// </summary>
    public static InteractPromptResult DetectInteractPromptF(
        Mat frameBgr,
        IOcrEngine? ocrEngine = null,
        string? expectedTargetName = null)
    {
        if (frameBgr is null || frameBgr.Empty() || frameBgr.Width < 64 || frameBgr.Height < 64)
            return new InteractPromptResult(false, null, false);

        var rect = ScaleRoi(frameBgr.Width, frameBgr.Height, 780, 300, 340, 170);
        using var roi = new Mat(frameBgr, rect);
        using var gray = new Mat();
        Cv2.CvtColor(roi, gray, ColorConversionCodes.BGR2GRAY);

        // Bright keycap badge + prompt pill typically forms a distinct bright compact region.
        using var brightMask = new Mat();
        Cv2.Threshold(gray, brightMask, 215, 255, ThresholdTypes.Binary);
        Cv2.FindContours(brightMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        double areaScale = (frameBgr.Width / BaseWidth) * (frameBgr.Height / BaseHeight);
        double minBadgeArea = Math.Max(80.0, 220.0 * areaScale);
        double maxBadgeArea = Math.Max(1200.0, 6000.0 * areaScale);

        bool badgeFound = false;
        foreach (var cnt in contours)
        {
            double area = Cv2.ContourArea(cnt);
            if (area < minBadgeArea || area > maxBadgeArea)
                continue;
            var box = Cv2.BoundingRect(cnt);
            double aspect = box.Width / (double)Math.Max(1, box.Height);
            if (aspect >= 0.7 && aspect <= 6.5)
            {
                badgeFound = true;
                break;
            }
        }

        string? ocrText = null;
        if (ocrEngine is { IsAvailable: true })
        {
            try
            {
                ocrText = ocrEngine.Recognize(roi)?.Trim();
            }
            catch
            {
                ocrText = null;
            }
        }

        bool hasExpected = !string.IsNullOrWhiteSpace(expectedTargetName);
        if (hasExpected)
        {
            bool matched = !string.IsNullOrWhiteSpace(ocrText) &&
                           ocrText.Contains(expectedTargetName!.Trim(), StringComparison.OrdinalIgnoreCase);
            return new InteractPromptResult(matched, ocrText, matched);
        }

        bool detected = badgeFound || !string.IsNullOrWhiteSpace(ocrText);
        return new InteractPromptResult(detected, ocrText, detected);
    }

    /// <summary>
    /// Detects nearshore ocean water strictly in the lower viewport (y &gt;= 0.48 * h)
    /// to eliminate false positives from upper-half blue sky.
    /// </summary>
    public static NearshoreWaterResult DetectNearshoreWater(Mat frameBgr, double minWaterRatio = 0.14)
    {
        if (frameBgr is null || frameBgr.Empty() || frameBgr.Width < 64 || frameBgr.Height < 64)
            return new NearshoreWaterResult(false, 0.0);

        int y0 = (int)Math.Round(frameBgr.Height * NearshoreTopYRatio);
        int x0 = (int)Math.Round(frameBgr.Width * 0.12);
        int rw = Math.Max(1, (int)Math.Round(frameBgr.Width * 0.76));
        int rh = Math.Max(1, (int)Math.Round(frameBgr.Height * 0.40));
        rh = Math.Min(rh, frameBgr.Height - y0);

        using var roi = new Mat(frameBgr, new Rect(x0, y0, Math.Min(rw, frameBgr.Width - x0), rh));
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        using var waterMask = new Mat();
        Cv2.InRange(hsv, new Scalar(88, 65, 70), new Scalar(128, 255, 245), waterMask);

        double ratio = Cv2.CountNonZero(waterMask) / (double)Math.Max(1, roi.Width * roi.Height);
        return new NearshoreWaterResult(ratio >= minWaterRatio, ratio);
    }

    /// <summary>
    /// Checks whether ocean water is predominantly present on the left or right lower margin
    /// so obstacle avoidance can steer away from the shoreline.
    /// </summary>
    public static (bool SeaOnLeft, bool SeaOnRight) DetectSideSeaPresence(Mat frameBgr, double threshold = 0.18)
    {
        if (frameBgr is null || frameBgr.Empty() || frameBgr.Width < 64 || frameBgr.Height < 64)
            return (false, false);

        int y0 = (int)Math.Round(frameBgr.Height * 0.50);
        int rh = Math.Max(1, (int)Math.Round(frameBgr.Height * 0.38));
        rh = Math.Min(rh, frameBgr.Height - y0);
        int sideW = Math.Max(1, (int)Math.Round(frameBgr.Width * 0.24));

        double leftRatio = ComputeSeaMaskRatio(frameBgr, new Rect(0, y0, sideW, rh));
        double rightRatio = ComputeSeaMaskRatio(frameBgr, new Rect(frameBgr.Width - sideW, y0, sideW, rh));
        return (leftRatio >= threshold, rightRatio >= threshold);
    }

    /// <summary>
    /// Computes mean absolute difference (MAD) on a downsampled center viewport ROI between two consecutive frames.
    /// Used for both 3D stall detection and M-map drag edge-hit pruning (MAD &lt; 1.5).
    /// </summary>
    public static double ComputeCenterMad(Mat prevBgr, Mat currBgr)
    {
        if (prevBgr is null || currBgr is null || prevBgr.Empty() || currBgr.Empty())
            return double.MaxValue;

        using var prevSmall = ExtractCenterGray(prevBgr);
        using var currSmall = ExtractCenterGray(currBgr);
        using var diff = new Mat();
        Cv2.Absdiff(prevSmall, currSmall, diff);
        return Cv2.Mean(diff).Val0;
    }

    private static double ComputeSeaMaskRatio(Mat frameBgr, Rect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return 0.0;
        using var roi = new Mat(frameBgr, rect);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(88, 65, 70), new Scalar(128, 255, 245), mask);
        return Cv2.CountNonZero(mask) / (double)(rect.Width * rect.Height);
    }

    private static Mat ExtractCenterGray(Mat bgr)
    {
        int x0 = (int)Math.Round(bgr.Width * 0.22);
        int y0 = (int)Math.Round(bgr.Height * 0.25);
        int rw = Math.Max(8, (int)Math.Round(bgr.Width * 0.56));
        int rh = Math.Max(8, (int)Math.Round(bgr.Height * 0.53));
        rw = Math.Min(rw, bgr.Width - x0);
        rh = Math.Min(rh, bgr.Height - y0);

        using var roi = new Mat(bgr, new Rect(x0, y0, rw, rh));
        using var resized = new Mat();
        Cv2.Resize(roi, resized, new Size(160, 90), 0, 0, InterpolationFlags.Area);
        var gray = new Mat();
        Cv2.CvtColor(resized, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    private static double ComputeConcentricContrastBonus(Mat roiGray, Rect bbox)
    {
        int innerW = Math.Max(2, bbox.Width / 3);
        int innerH = Math.Max(2, bbox.Height / 3);
        int innerX = bbox.X + (bbox.Width - innerW) / 2;
        int innerY = bbox.Y + (bbox.Height - innerH) / 2;

        using var fullBox = new Mat(roiGray, bbox);
        using var innerBox = new Mat(roiGray, new Rect(innerX, innerY, innerW, innerH));
        double fullMean = Cv2.Mean(fullBox).Val0;
        double innerMean = Cv2.Mean(innerBox).Val0;
        double delta = Math.Abs(innerMean - fullMean);
        return Math.Clamp(delta / 40.0, 0.0, 1.0);
    }
}
