using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.AutoPick;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed record TreeChopHitFeedback(bool HitConfirmed, double MotionEnergy, double FlashRatio);

public sealed record TreeGroundDropDelta(
    bool DropDetected,
    int CandidateBlobs,
    double MaxBlobAreaRatio,
    double WarmChangedRatio);

/// <summary>
/// Ported battle-tested woodcutting vision &amp; pickup-guard primitives for Nav V2 LiveTreeActions:
/// - Center-band chop impact detection (motion energy + strong flash ratio)
/// - PhaseCorrelate-compensated flanking ground drop delta (1-swing bounce-off / depleted tree early exit)
/// - AutoPickPrescreener + AutoPickConfig whitelist/blacklist F-key pickup guard (zero blind NPC dialogue)
/// </summary>
public static class TreeSwingVision
{
    private static readonly string[] ExtraWoodPickupKeywords =
    [
        "木", "枝", "果", "竹", "仙人掌", "松果", "树脂", "橡果", "椰子", "苹果", "梨", "桃", "橙", "拾取"
    ];

    public static TreeChopHitFeedback DetectChopHitFeedback(Mat beforeBgr, Mat afterBgr)
    {
        if (beforeBgr is null || afterBgr is null || beforeBgr.Empty() || afterBgr.Empty()
            || beforeBgr.Size() != afterBgr.Size())
        {
            return new TreeChopHitFeedback(false, 0.0, 0.0);
        }

        int w = beforeBgr.Width;
        int h = beforeBgr.Height;
        var rect = new Rect(
            (int)(w * 0.32),
            (int)(h * 0.24),
            Math.Max(32, (int)(w * 0.36)),
            Math.Max(32, (int)(h * 0.44)));
        rect = rect.Intersect(new Rect(0, 0, w, h));
        if (rect.Width < 16 || rect.Height < 16)
            return new TreeChopHitFeedback(false, 0.0, 0.0);

        using var roiA = new Mat(beforeBgr, rect);
        using var roiB = new Mat(afterBgr, rect);
        using var grayA = ToGray(roiA);
        using var grayB = ToGray(roiB);
        using var diff = new Mat();
        Cv2.Absdiff(grayA, grayB, diff);

        double meanDiff = Cv2.Mean(diff).Val0;
        using var strongChange = new Mat();
        Cv2.Threshold(diff, strongChange, 26, 255, ThresholdTypes.Binary);
        double flashRatio = Cv2.CountNonZero(strongChange) / Math.Max(1.0, diff.Rows * diff.Cols);

        bool confirmed = meanDiff >= 4.2 && flashRatio >= 0.018;
        return new TreeChopHitFeedback(confirmed, meanDiff, flashRatio);
    }

