using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public enum StaminaGuardResult
{
    Ready,
    WaitingTriggerDelay,
    OutOfFoodAbort,
    Deferred,
    EatSubmitted,
    CooldownActive
}

/// <summary>One guard per game session. Active tasks supply frames and safe input boundaries.</summary>
public sealed class StaminaGuardController
{
    private const long EatCooldownMs = 10_000;
    private const long ZeroDetectionGapResetMs = 800;
    private const string TemporaryScene = "common-stamina";
    private static readonly ConditionalWeakTable<GameProcessDetector, StaminaGuardController> Instances = new();
    private readonly StaminaSampler _sampler = new();
    private readonly object _sync = new();
    private readonly AutomationSceneCoordinator? _scenes;
    private readonly GameProcessDetector _process;
    private readonly IConfigService? _config;
    private readonly ILogger _logger;
    private readonly InputOwner _owner = new("StaminaGuard");
    private readonly Func<IntPtr, bool> _tap;
    private readonly Func<long> _clock;
    private long? _lastAttempt;
    private long _lastSampleTick;
    private long? _firstZero;
    private long? _lastZero;
    private IntPtr _window;

    // Directly constructed services (including the standalone runner) share the same scope as DI.
    internal static StaminaGuardController Shared(GameProcessDetector process, IConfigService? config,
        ILogger logger, AutomationSceneCoordinator? scenes) =>
        Instances.GetValue(process, key => new StaminaGuardController(key, config, logger, scenes));

