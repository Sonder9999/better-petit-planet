using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Shared live runtime for semi-auto highlight-pin quick catch (BugCatching & Beachcombing).
/// Uses base L1 detectors (Tool, HighlightPin, Scene, Stamina, Sprint, Jump) with foreground hard guard,
/// F12 emergency stop, real-time VisionPreviewPanel frames + ROI boxes, and structured review logging.
/// Note: Sprint is detection-only (no automatic walk toggle).
/// </summary>
public abstract class HighlightQuickCatchServiceBase : IBetaModuleService, IVisionPreviewProvider, IDisposable
{
    private static readonly CommonPerceptionMask ActiveMask =
        CommonPerceptionMask.CurrentTool |
        CommonPerceptionMask.HighlightPin |
        CommonPerceptionMask.Scene |
        CommonPerceptionMask.Stamina |
        CommonPerceptionMask.Sprint |
        CommonPerceptionMask.Jump |
        CommonPerceptionMask.CollectiblePopup;

    private const int YieldSleepMs = 30;
    private const int YieldNotifyIntervalMs = 500;

    private readonly GameProcessDetector _processDetector;
    private readonly ILogger _logger;
    private readonly AutomationSceneCoordinator? _sceneCoordinator;
    private readonly InputOwner _inputOwner;
    private readonly StaminaGuardController _staminaGuard;
    private readonly ToolWheelSwitcher _wheelSwitcher;
    private readonly CollectibleTracker _collectibleTracker = new();
    private readonly HighlightPinType _expectedPin;
    private readonly FishingToolType _expectedTool;
    private readonly string _logTag;
    private readonly string _snapshotPrefix;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Task _completion = Task.CompletedTask;
    private int _closing;

    private volatile bool _isRunning;
    private volatile bool _showRoiOverlay = true;
    private volatile bool _autoSwitchTool;
    private volatile bool _autoEatFood = true;
    private int _triggerCount;
    private string _statusText;
    private VisionPreviewSnapshot _previewSnapshot;
    private Mat? _lastFrameClone;
    private IReadOnlyList<VisionOverlayBox> _lastBoxes = Array.Empty<VisionOverlayBox>();
    private string _lastStatusLine = "";

    public abstract BetaModuleDescriptor Descriptor { get; }
    public bool IsRunning => _isRunning;
    public string StatusText => Volatile.Read(ref _statusText);
    public Task Completion => Volatile.Read(ref _completion);
    protected int TriggerCount => Volatile.Read(ref _triggerCount);

    public bool ShowRoiOverlay
    {
        get => _showRoiOverlay;
        set { _showRoiOverlay = value; NotifyStateChanged(); }
    }

    protected bool AutoSwitchToolInternal
    {
        get => _autoSwitchTool;
        set { _autoSwitchTool = value; NotifyStateChanged(); }
    }

    public event EventHandler? StateChanged;

    protected HighlightQuickCatchServiceBase(
        GameProcessDetector processDetector,
        ILogger logger,
        string ownerName,
        string logTag,
        string snapshotPrefix,
        HighlightPinType expectedPin,
        FishingToolType expectedTool,
        string initialStatus,
        IConfigService? configService = null,
        AutomationSceneCoordinator? sceneCoordinator = null)
    {
        _processDetector = processDetector;
        _logger = logger;
        _sceneCoordinator = sceneCoordinator;
        _logTag = logTag;
        _snapshotPrefix = snapshotPrefix;
        _expectedPin = expectedPin;
        _expectedTool = expectedTool;
        _statusText = initialStatus;

        _inputOwner = new InputOwner(ownerName);
        _staminaGuard = new StaminaGuardController(
            processDetector,
            _inputOwner,
            logger,
            triggerDelayMsProvider: () => configService?.Config.General.AutoEatDelayMs ?? StaminaGuardController.DefaultTriggerDelayMs);
        _wheelSwitcher = new ToolWheelSwitcher(processDetector, _inputOwner, logger);
        _previewSnapshot = BuildIdlePreview();
        _sceneCoordinator?.RegisterScene(Descriptor.ModuleId, this);
    }

