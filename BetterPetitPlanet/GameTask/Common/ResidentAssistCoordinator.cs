using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public sealed record ResidentAssistOptions
{
    public bool EnableAutoDialogue { get; init; } = true;
    public bool EnableNormalPick { get; init; } = true;
    public bool EnableMatureCropHarvest { get; init; } = true;
    public bool EnableSnowballPick { get; init; }
    public bool EnableAutoJump { get; init; }
    public bool EnableSafeAutoEat { get; init; } = true;

    public AutoPickFilterOptions ToPickFilterOptions() => new()
    {
        EnableNormalPick = EnableNormalPick,
        EnableMatureCropHarvest = EnableMatureCropHarvest,
        EnableSnowballPick = EnableSnowballPick
    };
}

public readonly record struct ResidentAssistTickOutcome(
    bool HadActivity,
    int NextIntervalMs,
    bool IsHighFrequency,
    string LastActionSummary,
    bool ShouldStopAll = false);

public interface IResidentAssistRuntime
{
    bool IsGameForeground();
    bool IsEmergencyStopPressed();
    Mat? CaptureFrame();
    string RecognizeText(Mat roi);
    bool TapKey(string keyName, int holdMs = 45);
    bool LeftClick(int holdMs = 35);
    void Sleep(int milliseconds, CancellationToken ct);
}

/// <summary>
/// Adaptive lightweight scheduler unifying resident exploration assists:
/// AutoDialogue (with neighbor menu blacklist), AutoPick (3 toggles + whitelist/blacklist),
/// AutoJump, and SafeAutoEat (dual pre-check).
/// Scales down to 200ms (foreground idle) / 500ms (background idle) and escalates to 50-80ms on activity.
/// </summary>
public sealed class ResidentAssistCoordinator
{
    private readonly ResidentAssistRules _rules;
    private readonly Func<long> _clockMs;
    private readonly ILogger? _logger;
    private readonly AutoJumpController? _jumpController;

    private long _lastActivityTickMs = long.MinValue;
    private long _lastDialogueClickTickMs = long.MinValue;
    private long _lastPickTickMs = long.MinValue;
    private long _lastEatTickMs = long.MinValue;

    public int ForegroundIdleIntervalMs => Math.Clamp(_rules.Scheduler.ForegroundIdleIntervalMs, 100, 1000);
    public int BackgroundIdleIntervalMs => Math.Clamp(_rules.Scheduler.BackgroundIdleIntervalMs, 250, 2000);
    public int ActiveIntervalMs => Math.Clamp(_rules.Scheduler.ActiveIntervalMs, 50, 80);
    public int ActiveHoldMs => Math.Clamp(_rules.Scheduler.ActiveHoldMs, 200, 5000);

    public int CurrentIntervalMs { get; private set; }
    public bool IsHighFrequencyActive { get; private set; }
    public ResidentAssistRules Rules => _rules;

    public ResidentAssistCoordinator(
        ResidentAssistRules? rules = null,
        Func<long>? clockMs = null,
        ILogger? logger = null,
        AutoJumpController? jumpController = null)
    {
        _rules = rules ?? ResidentAssistRulesLoader.Load(logger: logger);
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _logger = logger;
        _jumpController = jumpController;
        CurrentIntervalMs = ForegroundIdleIntervalMs;
    }

    public void ResetSchedulingState()
    {
        _lastActivityTickMs = long.MinValue;
        _lastDialogueClickTickMs = long.MinValue;
        _lastPickTickMs = long.MinValue;
        _lastEatTickMs = long.MinValue;
        IsHighFrequencyActive = false;
        CurrentIntervalMs = ForegroundIdleIntervalMs;
        _jumpController?.ResetCooldown();
    }

    /// <summary>
    /// Computes the next polling interval based on foreground status and recent sub-task activity.
    /// Escalates to 50-80ms while active and steps down to 200ms (foreground) or 500ms (background) when idle.
    /// </summary>
    public int ComputeNextIntervalMs(bool isForeground, bool hasActivity, long? nowOverrideMs = null)
    {
        long now = nowOverrideMs ?? _clockMs();
        if (hasActivity)
        {
            _lastActivityTickMs = now;
        }

        bool stillActive = _lastActivityTickMs != long.MinValue && (now - _lastActivityTickMs) < ActiveHoldMs;
        IsHighFrequencyActive = stillActive && isForeground;

        if (IsHighFrequencyActive)
        {
            CurrentIntervalMs = ActiveIntervalMs;
            return CurrentIntervalMs;
        }

        CurrentIntervalMs = isForeground ? ForegroundIdleIntervalMs : BackgroundIdleIntervalMs;
        return CurrentIntervalMs;
    }

