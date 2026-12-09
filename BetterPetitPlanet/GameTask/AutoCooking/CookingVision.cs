using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoCooking;

/// <summary>
/// Vision detector for safe auto-cooking:
/// 1) Outer-ring HSV quality classification of right-side ingredient slots (fail-closed).
/// 2) Two-frame stability verification before clicking start.
/// 3) High-quality ingredient confirmation popup detection (OCR keywords + modal button structure fallback).
/// </summary>
public static class CookingVision
{
    public static readonly FishingNormalizedRect IngredientPanelRoi = new(0.60, 0.22, 0.96, 0.78);
    public static readonly FishingNormalizedRect PopupModalRoi = new(0.28, 0.30, 0.72, 0.70);
    public static readonly FishingNormalizedRect PopupTextRoi = new(0.32, 0.36, 0.68, 0.54);

    public static readonly Point2d StartCookingButtonNorm = new(0.835, 0.885);
    public static readonly Point2d PopupCancelButtonNorm = new(0.415, 0.615);
    public static readonly Point2d PopupConfirmButtonNorm = new(0.585, 0.615);
    public static readonly Point2d SkipAnimationClickNorm = new(0.500, 0.820);

    private const double MinDominantRingRatio = 0.40;

    /// <summary>
    /// Classifies a single ingredient slot patch by sampling its outer ring pixels in HSV space.
    /// The central icon area is masked out so ingredient artwork cannot bias the rarity color.
    /// </summary>
    public static SlotQualityReading ClassifySlotOuterRing(Mat slotPatch, int slotIndex, Rect pixelBounds)
    {
        if (slotPatch is null || slotPatch.Empty() || slotPatch.Width < 12 || slotPatch.Height < 12)
        {
            return new SlotQualityReading(slotIndex, pixelBounds, IngredientQuality.Unknown, 0, 0, 0, 0);
        }

        using var hsv = new Mat();
        Cv2.CvtColor(slotPatch, hsv, ColorConversionCodes.BGR2HSV);

        using var ringMask = BuildOuterRingMask(slotPatch.Width, slotPatch.Height);
        int totalRingPixels = Cv2.CountNonZero(ringMask);
        if (totalRingPixels <= 0)
        {
            return new SlotQualityReading(slotIndex, pixelBounds, IngredientQuality.Unknown, 0, 0, 0, 0);
        }

        int normalCount = CountInRange(hsv, ringMask, new Scalar(0, 0, 135), new Scalar(180, 48, 255));
        int blueCount = CountInRange(hsv, ringMask, new Scalar(92, 65, 90), new Scalar(126, 255, 255));
        int purpleCount = CountInRange(hsv, ringMask, new Scalar(127, 55, 80), new Scalar(162, 255, 255));
        int goldCount = CountInRange(hsv, ringMask, new Scalar(14, 95, 145), new Scalar(34, 255, 255));

        Scalar mean = Cv2.Mean(hsv, ringMask);

        var candidates = new (IngredientQuality Quality, int Count)[]
        {
            (IngredientQuality.Gold, goldCount),
            (IngredientQuality.Purple, purpleCount),
            (IngredientQuality.Blue, blueCount),
            (IngredientQuality.Normal, normalCount),
        };

        var best = candidates.OrderByDescending(c => c.Count).First();
        double ratio = best.Count / (double)totalRingPixels;
        IngredientQuality quality = ratio >= MinDominantRingRatio ? best.Quality : IngredientQuality.Unknown;

        return new SlotQualityReading(
            slotIndex,
            pixelBounds,
            quality,
            Math.Round(ratio, 3),
            Math.Round(mean.Val0, 1),
            Math.Round(mean.Val1, 1),
            Math.Round(mean.Val2, 1));
    }

    /// <summary>
    /// Detects visible ingredient slots on the right-side recipe panel and classifies each slot's outer ring.
    /// </summary>
    public static IReadOnlyList<SlotQualityReading> InspectIngredientSlots(Mat frame)
    {
        if (frame is null || frame.Empty())
            return Array.Empty<SlotQualityReading>();

        using var panel = IngredientPanelRoi.CropView(frame, out var panelRect);
        if (panel.Empty())
            return Array.Empty<SlotQualityReading>();

        var slotRects = DetectCandidateSlotRects(panel, frame.Width, frame.Height);
        var results = new List<SlotQualityReading>(slotRects.Count);
        for (int i = 0; i < slotRects.Count; i++)
        {
            Rect local = slotRects[i];
            using var patch = new Mat(panel, local);
            var globalRect = new Rect(panelRect.X + local.X, panelRect.Y + local.Y, local.Width, local.Height);
            results.Add(ClassifySlotOuterRing(patch, i, globalRect));
        }

        return results;
    }

