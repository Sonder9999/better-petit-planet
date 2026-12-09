using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.Common.Yolo;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Woodcutting;

/// <summary>
/// OpenCvSharp vision primitives for woodcutting & fruit shaking:
/// - 3D tree target selection from tree_v2.onnx detections
/// - Dual-criteria shake-tree lock badge detector (bright ring ratio + circularity)
/// - Chop swing impact feedback detector (center-trunk motion energy + flash delta)
/// - Top-center toast banner presence detector
/// </summary>
public static class WoodcuttingVision
{
    public static bool IsChoppableClass(string? key) => key is "tree_mature" or "bamboo" or "cactus";

    /// <summary>
    /// Selects the best visible choppable tree target from YOLO detections,
    /// favoring horizontally centered trees with lower/larger trunks (closer to the player).
    /// </summary>
    public static TreeVisualTarget? SelectBestTreeTarget(
        IReadOnlyList<YoloDetection> detections,
        int frameWidth,
        int frameHeight,
        float minConfidence = 0.38f)
    {
        if (detections is null || detections.Count == 0 || frameWidth <= 0 || frameHeight <= 0)
            return null;

        TreeVisualTarget? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (var det in detections)
        {
            if (det.Confidence < minConfidence || !IsChoppableClass(det.Key))
                continue;

            double boxW = Math.Max(0.0, det.X2 - det.X1);
            double boxH = Math.Max(0.0, det.Y2 - det.Y1);
            double wNorm = det.NormW > 0 ? det.NormW : boxW / frameWidth;
            double hNorm = det.NormH > 0 ? det.NormH : boxH / frameHeight;
            double xNorm = det.NormW > 0 ? det.NormX : det.X1 / frameWidth;
            double yNorm = det.NormH > 0 ? det.NormY : det.Y1 / frameHeight;
            double cxNorm = xNorm + wNorm * 0.5;
            double cyNorm = yNorm + hNorm * 0.5;
            double baseYNorm = yNorm + hNorm;
            double centerErr = cxNorm - 0.5;

            // Prioritize trees near center horizontally and close to player vertically (large baseY & height).
            double score = baseYNorm * 1.45 + hNorm * 1.15 - Math.Abs(centerErr) * 1.85 + det.Confidence * 0.25;
            if (score > bestScore)
            {
                bestScore = score;
                best = new TreeVisualTarget(
                    det.Key,
                    det.Confidence,
                    cxNorm,
                    cyNorm,
                    wNorm,
                    hNorm,
                    baseYNorm,
                    centerErr);
            }
        }

        return best;
    }

    /// <summary>
    /// Dual-criteria detector for the tree interaction / shake lock badge in the center interaction band:
    /// requires BOTH a localized high-contrast bright ring/badge contour AND high circularity/compactness
    /// so sunlit snow or flat UI rectangles do not false-trigger.
    /// </summary>
    public static ShakeLockBadgeResult DetectShakeLockBadge(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty())
            return new ShakeLockBadgeResult(false, 0.0, 0.0);

        int w = frameBgr.Width;
        int h = frameBgr.Height;
        int x0 = (int)(w * 0.36);
        int y0 = (int)(h * 0.34);
        int rw = Math.Max(32, (int)(w * 0.28));
        int rh = Math.Max(32, (int)(h * 0.38));

        using var roi = new Mat(frameBgr, new Rect(x0, y0, Math.Min(rw, w - x0), Math.Min(rh, h - y0)));
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        // Bright warm-white / gold interaction badge ring
        using var brightMask = new Mat();
        Cv2.InRange(hsv, new Scalar(12, 55, 205), new Scalar(42, 255, 255), brightMask);

        double brightRatio = Cv2.CountNonZero(brightMask) / Math.Max(1.0, brightMask.Rows * brightMask.Cols);
        if (brightRatio < 0.002 || brightRatio > 0.35)
            return new ShakeLockBadgeResult(false, brightRatio, 0.0);

        Cv2.FindContours(brightMask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        double bestCompactness = 0.0;
        double minArea = Math.Max(24.0, (h / 720.0) * (h / 720.0) * 60.0);
        double maxArea = (h / 720.0) * (h / 720.0) * 6500.0;

        foreach (var c in contours)
        {
            double area = Cv2.ContourArea(c);
            if (area < minArea || area > maxArea)
                continue;

            double perim = Cv2.ArcLength(c, true);
            if (perim < 1e-3)
                continue;

            double circularity = 4.0 * Math.PI * area / (perim * perim);
            var bbox = Cv2.BoundingRect(c);
            double aspect = bbox.Height > 0 ? bbox.Width / (double)bbox.Height : 0.0;
            if (aspect is >= 0.60 and <= 1.65 && circularity > bestCompactness)
                bestCompactness = circularity;
        }

        bool isLocked = brightRatio >= 0.004 && bestCompactness >= 0.52;
        return new ShakeLockBadgeResult(isLocked, brightRatio, bestCompactness);
    }

