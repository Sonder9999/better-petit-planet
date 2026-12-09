using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoCooking;

/// <summary>
/// Safe automatic cooking loop with dual fail-closed protection:
/// 1) Pre-cook two-frame outer-ring quality check across all visible right-side ingredient slots.
/// 2) Post-click high-quality confirmation modal guard (cancel + verify closed under Blue; confirm under Purple/Gold).
/// </summary>
public sealed class AutoCookingService
{
    private readonly IAutoCookingActuator _actuator;
    private readonly CookingRuleConfig _cookingRules;
    private readonly ILogger? _logger;

    public AutoCookingService(
        IAutoCookingActuator actuator,
        CookingRuleConfig? cookingRules = null,
        ILogger? logger = null)
    {
        _actuator = actuator ?? throw new ArgumentNullException(nameof(actuator));
        _cookingRules = cookingRules ?? ResidentAssistRulesLoader.Load().Cooking;
        _logger = logger;
    }

    public Task<AutoCookingStats> RunAsync(
        AutoCookingOptions? options = null,
        CancellationToken ct = default,
        Action<string>? onStatus = null)
    {
        var opts = options ?? new AutoCookingOptions();
        return Task.Run(() => ExecuteLoop(opts, ct, onStatus), ct);
    }

    private AutoCookingStats ExecuteLoop(AutoCookingOptions options, CancellationToken ct, Action<string>? onStatus)
    {
        int completedRounds = 0;
        int popupsConfirmed = 0;
        int popupsBlocked = 0;

        void Report(string msg)
        {
            _logger?.LogInformation("[AutoCooking] {Message}", msg);
            onStatus?.Invoke(msg);
        }

        while (true)
        {
            if (ct.IsCancellationRequested || _actuator.IsEmergencyStopPressed())
            {
                return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                    AutoCookingStopReason.Cancelled, "已停止安全自动做菜");
            }

            if (options.MaxRounds > 0 && completedRounds >= options.MaxRounds)
            {
                return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                    AutoCookingStopReason.CompletedMaxRounds, $"已完成目标 {completedRounds} 轮烹饪");
            }