    public ResidentAssistTickOutcome ExecuteSingleTick(
        IResidentAssistRuntime runtime,
        ResidentAssistOptions options,
        long? nowOverrideMs = null)
    {
        long now = nowOverrideMs ?? _clockMs();
        bool isForeground = runtime.IsGameForeground();

        if (!isForeground)
        {
            int bgInterval = ComputeNextIntervalMs(isForeground: false, hasActivity: false, now);
            return new ResidentAssistTickOutcome(false, bgInterval, IsHighFrequencyActive, "后台低频观测中");
        }

        using Mat? frame = runtime.CaptureFrame();
        if (frame is null || frame.Empty())
        {
            int interval = ComputeNextIntervalMs(isForeground: true, hasActivity: false, now);
            return new ResidentAssistTickOutcome(false, interval, IsHighFrequencyActive, "等待游戏画面");
        }

        bool hadActivity = false;
        string summary = "空闲低频待机";
        bool shouldStopAll = false;

        var scene = SceneStateDetector.Detect(frame, new AutoFishing.ToolWheelResult());

        // 1. Auto-dialogue with neighbor menu blacklist & right-option/3-dot pause guard.
        if (options.EnableAutoDialogue && scene.State == GameSceneState.DialogueOrNewSpecies)
        {
            string optionText = string.Empty;
            using (var optRoi = NeighborDialogueGuard.RightOptionCapsuleRoi.CropView(frame, out _))
            {
                if (!optRoi.Empty())
                    optionText = runtime.RecognizeText(optRoi);
            }

            var guard = NeighborDialogueGuard.Evaluate(frame, optionText, _rules.Dialogue);
            if (guard.Action == DialogueGuardAction.AllowAdvance)
            {
                if (_lastDialogueClickTickMs == long.MinValue || now - _lastDialogueClickTickMs >= 160)
                {
                    if (runtime.LeftClick(35))
                    {
                        _lastDialogueClickTickMs = now;
                        hadActivity = true;
                        summary = "自动推进对话";
                    }
                }
                else
                {
                    hadActivity = true;
                    summary = "对话进行中";
                }
            }
            else
            {
                summary = guard.Action == DialogueGuardAction.PauseBlacklistedMenu
                    ? $"命中友邻黑名单({guard.MatchedKeyword})，已暂停"
                    : "检测到选项或等待状态，暂停点击";
            }
        }

        // 2. Auto-pick with 3 category toggles & whitelist/blacklist.
        bool anyPickEnabled = options.EnableNormalPick || options.EnableMatureCropHarvest || options.EnableSnowballPick;
        if (!hadActivity && anyPickEnabled && scene.State == GameSceneState.WorldPlayable)
        {
            var roiRect = PetitRoiCalculator.Calculate(frame.Width, frame.Height);
            if (roiRect.Width > 0 && roiRect.Height > 0)
            {
                using var pickPatch = new Mat(frame, roiRect);
                var prescreen = AutoPickPrescreener.Evaluate(pickPatch, "F", 0.58);
                if (prescreen.CanContainPrompt && (_lastPickTickMs == long.MinValue || now - _lastPickTickMs >= 180))
                {
                    string recognized = runtime.RecognizeText(pickPatch);
                    var decision = AutoPickFilterController.Evaluate(recognized, options.ToPickFilterOptions(), _rules.AutoPick);
                    if (decision.ShouldPick && runtime.TapKey("F", 40))
                    {
                        _lastPickTickMs = now;
                        hadActivity = true;
                        summary = $"已执行拾取({decision.Category})";
                    }
                }
            }
        }

        // 3. Optional auto-jump when right-side Space prompt is visible.
        if (!hadActivity && options.EnableAutoJump && scene.State == GameSceneState.WorldPlayable)
        {
            var jumpPrompt = JumpPromptDetector.Detect(frame);
            if (jumpPrompt.CanJump)
            {
                bool jumped = _jumpController is not null
                    ? _jumpController.TryJumpIfPromptVisible(jumpPrompt)
                    : runtime.TapKey("Space", 40);

                if (jumped)
                {
                    hadActivity = true;
                    summary = "识别跳跃提示，已自动跳跃";
                }
            }
        }

        // 4. Safe auto-eat with dual pre-check (no tool wheel/animation and no blocking popup).
        if (!hadActivity && options.EnableSafeAutoEat)
        {
            var staminaObs = StaminaWarningDetector.Detect(frame);
            bool hasBlockingPopup = scene.State is GameSceneState.MenuOrConfig or GameSceneState.DialogueOrNewSpecies;
            bool isToolBusy = scene.State == GameSceneState.ToolWheelOpen;

            var eatAction = SafeAutoEatGuard.Evaluate(
                staminaObs,
                new SafeEatPrecheckContext(
                    IsToolAnimationActive: isToolBusy,
                    HasBlockingPopup: hasBlockingPopup));

            if (eatAction == SafeEatAction.StopOutOfFood)
            {
                summary = "食物已耗尽，安全停机提示";
                shouldStopAll = true;
            }
            else if (eatAction == SafeEatAction.StopBagFull)
            {
                summary = "背包已满，安全停机提示";
                shouldStopAll = true;
            }
            else if (eatAction == SafeEatAction.PressZToEat &&
                     (_lastEatTickMs == long.MinValue || now - _lastEatTickMs >= StaminaGuardController.DefaultEatCooldownMs))
            {
                if (runtime.TapKey("Z", 50))
                {
                    _lastEatTickMs = now;
                    hadActivity = true;
                    summary = "体力归零，已安全按 Z 进食";
                }
            }
        }

        int nextInterval = ComputeNextIntervalMs(isForeground: true, hadActivity, now);
        return new ResidentAssistTickOutcome(hadActivity, nextInterval, IsHighFrequencyActive, summary, shouldStopAll);
    }