    public static TreeGroundDropDelta DetectGroundDropDeltaDetailed(Mat beforeBgr, Mat afterBgr)
    {
        if (beforeBgr is null || afterBgr is null || beforeBgr.Empty() || afterBgr.Empty()
            || beforeBgr.Size() != afterBgr.Size() || beforeBgr.Channels() < 3 || afterBgr.Channels() < 3)
        {
            return new TreeGroundDropDelta(true, 0, 0.0, 0.0);
        }

        int w = beforeBgr.Width;
        int h = beforeBgr.Height;

        Mat alignedBefore = beforeBgr;
        Mat? warpedBefore = null;
        int borderPadX = 0, borderPadY = 0;
        try
        {
            const int pw = 320, ph = 180;
            using var gA = ToGray(beforeBgr);
            using var gB = ToGray(afterBgr);
            using var sA = new Mat();
            using var sB = new Mat();
            Cv2.Resize(gA, sA, new Size(pw, ph), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(gB, sB, new Size(pw, ph), 0, 0, InterpolationFlags.Area);
            using var fA = new Mat();
            using var fB = new Mat();
            sA.ConvertTo(fA, MatType.CV_32FC1);
            sB.ConvertTo(fB, MatType.CV_32FC1);
            using var hann = new Mat();
            Cv2.CreateHanningWindow(hann, new Size(pw, ph), MatType.CV_32FC1);
            Point2d shift = Cv2.PhaseCorrelate(fA, fB, hann, out double response);
            double sx = shift.X * (w / (double)pw);
            double sy = shift.Y * (h / (double)ph);
            if (response >= 0.15 && Math.Abs(sx) <= w * 0.15 && Math.Abs(sy) <= h * 0.15
                && (Math.Abs(sx) >= 1.5 || Math.Abs(sy) >= 1.5))
            {
                warpedBefore = new Mat();
                using var affine = new Mat(2, 3, MatType.CV_64FC1);
                affine.Set(0, 0, 1.0); affine.Set(0, 1, 0.0); affine.Set(0, 2, sx);
                affine.Set(1, 0, 0.0); affine.Set(1, 1, 1.0); affine.Set(1, 2, sy);
                Cv2.WarpAffine(beforeBgr, warpedBefore, affine, new Size(w, h), InterpolationFlags.Linear, BorderTypes.Replicate);
                alignedBefore = warpedBefore;
                borderPadX = (int)Math.Ceiling(Math.Abs(sx)) + 4;
                borderPadY = (int)Math.Ceiling(Math.Abs(sy)) + 4;
            }

            Rect[] strips =
            [
                new Rect((int)(w * 0.18), (int)(h * 0.56), Math.Max(16, (int)(w * 0.22)), Math.Max(16, (int)(h * 0.32))),
                new Rect((int)(w * 0.60), (int)(h * 0.56), Math.Max(16, (int)(w * 0.22)), Math.Max(16, (int)(h * 0.32))),
                new Rect((int)(w * 0.36), (int)(h * 0.66), Math.Max(16, (int)(w * 0.28)), Math.Max(16, (int)(h * 0.24)))
            ];

            int totalCandidateBlobs = 0;
            double maxBlobAreaRatio = 0.0;
            double maxWarmChangedRatio = 0.0;

            using var morphKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            var safeBounds = new Rect(
                Math.Clamp(borderPadX, 0, w - 1),
                Math.Clamp(borderPadY, 0, h - 1),
                Math.Max(1, w - 2 * borderPadX),
                Math.Max(1, h - 2 * borderPadY));

            foreach (var rawRect in strips)
            {
                var rect = rawRect.Intersect(safeBounds);
                if (rect.Width < 12 || rect.Height < 12)
                    continue;

                using var roiA = new Mat(alignedBefore, rect);
                using var roiB = new Mat(afterBgr, rect);
                using var diffBgr = new Mat();
                Cv2.Absdiff(roiA, roiB, diffBgr);

                Mat[] ch = Cv2.Split(diffBgr);
                using var maxRG = new Mat();
                using var maxCh = new Mat();
                try
                {
                    Cv2.Max(ch[0], ch[1], maxRG);
                    Cv2.Max(maxRG, ch[2], maxCh);
                }
                finally
                {
                    foreach (var c in ch) c.Dispose();
                }

                using var strong = new Mat();
                Cv2.Threshold(maxCh, strong, 38, 255, ThresholdTypes.Binary);

                using var hsvB = new Mat();
                Cv2.CvtColor(roiB, hsvB, ColorConversionCodes.BGR2HSV);

                using var warmRich = new Mat();
                using var warmLight = new Mat();
                using var warmMask = new Mat();
                Cv2.InRange(hsvB, new Scalar(4, 55, 65), new Scalar(28, 255, 255), warmRich);
                Cv2.InRange(hsvB, new Scalar(8, 38, 155), new Scalar(28, 255, 255), warmLight);
                Cv2.BitwiseOr(warmRich, warmLight, warmMask);

                using var warmChanged = new Mat();
                Cv2.BitwiseAnd(strong, warmMask, warmChanged);

                using var cleaned = new Mat();
                Cv2.MorphologyEx(warmChanged, cleaned, MorphTypes.Open, morphKernel);

                double stripArea = Math.Max(1.0, rect.Width * rect.Height);
                double warmRatio = Cv2.CountNonZero(cleaned) / stripArea;
                if (warmRatio > maxWarmChangedRatio)
                    maxWarmChangedRatio = warmRatio;

                Cv2.FindContours(cleaned, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
                double minBlobArea = Math.Max(36.0, stripArea * 0.0018);
                double maxBlobArea = stripArea * (w <= 720 ? 0.095 : 0.065);

                foreach (var c in contours)
                {
                    double area = Cv2.ContourArea(c);
                    if (area < minBlobArea || area > maxBlobArea)
                        continue;

                    var bbox = Cv2.BoundingRect(c);
                    if (bbox.Width < 5 || bbox.Height < 5)
                        continue;

                    double aspect = bbox.Width / (double)bbox.Height;
                    double fill = area / Math.Max(1.0, bbox.Width * bbox.Height);
                    if (aspect is >= 0.25 and <= 4.0 && fill >= 0.25)
                    {
                        totalCandidateBlobs++;
                        double ratio = area / stripArea;
                        if (ratio > maxBlobAreaRatio)
                            maxBlobAreaRatio = ratio;
                    }
                }
            }

            return new TreeGroundDropDelta(
                totalCandidateBlobs > 0,
                totalCandidateBlobs,
                maxBlobAreaRatio,
                maxWarmChangedRatio);
        }
        finally
        {
            warpedBefore?.Dispose();
        }
    }

    public static bool IsSafePickupPrompt(
        Mat frameBgr,
        FishingNormalizedRect promptRoi,
        Func<Mat, string?>? readText,
        IReadOnlyList<string> extraBlacklist,
        out string? recognizedText)
    {
        recognizedText = null;
        if (frameBgr is null || frameBgr.Empty() || readText is null)
            return false;

        using var roi = promptRoi.CropView(frameBgr, out _);
        if (roi.Empty())
            return false;

        bool prescreenPassed = EvaluatePrescreenerResolutionAware(roi, frameBgr.Height);
        if (!prescreenPassed && !HasBrightPromptText(roi))
            return false;

        var raw = readText(roi);
        string? text = raw is null ? null : new string(raw.Where(c => !char.IsWhiteSpace(c)).ToArray());
        recognizedText = text;
        if (string.IsNullOrEmpty(text) || text.Count(char.IsLetter) < 2)
            return false;

        foreach (string bw in AutoPickConfig.DefaultBlacklist)
        {
            if (!string.IsNullOrWhiteSpace(bw) && text.Contains(bw.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        foreach (string bw in extraBlacklist)
        {
            if (!string.IsNullOrWhiteSpace(bw) && text.Contains(bw, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        foreach (string ww in AutoPickConfig.DefaultWhitelist)
        {
            if (!string.IsNullOrWhiteSpace(ww) && text.Contains(ww.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        foreach (string kw in ExtraWoodPickupKeywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Only allow non-whitelist fallback when F-key template explicitly matched with high confidence.
        return prescreenPassed;
    }

    public static void TrySaveVerificationSnapshot(
        string? snapshotDir,
        Mat frameBgr,
        string treeId,
        int swingNumber,
        string outcomeLabel,
        TreeChopHitFeedback hit,
        TreeGroundDropDelta drop,
        bool newPrompt)
    {
        if (string.IsNullOrWhiteSpace(snapshotDir) || frameBgr is null || frameBgr.Empty())
            return;
        try
        {
            Directory.CreateDirectory(snapshotDir);
            using var vis = frameBgr.Channels() == 4
                ? frameBgr.CvtColor(ColorConversionCodes.BGRA2BGR)
                : frameBgr.Clone();
            int w = vis.Width;
            string label = $"{treeId} S{swingNumber} {outcomeLabel} hit={hit.HitConfirmed}(d={hit.MotionEnergy:F1}) drop={drop.DropDetected}(b={drop.CandidateBlobs}) p={(newPrompt ? 1 : 0)}";
            Cv2.Rectangle(vis, new Rect(0, 0, w, 34), new Scalar(0, 0, 0), -1);
            var color = outcomeLabel == "HIT"
                ? new Scalar(0, 255, 0)
                : outcomeLabel == "REFLECTED"
                    ? new Scalar(0, 200, 255)
                    : new Scalar(80, 80, 255);
            Cv2.PutText(vis, label, new Point(10, 24), HersheyFonts.HersheySimplex, 0.65, color, 2);

            string safeId = new string(treeId.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
            string fileName = $"{DateTime.Now:HHmmss_fff}_{safeId}_s{swingNumber}_{outcomeLabel}.png";
            Cv2.ImWrite(Path.Combine(snapshotDir, fileName), vis);
        }
        catch
        {
            // Best-effort diagnostics snapshot only.
        }
    }

    private static bool EvaluatePrescreenerResolutionAware(Mat roi, int fullFrameHeight)
    {
        if (fullFrameHeight > 1200)
        {
            double scale = 1080.0 / fullFrameHeight;
            int rw = Math.Max(40, (int)Math.Round(roi.Cols * scale));
            int rh = Math.Max(20, (int)Math.Round(roi.Rows * scale));
            using var resized = new Mat();
            Cv2.Resize(roi, resized, new Size(rw, rh), 0, 0, InterpolationFlags.Area);
            return AutoPickPrescreener.Evaluate(resized, "F", 0.55).CanContainPrompt;
        }
        return AutoPickPrescreener.Evaluate(roi, "F", 0.55).CanContainPrompt;
    }

    private static bool HasBrightPromptText(Mat roi)
    {
        using var gray = ToGray(roi);
        using var bright = new Mat();
        Cv2.Threshold(gray, bright, 200, 255, ThresholdTypes.Binary);
        return Cv2.CountNonZero(bright) >= Math.Max(40, roi.Rows * roi.Cols / 1500);
    }

    private static Mat ToGray(Mat src)
    {
        if (src.Channels() == 1) return src.Clone();
        var dst = new Mat();
        Cv2.CvtColor(src, dst, src.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return dst;
    }
}
