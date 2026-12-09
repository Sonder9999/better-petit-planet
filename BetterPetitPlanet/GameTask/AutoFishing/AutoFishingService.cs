using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing.Algorithms;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Common.Yolo;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Live auto-fishing assistant service (Part 1: Rod detection + Auto-Equip + Bite Hook + Normal/Fast Reeling).
/// Runs a guarded background capture/perception loop with dynamic 33ms/8ms polling and guaranteed input release.
/// </summary>
public sealed class AutoFishingService : IAutoFishingService, IAutoFishingPatrolService, IDisposable
{
    private const int VkF12 = 0x7B;
    private const int PatrolTickIntervalMs = 120;

    private readonly IConfigService _configService;
    private readonly GameProcessDetector _processDetector;
    private readonly YoloModelManager _yoloModels;
    private readonly ILogger<AutoFishingService> _logger;
    private readonly AutomationSceneCoordinator? _sceneCoordinator;
    private readonly InputOwner _inputOwner = new("AutoFishing");
    private readonly FishingCatchSessionTracker _catchTracker = new();
    private readonly HashSet<string> _heldPatrolKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Task _completion = Task.CompletedTask;
    private int _closing;
    private bool _exclusiveCaptureEngaged;

    private volatile bool _isRunning;
    private volatile bool _showRoiOverlay = true;
    private volatile bool _mouseLeftHeld;
    private string _statusText = "就绪 · 装备鱼竿后自动抛竿、监测咬钩并控线收杆（F12 急停）";
    private string _stateMachineStage = "待机";
    private string _tensionStatusText = "未进入收杆";
    private string _detectedToolText = "未检测";
    private string _shadowStatusText = "未检测到鱼影";
    private int _caughtCount;
    private int _goldenShadowCount;
    private bool _lastFrameHadGolden;
    private double _avgFrameLatencyMs;
    private VisionPreviewSnapshot _previewSnapshot;
    private Mat? _lastFrameClone;

    private string _fishingMode;
    private string _targetShadowFilter;
    private bool _redLineTapControlEnabled;
    private bool _landMaskStuckGuardEnabled;
    private bool _staminaGuardEnabled;
    private bool _autoCastEnabled;
    private bool _autoHookOnBiteEnabled;
    private bool _enableLineRegionLock;
    private bool _enableShadowDetection;
    private FishingPatrolMode _patrolMode = FishingPatrolMode.FixedSpot;
    private FishingPatrolDirection _patrolDirection = FishingPatrolDirection.Auto;
    private string _patrolStatusText = "定点模式";

    public BetaModuleDescriptor Descriptor { get; } = new(
        "auto-fishing",
        "自动钓鱼",
        "Beta · 日常自动化",
        "已接入 · 自动抛竿与收杆",
        "BetterPetitPlanet.GameTask.AutoFishing",
        true);

    public bool IsRunning => _isRunning;
    public string StatusText => Volatile.Read(ref _statusText);
    public Task Completion => Volatile.Read(ref _completion);

    public event EventHandler? StateChanged;

    public AutoFishingService(
        IConfigService configService,
        GameProcessDetector processDetector,
        YoloModelManager yoloModels,
        ILogger<AutoFishingService> logger,
        AutomationSceneCoordinator? sceneCoordinator = null)
    {
        _configService = configService;
        _processDetector = processDetector;
        _yoloModels = yoloModels;
        _logger = logger;
        _sceneCoordinator = sceneCoordinator;
        _sceneCoordinator?.RegisterScene(Descriptor.ModuleId, this);

        var cfg = _configService.Config.AutoFishing;
        var initialAlgo = FishingReelAlgorithmRegistry.ParseConfigKey(cfg.ReelMode);
        var initialDesc = FishingReelAlgorithmRegistry.GetDescriptor(initialAlgo);
        _fishingMode = initialDesc.DisplayName;
        if (!string.Equals(cfg.ReelMode, initialDesc.ConfigKey, StringComparison.Ordinal))
        {
            cfg.ReelMode = initialDesc.ConfigKey;
            _configService.Save();
        }
        _targetShadowFilter = cfg.ShadowFilter;
        _redLineTapControlEnabled = true;
        if (cfg.AutoEquipRodEnabled)
        {
            cfg.AutoEquipRodEnabled = false;
            _configService.Save();
        }
        _autoCastEnabled = cfg.AutoCastEnabled;
        _autoHookOnBiteEnabled = cfg.AutoHookOnBiteEnabled;
        _enableLineRegionLock = cfg.EnableLineRegionLock;
        _enableShadowDetection = cfg.EnableShadowDetection;
        _landMaskStuckGuardEnabled = false;
        _staminaGuardEnabled = false;

        _previewSnapshot = BuildIdlePreview();
    }

    public string FishingMode
    {
        get => _fishingMode;
        set
        {
            var algo = FishingReelAlgorithmRegistry.ParseDisplayName(value);
            var desc = FishingReelAlgorithmRegistry.GetDescriptor(algo);
            if (_fishingMode == desc.DisplayName) return;
            _fishingMode = desc.DisplayName;
            _configService.Config.AutoFishing.ReelMode = desc.ConfigKey;
            _configService.Save();
            if (_isRunning)
                _statusText = $"运行中 · {_fishingMode} · 按 F12 急停";
            NotifyStateChanged();
        }
    }

    public string TargetShadowFilter
    {
        get => _targetShadowFilter;
        set
        {
            if (_targetShadowFilter == value) return;
            _targetShadowFilter = value;
            _configService.Config.AutoFishing.ShadowFilter = value;
            _configService.Save();
            NotifyStateChanged();
        }
    }