    protected abstract string PanelTitlePrefix { get; }
    protected abstract string IdleFooterNote { get; }

    public VisionPreviewSnapshot GetPreviewSnapshot()
    {
        lock (_stateLock)
            return _previewSnapshot;
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "程序正在退出，无法启动。";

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
            _triggerCount = 0;
            _staminaGuard.ResetCooldown();
            _statusText = $"运行中 · 等待{CommonPerceptionPipeline.FormatPinShort(_expectedPin)}高亮标（F12 急停）";
            _logger.LogInformation("[{Tag}] 启动半自动高亮标捕获 | TargetPin={Pin} TargetTool={Tool} AutoSwitch={AutoSwitch}",
                _logTag, _expectedPin, _expectedTool, _autoSwitchTool);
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
                _statusText = "已停止 · 待机中";
                NotifyStateChanged();
                return _statusText;
            }

            _cts?.Cancel();
            if (_loopTask is { } task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
                catch { /* best effort */ }
            }

            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
            _isRunning = false;
            _statusText = "已停止 · 已安全释放键鼠";
            _logger.LogInformation("[{Tag}] 已停止半自动高亮标捕获 (本次触发 {Count} 次)", _logTag, _triggerCount);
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
        HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
    }

    public Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Mat? frameToSave = null;
            IReadOnlyList<VisionOverlayBox> boxes;
            string statusLine;

            lock (_stateLock)
            {
                if (_lastFrameClone is not null && !_lastFrameClone.Empty())
                    frameToSave = _lastFrameClone.Clone();
                boxes = _lastBoxes;
                statusLine = _lastStatusLine;
            }

            if (frameToSave is null)
            {
                IntPtr hwnd = _processDetector.FindMainWindowHandle();
                if (hwnd == IntPtr.Zero)
                    return Task.FromResult("未检测到《星布谷地》游戏窗口，无法截图留档。");
                frameToSave = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            }

            if (frameToSave is null || frameToSave.Empty())
                return Task.FromResult("游戏画面捕获失败（窗口可能已最小化）。");

            using (frameToSave)
            {
                var (rawPath, annotatedPath) = AutomationFrameHelper.SaveReviewSnapshot(
                    frameToSave, _snapshotPrefix, boxes, statusLine);
                _logger.LogInformation("[{Tag}] 保存 Review 快照: raw={RawPath}, overlay={OverlayPath}", _logTag, rawPath, annotatedPath);
                return Task.FromResult($"已保存原图与画框快照：{System.IO.Path.GetFileName(annotatedPath)}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Tag}] 保存快照失败", _logTag);
            return Task.FromResult($"截图失败：{ex.Message}");
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        try
        {
            using var pipeline = new CommonPerceptionPipeline();
            _staminaGuard.ResetCooldown();
            _collectibleTracker.Reset();
            var engine = new HighlightQuickTriggerEngine(
                _expectedPin,
                _expectedTool,
                _autoSwitchTool ? ToolMismatchPolicy.AutoSwitch : ToolMismatchPolicy.MatchOnly);

            var sw = Stopwatch.StartNew();
            double emaMs = 0.0;
            long lastPreviewUpdateMs = -1000;
            long lastMismatchLogMs = -5000;
            long lastOutOfFoodLogMs = -10000;
            long lastYieldNotifyMs = -1000;
            string lastDecisionNote = "等待目标高亮标";

            while (!ct.IsCancellationRequested)
            {
                if (AutomationFrameHelper.IsF12Pressed())
                {
                    _logger.LogInformation("[{Tag}] 检测到 F12 急停热键", _logTag);
                    _statusText = "已急停 (F12) · 已安全释放键鼠";
                    break;
                }

                // 独占采集让出（吸收自 PR #18）：自动钓鱼提竿/收线期间完全跳过 GDI 截图与视觉推理，
                // 避免与钓鱼 8ms 控线循环争抢截图与 CPU 资源。
                if (_sceneCoordinator?.IsYieldRequiredForExclusiveCapture(Descriptor.ModuleId) == true)
                {
                    if (sw.ElapsedMilliseconds - lastYieldNotifyMs >= YieldNotifyIntervalMs)
                    {
                        lastYieldNotifyMs = sw.ElapsedMilliseconds;
                        lastDecisionNote = "自动钓鱼提竿/收线中，已暂停采集与输入";
                        _statusText = $"已让出 · 自动钓鱼收线中（{_sceneCoordinator.ExclusiveCaptureHeldMs / 1000.0:0.0}s）· F12 急停";
                        NotifyStateChanged();
                    }

                    Thread.Sleep(YieldSleepMs);
                    continue;
                }

                IntPtr hwnd = _processDetector.FindMainWindowHandle();
                bool isFg = hwnd != IntPtr.Zero && _processDetector.IsGameForeground();
                if (!isFg)
                {
                    if (sw.ElapsedMilliseconds - lastPreviewUpdateMs >= 300)
                    {
                        _statusText = hwnd == IntPtr.Zero ? "等待《星布谷地》游戏启动..." : "游戏未在前台 (已暂停自动捕获)";
                        lastPreviewUpdateMs = sw.ElapsedMilliseconds;
                        NotifyStateChanged();
                    }
                    Thread.Sleep(120);
                    continue;
                }

                engine.Policy = _autoSwitchTool ? ToolMismatchPolicy.AutoSwitch : ToolMismatchPolicy.MatchOnly;

                long t0 = sw.ElapsedMilliseconds;
                using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
                if (frame is null || frame.Empty())
                {
                    Thread.Sleep(80);
                    continue;
                }

                var perception = pipeline.Detect(frame, ActiveMask);
                _collectibleTracker.ObserveNonBlocking(frame, perception.CollectiblePopup, sw.ElapsedMilliseconds, ct, entry =>
                {
                    _logger.LogInformation("[{Tag}] 收集物入账 OCR: {Name} (累计 {Total} 件, 去重 {Unique} 种)",
                        _logTag, entry.Name, _collectibleTracker.TotalCount, _collectibleTracker.UniqueCount);
                });
                double elapsedMs = Math.Max(0.1, sw.ElapsedMilliseconds - t0);
                emaMs = emaMs <= 0 ? elapsedMs : emaMs * 0.8 + elapsedMs * 0.2;

                // 1. Check global trigger mutual exclusion (multiple scenes can stay enabled, but cannot trigger simultaneously)
                bool skipTriggerThisFrame = false;
                if (_sceneCoordinator?.IsBlockedByOtherTrigger(Descriptor.ModuleId) == true)
                {
                    skipTriggerThisFrame = true;
                    lastDecisionNote = $"互斥让行中 ({_sceneCoordinator.ActiveTriggerSceneId})";
                }

                // 2. Handle stamina zero (only when holding this scene's tool & holding trigger lease to avoid double-Z)
                if (!skipTriggerThisFrame &&
                    _autoEatFood &&
                    perception.Tool.Tool == _expectedTool &&
                    (perception.Stamina.IsPouchEmptyIcon || perception.Stamina.IsNoFoodToast))
                {
                    if (_sceneCoordinator is null || _sceneCoordinator.TryAcquireTriggerLease(Descriptor.ModuleId, ttlMs: 1500))
                    {
                        var guard = _staminaGuard.EnsureStamina(hwnd, perception.Stamina, ct);
                        if (guard == StaminaGuardResult.OutOfFoodAbort)
                        {
                            lastDecisionNote = "无食物，已暂停捕获";
                            skipTriggerThisFrame = true;
                            if (sw.ElapsedMilliseconds - lastOutOfFoodLogMs >= 10000)
                            {
                                lastOutOfFoodLogMs = sw.ElapsedMilliseconds;
                                _logger.LogWarning("[{Tag}] 力气归零且无食物，暂停自动触发", _logTag);
                            }
                        }
                        else if (guard == StaminaGuardResult.WaitingTriggerDelay)
                        {
                            lastDecisionNote = $"力气归零，{_staminaGuard.PendingEatRemainingMs / 1000.0:0.0}s 后按 Z 补食";
                        }
                        else if (guard == StaminaGuardResult.Replenished)
                        {
                            lastDecisionNote = "已按 Z 补食并恢复";
                        }
                        else if (guard == StaminaGuardResult.StillDepleted)
                        {
                            lastDecisionNote = "已按 Z 补食 (10秒冷却等待恢复)";
                        }
                        // CooldownActive: do NOT press Z again and do NOT block normal detection
                    }
                    else
                    {
                        skipTriggerThisFrame = true;
                        lastDecisionNote = $"互斥让行中 ({_sceneCoordinator.ActiveTriggerSceneId})";
                    }
                }

                // 3. Evaluate highlight pin quick trigger (re-check exclusive capture gate to close race window)
                if (!skipTriggerThisFrame && _sceneCoordinator?.IsYieldRequiredForExclusiveCapture(Descriptor.ModuleId) != true)
                {
                    var decision = engine.Evaluate(
                        perception.Scene.State,
                        perception.Tool.Tool,
                        perception.HighlightPin,
                        sw.ElapsedMilliseconds);

                    if (decision.Action == QuickTriggerAction.ClickLeft)
                    {
                        if (_sceneCoordinator is null || _sceneCoordinator.TryAcquireTriggerLease(Descriptor.ModuleId, ttlMs: 600))
                        {
                            if (AutomationInputHelper.TryLeftClick(_processDetector, holdMs: 35))
                            {
                                int count = Interlocked.Increment(ref _triggerCount);
                                lastDecisionNote = $"命中捕获 #{count} ({perception.HighlightPin.Confidence:P0})";
                                _logger.LogInformation(
                                    "[{Tag}] 触发瞬发捕获 #{Count} | Pin={Pin}({Conf:P0}, Box={X},{Y},{W}x{H}) Tool={Tool} Sprint={Sprint} Jump={Jump} Latency={Ms:F1}ms",
                                    _logTag, count,
                                    perception.HighlightPin.PinType, perception.HighlightPin.Confidence,
                                    perception.HighlightPin.Bbox.X, perception.HighlightPin.Bbox.Y,
                                    perception.HighlightPin.Bbox.Width, perception.HighlightPin.Bbox.Height,
                                    perception.Tool.Tool, perception.Sprint.IsSprintHighlighted, perception.Jump.CanJump, elapsedMs);
                            }
                        }
                        else
                        {
                            lastDecisionNote = $"互斥让行中 ({_sceneCoordinator.ActiveTriggerSceneId})";
                        }
                    }
                    else if (decision.Action == QuickTriggerAction.RequestToolSwitch)
                    {
                        if (_sceneCoordinator is null || _sceneCoordinator.TryAcquireTriggerLease(Descriptor.ModuleId, ttlMs: 1500))
                        {
                            lastDecisionNote = $"自动切换{CommonPerceptionPipeline.FormatToolShort(decision.TargetTool)}...";
                            bool switched = _wheelSwitcher.SwitchTo(hwnd, pipeline, decision.TargetTool, ct);
                            lastDecisionNote = switched
                                ? $"已切至{CommonPerceptionPipeline.FormatToolShort(decision.TargetTool)}"
                                : $"切换{CommonPerceptionPipeline.FormatToolShort(decision.TargetTool)}失败";
                        }
                        else
                        {
                            lastDecisionNote = $"互斥让行中 ({_sceneCoordinator.ActiveTriggerSceneId})";
                        }
                    }
                    else if (perception.HighlightPin.PinType == _expectedPin &&
                             perception.Tool.Tool != _expectedTool &&
                             sw.ElapsedMilliseconds - lastMismatchLogMs >= 2000)
                    {
                        lastMismatchLogMs = sw.ElapsedMilliseconds;
                        lastDecisionNote = decision.Reason;
                        _logger.LogInformation("[{Tag}] 检出目标高亮标({Conf:P0})但未触发: {Reason}",
                            _logTag, perception.HighlightPin.Confidence, decision.Reason);
                    }
                }

                // Throttle WPF preview bitmap updates to ~15 FPS so detection loop stays ultra-responsive (~25ms)
                if (sw.ElapsedMilliseconds - lastPreviewUpdateMs >= 65 || perception.HighlightPin.PinType == _expectedPin)
                {
                    lastPreviewUpdateMs = sw.ElapsedMilliseconds;
                    string lastItem = _collectibleTracker.LastRecognizedName;
                    var boxes = CommonPerceptionPipeline.BuildOverlayBoxes(perception, ActiveMask, showIdleRois: true, lastCollectibleName: lastItem);
                    var previewBmp = AutomationFrameHelper.ToPreviewBitmapSource(frame, maxWidth: 960);

                    string ocrTag = string.IsNullOrEmpty(lastItem)
                        ? ""
                        : $" | 入账:{lastItem}(共{_collectibleTracker.TotalCount})";
                    string strip = $"工具:{CommonPerceptionPipeline.FormatToolShort(perception.Tool.Tool)} | " +
                                   $"高亮标:{CommonPerceptionPipeline.FormatPinShort(perception.HighlightPin.PinType)}" +
                                   (perception.HighlightPin.PinType != HighlightPinType.None ? $"({perception.HighlightPin.Confidence:P0})" : "") +
                                   $" | 力气:{(perception.Stamina.IsPouchEmptyIcon ? "0!" : "正常")} | " +
                                   $"疾跑:{(perception.Sprint.IsSprintHighlighted ? "开" : "关")} | " +
                                   $"跳跃:{(perception.Jump.CanJump ? "可跳" : "无")}{ocrTag} | {lastDecisionNote}";

                    string asciiStatus = $"[{_logTag}] Tool={perception.Tool.Tool} Pin={perception.HighlightPin.PinType}({perception.HighlightPin.Confidence:F2}) " +
                                         $"Scene={perception.Scene.State} StaminaZero={perception.Stamina.IsPouchEmptyIcon} Sprint={perception.Sprint.IsSprintHighlighted} " +
                                         $"Jump={perception.Jump.CanJump} Count={_triggerCount} {emaMs:F1}ms";

                    lock (_stateLock)
                    {
                        _lastFrameClone?.Dispose();
                        _lastFrameClone = frame.Clone();
                        _lastBoxes = boxes;
                        _lastStatusLine = asciiStatus;
                        _previewSnapshot = new VisionPreviewSnapshot(
                            $"{PanelTitlePrefix} ({frame.Width}×{frame.Height})",
                            strip,
                            $"平均耗时 {emaMs:F1}ms · 触发 {_triggerCount} 次 · 详细日志见 data/logs/better_petit_planet.log（F12 急停）",
                            boxes,
                            previewBmp);
                    }

                    _statusText = $"{lastDecisionNote} · 累计 {_triggerCount} 次 · F12 急停";
                    NotifyStateChanged();
                }

                Thread.Sleep(25);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[{Tag}] 运行循环异常中止", _logTag);
            _statusText = $"运行异常：{ex.Message}";
        }
        finally
        {
            _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            _isRunning = false;
            NotifyStateChanged();
        }
    }

    private VisionPreviewSnapshot BuildIdlePreview() => new(
        PanelTitlePrefix,
        "待机 · 启动后实时显示画面、工具状态、高亮标与基础检测 ROI 框",
        IdleFooterNote,
        Array.Empty<VisionOverlayBox>());

    protected void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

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
}

