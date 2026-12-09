using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.AutoCooking;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class AutoCookingTests
{
    [Fact]
    public void CookingVision_ClassifySlotOuterRing_DistinguishesNormalBluePurpleGoldAndUnknown()
    {
        // Normal (warm white/gray ring), Blue, Purple, Gold, and Unknown (unrecognized bright green)
        Assert.Equal(IngredientQuality.Normal, ClassifySyntheticSlot(new Scalar(220, 224, 228)));
        Assert.Equal(IngredientQuality.Blue, ClassifySyntheticSlot(new Scalar(235, 130, 35)));
        Assert.Equal(IngredientQuality.Purple, ClassifySyntheticSlot(new Scalar(215, 70, 165)));
        Assert.Equal(IngredientQuality.Gold, ClassifySyntheticSlot(new Scalar(40, 195, 245)));
        Assert.Equal(IngredientQuality.Unknown, ClassifySyntheticSlot(new Scalar(60, 210, 60)));
    }

    [Fact]
    public void CookingVision_VerifyTwoFrameSlots_EnforcesFailClosedAndQualityLimit()
    {
        // 1) Empty panel (0 slots) -> fail-closed
        using var emptyFrame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(30, 35, 42));
        var emptyResult = CookingVision.VerifyTwoFrameSlots(emptyFrame, emptyFrame, MaxAllowedQuality.Blue);
        Assert.False(emptyResult.IsSafeToCook);
        Assert.Equal(AutoCookingStopReason.NoIngredientSlotsDetected, emptyResult.StopReason);

        // 2) Unrecognized slot ring (occluded / green) -> fail-closed
        using var unknownFrame = RenderCookingFrame([new Scalar(235, 130, 35), new Scalar(60, 210, 60)]);
        var unknownResult = CookingVision.VerifyTwoFrameSlots(unknownFrame, unknownFrame, MaxAllowedQuality.Gold);
        Assert.False(unknownResult.IsSafeToCook);
        Assert.Equal(AutoCookingStopReason.UnrecognizedIngredientSlot, unknownResult.StopReason);

        // 3) Unstable frames (Blue in frame1, Purple in frame2) -> fail-closed
        using var blueFrame = RenderCookingFrame([new Scalar(220, 224, 228), new Scalar(235, 130, 35)]);
        using var purpleFrame = RenderCookingFrame([new Scalar(220, 224, 228), new Scalar(215, 70, 165)]);
        var unstable = CookingVision.VerifyTwoFrameSlots(blueFrame, purpleFrame, MaxAllowedQuality.Gold);
        Assert.False(unstable.IsSafeToCook);
        Assert.Equal(AutoCookingStopReason.UnstableSlotFrames, unstable.StopReason);

        // 4) Purple slot under Blue limit -> fail-closed
        var exceeded = CookingVision.VerifyTwoFrameSlots(purpleFrame, purpleFrame, MaxAllowedQuality.Blue);
        Assert.False(exceeded.IsSafeToCook);
        Assert.Equal(AutoCookingStopReason.IngredientQualityExceeded, exceeded.StopReason);

        // 5) Stable Normal + Blue under Blue limit -> Safe!
        var safe = CookingVision.VerifyTwoFrameSlots(blueFrame, blueFrame, MaxAllowedQuality.Blue);
        Assert.True(safe.IsSafeToCook);
        Assert.Equal(AutoCookingStopReason.None, safe.StopReason);
        Assert.Equal(2, safe.Slots.Count);
    }

    [Fact]
    public void CookingVision_DecideHighQualityPrompt_CancelsOnBlueAndConfirmsOnPurpleOrGold()
    {
        var noPopup = new HighQualityPromptDetection(false, CookingVision.PopupCancelButtonNorm, CookingVision.PopupConfirmButtonNorm, string.Empty, false);
        var detected = new HighQualityPromptDetection(true, CookingVision.PopupCancelButtonNorm, CookingVision.PopupConfirmButtonNorm, "本次烹饪会使用高品质的食材，是否确认？", false);

        Assert.Equal(HighQualityPromptDecision.None, CookingVision.DecideHighQualityPrompt(MaxAllowedQuality.Blue, noPopup));
        Assert.Equal(HighQualityPromptDecision.CancelAndStop, CookingVision.DecideHighQualityPrompt(MaxAllowedQuality.Blue, detected));
        Assert.Equal(HighQualityPromptDecision.ConfirmAndContinue, CookingVision.DecideHighQualityPrompt(MaxAllowedQuality.Purple, detected));
        Assert.Equal(HighQualityPromptDecision.ConfirmAndContinue, CookingVision.DecideHighQualityPrompt(MaxAllowedQuality.Gold, detected));
    }

    [Fact]
    public async Task AutoCookingService_BlueMode_CancelsAndStopsOnHighQualityPopup()
    {
        var rules = ResidentAssistRulesLoader.Load().Cooking;
        var actuator = new FakeAutoCookingActuator(
            slotColors: [new Scalar(220, 224, 228), new Scalar(235, 130, 35)],
            popupOcrTextOnFirstPoll: "本次烹饪会使用高品质的食材，是否确认？",
            popupClearsAfterCancel: true);

        var service = new AutoCookingService(actuator, rules);
        var stats = await service.RunAsync(new AutoCookingOptions
        {
            MaxAllowedQuality = MaxAllowedQuality.Blue,
            MaxRounds = 3,
            TwoFrameIntervalMs = 20,
            PopupPollTimeoutMs = 200,
            PopupPollIntervalMs = 20,
            PostRoundSettleMs = 50
        });

        Assert.Equal(AutoCookingStopReason.HighQualityPopupBlocked, stats.StopReason);
        Assert.Equal(0, stats.CompletedRounds);
        Assert.Equal(1, stats.HighQualityPopupsBlocked);
        Assert.Contains(actuator.Clicks, pt =>
            Math.Abs(pt.X - CookingVision.PopupCancelButtonNorm.X) < 0.01 &&
            Math.Abs(pt.Y - CookingVision.PopupCancelButtonNorm.Y) < 0.01);
    }

    [Fact]
    public async Task AutoCookingService_PurpleMode_ConfirmsHighQualityPopupAndCompletesRounds()
    {
        var rules = ResidentAssistRulesLoader.Load().Cooking;
        var actuator = new FakeAutoCookingActuator(
            slotColors: [new Scalar(235, 130, 35), new Scalar(215, 70, 165)],
            popupOcrTextOnFirstPoll: "本次烹饪会使用高品质的食材，是否确认？",
            popupClearsAfterCancel: true);

        var service = new AutoCookingService(actuator, rules);
        var stats = await service.RunAsync(new AutoCookingOptions
        {
            MaxAllowedQuality = MaxAllowedQuality.Purple,
            MaxRounds = 2,
            TwoFrameIntervalMs = 20,
            PopupPollTimeoutMs = 120,
            PopupPollIntervalMs = 20,
            SkipAnimationMaxClicks = 2,
            SkipAnimationClickIntervalMs = 40,
            PostRoundSettleMs = 50
        });

        Assert.Equal(AutoCookingStopReason.CompletedMaxRounds, stats.StopReason);
        Assert.Equal(2, stats.CompletedRounds);
        Assert.Equal(1, stats.HighQualityPopupsConfirmed);
        Assert.Contains(actuator.Clicks, pt =>
            Math.Abs(pt.X - CookingVision.PopupConfirmButtonNorm.X) < 0.01 &&
            Math.Abs(pt.Y - CookingVision.PopupConfirmButtonNorm.Y) < 0.01);
    }

    private static IngredientQuality ClassifySyntheticSlot(Scalar ringBgr)
    {
        using var patch = new Mat(96, 96, MatType.CV_8UC3, ringBgr);
        // Paint dark interior icon so we verify outer-ring sampling ignores inner artwork.
        Cv2.Rectangle(patch, new Rect(26, 26, 44, 44), new Scalar(25, 25, 25), -1);
        return CookingVision.ClassifySlotOuterRing(patch, 0, new Rect(0, 0, 96, 96)).Quality;
    }

    private static Mat RenderCookingFrame(IReadOnlyList<Scalar> slotRingColors)
    {
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(28, 32, 38));
        int startX = 1260;
        int y = 360;
        int size = 96;
        int gap = 28;
        for (int i = 0; i < slotRingColors.Count; i++)
        {
            int x = startX + i * (size + gap);
            Cv2.Rectangle(frame, new Rect(x, y, size, size), slotRingColors[i], -1);
            Cv2.Rectangle(frame, new Rect(x + 24, y + 24, size - 48, size - 48), new Scalar(30, 30, 30), -1);
        }
        return frame;
    }

    private sealed class FakeAutoCookingActuator : IAutoCookingActuator
    {
        private readonly IReadOnlyList<Scalar> _slotColors;
        private readonly string _popupOcrText;
        private readonly bool _popupClearsAfterCancel;
        private bool _popupPending;
        private bool _popupTriggeredOnce;

        public List<Point2d> Clicks { get; } = [];

        public FakeAutoCookingActuator(
            IReadOnlyList<Scalar> slotColors,
            string popupOcrTextOnFirstPoll,
            bool popupClearsAfterCancel)
        {
            _slotColors = slotColors;
            _popupOcrText = popupOcrTextOnFirstPoll;
            _popupClearsAfterCancel = popupClearsAfterCancel;
        }

        public bool IsGameForeground() => true;
        public bool IsEmergencyStopPressed() => false;

        public Mat? CaptureFrame() => RenderCookingFrame(_slotColors);

        public string RecognizeText(Mat roi)
        {
            if (_popupPending)
                return _popupOcrText;
            return string.Empty;
        }

        public bool ClickNormalized(double normX, double normY, int holdMs = 35)
        {
            Clicks.Add(new Point2d(normX, normY));

            if (Math.Abs(normX - CookingVision.StartCookingButtonNorm.X) < 0.01 &&
                Math.Abs(normY - CookingVision.StartCookingButtonNorm.Y) < 0.01)
            {
                if (!_popupTriggeredOnce && !string.IsNullOrEmpty(_popupOcrText))
                {
                    _popupPending = true;
                    _popupTriggeredOnce = true;
                }
            }
            else if (Math.Abs(normX - CookingVision.PopupCancelButtonNorm.X) < 0.01 &&
                     Math.Abs(normY - CookingVision.PopupCancelButtonNorm.Y) < 0.01)
            {
                if (_popupClearsAfterCancel)
                    _popupPending = false;
            }
            else if (Math.Abs(normX - CookingVision.PopupConfirmButtonNorm.X) < 0.01 &&
                     Math.Abs(normY - CookingVision.PopupConfirmButtonNorm.Y) < 0.01)
            {
                _popupPending = false;
            }

            return true;
        }

        public void Sleep(int milliseconds, CancellationToken ct)
        {
            // No-op for fast deterministic tests.
        }
    }
}
