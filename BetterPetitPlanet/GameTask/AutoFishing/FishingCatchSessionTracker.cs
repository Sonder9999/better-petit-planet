using System;
using System.Threading;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Tracks per-session catch statistics (Normal / Purple / Gold / Radiant) via CollectibleTracker
/// and detects new-compendium / radiant celebration dialogue bubbles visually without hardcoded wordlists.
/// </summary>
public sealed class FishingCatchSessionTracker
{
    public static readonly FishingNormalizedRect CelebrationBubbleRoi = new(0.24, 0.74, 0.76, 0.90);
    private const int BubbleSkipCooldownMs = 900;

    private readonly CollectibleTracker _collectibleTracker;
    private readonly object _lock = new();
    private int _total;
    private int _normal;
    private int _purple;
    private int _gold;
    private int _radiant;
    private int _skippedBubbles;
    private long _lastBubbleSkipMs = long.MinValue;
    private long _lastPopupRecordedMs = long.MinValue;

    public FishingCatchSessionTracker(CollectibleTracker? collectibleTracker = null)
    {
        _collectibleTracker = collectibleTracker ?? new CollectibleTracker();
    }

    public CollectibleTracker CollectibleTracker => _collectibleTracker;

    public FishingCatchStats Snapshot
    {
        get
        {
            lock (_lock)
                return new FishingCatchStats(_total, _normal, _purple, _gold, _radiant, _skippedBubbles);
        }
    }

    public string SummaryText
    {
        get
        {
            var s = Snapshot;
            return $"共 {s.Total} (普 {s.Normal} / 紫 {s.Purple} / 金 {s.Gold} / 焕彩 {s.Radiant})";
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _total = 0;
            _normal = 0;
            _purple = 0;
            _gold = 0;
            _radiant = 0;
            _skippedBubbles = 0;
            _lastBubbleSkipMs = long.MinValue;
            _lastPopupRecordedMs = long.MinValue;
        }
        _collectibleTracker.Reset();
    }

    public void RecordCatch(FishingCatchRarity rarity)
    {
        lock (_lock)
        {
            _total++;
            switch (rarity)
            {
                case FishingCatchRarity.Purple:
                    _purple++;
                    break;
                case FishingCatchRarity.Gold:
                    _gold++;
                    break;
                case FishingCatchRarity.Radiant:
                    _radiant++;
                    break;
                default:
                    _normal++;
                    break;
            }
        }
    }

    /// <summary>
    /// Observes left-side collectible popups non-blockingly and classifies catch rarity from visual badge color.
    /// </summary>
    public void ObservePopup(Mat frame, long nowMs, CancellationToken ct)
    {
        if (frame is null || frame.Empty())
            return;

        var popup = CollectiblePopupDetector.Detect(frame);
        if (!popup.HasPopup)
            return;

        FishingCatchRarity rarity = ClassifyRarityFromFrame(frame, popup);
        _collectibleTracker.ObserveNonBlocking(frame, popup, nowMs, ct, _ =>
        {
            lock (_lock)
            {
                if (nowMs - _lastPopupRecordedMs < 600)
                    return;
                _lastPopupRecordedMs = nowMs;
            }
            RecordCatch(rarity);
        });
    }

    /// <summary>
    /// Detects post-catch new-compendium / radiant celebration dialogue bubbles during Settling
    /// and returns true when a safe skip tap should be emitted.
    /// </summary>
    public bool ShouldSkipCelebrationBubble(
        Mat frame,
        FishingAssistStage stage,
        CurrentToolResult currentTool,
        TensionResult tension,
        long nowMs)
    {
        if (stage != FishingAssistStage.Settling)
            return false;
        if (currentTool.TabVisible || currentTool.HasFishingActionUi || tension.IsReelIconPresent)
            return false;

        lock (_lock)
        {
            if (_lastBubbleSkipMs != long.MinValue && (nowMs - _lastBubbleSkipMs) < BubbleSkipCooldownMs)
                return false;
        }

        if (!DetectCelebrationBubble(frame))
            return false;

        lock (_lock)
        {
            _lastBubbleSkipMs = nowMs;
            _skippedBubbles++;
        }
        return true;
    }