/// <summary>
/// Semi-auto Bug Catching service: checks BugNet tool + yellow Bug highlight pin -> instant left click.
/// </summary>
public sealed class BugCatchingService : HighlightQuickCatchServiceBase, IBugCatchingService
{
    private string _bugTimingProfile = "半自动高亮标瞬发 (一期)";

    public override BetaModuleDescriptor Descriptor { get; } = new(
        "bug-catching",
        "自动捉虫",
        "Beta · 日常自动化",
        "已接入 · 半自动瞬发",
        "BetterPetitPlanet.GameTask.Common",
        true);

    protected override string PanelTitlePrefix => "实时视觉预览 (捉虫高亮标 + 基础检测)";
    protected override string IdleFooterNote => "手持捕虫网（或开启自动切网），视野出现昆虫黄色高亮标即毫秒级挥网；疾跑/跳跃/力气仅显示或补食，不自动切步行";

    public BugCatchingService(
        GameProcessDetector processDetector,
        ILogger<BugCatchingService> logger,
        IConfigService? configService = null,
        AutomationSceneCoordinator? sceneCoordinator = null)
        : base(
            processDetector,
            logger,
            ownerName: "BugCatching",
            logTag: "BugCatching",
            snapshotPrefix: "bug",
            expectedPin: HighlightPinType.Bug,
            expectedTool: FishingToolType.BugNet,
            initialStatus: "就绪 · 手持捕虫网跑图，出现昆虫高亮标立即挥网（F12 急停）",
            configService: configService,
            sceneCoordinator: sceneCoordinator)
    { }