            if (!_actuator.IsGameForeground())
            {
                return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                    AutoCookingStopReason.GameNotForeground, "游戏窗口不在前台，已安全停机");
            }

            // Guard 1: Two-frame pre-cook slot color verification (fail-closed).
            using Mat? frame1 = _actuator.CaptureFrame();
            if (frame1 is null || frame1.Empty())
            {
                return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                    AutoCookingStopReason.CaptureUnavailable, "第 1 帧取图失败，已安全停机");
            }

            _actuator.Sleep(Math.Clamp(options.TwoFrameIntervalMs, 20, 500), ct);
            if (ct.IsCancellationRequested || _actuator.IsEmergencyStopPressed())
            {
                return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                    AutoCookingStopReason.Cancelled, "已停止安全自动做菜");
            }

            using Mat? frame2 = _actuator.CaptureFrame();
            var inspection = CookingVision.VerifyTwoFrameSlots(frame1, frame2, options.MaxAllowedQuality);
            if (!inspection.IsSafeToCook)
            {
                Report($"开锅前拦截：{inspection.Reason}");
                return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                    inspection.StopReason, inspection.Reason);
            }

            // Click Start Cooking.
            if (!_actuator.ClickNormalized(CookingVision.StartCookingButtonNorm.X, CookingVision.StartCookingButtonNorm.Y))
            {
                return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                    AutoCookingStopReason.StartButtonClickFailed, "点击开始烹饪失败，已停机");
            }

            // Guard 2: Poll for high-quality confirmation modal after clicking start.
            var popup = PollHighQualityPopup(options, ct);
            var decision = CookingVision.DecideHighQualityPrompt(options.MaxAllowedQuality, popup);

            if (decision == HighQualityPromptDecision.CancelAndStop)
            {
                popupsBlocked++;
                Report("检测到高品质食材确认弹窗，当前上限为蓝及以下，立即点取消并停机");
                _actuator.ClickNormalized(popup.CancelButtonNorm.X, popup.CancelButtonNorm.Y);
                _actuator.Sleep(Math.Clamp(options.TwoFrameIntervalMs, 20, 400), ct);

                // Second frame check to verify the confirmation popup actually closed.
                using Mat? verifyFrame = _actuator.CaptureFrame();
                var afterCancel = CookingVision.DetectHighQualityPopup(verifyFrame, _actuator.RecognizeText, _cookingRules);
                if (afterCancel.IsDetected)
                {
                    return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                        AutoCookingStopReason.HighQualityPopupCancelFailed, "尝试取消高品质弹窗后弹窗仍存在，已紧急停机");
                }

                return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                    AutoCookingStopReason.HighQualityPopupBlocked, "已取消高品质食材确认弹窗并安全停机");
            }

            if (decision == HighQualityPromptDecision.ConfirmAndContinue)
            {
                popupsConfirmed++;
                Report($"允许品质 {options.MaxAllowedQuality}，已自动确认高品质弹窗继续烹饪");
                _actuator.ClickNormalized(popup.ConfirmButtonNorm.X, popup.ConfirmButtonNorm.Y);
            }

            // Skip cooking animation and claim finished dish with debounced clicks.
            int skipClicks = Math.Clamp(options.SkipAnimationMaxClicks, 1, 15);
            int skipInterval = Math.Clamp(options.SkipAnimationClickIntervalMs, 40, 1000);
            for (int i = 0; i < skipClicks; i++)
            {
                if (ct.IsCancellationRequested || _actuator.IsEmergencyStopPressed())
                {
                    return BuildStats(completedRounds, popupsConfirmed, popupsBlocked,
                        AutoCookingStopReason.Cancelled, "烹饪演出跳过阶段收到取消信号，已停机");
                }

                _actuator.Sleep(skipInterval, ct);
                _actuator.ClickNormalized(CookingVision.SkipAnimationClickNorm.X, CookingVision.SkipAnimationClickNorm.Y);
            }

            completedRounds++;
            Report($"第 {completedRounds} 轮烹饪完成，等待界面稳定");

            // Post-round 350ms settle before next two-frame check.
            _actuator.Sleep(Math.Clamp(options.PostRoundSettleMs, 50, 1500), ct);
        }
    }

    private HighQualityPromptDetection PollHighQualityPopup(AutoCookingOptions options, CancellationToken ct)
    {
        int timeoutMs = Math.Clamp(options.PopupPollTimeoutMs, 60, 4000);
        int pollMs = Math.Clamp(options.PopupPollIntervalMs, 20, 500);
        var sw = Stopwatch.StartNew();

        while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < timeoutMs)
        {
            _actuator.Sleep(pollMs, ct);
            if (ct.IsCancellationRequested)
                break;

            using Mat? frame = _actuator.CaptureFrame();
            var detected = CookingVision.DetectHighQualityPopup(frame, _actuator.RecognizeText, _cookingRules);
            if (detected.IsDetected)
                return detected;
        }

        return new HighQualityPromptDetection(
            false,
            CookingVision.PopupCancelButtonNorm,
            CookingVision.PopupConfirmButtonNorm,
            string.Empty,
            false);
    }

    private static AutoCookingStats BuildStats(
        int rounds,
        int confirmed,
        int blocked,
        AutoCookingStopReason reason,
        string message) => new()
    {
        CompletedRounds = rounds,
        HighQualityPopupsConfirmed = confirmed,
        HighQualityPopupsBlocked = blocked,
        StopReason = reason,
        StatusMessage = message
    };
}

/// <summary>
/// Live game actuator using existing AutomationFrameHelper and AutomationInputHelper without altering their signatures.
/// </summary>
public sealed class LiveAutoCookingActuator : IAutoCookingActuator
{
    private readonly GameProcessDetector _processDetector;
    private readonly IOcrEngine? _ocrEngine;

    public LiveAutoCookingActuator(GameProcessDetector processDetector, IOcrEngine? ocrEngine = null)
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _ocrEngine = ocrEngine;
    }

    public bool IsGameForeground() => _processDetector.IsGameForeground();

    public bool IsEmergencyStopPressed() => AutomationFrameHelper.IsF12Pressed();

    public Mat? CaptureFrame()
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandleCached();
        if (hwnd == IntPtr.Zero)
            return null;
        return AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
    }

    public string RecognizeText(Mat roi)
    {
        if (_ocrEngine is null || !_ocrEngine.IsAvailable || roi is null || roi.Empty())
            return string.Empty;
        try
        {
            return _ocrEngine.Recognize(roi) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public bool ClickNormalized(double normX, double normY, int holdMs = 35)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandleCached();
        if (hwnd == IntPtr.Zero || !_processDetector.IsGameForeground())
            return false;

        var rect = AutomationFrameHelper.ReadClientRect(hwnd);
        if (rect.Width <= 0 || rect.Height <= 0)
            return false;

        AutomationFrameHelper.SetCursorNormalized(rect, normX, normY);
        Thread.Sleep(25);
        return AutomationInputHelper.TryLeftClick(_processDetector, holdMs);
    }

    public void Sleep(int milliseconds, CancellationToken ct)
    {
        if (milliseconds <= 0)
            return;
        ct.WaitHandle.WaitOne(milliseconds);
    }
}