    public bool RedLineTapControlEnabled
    {
        get => _redLineTapControlEnabled;
        set
        {
            if (_redLineTapControlEnabled == value) return;
            _redLineTapControlEnabled = value;
            NotifyStateChanged();
        }
    }

    public bool AutoEquipRodEnabled
    {
        get => false;
        set
        {
            if (_configService.Config.AutoFishing.AutoEquipRodEnabled)
            {
                _configService.Config.AutoFishing.AutoEquipRodEnabled = false;
                _configService.Save();
            }
        }
    }

    public bool AutoCastEnabled
    {
        get => _autoCastEnabled;
        set
        {
            if (_autoCastEnabled == value) return;
            _autoCastEnabled = value;
            _configService.Config.AutoFishing.AutoCastEnabled = value;
            _configService.Save();
            NotifyStateChanged();
        }
    }

    public bool AutoHookOnBiteEnabled
    {
        get => _autoHookOnBiteEnabled;
        set
        {
            if (_autoHookOnBiteEnabled == value) return;
            _autoHookOnBiteEnabled = value;
            _configService.Config.AutoFishing.AutoHookOnBiteEnabled = value;
            _configService.Save();
            NotifyStateChanged();
        }
    }

    public bool EnableLineRegionLock
    {
        get => _enableLineRegionLock;
        set
        {
            if (_enableLineRegionLock == value) return;
            _enableLineRegionLock = value;
            _configService.Config.AutoFishing.EnableLineRegionLock = value;
            _configService.Save();
            NotifyStateChanged();
        }
    }

    public bool EnableShadowDetection
    {
        get => _enableShadowDetection;
        set
        {
            if (_enableShadowDetection == value) return;
            _enableShadowDetection = value;
            _configService.Config.AutoFishing.EnableShadowDetection = value;
            _configService.Save();
            NotifyStateChanged();
        }
    }

    public bool LandMaskStuckGuardEnabled
    {
        get => _landMaskStuckGuardEnabled;
        set { _landMaskStuckGuardEnabled = value; NotifyStateChanged(); }
    }

    public bool StaminaGuardEnabled
    {
        get => _staminaGuardEnabled;
        set { _staminaGuardEnabled = value; NotifyStateChanged(); }
    }

    public bool ShowRoiOverlay
    {
        get => _showRoiOverlay;
        set { _showRoiOverlay = value; NotifyStateChanged(); }
    }

    public FishingPatrolMode PatrolMode
    {
        get => _patrolMode;
        set
        {
            if (_patrolMode == value) return;
            _patrolMode = value;
            _patrolStatusText = FormatPatrolIdleStatus(value);
            NotifyStateChanged();
        }
    }

    public FishingPatrolDirection PatrolDirection
    {
        get => _patrolDirection;
        set
        {
            if (_patrolDirection == value) return;
            _patrolDirection = value;
            NotifyStateChanged();
        }
    }

    public string PatrolStatusText => Volatile.Read(ref _patrolStatusText);
    public string CatchStatsSummaryText => _catchTracker.SummaryText;
    public FishingCatchStats CatchStats => _catchTracker.Snapshot;

    public string StateMachineStage => Volatile.Read(ref _stateMachineStage);
    public string TensionStatusText => Volatile.Read(ref _tensionStatusText);
    public string DetectedToolText => Volatile.Read(ref _detectedToolText);
    public string ShadowStatusText => Volatile.Read(ref _shadowStatusText);
    public int CaughtCount => Volatile.Read(ref _caughtCount);
    public int GoldenShadowCount => Volatile.Read(ref _goldenShadowCount);
    public double AvgFrameLatencyMs => Volatile.Read(ref _avgFrameLatencyMs);

    public VisionPreviewSnapshot GetPreviewSnapshot()
    {
        lock (_stateLock)
            return _previewSnapshot;
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "程序正在退出，无法启动自动钓鱼。";

        if (_isRunning)
            return StatusText;

        if (_sceneCoordinator is not null)
        {
            var (ok, error) = await _sceneCoordinator.PrepareSceneStartAsync(Descriptor.ModuleId, this, cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                _statusText = error;
                NotifyStateChanged();
                return _statusText;
            }
        }

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isRunning)
                return StatusText;

            _cts = new CancellationTokenSource();
            _isRunning = true;
            _caughtCount = 0;
            _goldenShadowCount = 0;
            _catchTracker.Reset();
            _patrolStatusText = FormatPatrolIdleStatus(_patrolMode);
            _statusText = $"运行中 · {_fishingMode} · 按 F12 急停";
            _stateMachineStage = "监测鱼竿与咬钩";
            NotifyStateChanged();