    public bool AutoSwitchNetEnabled
    {
        get => AutoSwitchToolInternal;
        set => AutoSwitchToolInternal = value;
    }

    // Detection-only for now; user explicitly requested no auto-walk toggle yet.
    public bool ForceWalkEnabled { get; set; }

    public string BugTimingProfile
    {
        get => _bugTimingProfile;
        set { _bugTimingProfile = value; NotifyStateChanged(); }
    }

    public int CaughtCount => TriggerCount;
    public int NewSpeciesCount => 0;

    public Task<string> TriggerSemiAutoSwingAsync(CancellationToken cancellationToken = default)
        => IsRunning ? StopAsync(cancellationToken) : StartAsync(cancellationToken);
}

/// <summary>
/// Semi-auto Beachcombing service: checks BeachClamp tool + yellow BeachCreature highlight pin -> instant left click.
/// </summary>
public sealed class BeachcombingService : HighlightQuickCatchServiceBase, IBeachcombingService
{
    private string _patrolRoute = "手动跑图 + 高亮标瞬发 (一期)";
    private string _targetFilter = "全部赶海生物高亮标";

    public override BetaModuleDescriptor Descriptor { get; } = new(
        "beachcombing",
        "自动赶海",
        "Beta · 日常自动化",
        "已接入 · 半自动瞬发",
        "BetterPetitPlanet.GameTask.Common",
        true);

