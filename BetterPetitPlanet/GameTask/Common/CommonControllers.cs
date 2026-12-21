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
    private long? _noFoodAt;
    private bool _restockPending;
    private long? _firstHealthy;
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
            SuspendConfirmation(recheckFood: true);
            return StaminaGuardResult.Ready;
        }
        var sample = Observe(hwnd, frame);
        if (sample.Observation.IsPouchEmptyIcon || sample.Observation.IsNoFoodToast)
        {
            var scene = SceneStateDetector.Detect(frame, new ToolWheelResult());
            if (scene.State != GameSceneState.WorldPlayable)
                return SuspendConfirmation(scene.State != GameSceneState.Unknown);
        }
        return Evaluate(sceneId, sample, canAct, ct);
    }

    internal StaminaGuardResult Evaluate(string sceneId, StaminaSample sample, bool canAct, CancellationToken ct,
        Func<bool>? tryBegin = null, Action<int>? end = null, Func<IntPtr, bool>? tapOverride = null,
        int? maxTriggerDelayMs = null)
    {
        lock (_sync)
        {
            var now = sample.TickMs;
            long age = _clock() - now;
            if (ct.IsCancellationRequested || age < 0 || age > ZeroDetectionGapResetMs ||
                now < _lastSampleTick)
                return StaminaGuardResult.Deferred;
            _lastSampleTick = now;
            if (_window != sample.Window || !Enabled)
            {
                ClearZero();
                if (_window != sample.Window)
                {
                    _lastAttempt = _noFoodAt = null;
                    _restockPending = false;
                }
                if (!Enabled) _restockPending = _noFoodAt.HasValue;
                _window = sample.Window;
                if (!Enabled) return StaminaGuardResult.Ready;
            }
            var observation = sample.Observation;
            if (observation.IsNoFoodToast)
            {
                ClearZero();
                _restockPending = false;
                if (_noFoodAt is null)
                {
                    _logger.LogWarning("[StaminaGuard] No food available (score={Score:P0})", observation.NoFoodMatchScore);
                }
                _noFoodAt = now;
                return StaminaGuardResult.OutOfFoodAbort;
            }

            // Missing frames and elapsed time never prove a restock. A restart or explicit
            // scene transition permits a recheck on a fresh, unobstructed world sample.
            if (_noFoodAt is long empty)
            {
                if (now <= empty || observation.HasTopDarkToast) return StaminaGuardResult.OutOfFoodAbort;
                if (!_restockPending)
                {
                    if (observation.IsPouchEmptyIcon) _firstHealthy = null;
                    else _firstHealthy ??= now;
                    if (_firstHealthy is null || now - _firstHealthy.Value < StaminaSampler.IntervalMs)
                        return StaminaGuardResult.OutOfFoodAbort;
                }
                _noFoodAt = null;
                _restockPending = false;
                ClearZero();
            }
            if (_lastZero is long last && now - last > ZeroDetectionGapResetMs) ClearZero();
            if (!observation.IsPouchEmptyIcon)
            {
                if (_lastZero is null) return StaminaGuardResult.Ready;
                _firstHealthy ??= now;
                if (now - _firstHealthy < StaminaSampler.IntervalMs) return StaminaGuardResult.WaitingTriggerDelay;
                ClearZero();
                return StaminaGuardResult.Ready;
            }

            _firstHealthy = null;
            _lastZero = now;
            if (_lastAttempt is long attempt && now - attempt < EatCooldownMs)
                return StaminaGuardResult.CooldownActive;
            _firstZero ??= now;
            if (now - _firstZero.Value < Math.Min(DelayMs, maxTriggerDelayMs ?? int.MaxValue)) return StaminaGuardResult.WaitingTriggerDelay;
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

    internal StaminaGuardResult SuspendConfirmation(bool recheckFood = false)
    {
        lock (_sync)
        {
            ClearZero();
            if (recheckFood && _noFoodAt.HasValue) _restockPending = true;
        }
        return StaminaGuardResult.Deferred;
    }

    private void ClearZero() => _firstZero = _lastZero = _firstHealthy = null;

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
        if (target is FishingToolType.Unknown or FishingToolType.Empty) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0 && ct.WaitHandle.WaitOne(180)) return false;
            if (!SafeToAct(hwnd, ct)) return false;
            if (TrySwitch(hwnd, pipeline, target, ct, out bool retry)) return true;
            if (!retry) return false;
        }
        return false;
    }

    private bool SafeToAct(IntPtr hwnd, CancellationToken ct) => !ct.IsCancellationRequested &&
        !AutomationFrameHelper.IsF12Pressed() && _processDetector.IsGameForeground() &&
        _processDetector.FindMainWindowHandleCached() == hwnd;

    private bool TrySwitch(IntPtr hwnd, CommonPerceptionPipeline pipeline, FishingToolType target,
        CancellationToken ct, out bool retry)
    {
        retry = false;

        using (Mat? preFrame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
        {
            if (preFrame is null || preFrame.Empty())
                return false;
            var wheel = pipeline.WheelDetector.Detect(preFrame, matchSlots: false);
            var tool = pipeline.ToolDetector.Detect(preFrame);
            if (!tool.TabVisible || SceneStateDetector.Detect(preFrame, wheel).State != GameSceneState.WorldPlayable)
                return false;
            if (tool.Tool == target) return true;
        }

        _logger.LogInformation("[ToolWheel] 开始通过 Tab 轮盘动态切换工具 -> {Target}", target);
        bool aimed = false;
        bool sawWheel = false;

        if (!SafeToAct(hwnd, ct) || !AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "Tab"))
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

                var wheel = pipeline.WheelDetector.Detect(frame, matchSlots: true);
                if (!wheel.IsOpen)
                {
                    if (!sawWheel) continue;
                    retry = true;
                    break;
                }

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
                if (!SafeToAct(hwnd, ct)) return false;
                AutomationFrameHelper.SetCursorNormalized(rect, nx, ny);
                if (ct.WaitHandle.WaitOne(55) || !SafeToAct(hwnd, ct)) return false;
                var cursor = System.Windows.Forms.Cursor.Position;
                aimed = Math.Abs(cursor.X - rect.Left - nx * rect.Width) <= 6 &&
                        Math.Abs(cursor.Y - rect.Top - ny * rect.Height) <= 6;
                retry = !aimed;
                break;
            }

            if (!aimed && sawWheel && SafeToAct(hwnd, ct))
            {
                using var check = AutomationFrameHelper.CaptureClientFrame(hwnd, out var bounds);
                if (check is not null && pipeline.WheelDetector.Detect(check, matchSlots: false).IsOpen && SafeToAct(hwnd, ct))
                    AutomationFrameHelper.SetCursorNormalized(bounds, 0.5, 0.5);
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
            if (!SafeToAct(hwnd, ct)) return false;
            var tool = pipeline.ToolDetector.Detect(frame);
            if (tool.TabVisible && tool.Tool == target &&
                SceneStateDetector.Detect(frame, pipeline.WheelDetector.Detect(frame, matchSlots: false)).State == GameSceneState.WorldPlayable)
            {
                _logger.LogInformation("[ToolWheel] 工具切换验证通过: {Target} (耗时 {Ms}ms)", target, verifySw.ElapsedMilliseconds);
                return true;
            }
        }

        retry = true;
        _logger.LogWarning("[ToolWheel] 释放 Tab 后未能确认切换至 {Target}", target);
        return false;
    }
}