    public static bool DetectCelebrationBubble(Mat bgrFrame)
    {
        if (bgrFrame is null || bgrFrame.Empty() || bgrFrame.Channels() != 3)
            return false;

        using Mat roi = CelebrationBubbleRoi.CropView(bgrFrame, out _);
        if (roi.Empty())
            return false;

        using Mat hsv = new();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);

        // Cream/white dialogue card body: high brightness, low saturation
        using Mat cardMask = new();
        Cv2.InRange(hsv, new Scalar(0, 0, 210), new Scalar(180, 55, 255), cardMask);
        double totalPx = Math.Max(1.0, roi.Width * roi.Height);
        double cardRatio = Cv2.CountNonZero(cardMask) / totalPx;
        if (cardRatio < 0.42)
            return false;

        // Dark dialogue text strokes inside the card
        using Mat gray = new();
        using Mat textMask = new();
        Cv2.CvtColor(roi, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Threshold(gray, textMask, 110, 255, ThresholdTypes.BinaryInv);
        double textRatio = Cv2.CountNonZero(textMask) / totalPx;
        return textRatio is >= 0.015 and <= 0.35;
    }

    public static FishingCatchRarity ClassifyRarityFromFrame(Mat bgrFrame, CollectiblePopupResult popup)
    {
        var roiPx = CollectiblePopupDetector.PopupRoi.ToPixelRect(bgrFrame.Width, bgrFrame.Height);
        if (roiPx.Width <= 4 || roiPx.Height <= 4)
            return FishingCatchRarity.Normal;

        // Sample the left icon/accent strip of the collectible toast
        int badgeW = Math.Clamp((int)(roiPx.Width * 0.24), 4, roiPx.Width);
        var badgeRect = new Rect(roiPx.X, roiPx.Y, badgeW, roiPx.Height);
        using Mat badge = new(bgrFrame, badgeRect);
        return ClassifyRarityFromPatch(badge);
    }

    public static FishingCatchRarity ClassifyRarityFromPatch(Mat bgrPatch)
    {
        if (bgrPatch is null || bgrPatch.Empty() || bgrPatch.Channels() != 3)
            return FishingCatchRarity.Normal;

        using Mat hsv = new();
        Cv2.CvtColor(bgrPatch, hsv, ColorConversionCodes.BGR2HSV);
        double total = Math.Max(1.0, bgrPatch.Width * bgrPatch.Height);

        using Mat purpleMask = new();
        using Mat goldMask = new();
        using Mat cyanMask = new();
        using Mat pinkMask = new();

        Cv2.InRange(hsv, new Scalar(125, 90, 110), new Scalar(155, 255, 255), purpleMask);
        Cv2.InRange(hsv, new Scalar(16, 115, 165), new Scalar(34, 255, 255), goldMask);
        Cv2.InRange(hsv, new Scalar(82, 100, 140), new Scalar(108, 255, 255), cyanMask);
        Cv2.InRange(hsv, new Scalar(156, 100, 140), new Scalar(179, 255, 255), pinkMask);

        double purpleRatio = Cv2.CountNonZero(purpleMask) / total;
        double goldRatio = Cv2.CountNonZero(goldMask) / total;
        double cyanRatio = Cv2.CountNonZero(cyanMask) / total;
        double pinkRatio = Cv2.CountNonZero(pinkMask) / total;

        // Iridescent / radiant badge contains simultaneous multi-hue spectrum highlights (e.g. cyan + pink/purple + gold)
        int vividBands = (purpleRatio >= 0.04 ? 1 : 0) +
                         (goldRatio >= 0.04 ? 1 : 0) +
                         (cyanRatio >= 0.04 ? 1 : 0) +
                         (pinkRatio >= 0.04 ? 1 : 0);
        if (vividBands >= 3)
            return FishingCatchRarity.Radiant;

        if (goldRatio >= 0.08 && goldRatio >= purpleRatio)
            return FishingCatchRarity.Gold;

        if (purpleRatio >= 0.08)
            return FishingCatchRarity.Purple;

        return FishingCatchRarity.Normal;
    }
}