    protected override string PanelTitlePrefix => "实时视觉预览 (赶海高亮标 + 基础检测)";
    protected override string IdleFooterNote => "手持赶海夹（或开启自动切夹），视野出现赶海生物黄色高亮标即毫秒级下钳；疾跑/跳跃/力气实时标注，不自动切步行";

    public BeachcombingService(
        GameProcessDetector processDetector,
        ILogger<BeachcombingService> logger,
        IConfigService? configService = null,
        AutomationSceneCoordinator? sceneCoordinator = null)
        : base(
            processDetector,
            logger,
            ownerName: "Beachcombing",
            logTag: "Beachcombing",
            snapshotPrefix: "beach",
            expectedPin: HighlightPinType.BeachCreature,
            expectedTool: FishingToolType.BeachClamp,
            initialStatus: "就绪 · 手持赶海夹跑图，出现赶海高亮标立即下钳（F12 急停）",
            configService: configService,
            sceneCoordinator: sceneCoordinator)
    { }

    public bool AutoSwitchClampEnabled
    {
        get => AutoSwitchToolInternal;
        set => AutoSwitchToolInternal = value;
    }

    // Detection-only for now; user explicitly requested no auto-walk toggle yet.
    public bool ForceWalkApproachEnabled { get; set; }
    public bool AlertExclamationStopEnabled { get; set; }

    public string PatrolRoute
    {
        get => _patrolRoute;
        set { _patrolRoute = value; NotifyStateChanged(); }
    }

    public string TargetFilter
    {
        get => _targetFilter;
        set { _targetFilter = value; NotifyStateChanged(); }
    }

    public int HarvestedCount => TriggerCount;
    public int AlertStopCount => 0;
    public int SpookedCount => 0;
}
