using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public enum StaminaGuardResult
{
    Ready,
    WaitingTriggerDelay,
    Replenished,
    OutOfFoodAbort,
    StillDepleted,
    CooldownActive,
    CaptureUnavailable
}

/// <summary>
/// Stamina &amp; food guard controller (ported from lab SDD #04, jitter-tolerant delay absorbed from PR #18).
/// When Z-key stamina hits red "0", observes for the configured delay (default 3s, tolerating 800ms single-frame drops)
/// before pressing Z once and enforcing a 10-second cooldown so eating animations / movement never trigger repeated Z presses.
/// </summary>
public sealed class StaminaGuardController
{
    public const long DefaultEatCooldownMs = 10_000;
    public const long DefaultTriggerDelayMs = 3_000;

    /// <summary>归零状态连续可见的中断容忍时长；超过该间隔视为新的一次触发，重新计时。</summary>
    private const long ZeroDetectionGapResetMs = 800;

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly ILogger _logger;
    private readonly long _eatCooldownMs;
    private readonly long _defaultTriggerDelayMs;
    private readonly Func<long>? _triggerDelayMsProvider;
    private long _lastEatAttemptTickMs = long.MinValue;
    private long _zeroFirstSeenTickMs = long.MinValue;
    private long _lastZeroSeenTickMs = long.MinValue;

    public StaminaGuardController(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        ILogger logger,
        long eatCooldownMs = DefaultEatCooldownMs,
        long triggerDelayMs = DefaultTriggerDelayMs,
        Func<long>? triggerDelayMsProvider = null)
    {
        _processDetector = processDetector;
        _inputOwner = inputOwner;
        _logger = logger;
        _eatCooldownMs = Math.Max(1000, eatCooldownMs);
        _defaultTriggerDelayMs = Math.Clamp(triggerDelayMs, 0, 30_000);
        _triggerDelayMsProvider = triggerDelayMsProvider;
    }

    public void ResetCooldown()
    {
        _lastEatAttemptTickMs = long.MinValue;
        ClearZeroTracking();
    }

    /// <summary>距离按下 Z 还剩多少毫秒；未处于等待状态或已恢复超时时返回 0。</summary>
    public long PendingEatRemainingMs
    {
        get
        {
            long firstSeen = Volatile.Read(ref _zeroFirstSeenTickMs);
            long lastSeen = Volatile.Read(ref _lastZeroSeenTickMs);
            if (firstSeen == long.MinValue || lastSeen == long.MinValue)
                return 0;

            long now = Environment.TickCount64;
            if (now - lastSeen > ZeroDetectionGapResetMs)
                return 0;

            long triggerDelayMs = Math.Clamp(_triggerDelayMsProvider?.Invoke() ?? _defaultTriggerDelayMs, 0, 30_000);
            long waited = now - firstSeen;
            return waited >= triggerDelayMs ? 0 : triggerDelayMs - waited;
        }
    }