    internal StaminaGuardController(GameProcessDetector process, IConfigService? config, ILogger logger,
        AutomationSceneCoordinator? scenes, Func<IntPtr, bool>? tap = null, Func<long>? clock = null)
    {
        _process = process;
        _config = config;
        _logger = logger;
        _scenes = scenes;
        _tap = tap ?? Tap;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    private bool Enabled => _config?.Config.General.StaminaGuardEnabled ?? true;
    private int DelayMs => Math.Clamp(_config?.Config.General.AutoEatDelayMs ?? 3000, 0, 30_000);

    internal static string? StatusText(StaminaGuardResult result) => result switch
    {
        StaminaGuardResult.OutOfFoodAbort => "无食物，已暂停自动操作",
        StaminaGuardResult.WaitingTriggerDelay => "力气归零，等待确认",
        StaminaGuardResult.EatSubmitted => "已按 Z 补食，等待恢复",
        StaminaGuardResult.CooldownActive => "补食冷却中，等待恢复",
        StaminaGuardResult.Deferred => "等待安全补食时机",
        _ => null
    };

    internal StaminaSample Observe(IntPtr hwnd, Mat frame) =>
        _sampler.Read(hwnd, frame, _clock(), StaminaWarningDetector.Detect);

    internal StaminaGuardResult ProcessFrame(string sceneId, IntPtr hwnd, Mat frame, bool canAct, CancellationToken ct)
    {
        if (!Enabled)
        {
            lock (_sync) ClearZero();
            return StaminaGuardResult.Ready;
        }
        return Evaluate(sceneId, Observe(hwnd, frame), canAct, ct);
    }

    internal StaminaGuardResult Evaluate(string sceneId, StaminaSample sample, bool canAct, CancellationToken ct,
        Func<bool>? tryBegin = null, Action<int>? end = null, Func<IntPtr, bool>? tapOverride = null)
    {
        lock (_sync)
        {
            var now = sample.TickMs;
            if (ct.IsCancellationRequested || now < _lastSampleTick || _clock() - now > ZeroDetectionGapResetMs)
                return StaminaGuardResult.Deferred;
            _lastSampleTick = now;
            if (_window != sample.Window || !Enabled)
            {
                ClearZero();
                _window = sample.Window;
                if (!Enabled) return StaminaGuardResult.Ready;
            }
            var observation = sample.Observation;
            if (observation.IsNoFoodToast)
            {
                ClearZero();
                if (_lastAttempt is null || now - _lastAttempt.Value >= EatCooldownMs)
                {
                    _lastAttempt = now;
                    _logger.LogWarning("[StaminaGuard] No food available (score={Score:P0})", observation.NoFoodMatchScore);
                }
                return StaminaGuardResult.OutOfFoodAbort;
            }

            if (_lastZero is long last && now - last > ZeroDetectionGapResetMs) ClearZero();
            if (!observation.IsPouchEmptyIcon)
                return _lastZero is null ? StaminaGuardResult.Ready : StaminaGuardResult.WaitingTriggerDelay;

            _lastZero = now;
            if (_lastAttempt is long attempt && now - attempt < EatCooldownMs)
                return StaminaGuardResult.CooldownActive;
            _firstZero ??= now;
            if (now - _firstZero.Value < DelayMs) return StaminaGuardResult.WaitingTriggerDelay;
            if (!canAct || _scenes?.IsExclusiveCaptureActive == true)
                return StaminaGuardResult.Deferred;

            // A patrol owns its lease across stops. Renew that lease, never release it here.
            // Otherwise acquire a short, distinct lease that only this guard may release.
            bool borrowed = string.Equals(_scenes?.ActiveTriggerSceneId, sceneId, StringComparison.OrdinalIgnoreCase);
            string lease = borrowed ? sceneId : TemporaryScene;
            if (_scenes is not null && !_scenes.TryAcquireTriggerLease(lease, 1500))
                return StaminaGuardResult.Deferred;
            bool entered = false;
            bool sent = false;
            try
            {
                entered = tryBegin?.Invoke() ?? true;
                var tap = tapOverride ?? _tap;
                if (!entered || ct.IsCancellationRequested || !Enabled || _scenes?.IsExclusiveCaptureActive == true ||
                    _clock() - now > ZeroDetectionGapResetMs ||
                    (_scenes is not null && !string.Equals(_scenes.ActiveTriggerSceneId, lease, StringComparison.OrdinalIgnoreCase)) ||
                    !tap(sample.Window)) return StaminaGuardResult.Deferred;
                sent = true;
                _lastAttempt = _clock();
                _firstZero = null;
                _logger.LogInformation("[StaminaGuard] Submitted Z for {Scene}, cooldown {Ms}ms", sceneId, EatCooldownMs);
                return StaminaGuardResult.EatSubmitted;
            }
            finally
            {
                try { if (entered) end?.Invoke(sent ? 400 : 0); }
                finally { if (!borrowed) _scenes?.ReleaseTriggerLease(TemporaryScene); }
            }
        }
    }

    private bool Tap(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _process.FindMainWindowHandle() != hwnd || AutomationFrameHelper.IsF12Pressed())
            return false;
        try { return AutomationInputHelper.TryTapKey(_process, _owner, "Z", holdMs: 50); }
        finally { HardwareInputSimulator.ReleaseOwnedKeys(_owner); }
    }

    private void ClearZero() => _firstZero = _lastZero = null;

    // Travel handoffs have no running perception loop. Never start a second worker.
    internal async Task WaitUntilReadyAsync(string sceneId, Func<Mat, bool> blocked, CancellationToken ct)
    {
        long deadline = _clock() + DelayMs + 15_000;
        while (Enabled)
        {
            ct.ThrowIfCancellationRequested();
            if (AutomationFrameHelper.IsF12Pressed() || !_process.IsGameForeground())
                throw new OperationCanceledException("Stamina recovery interrupted.", ct);
            if (_clock() >= deadline) throw new TimeoutException("等待力气恢复超时。");
            var hwnd = _process.FindMainWindowHandle();
            using (var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
            {
                if (frame is null || frame.Empty()) throw new InvalidOperationException("无法获取游戏画面，无法确认力气状态。");
                if (blocked(frame)) throw new InvalidOperationException("游戏正在加载或有弹窗遮挡，已中止补食。");
                var result = ProcessFrame(sceneId, hwnd, frame, true, ct);
                if (result == StaminaGuardResult.Ready) return;
                if (result == StaminaGuardResult.OutOfFoodAbort) throw new InvalidOperationException("没有可用食物，无法恢复力气。");
            }
            await Task.Delay(StaminaSampler.IntervalMs, ct).ConfigureAwait(false);
        }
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