    /// <summary>
    /// Compares pre-swing and post-swing frames in the center trunk band to confirm an axe impact
    /// (wood-chip burst / trunk shake / hit flash).
    /// </summary>
    public static ChopHitFeedbackResult DetectChopHitFeedback(Mat beforeBgr, Mat afterBgr)
    {
        if (beforeBgr is null || afterBgr is null || beforeBgr.Empty() || afterBgr.Empty()
            || beforeBgr.Size() != afterBgr.Size())
        {
            return new ChopHitFeedbackResult(false, 0.0, 0.0);
        }

        int w = beforeBgr.Width;
        int h = beforeBgr.Height;
        var rect = new Rect(
            (int)(w * 0.32),
            (int)(h * 0.24),
            Math.Max(32, (int)(w * 0.36)),
            Math.Max(32, (int)(h * 0.44)));

        using var roiA = new Mat(beforeBgr, rect);
        using var roiB = new Mat(afterBgr, rect);
        using var grayA = new Mat();
        using var grayB = new Mat();
        Cv2.CvtColor(roiA, grayA, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(roiB, grayB, ColorConversionCodes.BGR2GRAY);

        using var diff = new Mat();
        Cv2.Absdiff(grayA, grayB, diff);

        double meanDiff = Cv2.Mean(diff).Val0;
        using var strongChange = new Mat();
        Cv2.Threshold(diff, strongChange, 26, 255, ThresholdTypes.Binary);
        double flashRatio = Cv2.CountNonZero(strongChange) / Math.Max(1.0, diff.Rows * diff.Cols);

        bool confirmed = meanDiff >= 4.2 && flashRatio >= 0.018;
        return new ChopHitFeedbackResult(confirmed, meanDiff, flashRatio);
    }

    /// <summary>
    /// Detects high-contrast top-center toast notification banners (used to flag low stamina / bag full / exhausted tree).
    /// </summary>
    public static WoodcuttingToastKind DetectToastBanner(Mat frameBgr, string? recognizedToastText = null)
    {
        if (!string.IsNullOrWhiteSpace(recognizedToastText))
        {
            if (recognizedToastText.Contains("体力", StringComparison.OrdinalIgnoreCase)
                || recognizedToastText.Contains("精力", StringComparison.OrdinalIgnoreCase)
                || recognizedToastText.Contains("stamina", StringComparison.OrdinalIgnoreCase))
                return WoodcuttingToastKind.LowStamina;

            if (recognizedToastText.Contains("背包", StringComparison.OrdinalIgnoreCase)
                || recognizedToastText.Contains("已满", StringComparison.OrdinalIgnoreCase)
                || recognizedToastText.Contains("bag", StringComparison.OrdinalIgnoreCase))
                return WoodcuttingToastKind.BagFull;

            if (recognizedToastText.Contains("无法", StringComparison.OrdinalIgnoreCase)
                || recognizedToastText.Contains("上限", StringComparison.OrdinalIgnoreCase)
                || recognizedToastText.Contains("不再产出", StringComparison.OrdinalIgnoreCase))
                return WoodcuttingToastKind.TreeExhausted;
        }

        if (frameBgr is null || frameBgr.Empty())
            return WoodcuttingToastKind.None;

        int w = frameBgr.Width;
        int h = frameBgr.Height;
        var rect = new Rect(
            (int)(w * 0.30),
            (int)(h * 0.14),
            Math.Max(40, (int)(w * 0.40)),
            Math.Max(20, (int)(h * 0.10)));

        using var roi = new Mat(frameBgr, rect);
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        // Dark translucent toast pill with bright white text inside.
        using var darkBg = new Mat();
        using var brightTxt = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 0), new Scalar(180, 90, 75), darkBg);
        Cv2.InRange(hsv, new Scalar(0, 0, 215), new Scalar(180, 45, 255), brightTxt);

        double area = Math.Max(1.0, roi.Rows * roi.Cols);
        double darkRatio = Cv2.CountNonZero(darkBg) / area;
        double txtRatio = Cv2.CountNonZero(brightTxt) / area;

        if (darkRatio >= 0.28 && txtRatio is >= 0.02 and <= 0.35)
            return WoodcuttingToastKind.UnknownBanner;

        return WoodcuttingToastKind.None;
    }
}