    public StaminaGuardResult EnsureStamina(IntPtr hwnd, StaminaWarningResult currentObservation, CancellationToken ct, int settleCheckMs = 450)
    {
        long now = Environment.TickCount64;

        if (currentObservation.IsNoFoodToast)
        {
            ClearZeroTracking();
            if (_lastEatAttemptTickMs == long.MinValue || now - _lastEatAttemptTickMs >= _eatCooldownMs)
            {
                _lastEatAttemptTickMs = now;
                _logger.LogWarning("[StaminaGuard] 检测到顶部无食物提示 (score={Score:P0})，中止补食", currentObservation.NoFoodMatchScore);
            }
            return StaminaGuardResult.OutOfFoodAbort;
        }

        if (!currentObservation.IsPouchEmptyIcon)
        {
            long lastSeen = Volatile.Read(ref _lastZeroSeenTickMs);
            if (lastSeen != long.MinValue && now - lastSeen > ZeroDetectionGapResetMs)
            {
                ClearZeroTracking();
            }
            return StaminaGuardResult.Ready;
        }

        if (_lastEatAttemptTickMs != long.MinValue && now - _lastEatAttemptTickMs < _eatCooldownMs)
        {
            ClearZeroTracking();
            return StaminaGuardResult.CooldownActive;
        }

        long triggerDelayMs = Math.Clamp(_triggerDelayMsProvider?.Invoke() ?? _defaultTriggerDelayMs, 0, 30_000);
        if (triggerDelayMs > 0)
        {
            // 单帧抖动丢检不算中断：只有归零状态连续消失超过容忍时长，才重新计时
            long prevLastSeen = Volatile.Read(ref _lastZeroSeenTickMs);
            bool started = prevLastSeen == long.MinValue || now - prevLastSeen > ZeroDetectionGapResetMs;
            if (started)
                Volatile.Write(ref _zeroFirstSeenTickMs, now);
            Volatile.Write(ref _lastZeroSeenTickMs, now);

            long firstSeen = Volatile.Read(ref _zeroFirstSeenTickMs);
            if (firstSeen == long.MinValue)
            {
                firstSeen = now;
                Volatile.Write(ref _zeroFirstSeenTickMs, now);
            }

            long waitedMs = now - firstSeen;
            if (waitedMs < triggerDelayMs)
            {
                if (started)
                {
                    _logger.LogInformation("[StaminaGuard] 检测到力气归零 (redZero={Px}px)，等待 {DelaySec:0.0}s 后按 Z 补食（期间恢复则取消）",
                        currentObservation.RedZeroPixels1080p, triggerDelayMs / 1000.0);
                }
                return StaminaGuardResult.WaitingTriggerDelay;
            }
        }

        ClearZeroTracking();
        _lastEatAttemptTickMs = now;
        _logger.LogInformation("[StaminaGuard] 检测到力气归零 (redZero={Px}px, delay={DelayMs}ms)，按一次 Z 键进食并进入 {CooldownSec}s 冷却",
            currentObservation.RedZeroPixels1080p, triggerDelayMs, _eatCooldownMs / 1000);

        if (!AutomationInputHelper.TryTapKey(_processDetector, _inputOwner, "Z", holdMs: 50))
        {
            _logger.LogWarning("[StaminaGuard] 游戏不在前台，取消按 Z 补食");
            return StaminaGuardResult.StillDepleted;
        }

        // Brief settle check for immediate "no food" toast; do NOT re-press Z during the 10s cooldown.
        var sw = Stopwatch.StartNew();
        long settleBudgetMs = Math.Clamp(settleCheckMs, 0, 1000);
        while (settleBudgetMs > 0 && !ct.IsCancellationRequested && sw.ElapsedMilliseconds < settleBudgetMs)
        {
            Thread.Sleep(150);
            using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is null || frame.Empty())
                return StaminaGuardResult.CaptureUnavailable;

            var obs = StaminaWarningDetector.Detect(frame);
            if (obs.IsNoFoodToast)
            {
                _logger.LogWarning("[StaminaGuard] 按 Z 后出现无食物提示 (score={Score:P0})，判定无粮中止", obs.NoFoodMatchScore);
                return StaminaGuardResult.OutOfFoodAbort;
            }
            if (!obs.IsPouchEmptyIcon)
            {
                _logger.LogInformation("[StaminaGuard] 补食成功，力气已恢复 (耗时 {Ms}ms)", sw.ElapsedMilliseconds);
                return StaminaGuardResult.Replenished;
            }
        }

        _logger.LogInformation("[StaminaGuard] 已发送一次 Z 键，等待进食动画与体力恢复（{CooldownSec}s 内不再重复按 Z）", _eatCooldownMs / 1000);
        return StaminaGuardResult.StillDepleted;
    }

    private void ClearZeroTracking()
    {
        Volatile.Write(ref _zeroFirstSeenTickMs, long.MinValue);
        Volatile.Write(ref _lastZeroSeenTickMs, long.MinValue);
    }
}

/// <summary>
/// Dialogue & new-species settlement popup skipper (ported from lab SDD #05).
/// </summary>
public sealed class DialogSkipController
{
    private readonly GameProcessDetector _processDetector;
    private readonly ILogger _logger;

    public DialogSkipController(GameProcessDetector processDetector, ILogger logger)
    {
        _processDetector = processDetector;
        _logger = logger;
    }