    /// <summary>
    /// Fail-closed two-frame verification before starting cooking.
    /// Requires both frames to detect the exact same non-zero number of slots,
    /// zero Unknown slots, identical per-slot quality across frames, and every slot within maxAllowed.
    /// </summary>
    public static CookingSlotsInspectionResult VerifyTwoFrameSlots(
        Mat? frame1,
        Mat? frame2,
        MaxAllowedQuality maxAllowed)
    {
        if (frame1 is null || frame1.Empty() || frame2 is null || frame2.Empty())
        {
            return new CookingSlotsInspectionResult(
                false,
                AutoCookingStopReason.CaptureUnavailable,
                "未获取到有效画面，已安全停机",
                Array.Empty<SlotQualityReading>());
        }

        var slots1 = InspectIngredientSlots(frame1);
        var slots2 = InspectIngredientSlots(frame2);

        if (slots1.Count == 0 || slots2.Count == 0)
        {
            return new CookingSlotsInspectionResult(
                false,
                AutoCookingStopReason.NoIngredientSlotsDetected,
                "未检出右侧食材槽位，禁止开锅",
                slots2.Count > 0 ? slots2 : slots1);
        }

        if (slots1.Count != slots2.Count)
        {
            return new CookingSlotsInspectionResult(
                false,
                AutoCookingStopReason.UnstableSlotFrames,
                $"双帧槽位数量不一致 ({slots1.Count} vs {slots2.Count})，禁止开锅",
                slots2);
        }

        for (int i = 0; i < slots1.Count; i++)
        {
            var s1 = slots1[i];
            var s2 = slots2[i];

            if (s1.Quality == IngredientQuality.Unknown || s2.Quality == IngredientQuality.Unknown)
            {
                return new CookingSlotsInspectionResult(
                    false,
                    AutoCookingStopReason.UnrecognizedIngredientSlot,
                    $"槽位 #{i + 1} 底色无法识别（可能缺料或被遮挡），已停机",
                    slots2);
            }

            if (s1.Quality != s2.Quality)
            {
                return new CookingSlotsInspectionResult(
                    false,
                    AutoCookingStopReason.UnstableSlotFrames,
                    $"槽位 #{i + 1} 双帧品质不稳定 ({s1.Quality} -> {s2.Quality})，已停机",
                    slots2);
            }

            if ((int)s1.Quality > (int)maxAllowed)
            {
                return new CookingSlotsInspectionResult(
                    false,
                    AutoCookingStopReason.IngredientQualityExceeded,
                    $"槽位 #{i + 1} 品质 {s1.Quality} 超过上限 {maxAllowed}，已拦截开锅",
                    slots2);
            }
        }

        return new CookingSlotsInspectionResult(
            true,
            AutoCookingStopReason.None,
            $"双帧校验通过（{slots2.Count} 个槽位均在 {maxAllowed} 及以下）",
            slots2);
    }

    /// <summary>
    /// Detects the high-quality ingredient confirmation modal via OCR keywords and structural button fallback.
    /// Keywords are sourced from externalized ResidentAssistRules.
    /// </summary>
    public static HighQualityPromptDetection DetectHighQualityPopup(
        Mat? frame,
        Func<Mat, string>? ocrRecognizer,
        CookingRuleConfig? cookingRules = null)
    {
        if (frame is null || frame.Empty())
        {
            return new HighQualityPromptDetection(false, PopupCancelButtonNorm, PopupConfirmButtonNorm, string.Empty, false);
        }

        var rules = cookingRules ?? ResidentAssistRulesLoader.Load().Cooking;
        string recognized = string.Empty;

        if (ocrRecognizer is not null)
        {
            using var textRoi = PopupTextRoi.CropView(frame, out _);
            if (!textRoi.Empty())
            {
                recognized = (ocrRecognizer(textRoi) ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(recognized))
                {
                    bool hitKeyword = rules.HighQualityPopupKeywords.Any(k =>
                        !string.IsNullOrWhiteSpace(k) &&
                        recognized.Contains(k, StringComparison.OrdinalIgnoreCase));

                    if (hitKeyword)
                    {
                        return new HighQualityPromptDetection(
                            true,
                            PopupCancelButtonNorm,
                            PopupConfirmButtonNorm,
                            recognized,
                            DetectedByStructure: false);
                    }
                }
            }
        }

        bool structuralMatch = HasModalConfirmationStructure(frame);
        return new HighQualityPromptDetection(
            structuralMatch,
            PopupCancelButtonNorm,
            PopupConfirmButtonNorm,
            recognized,
            DetectedByStructure: structuralMatch);
    }

    /// <summary>
    /// Decides whether to cancel-and-stop or confirm-and-continue when a high-quality popup appears.
    /// </summary>
    public static HighQualityPromptDecision DecideHighQualityPrompt(
        MaxAllowedQuality maxAllowed,
        HighQualityPromptDetection detection)
    {
        if (!detection.IsDetected)
            return HighQualityPromptDecision.None;

        return maxAllowed == MaxAllowedQuality.Blue
            ? HighQualityPromptDecision.CancelAndStop
            : HighQualityPromptDecision.ConfirmAndContinue;
    }

    private static List<Rect> DetectCandidateSlotRects(Mat panelBgr, int fullWidth, int fullHeight)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(panelBgr, hsv, ColorConversionCodes.BGR2HSV);