            var token = _cts.Token;
            _loopTask = Task.Run(() => RunLoop(token), CancellationToken.None);
            _completion = _loopTask;
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_isRunning && _loopTask is null)
            {
                _statusText = "已停止 · 自动钓鱼待机中";
                NotifyStateChanged();
                return _statusText;
            }

            _cts?.Cancel();
            if (_loopTask is { } task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
                catch { /* best effort */ }
            }

            ReleaseAllPatrolKeys();
            ReleaseLeftMouseSafe();
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
            _isRunning = false;
            _stateMachineStage = "已停止";
            _tensionStatusText = "未进入收杆";
            _statusText = "已停止 · 已安全释放所有键鼠输入";
            NotifyStateChanged();
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
            _sceneCoordinator?.NotifySceneStopped(Descriptor.ModuleId);
        }
    }

    public void RequestStop(long deadlineMs)
    {
        Interlocked.Exchange(ref _closing, 1);
        _cts?.Cancel();
        ReleaseExclusiveCapture();
        ReleaseAllPatrolKeys();
        ReleaseLeftMouseSafe();
        HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
    }

    public Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "data", "snapshots");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"fishing_{DateTime.Now:yyyyMMdd_HHmmss}.png");

            Mat? frameToSave = null;
            lock (_stateLock)
            {
                if (_lastFrameClone is not null && !_lastFrameClone.Empty())
                    frameToSave = _lastFrameClone.Clone();
            }

            if (frameToSave is null)
            {
                IntPtr hwnd = _processDetector.FindMainWindowHandle();
                if (hwnd == IntPtr.Zero)
                    return Task.FromResult("未检测到《星布谷地》游戏窗口，无法截图留档。");
                frameToSave = CaptureClientFrame(hwnd, out _);
            }

            if (frameToSave is null || frameToSave.Empty())
                return Task.FromResult("游戏画面捕获失败（窗口可能已最小化）。");

            using (frameToSave)
            {
                Cv2.ImEncode(".png", frameToSave, out byte[] bytes);
                File.WriteAllBytes(file, bytes);
            }

            return Task.FromResult($"已保存钓鱼画面快照：{file}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存钓鱼快照失败");
            return Task.FromResult($"截图失败：{ex.Message}");
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        try
        {
            using var pipeline = new FishingPerceptionPipeline(
                enableLineRegionLock: _enableLineRegionLock,
                yoloModels: _yoloModels);
            using var inputMonitor = new PlayerInputActivityMonitor();
            using var coastlinePatrol = new CoastlinePatrolController(_patrolDirection);
            var whiteLinePatrol = new WhiteLinePatrolController(_patrolDirection);
            var engine = new FishingReelAssistEngine(BuildCurrentOptions());

            var clock = Stopwatch.StartNew();
            int pollIntervalMs = 33;
            double emaLatency = 0.0;
            long lastUiNotifyMs = 0;
            long lastPatrolTickMs = 0;
            bool needsTopDownRestore = false;
            bool whiteLineTimedOut = false;
            FishingAssistStage lastLoggedStage = engine.Stage;

            _logger.LogInformation(
                "[AutoFishing] 启动自动钓鱼循环 | Mode={Mode} Patrol={Patrol}({Dir}) AutoCast={AutoCast} AutoHook={AutoHook} Shadow={Shadow} InputHook={InputHook}",
                _fishingMode, _patrolMode, _patrolDirection, _autoCastEnabled, _autoHookOnBiteEnabled, _enableShadowDetection, inputMonitor.IsHookActive);

            while (!ct.IsCancellationRequested)
            {
                // Global F12 emergency stop check
                if ((GetAsyncKeyState(VkF12) & 0x8000) != 0)
                {
                    _logger.LogInformation("自动钓鱼检测到 F12 急停热键");
                    _statusText = "已急停 (F12) · 已安全释放键鼠";
                    break;
                }

                IntPtr hwnd = _processDetector.FindMainWindowHandle();
                bool isFg = hwnd != IntPtr.Zero && _processDetector.IsGameForeground();

                if (!isFg)
                {
                    ReleaseExclusiveCapture();
                    ReleaseAllPatrolKeys();
                    _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
                    if (_mouseLeftHeld)
                        ReleaseLeftMouseSafe();
                    var resetCmds = engine.Reset();
                    foreach (var c in resetCmds)
                    {
                        if (c is FishingSetIntervalCommand si) pollIntervalMs = si.IntervalMs;
                    }
                    pipeline.ResetRound();
                    coastlinePatrol.Reset();
                    whiteLinePatrol.Reset();

                    if (clock.ElapsedMilliseconds - lastUiNotifyMs >= 250)
                    {
                        _stateMachineStage = hwnd == IntPtr.Zero ? "等待游戏启动" : "游戏未在前台 (已暂停输入)";
                        _tensionStatusText = "前台守护暂停";
                        if (_patrolMode != FishingPatrolMode.FixedSpot)
                            _patrolStatusText = "非前台 · 巡逻仅前台生效，已暂停";
                        lastUiNotifyMs = clock.ElapsedMilliseconds;
                        NotifyStateChanged();
                    }

                    Thread.Sleep(120);
                    continue;
                }

                var currentOpts = BuildCurrentOptions();
                engine.Options = currentOpts;
                coastlinePatrol.Direction = _patrolDirection;
                whiteLinePatrol.Direction = _patrolDirection;
                pipeline.ShadowDetector.PreferGolden = _targetShadowFilter != "五条小鱼群优先";
                pipeline.PreferFiveSchool = _targetShadowFilter == "五条小鱼群优先";

                long frameStartMs = clock.ElapsedMilliseconds;
                using Mat? frame = CaptureClientFrame(hwnd, out var clientRect);
                if (frame is null || frame.Empty())
                {
                    Thread.Sleep(50);
                    continue;
                }

                bool manualBusy = inputMonitor.IsManualControlBusy(currentOpts.ManualMoveSettleMs, currentOpts.ManualMouseSettleMs);
                bool manualMoveHeld = inputMonitor.IsMovementKeyHeldNow();
                bool blockedByOtherScene = _sceneCoordinator?.IsBlockedByOtherTrigger(Descriptor.ModuleId) == true;

                var obs = pipeline.Analyze(
                    frame,
                    frameStartMs,
                    detectShadow: _enableShadowDetection || _autoCastEnabled || _patrolMode != FishingPatrolMode.FixedSpot,
                    detectAimRing: engine.Stage is FishingAssistStage.Aiming or FishingAssistStage.Cancelling) with
                {
                    IsManualInputBusy = manualBusy || blockedByOtherScene,
                    IsManualMoveHeld = manualMoveHeld
                };
                var cmds = engine.Step(obs);

                // Observe collectible popups & auto-skip new-compendium / radiant celebration dialogue bubbles
                _catchTracker.ObservePopup(frame, frameStartMs, ct);

                // 提竿 / 收线属于毫秒级关键阶段：先置位独占采集闸门再执行键鼠指令，
                // 让赶海 / 捉虫等后台循环在下一轮开头直接跳过 GDI 截图与视觉推理。
                UpdateExclusiveCapture(engine.Stage);

                bool hasActionCmd = cmds.Any(c => c is not FishingSetIntervalCommand);
                bool canExecuteAction = true;
                if (engine.Stage != FishingAssistStage.Idle || hasActionCmd || _patrolMode != FishingPatrolMode.FixedSpot)
                {
                    canExecuteAction = _sceneCoordinator is null ||
                        _sceneCoordinator.TryAcquireTriggerLease(Descriptor.ModuleId, ttlMs: 1200);
                }
                else
                {
                    _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
                }

                if (engine.Stage != lastLoggedStage)
                {
                    if (lastLoggedStage == FishingAssistStage.Settling &&
                        engine.Stage == FishingAssistStage.Idle &&
                        _patrolMode != FishingPatrolMode.FixedSpot)
                    {
                        needsTopDownRestore = true;
                    }
                    _logger.LogInformation(
                        "[AutoFishing] 阶段切换: {From} -> {To} | Tool={Tool}(Tab={Tab},ActionUi={ActionUi}) Shadows={Shadows} AimRing={AimRing} ManualBusy={ManualBusy} Bite={Bite} Tension={Tension}",
                        lastLoggedStage,
                        engine.Stage,
                        obs.CurrentTool.Tool,
                        obs.CurrentTool.TabVisible,
                        obs.CurrentTool.HasFishingActionUi,
                        obs.SafeShadow.SafeCandidates.Count,
                        obs.AimRing.State,
                        obs.IsManualInputBusy,
                        obs.Bite.IsBiting,
                        obs.Tension.Level);
                    lastLoggedStage = engine.Stage;
                }

                if (canExecuteAction &&
                    _catchTracker.ShouldSkipCelebrationBubble(frame, engine.Stage, obs.CurrentTool, obs.Tension, frameStartMs))
                {
                    ExecuteActionCommand(new FishingKeyTapCommand("Space", 45), clientRect);
                }

                foreach (var cmd in cmds)
                {
                    if (cmd is FishingSetIntervalCommand si)
                    {
                        pollIntervalMs = Math.Clamp(si.IntervalMs, 8, 100);
                    }
                    else if (canExecuteAction)
                    {
                        ExecuteActionCommand(cmd, clientRect);
                    }
                }

                // Foreground-only patrol movement when Idle with FishingRod equipped and no sighting pause
                if (_patrolMode == FishingPatrolMode.FixedSpot || engine.Stage != FishingAssistStage.Idle)
                {
                    ReleaseAllPatrolKeys();
                    if (_patrolMode == FishingPatrolMode.FixedSpot)
                        whiteLineTimedOut = false;
                }
                else if (obs.CurrentTool.Tool == FishingToolType.FishingRod &&
                         obs.CurrentTool.TabVisible &&
                         !obs.IsManualInputBusy &&
                         !engine.ShouldPausePatrol &&
                         canExecuteAction &&
                         !whiteLineTimedOut)
                {
                    if (needsTopDownRestore)
                    {
                        SendRelativeMouseSmooth(0, 160);
                        needsTopDownRestore = false;
                    }

                    if ((frameStartMs - lastPatrolTickMs) >= PatrolTickIntervalMs)
                    {
                        lastPatrolTickMs = frameStartMs;
                        if (_patrolMode == FishingPatrolMode.CoastlinePatrol)
                        {
                            var decision = coastlinePatrol.Step(frame, frameStartMs);
                            SyncPatrolKeys(decision.MoveKeys);
                            if (decision.YawDeltaPx != 0)
                                SendRelativeMouseSmooth(decision.YawDeltaPx, 0);
                            _patrolStatusText = decision.StatusText;
                        }
                        else if (_patrolMode == FishingPatrolMode.WhiteLinePatrol)
                        {
                            var decision = whiteLinePatrol.Step(frame, frameStartMs);
                            if (decision.Action == PatrolMoveAction.SafeStopTimeout)
                            {
                                ReleaseAllPatrolKeys();
                                whiteLineTimedOut = true;
                                _patrolStatusText = decision.StatusText;
                                _statusText = decision.StatusText;
                            }
                            else
                            {
                                SyncPatrolKeys(decision.MoveKeys);
                                if (decision.YawDeltaPx != 0)
                                    SendRelativeMouseSmooth(decision.YawDeltaPx, 0);
                                _patrolStatusText = decision.StatusText;
                            }
                        }
                    }
                }
                else
                {
                    ReleaseAllPatrolKeys();
                    if (engine.ShouldPausePatrol)
                        _patrolStatusText = "发现鱼影 · 暂停巡逻瞄准";
                }

                double frameMs = clock.ElapsedMilliseconds - frameStartMs;
                emaLatency = emaLatency <= 0.01 ? frameMs : (emaLatency * 0.85 + frameMs * 0.15);

                if (clock.ElapsedMilliseconds - lastUiNotifyMs >= 100)
                {
                    UpdateLiveTelemetry(frame, obs, engine, emaLatency, pollIntervalMs);
                    lastUiNotifyMs = clock.ElapsedMilliseconds;
                    NotifyStateChanged();
                }

                int sleepMs = Math.Max(1, pollIntervalMs - (int)(clock.ElapsedMilliseconds - frameStartMs));
                Thread.Sleep(sleepMs);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "自动钓鱼运行循环异常");
            _statusText = $"运行异常：{ex.Message}";
        }
        finally
        {
            ReleaseExclusiveCapture();
            ReleaseAllPatrolKeys();
            _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
            ReleaseLeftMouseSafe();
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            _isRunning = false;
            NotifyStateChanged();
        }
    }

    private void SyncPatrolKeys(IReadOnlyList<string> desiredKeys)
    {
        var desired = new HashSet<string>(desiredKeys, StringComparer.OrdinalIgnoreCase);
        var toRelease = new List<string>();
        foreach (string held in _heldPatrolKeys)
        {
            if (!desired.Contains(held))
                toRelease.Add(held);
        }
        foreach (string key in toRelease)
        {
            SetPatrolKey(key, pressed: false);
        }
        foreach (string key in desired)
        {
            if (!_heldPatrolKeys.Contains(key))
                SetPatrolKey(key, pressed: true);
        }
    }

    private void ReleaseAllPatrolKeys()
    {
        if (_heldPatrolKeys.Count == 0)
            return;
        foreach (string key in _heldPatrolKeys.ToArray())
            SetPatrolKey(key, pressed: false);
    }

    private void SetPatrolKey(string keyName, bool pressed)
    {
        ushort sc = HardwareInputSimulator.GetScancode(keyName);
        ushort vk = HardwareInputSimulator.GetVirtualKey(keyName);
        if (sc == 0 && vk == 0)
            return;
        if (pressed)
        {
            if (_processDetector.IsGameForeground() &&
                HardwareInputSimulator.SendKey(_inputOwner, sc, vk, isKeyUp: false))
            {
                _heldPatrolKeys.Add(keyName);
            }
        }
        else
        {
            HardwareInputSimulator.SendKey(_inputOwner, sc, vk, isKeyUp: true);
            _heldPatrolKeys.Remove(keyName);
        }
    }

    private static string FormatPatrolIdleStatus(FishingPatrolMode mode) => mode switch
    {
        FishingPatrolMode.CoastlinePatrol => "海岸巡逻 · 就绪 (仅前台)",
        FishingPatrolMode.WhiteLinePatrol => "白线巡线 · 就绪 (仅前台)",
        _ => "定点模式"
    };

    private void UpdateExclusiveCapture(FishingAssistStage stage)
    {
        bool critical = stage is FishingAssistStage.Hooking or FishingAssistStage.Reeling;
        if (critical == _exclusiveCaptureEngaged)
            return;

        _exclusiveCaptureEngaged = critical;
        _sceneCoordinator?.SetExclusiveCapture(Descriptor.ModuleId, critical);
    }

    private void ReleaseExclusiveCapture()
    {
        _exclusiveCaptureEngaged = false;
        _sceneCoordinator?.SetExclusiveCapture(Descriptor.ModuleId, false);
    }

    private FishingControlOptions BuildCurrentOptions() => new()
    {
        Algorithm = FishingReelAlgorithmRegistry.ParseDisplayName(_fishingMode),
        AutoEquipRodEnabled = false,
        AutoCastEnabled = _autoCastEnabled,
        AutoHookOnBiteEnabled = _autoHookOnBiteEnabled,
        EnableLineRegionLock = _enableLineRegionLock,
        UseTimeBasedSighting = true,
        PatrolMode = _patrolMode,
        PatrolDirection = _patrolDirection
    };

    private void UpdateLiveTelemetry(
        Mat frame,
        FishingFrameObservation obs,
        FishingReelAssistEngine engine,
        double latencyMs,
        int intervalMs)
    {
        _avgFrameLatencyMs = latencyMs;
        _caughtCount = engine.CompletedRounds;
        _detectedToolText = FormatToolName(obs.CurrentTool);
        _stateMachineStage = (engine.Stage == FishingAssistStage.Idle && obs.IsManualInputBusy && _autoCastEnabled)
            ? "待机 · 玩家操作中已让权"
            : FormatStage(engine.Stage);
        _tensionStatusText = FormatTensionStatus(obs.Tension, engine);

        var shadow = obs.SafeShadow;
        bool hasGoldenNow = shadow.ShadowType == ShadowType.GoldenShadow;
        if (hasGoldenNow && !_lastFrameHadGolden)
            _goldenShadowCount++;
        _lastFrameHadGolden = hasGoldenNow;
        string backendTag = shadow.DetectorBackend.StartsWith("YOLO", StringComparison.Ordinal) ? "YOLO" : "CV";
        int extraFishingObjs = shadow.SafeYoloDetections.Count(d => d.ClassId >= 3);
        _shadowStatusText = !_enableShadowDetection
            ? "已关闭"
            : shadow.ShadowType switch
            {
                ShadowType.GoldenShadow => $"金色鱼影 ({backendTag} · {shadow.SafeCandidates.Count})",
                ShadowType.FiveFishSchool => $"五条鱼群 ({backendTag} · {shadow.SafeCandidates.Count})",
                ShadowType.SingleShadow => $"单鱼影 ({backendTag} · {shadow.SafeCandidates.Count})",
                _ => extraFishingObjs > 0
                    ? $"浮漂/落点 ({backendTag} · {extraFishingObjs})"
                    : $"未检测到鱼影 ({backendTag})"
            };

        var boxes = new List<VisionOverlayBox>();
        double w = Math.Max(1, obs.FrameWidth);
        double h = Math.Max(1, obs.FrameHeight);

        if (_enableShadowDetection && shadow.SafeYoloDetections.Count > 0)
        {
            int idx = 0;
            foreach (var det in shadow.SafeYoloDetections)
            {
                bool isFishClass = det.ClassId is 0 or 1 or 2;
                if (isFishClass && _targetShadowFilter == "仅金色鱼影" && det.ClassId != 2)
                    continue;
                idx++;
                boxes.Add(det.ToOverlayBox("yolo-fish", idx));
            }
        }
        else if (_enableShadowDetection && shadow.SafeCandidates.Count > 0)
        {
            int idx = 0;
            foreach (var cand in shadow.SafeCandidates.Take(3))
            {
                if (_targetShadowFilter == "仅金色鱼影" && cand.ShadowType != ShadowType.GoldenShadow)
                    continue;
                idx++;
                string color = cand.ShadowType switch
                {
                    ShadowType.GoldenShadow => "#FFB900",
                    ShadowType.FiveFishSchool => "#38BDF8",
                    _ => "#34D399"
                };
                string label = cand.ShadowType switch
                {
                    ShadowType.GoldenShadow => $"鱼影 #{idx} · 金色鱼影",
                    ShadowType.FiveFishSchool => $"鱼影 #{idx} · 五条鱼群",
                    _ => $"鱼影 #{idx} · 普通鱼影"
                };
                double bw = cand.ShadowType == ShadowType.FiveFishSchool ? 0.14 : 0.09;
                double bh = cand.ShadowType == ShadowType.FiveFishSchool ? 0.14 : 0.10;
                boxes.Add(new VisionOverlayBox(
                    $"shadow-{idx}",
                    label,
                    Math.Clamp(cand.Center.X / w - bw * 0.5, 0, 1.0 - bw),
                    Math.Clamp(cand.Center.Y / h - bh * 0.5, 0, 1.0 - bh),
                    bw,
                    bh,
                    color,
                    IsDashed: cand.ShadowType == ShadowType.SingleShadow));
            }
        }

        if (obs.AimRing.State != AimRingState.None &&
            obs.AimRing.RingBox.Width > 0 &&
            obs.AimRing.RingBox.Height > 0 &&
            !shadow.SafeYoloDetections.Any(d => d.ClassId is 4 or 5))
        {
            var rb = obs.AimRing.RingBox;
            bool isSolid = obs.AimRing.State == AimRingState.SolidLocked;
            bool isInvalid = obs.AimRing.State == AimRingState.InvalidTerrain;
            string ringLabel = isSolid
                ? "实线落点圈 · 可甩竿"
                : isInvalid
                    ? "红圈无效区 · 取消抛竿"
                    : "虚线落点圈 · 瞄准中";
            string ringColor = isSolid ? "#22C55E" : isInvalid ? "#EF4444" : "#F97316";
            boxes.Add(new VisionOverlayBox(
                "aim-ring",
                ringLabel,
                rb.X / w, rb.Y / h, rb.Width / w, rb.Height / h,
                ringColor,
                IsDashed: !isSolid && !isInvalid));
        }

        if (obs.Bite.HookBbox is { } hb)
        {
            boxes.Add(new VisionOverlayBox(
                "bite-hook",
                "咬钩 · 黄色鱼钩",
                hb.X / w, hb.Y / h, hb.Width / w, hb.Height / h,
                "#F59E0B"));
        }
        else if (obs.Bite.HasButtonYellowGlow)
        {
            var r = FishingBiteDetector.BiteButtonRoi;
            boxes.Add(new VisionOverlayBox(
                "bite-btn",
                "咬钩 · 右下角黄光",
                r.X1, r.Y1, r.X2 - r.X1, r.Y2 - r.Y1,
                "#F59E0B"));
        }

        if (obs.Tension.LockedRoi is { } lockRoi)
        {
            boxes.Add(new VisionOverlayBox(
                "tension-lock",
                "蓝框锁定 ROI",
                lockRoi.X / w, lockRoi.Y / h, lockRoi.Width / w, lockRoi.Height / h,
                "#38BDF8",
                IsDashed: true));
        }

        if (obs.Tension.PrimaryLine is { } line)
        {
            int lx = Math.Min(line.X1, line.X2);
            int ly = Math.Min(line.Y1, line.Y2);
            int lw = Math.Max(12, Math.Abs(line.X2 - line.X1));
            int lh = Math.Max(12, Math.Abs(line.Y2 - line.Y1));
            string color = obs.Tension.Level switch
            {
                TensionLevel.RedDanger => "#F43F5E",
                TensionLevel.YellowCaution => "#F59E0B",
                _ => "#34D399"
            };
            boxes.Add(new VisionOverlayBox(
                "tension-line",
                $"张力线 · {obs.Tension.Level}",
                lx / w, ly / h, lw / w, lh / h,
                color));
        }

        if (obs.ToolWheel.IsOpen)
        {
            var rodSlot = obs.ToolWheel.SafeSlots.FirstOrDefault(s => s.Tool == FishingToolType.FishingRod);
            if (rodSlot?.NormCenter is { } nc)
            {
                boxes.Add(new VisionOverlayBox(
                    "wheel-rod",
                    $"轮盘鱼竿 #{rodSlot.SlotIndex}",
                    Math.Clamp(nc.X - 0.03, 0, 0.94),
                    Math.Clamp(nc.Y - 0.05, 0, 0.90),
                    0.06, 0.10,
                    "#34D399"));
            }
        }

        string modeTag = _fishingMode;
        ImageSource? previewImage = CreateFrozenPreviewImage(frame);
        var snap = new VisionPreviewSnapshot(
            "实时视觉识别画框预览 (鱼竿与收杆)",
            $"LIVE · {obs.FrameWidth}×{obs.FrameHeight} · {latencyMs:0.0} ms · {intervalMs}ms 轮询 · {modeTag}{(_exclusiveCaptureEngaged ? " · 独占采集" : "")}",
            $"工具: {_detectedToolText} | 阶段: {_stateMachineStage} | 张力: {_tensionStatusText}",
            boxes,
            previewImage);

        lock (_stateLock)
        {
            _previewSnapshot = snap;
            _lastFrameClone?.Dispose();
            _lastFrameClone = frame.Clone();
        }
    }

    private static ImageSource? CreateFrozenPreviewImage(Mat bgrFrame)
    {
        if (bgrFrame.Empty() || bgrFrame.Channels() != 3)
            return null;

        const int maxPreviewWidth = 960;
        Mat src = bgrFrame;
        Mat? resized = null;
        try
        {
            if (bgrFrame.Width > maxPreviewWidth)
            {
                int targetH = Math.Max(1, (int)Math.Round(bgrFrame.Height * (maxPreviewWidth / (double)bgrFrame.Width)));
                resized = new Mat();
                Cv2.Resize(bgrFrame, resized, new OpenCvSharp.Size(maxPreviewWidth, targetH), 0, 0, InterpolationFlags.Linear);
                src = resized;
            }

            int stride = (int)src.Step();
            int bufferSize = stride * src.Height;
            var bmp = BitmapSource.Create(
                src.Width,
                src.Height,
                96,
                96,
                PixelFormats.Bgr24,
                null,
                src.Data,
                bufferSize,
                stride);
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private void ExecuteActionCommand(FishingActionCommand cmd, NativeClientRect clientRect)
    {
        if (!_processDetector.IsGameForeground())
        {
            ReleaseLeftMouseSafe();
            return;
        }

        switch (cmd)
        {
            case FishingMouseButtonCommand mb:
                SetLeftMouse(mb.Pressed);
                break;

            case FishingMouseClickCommand click:
                SetLeftMouse(true);
                Thread.Sleep(Math.Clamp(click.HoldMs, 20, 120));
                SetLeftMouse(false);
                break;

            case FishingMouseMoveNormalizedCommand move:
                int sx = clientRect.Left + (int)Math.Round(move.NormX * clientRect.Width);
                int sy = clientRect.Top + (int)Math.Round(move.NormY * clientRect.Height);
                SetCursorPos(sx, sy);
                break;

            case FishingMouseMoveRelativeCommand moveRel:
                SendRelativeMouseSmooth(moveRel.Dx, moveRel.Dy);
                break;

            case FishingKeyTapCommand key:
                ushort sc = HardwareInputSimulator.GetScancode(key.KeyName);
                ushort vk = HardwareInputSimulator.GetVirtualKey(key.KeyName);
                if (sc != 0 || vk != 0)
                {
                    if (HardwareInputSimulator.SendKey(_inputOwner, sc, vk, isKeyUp: false))
                    {
                        Thread.Sleep(Math.Clamp(key.HoldMs, 25, 150));
                        HardwareInputSimulator.SendKey(_inputOwner, sc, vk, isKeyUp: true);
                    }
                }
                break;

            case FishingKeyHoldCommand hold:
                SetPatrolKey(hold.KeyName, hold.Pressed);
                break;
        }
    }

    private void SendRelativeMouseSmooth(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        const int maxStepPx = 24;
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) / (double)maxStepPx));
        int accX = 0, accY = 0;

        for (int i = 1; i <= steps; i++)
        {
            if (!_processDetector.IsGameForeground() || (GetAsyncKeyState(VkF12) & 0x8000) != 0)
                return;

            int targetX = (int)Math.Round(dx * (i / (double)steps));
            int targetY = (int)Math.Round(dy * (i / (double)steps));
            int stepX = targetX - accX;
            int stepY = targetY - accY;
            accX = targetX;
            accY = targetY;

            if (stepX == 0 && stepY == 0) continue;

            var input = new User32.INPUT
            {
                type = User32.INPUTTYPE.INPUT_MOUSE,
                mi = new User32.MOUSEINPUT
                {
                    dx = stepX,
                    dy = stepY,
                    dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_MOVE,
                    dwExtraInfo = unchecked((IntPtr)(long)PlayerInputActivityMonitor.ProgramInputSignature.ToUInt64())
                }
            };
            User32.SendInput(1, new[] { input }, Marshal.SizeOf<User32.INPUT>());
            if (i < steps)
                Thread.Sleep(4);
        }
    }

    private void SetLeftMouse(bool pressed)
    {
        if (pressed == _mouseLeftHeld) return;
        if (pressed && !_processDetector.IsGameForeground()) return;

        var input = new User32.INPUT
        {
            type = User32.INPUTTYPE.INPUT_MOUSE,
            mi = new User32.MOUSEINPUT
            {
                dwFlags = pressed
                    ? User32.MOUSEEVENTF.MOUSEEVENTF_LEFTDOWN
                    : User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP,
                dwExtraInfo = unchecked((IntPtr)(long)PlayerInputActivityMonitor.ProgramInputSignature.ToUInt64())
            }
        };
        User32.SendInput(1, new[] { input }, Marshal.SizeOf<User32.INPUT>());
        _mouseLeftHeld = pressed;
    }

    private void ReleaseLeftMouseSafe()
    {
        if (!_mouseLeftHeld) return;
        try
        {
            var input = new User32.INPUT
            {
                type = User32.INPUTTYPE.INPUT_MOUSE,
                mi = new User32.MOUSEINPUT
                {
                    dwFlags = User32.MOUSEEVENTF.MOUSEEVENTF_LEFTUP,
                    dwExtraInfo = unchecked((IntPtr)(long)PlayerInputActivityMonitor.ProgramInputSignature.ToUInt64())
                }
            };
            User32.SendInput(1, new[] { input }, Marshal.SizeOf<User32.INPUT>());
        }
        catch { /* ignore */ }
        finally
        {
            _mouseLeftHeld = false;
        }
    }

    private static string FormatToolName(CurrentToolResult tool)
    {
        if (!tool.TabVisible)
        {
            if (CurrentToolDetector.IsNonFishingTool(tool.Tool))
            {
                string nonRodName = tool.Tool switch
                {
                    FishingToolType.BugNet => "捕虫网",
                    FishingToolType.BeachClamp => "赶海夹",
                    FishingToolType.Axe => "斧头",
                    FishingToolType.Hands => "空手",
                    FishingToolType.Empty => "空槽位",
                    _ => "非鱼竿工具"
                };
                return $"{nonRodName} (非钓鱼态 · 已拦截)";
            }
            return "抛竿/收杆中 (Tab 隐藏)";
        }
        return tool.Tool switch
        {
            FishingToolType.FishingRod => $"鱼竿 ({tool.Confidence:P0})",
            FishingToolType.BugNet => "捕虫网",
            FishingToolType.BeachClamp => "赶海夹",
            FishingToolType.Axe => "斧头",
            FishingToolType.Hands => "空手",
            FishingToolType.Empty => "空槽位",
            _ => "未装备鱼竿"
        };
    }

    private static string FormatStage(FishingAssistStage stage) => stage switch
    {
        FishingAssistStage.Idle => "待机 · 监测鱼竿",
        FishingAssistStage.EquippingRod => "Tab 轮盘自动切鱼竿",
        FishingAssistStage.Aiming => "蓄力瞄准 · 寻找实线落点圈",
        FishingAssistStage.Cancelling => "拖回陆地 · 取消抛竿",
        FishingAssistStage.Casting => "甩竿抛漂 · 等待入水",
        FishingAssistStage.WaitingBite => "浮漂入水 · 8ms 监测咬钩",
        FishingAssistStage.Hooking => "咬钩提竿",
        FishingAssistStage.Reeling => "大鱼拉扯 · 自动控线收杆",
        FishingAssistStage.Settling => "收杆结算",
        FishingAssistStage.Retracting => "目标超距 · 自动收竿",
        _ => "待机"
    };

    private static string FormatTensionStatus(TensionResult tension, FishingReelAssistEngine engine)
    {
        if (engine.Stage != FishingAssistStage.Reeling && !tension.IsReelIconPresent)
            return "未进入收杆";

        string levelLabel = tension.Level switch
        {
            TensionLevel.RedDanger => "红线危险",
            TensionLevel.YellowCaution => "黄线警戒",
            _ => "白线安全"
        };
        string phaseLabel = engine.TensionPhase switch
        {
            TensionPhase.StartupHold => "起手保护长按",
            TensionPhase.Holding => "持续长按",
            TensionPhase.RedPush => "红线跟拉",
            TensionPhase.YellowPreempt => "黄线预泄压",
            TensionPhase.PulseRelease => "点放泄压(松开)",
            TensionPhase.PulseTap => "点放收线(轻点)",
            _ => "待机"
        };
        string motionTag = tension.IsFishStalled ? $"停滞({tension.FishVel1080PerSec:0})" : $"拉近({tension.FishVel1080PerSec:0})";
        return $"{levelLabel} · {phaseLabel} · {motionTag}";
    }

    private VisionPreviewSnapshot BuildIdlePreview() => new(
        "实时视觉识别画框预览 (鱼竿与收杆)",
        $"就绪 · {_fishingMode} · 等待启动",
        "双通道咬钩检测：水面黄色鱼钩(主) + 右下角大黄光(副)；已集成 6 种收杆算法（支持实时切换）",
        Array.Empty<VisionOverlayBox>());

    private void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        RequestStop(Environment.TickCount64 + 500);
        lock (_stateLock)
        {
            _lastFrameClone?.Dispose();
            _lastFrameClone = null;
        }
        _lifecycleLock.Dispose();
    }

    private static Mat? CaptureClientFrame(IntPtr hwnd, out NativeClientRect clientRect)
    {
        clientRect = ReadClientRect(hwnd);
        if (clientRect.Width <= 0 || clientRect.Height <= 0)
            return null;

        using var bmp = new Bitmap(clientRect.Width, clientRect.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(
                clientRect.Left,
                clientRect.Top,
                0,
                0,
                new System.Drawing.Size(clientRect.Width, clientRect.Height),
                CopyPixelOperation.SourceCopy);
        }
        return BitmapConverter.ToMat(bmp);
    }

    private static NativeClientRect ReadClientRect(IntPtr hwnd)
    {
        if (!GetClientRect(hwnd, out var rc)) return default;
        var pt = new NativePoint { X = 0, Y = 0 };
        if (!ClientToScreen(hwnd, ref pt)) return default;
        return new NativeClientRect(pt.X, pt.Y, rc.Right - rc.Left, rc.Bottom - rc.Top);
    }

    private readonly record struct NativeClientRect(int Left, int Top, int Width, int Height);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
}