    public bool SkipUntilWorldPlayable(IntPtr hwnd, CommonPerceptionPipeline pipeline, CancellationToken ct, int maxClicks = 12)
    {
        for (int click = 0; click < maxClicks && !ct.IsCancellationRequested; click++)
        {
            if (AutomationFrameHelper.IsF12Pressed() || !_processDetector.IsGameForeground())
                return false;

            using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is null || frame.Empty())
                return false;

            var wheel = pipeline.WheelDetector.Detect(frame, matchSlots: false);
            var scene = SceneStateDetector.Detect(frame, wheel);
            if (scene.State == GameSceneState.WorldPlayable)
            {
                if (click > 0)
                    _logger.LogInformation("[DialogSkip] 新品种/对话弹窗已跳过 (共点击 {Clicks} 次)", click);
                return true;
            }
            if (scene.State != GameSceneState.DialogueOrNewSpecies)
                return false;

            _logger.LogDebug("[DialogSkip] 检测到对话/新品种弹窗 (ratio={Ratio:P0})，点击左键跳过 #{Click}", scene.DialogueBoxRatio, click + 1);
            AutomationInputHelper.TryLeftClick(_processDetector, holdMs: 35);
            Thread.Sleep(200);
        }

        return false;
    }
}

/// <summary>
/// Dynamic 9-slot Tab tool-wheel switcher (ported from lab SDD #02 using sunlit-snow hardened ToolWheelDetector).
/// </summary>
public sealed class ToolWheelSwitcher
{
    private const int PollMs = 45;
    private const int TimeoutMs = 560;
    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly ILogger _logger;

    public ToolWheelSwitcher(GameProcessDetector processDetector, InputOwner inputOwner, ILogger logger)
    {
        _processDetector = processDetector;
        _inputOwner = inputOwner;
        _logger = logger;
    }

    public bool SwitchTo(IntPtr hwnd, CommonPerceptionPipeline pipeline, FishingToolType target, CancellationToken ct)
    {
        if (target is FishingToolType.Unknown or FishingToolType.Empty)
            return false;

        using (Mat? preFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
        {
            if (preFrame is null || preFrame.Empty())
                return false;
            if (pipeline.ToolDetector.Detect(preFrame).Tool == target)
                return true;
            if (pipeline.WheelDetector.Detect(preFrame, matchSlots: false).IsOpen)
                return false;
        }

        _logger.LogInformation("[ToolWheel] 开始通过 Tab 轮盘动态切换工具 -> {Target}", target);
        bool aimed = false;
        bool sawWheel = false;
        ClientWindowRect lastRect = default;

        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "Tab"))
            return false;

        try
        {
            var sw = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < TimeoutMs)
            {
                if (AutomationFrameHelper.IsF12Pressed() || !_processDetector.IsGameForeground())
                    break;

                Thread.Sleep(PollMs);
                using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out var rect);
                if (frame is null || frame.Empty())
                    continue;
                lastRect = rect;

                var wheel = pipeline.WheelDetector.Detect(frame, matchSlots: true);
                if (!wheel.IsOpen)
                    continue;

                sawWheel = true;
                var match = wheel.SafeSlots
                    .Where(s => s.Tool == target)
                    .OrderByDescending(s => s.Confidence)
                    .FirstOrDefault();

                if (match is null)
                    continue;

                double nx = match.NormCenter?.X ?? (match.Center.X / (double)frame.Width);
                double ny = match.NormCenter?.Y ?? (match.Center.Y / (double)frame.Height);
                _logger.LogInformation("[ToolWheel] 命中槽位 #{Slot} ({Tool}, conf={Conf:P0})，移动光标至 ({Nx:F3}, {Ny:F3})",
                    match.SlotIndex, match.Tool, match.Confidence, nx, ny);
                AutomationFrameHelper.SetCursorNormalized(rect, nx, ny);
                Thread.Sleep(55);
                aimed = true;
                break;
            }

            if (!aimed && sawWheel && lastRect.Width > 0)
            {
                _logger.LogWarning("[ToolWheel] 未在轮盘中匹配到目标工具 {Target}，移回中心取消选择", target);
                AutomationFrameHelper.SetCursorNormalized(lastRect, 0.5, 0.5);
                Thread.Sleep(35);
            }
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, "Tab");
        }

        if (!aimed)
            return false;

        var verifySw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested && verifySw.ElapsedMilliseconds < TimeoutMs)
        {
            Thread.Sleep(PollMs);
            using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is null || frame.Empty())
                continue;
            if (!pipeline.WheelDetector.Detect(frame, matchSlots: false).IsOpen &&
                pipeline.ToolDetector.Detect(frame).Tool == target)
            {
                _logger.LogInformation("[ToolWheel] 工具切换验证通过: {Target} (耗时 {Ms}ms)", target, verifySw.ElapsedMilliseconds);
                return true;
            }
        }

        _logger.LogWarning("[ToolWheel] 释放 Tab 后未能确认切换至 {Target}", target);
        return false;
    }
}