        // Foreground mask: pixels distinct from dark UI backdrop (either bright/cream or saturated color).
        using var brightMask = new Mat();
        using var satMask = new Mat();
        using var fgMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 120), new Scalar(180, 255, 255), brightMask);
        Cv2.InRange(hsv, new Scalar(0, 50, 75), new Scalar(180, 255, 255), satMask);
        Cv2.BitwiseOr(brightMask, satMask, fgMask);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        using var closed = new Mat();
        Cv2.MorphologyEx(fgMask, closed, MorphTypes.Close, kernel);

        Cv2.FindContours(closed, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        double minSize = Math.Max(20, fullWidth * 0.030);
        double maxSize = Math.Max(minSize + 10, fullWidth * 0.130);
        var rects = new List<Rect>();

        foreach (var contour in contours)
        {
            Rect box = Cv2.BoundingRect(contour);
            if (box.Width < minSize || box.Height < minSize || box.Width > maxSize || box.Height > maxSize)
                continue;

            double aspect = box.Width / (double)box.Height;
            if (aspect is < 0.72 or > 1.38)
                continue;

            double fillRatio = Cv2.ContourArea(contour) / Math.Max(1.0, box.Width * box.Height);
            if (fillRatio < 0.45)
                continue;

            rects.Add(box);
        }

        // Order top-to-bottom (row bucket), then left-to-right.
        int rowTolerance = Math.Max(16, (int)(fullHeight * 0.04));
        return rects
            .OrderBy(r => r.Y / rowTolerance)
            .ThenBy(r => r.X)
            .ToList();
    }

    private static Mat BuildOuterRingMask(int width, int height)
    {
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(255));
        int insetX = Math.Max(3, (int)Math.Round(width * 0.22));
        int insetY = Math.Max(3, (int)Math.Round(height * 0.22));
        int innerW = Math.Max(1, width - insetX * 2);
        int innerH = Math.Max(1, height - insetY * 2);
        Cv2.Rectangle(mask, new Rect(insetX, insetY, innerW, innerH), Scalar.All(0), -1);
        return mask;
    }

    private static int CountInRange(Mat hsv, Mat ringMask, Scalar lower, Scalar upper)
    {
        using var rangeMask = new Mat();
        using var combined = new Mat();
        Cv2.InRange(hsv, lower, upper, rangeMask);
        Cv2.BitwiseAnd(rangeMask, ringMask, combined);
        return Cv2.CountNonZero(combined);
    }

    private static bool HasModalConfirmationStructure(Mat frame)
    {
        // Structural fallback: centered bright/cream dialog modal + dimmed corners + two distinct lower buttons.
        using var modal = PopupModalRoi.CropView(frame, out _);
        if (modal.Empty() || modal.Width < 80 || modal.Height < 60)
            return false;

        using var modalHsv = new Mat();
        Cv2.CvtColor(modal, modalHsv, ColorConversionCodes.BGR2HSV);
        using var creamMask = new Mat();
        Cv2.InRange(modalHsv, new Scalar(10, 0, 175), new Scalar(45, 80, 255), creamMask);
        double modalCreamRatio = Cv2.CountNonZero(creamMask) / (double)Math.Max(1, modal.Width * modal.Height);
        if (modalCreamRatio < 0.42)
            return false;

        // Check dimmed backdrop at top-left corner.
        var cornerRoi = new FishingNormalizedRect(0.02, 0.02, 0.14, 0.14);
        using var corner = cornerRoi.CropView(frame, out _);
        using var cornerHsv = new Mat();
        Cv2.CvtColor(corner, cornerHsv, ColorConversionCodes.BGR2HSV);
        double cornerMeanV = Cv2.Mean(cornerHsv).Val2;
        if (cornerMeanV > 95)
            return false;

        // Check two lower button regions (left cancel + right confirm) have non-cream button fills.
        var leftBtnRoi = new FishingNormalizedRect(0.34, 0.57, 0.48, 0.66);
        var rightBtnRoi = new FishingNormalizedRect(0.52, 0.57, 0.66, 0.66);
        return HasButtonFill(frame, leftBtnRoi) && HasButtonFill(frame, rightBtnRoi);
    }

    private static bool HasButtonFill(Mat frame, FishingNormalizedRect btnRoi)
    {
        using var patch = btnRoi.CropView(frame, out _);
        if (patch.Empty())
            return false;

        using var hsv = new Mat();
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
        using var darkBtn = new Mat();
        using var accentBtn = new Mat();
        using var combined = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 25), new Scalar(180, 90, 125), darkBtn);
        Cv2.InRange(hsv, new Scalar(12, 80, 130), new Scalar(42, 255, 255), accentBtn);
        Cv2.BitwiseOr(darkBtn, accentBtn, combined);
        double ratio = Cv2.CountNonZero(combined) / (double)Math.Max(1, patch.Width * patch.Height);
        return ratio >= 0.30;
    }
}