    public Task RunLoopAsync(
        IResidentAssistRuntime runtime,
        Func<ResidentAssistOptions> optionsProvider,
        CancellationToken ct,
        Action<ResidentAssistTickOutcome>? onTick = null)
    {
        ResetSchedulingState();
        return Task.Run(() =>
        {
            _logger?.LogInformation("[ResidentAssist] 常驻探索辅助自适应调度已启动");
            while (!ct.IsCancellationRequested && !runtime.IsEmergencyStopPressed())
            {
                var options = optionsProvider();
                var outcome = ExecuteSingleTick(runtime, options);
                onTick?.Invoke(outcome);
                if (outcome.ShouldStopAll)
                {
                    _logger?.LogWarning("[ResidentAssist] 触发安全停机: {Summary}", outcome.LastActionSummary);
                    break;
                }
                runtime.Sleep(outcome.NextIntervalMs, ct);
            }
            _logger?.LogInformation("[ResidentAssist] 常驻探索辅助自适应调度已停止");
        }, ct);
    }
}

/// <summary>
/// Live runtime adapter for ResidentAssistCoordinator using existing AutomationFrameHelper &amp; AutomationInputHelper.
/// </summary>
public sealed class LiveResidentAssistRuntime : IResidentAssistRuntime
{
    private readonly GameProcessDetector _processDetector;
    private readonly IOcrEngine? _ocrEngine;
    private readonly InputOwner _inputOwner;

    public LiveResidentAssistRuntime(
        GameProcessDetector processDetector,
        IOcrEngine? ocrEngine = null,
        InputOwner? inputOwner = null)
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _ocrEngine = ocrEngine;
        _inputOwner = inputOwner ?? new InputOwner("ResidentAssist");
    }

    public bool IsGameForeground() => _processDetector.IsGameForegroundCached();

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

    public bool TapKey(string keyName, int holdMs = 45)
        => AutomationInputHelper.TryTapKey(_processDetector, _inputOwner, keyName, holdMs);

    public bool LeftClick(int holdMs = 35)
        => AutomationInputHelper.TryLeftClick(_processDetector, holdMs);

    public void Sleep(int milliseconds, CancellationToken ct)
    {
        if (milliseconds <= 0)
            return;
        ct.WaitHandle.WaitOne(milliseconds);
    }
}
