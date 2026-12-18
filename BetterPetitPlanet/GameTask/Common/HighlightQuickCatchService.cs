using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Navigation;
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
    private int _triggerCount;
    private string _statusText;
    private string? _overrideExitStatus;
    private VisionPreviewSnapshot _previewSnapshot;
    private Mat? _lastFrameClone;
    private IReadOnlyList<VisionOverlayBox> _lastBoxes = Array.Empty<VisionOverlayBox>();
    private string _lastStatusLine = "";

    public abstract BetaModuleDescriptor Descriptor { get; }
    public bool IsRunning => _isRunning;
    public string StatusText => Volatile.Read(ref _statusText);
    public Task Completion => Volatile.Read(ref _completion);
    protected int TriggerCount => Volatile.Read(ref _triggerCount);
    protected GameProcessDetector ProcessDetector => _processDetector;
    protected ILogger Logger => _logger;
    protected AutomationSceneCoordinator? SceneCoordinator => _sceneCoordinator;
    protected virtual bool IsNavigationBlockingTriggers => false;
    protected virtual string? PatrolStatusSuffix => null;
    protected virtual int StopWaitTimeoutSeconds => 2;
    protected virtual bool TryBeginTriggerAction() => true;
    protected virtual bool TryBeginRecovery() => TryBeginTriggerAction();
    protected virtual void EndTriggerAction(int holdAfterMs = 0) { }
    protected virtual void OnLoopStarted(CancellationToken ct) { }
    protected virtual void OnLoopFinishing() { }
    protected virtual void OnRequestStopImmediate() { }

    protected void AbortRunFromExtension(string statusMessage)
    {
        Volatile.Write(ref _overrideExitStatus, statusMessage);
        _statusText = statusMessage;
        try { _cts?.Cancel(); } catch { /* best effort */ }
        NotifyStateChanged();
    }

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
        AutomationSceneCoordinator? sceneCoordinator = null,
        StaminaGuardController? stamina = null)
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
        _staminaGuard = stamina ?? StaminaGuardController.Shared(processDetector, configService, logger, sceneCoordinator);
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
            Volatile.Write(ref _overrideExitStatus, null);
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
                try { await task.WaitAsync(TimeSpan.FromSeconds(Math.Max(2, StopWaitTimeoutSeconds)), cancellationToken).ConfigureAwait(false); }
                catch { /* best effort */ }
            }

            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
            _isRunning = false;
            _statusText = Volatile.Read(ref _overrideExitStatus) ?? "已停止 · 已安全释放键鼠";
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
        OnRequestStopImmediate();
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
            _collectibleTracker.Reset();
            OnLoopStarted(ct);
            var engine = new HighlightQuickTriggerEngine(
                _expectedPin,
                _expectedTool,
                _autoSwitchTool ? ToolMismatchPolicy.AutoSwitch : ToolMismatchPolicy.MatchOnly);

            var sw = Stopwatch.StartNew();
            double emaMs = 0.0;
            long lastPreviewUpdateMs = -1000;
            long lastMismatchLogMs = -5000;
            long lastYieldNotifyMs = -1000;
            string lastDecisionNote = "等待目标高亮标";

            while (!ct.IsCancellationRequested)
            {
                if (AutomationFrameHelper.IsF12Pressed())
                {
                    _logger.LogInformation("[{Tag}] 检测到 F12 急停热键", _logTag);
                    _statusText = "已急停 (F12) · 已安全释放键鼠";
                    try { _cts?.Cancel(); } catch { /* best effort */ }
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

                // Use non-blocking cached window discovery on this 25ms polling thread so we never race
                // concurrent synchronous refreshes in navigation/camera primitives (GameWindowDiscoveryCache).
                IntPtr hwnd = _processDetector.FindMainWindowHandleCached();
                bool isFg = hwnd != IntPtr.Zero && _processDetector.IsGameForegroundCached();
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

                var sample = _staminaGuard.Observe(hwnd, frame);
                var perception = pipeline.Detect(frame, ActiveMask, sample.Observation);
                _collectibleTracker.ObserveNonBlocking(frame, perception.CollectiblePopup, sw.ElapsedMilliseconds, ct, entry =>
                {
                    _logger.LogInformation("[{Tag}] 收集物入账 OCR: {Name} (累计 {Total} 件, 去重 {Unique} 种)",
                        _logTag, entry.Name, _collectibleTracker.TotalCount, _collectibleTracker.UniqueCount);
                });
                double elapsedMs = Math.Max(0.1, sw.ElapsedMilliseconds - t0);
                emaMs = emaMs <= 0 ? elapsedMs : emaMs * 0.8 + elapsedMs * 0.2;

                // 1. Check global trigger mutual exclusion & navigation non-walk phase suppression
                bool skipTriggerThisFrame = false;
                if (_sceneCoordinator?.IsBlockedByOtherTrigger(Descriptor.ModuleId) == true)
                {
                    skipTriggerThisFrame = true;
                    lastDecisionNote = $"互斥让行中 ({_sceneCoordinator.ActiveTriggerSceneId})";
                }
                else if (IsNavigationBlockingTriggers)
                {
                    skipTriggerThisFrame = true;
                    lastDecisionNote = PatrolStatusSuffix ?? "海滩巡逻定位中，暂不触发下钳";
                }

                // Let the shared guard pause walking only when a tap is due.
                if (!skipTriggerThisFrame && perception.Tool.Tool == _expectedTool)
                {
                    var guard = _staminaGuard.Evaluate(Descriptor.ModuleId, sample,
                        perception.Scene.State == GameSceneState.WorldPlayable, ct, TryBeginRecovery, EndTriggerAction);
                    skipTriggerThisFrame = guard != StaminaGuardResult.Ready;
                    lastDecisionNote = StaminaGuardController.StatusText(guard) ?? lastDecisionNote;
                }

                // 3. Evaluate highlight pin quick trigger (re-check exclusive capture & navigation gate to close race window)
                if (!skipTriggerThisFrame &&
                    !IsNavigationBlockingTriggers &&
                    _sceneCoordinator?.IsYieldRequiredForExclusiveCapture(Descriptor.ModuleId) != true)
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
                            if (TryBeginTriggerAction())
                            {
                                bool clicked = false;
                                try
                                {
                                    if (AutomationInputHelper.TryLeftClick(_processDetector, holdMs: 35))
                                    {
                                        clicked = true;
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
                                finally
                                {
                                    EndTriggerAction(clicked ? 900 : 0);
                                }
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
                            if (TryBeginTriggerAction())
                            {
                                try
                                {
                                    lastDecisionNote = $"自动切换{CommonPerceptionPipeline.FormatToolShort(decision.TargetTool)}...";
                                    bool switched = _wheelSwitcher.SwitchTo(hwnd, pipeline, decision.TargetTool, ct);
                                    lastDecisionNote = switched
                                        ? $"已切至{CommonPerceptionPipeline.FormatToolShort(decision.TargetTool)}"
                                        : $"切换{CommonPerceptionPipeline.FormatToolShort(decision.TargetTool)}失败";
                                }
                                finally
                                {
                                    EndTriggerAction(250);
                                }
                            }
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
                            PanelTitlePrefix,
                            strip,
                            $"已触发 {_triggerCount} 次 · F12 急停",
                            boxes,
                            previewBmp);
                    }

                    string? patrolInfo = PatrolStatusSuffix;
                    _statusText = string.IsNullOrWhiteSpace(patrolInfo)
                        ? $"{lastDecisionNote} · 累计 {_triggerCount} 次 · F12 急停"
                        : $"{patrolInfo} · {lastDecisionNote} · 累计 {_triggerCount} 次";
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
            try { _cts?.Cancel(); } catch { /* ensure extension patrol stops */ }
            OnLoopFinishing();
            _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            if (Volatile.Read(ref _overrideExitStatus) is { } extStatus)
                _statusText = extStatus;
            _isRunning = false;
            _sceneCoordinator?.NotifySceneStopped(Descriptor.ModuleId);
            NotifyStateChanged();
        }
    }

    private VisionPreviewSnapshot BuildIdlePreview() => new(
        PanelTitlePrefix,
        "待机 · 启动后实时显示画面与目标识别框",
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
    private string _bugTimingProfile = "高亮标瞬发";

    public override BetaModuleDescriptor Descriptor { get; } = new(
        "bug-catching",
        "捉虫辅助",
        "日常辅助",
        "半自动辅助",
        "BetterPetitPlanet.GameTask.Common",
        true);

    protected override string PanelTitlePrefix => "捉虫实时画面预览";
    protected override string IdleFooterNote => "手持捕虫网或开启自动切网，出现昆虫高亮标即自动挥网";

    public BugCatchingService(
        GameProcessDetector processDetector,
        ILogger<BugCatchingService> logger,
        IConfigService? configService = null,
        AutomationSceneCoordinator? sceneCoordinator = null,
        StaminaGuardController? stamina = null)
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
            sceneCoordinator: sceneCoordinator,
            stamina: stamina)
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
/// Beachcombing service: supports manual quick-catch (default) and universal full-beach coastal
/// patrol powered by UniversalPatrolSession + PatrolActionCooperationGate + AutomationPriorityGate.
/// </summary>
public sealed class BeachcombingService : HighlightQuickCatchServiceBase, IBeachcombingService
{
    private readonly IConfigService? _configService;
    private readonly IOcrEngine? _ocrEngine;
    private readonly AutomationPriorityGate _patrolGate;
    private readonly PatrolActionCooperationGate _cooperationGate = new();
    private string _patrolRoute;
    private string _targetFilter = "全部赶海生物高亮标";
    private bool _requireBlueLocalNameplate;
    private volatile bool _coastalPatrolActive;
    private string? _patrolStatusText;
    private IUniversalPatrolSession? _activeSession;
    private Task? _patrolTask;

    public override BetaModuleDescriptor Descriptor { get; } = new(
        "beachcombing",
        "赶海辅助",
        "日常辅助",
        "支持全海滩巡逻",
        "BetterPetitPlanet.GameTask.Common",
        true);

    protected override string PanelTitlePrefix => "赶海实时画面预览";
    protected override string IdleFooterNote => "手持赶海夹或开启自动切夹；可选手动跑图或全海滩循环巡逻";
    protected override bool IsNavigationBlockingTriggers => _coastalPatrolActive && _cooperationGate.IsNavNonWalkActive;
    protected override string? PatrolStatusSuffix => _coastalPatrolActive ? Volatile.Read(ref _patrolStatusText) : null;
    protected override int StopWaitTimeoutSeconds => _coastalPatrolActive ? 8 : 2;

    public BeachcombingPatrolMode PatrolMode => BeachcombingPatrolRoutes.ParseMode(_patrolRoute);

    public BeachcombingService(
        GameProcessDetector processDetector,
        ILogger<BeachcombingService> logger,
        IConfigService? configService = null,
        AutomationSceneCoordinator? sceneCoordinator = null,
        IOcrEngine? ocrEngine = null,
        StaminaGuardController? stamina = null)
        : base(
            processDetector,
            logger,
            ownerName: "Beachcombing",
            logTag: "Beachcombing",
            snapshotPrefix: "beach",
            expectedPin: HighlightPinType.BeachCreature,
            expectedTool: FishingToolType.BeachClamp,
            initialStatus: "就绪 · 手持赶海夹跑图或开启全海滩循环巡逻（F12 急停）",
            configService: configService,
            sceneCoordinator: sceneCoordinator,
            stamina: stamina)
    {
        _configService = configService;
        _ocrEngine = ocrEngine;
        _patrolGate = new AutomationPriorityGate(sceneCoordinator, Descriptor.ModuleId);
        var cfg = configService?.Config.Beachcombing;
        _patrolRoute = BeachcombingPatrolRoutes.NormalizeLabel(cfg?.PatrolRoute);
        _requireBlueLocalNameplate = cfg?.RequireBlueLocalNameplate ?? false;
        AutoSwitchToolInternal = cfg?.AutoSwitchClampEnabled ?? false;
    }

    public bool AutoSwitchClampEnabled
    {
        get => AutoSwitchToolInternal;
        set
        {
            AutoSwitchToolInternal = value;
            if (_configService is not null)
            {
                _configService.Config.Beachcombing.AutoSwitchClampEnabled = value;
                _configService.Save();
            }
        }
    }

    public bool RequireBlueLocalNameplate
    {
        get => _requireBlueLocalNameplate;
        set
        {
            if (IsRunning || _requireBlueLocalNameplate == value) return;
            _requireBlueLocalNameplate = value;
            if (_configService is not null)
            {
                _configService.Config.Beachcombing.RequireBlueLocalNameplate = value;
                _configService.Save();
            }
            NotifyStateChanged();
        }
    }

    // Detection-only for now; user explicitly requested no auto-walk toggle yet.
    public bool ForceWalkApproachEnabled { get; set; }
    public bool AlertExclamationStopEnabled { get; set; }

    public string PatrolRoute
    {
        get => _patrolRoute;
        set
        {
            if (IsRunning) return;
            string normalized = BeachcombingPatrolRoutes.NormalizeLabel(value);
            if (string.Equals(_patrolRoute, normalized, StringComparison.Ordinal)) return;
            _patrolRoute = normalized;
            if (_configService is not null)
            {
                _configService.Config.Beachcombing.PatrolRoute = normalized;
                _configService.Save();
            }
            NotifyStateChanged();
        }
    }

    public string TargetFilter
    {
        get => _targetFilter;
        set { _targetFilter = value; NotifyStateChanged(); }
    }

    public int HarvestedCount => TriggerCount;
    public int AlertStopCount => 0;
    public int SpookedCount => 0;

    protected override void OnLoopStarted(CancellationToken ct)
    {
        _cooperationGate.Reset();
        if (PatrolMode != BeachcombingPatrolMode.CoastalLoop)
        {
            _coastalPatrolActive = false;
            Volatile.Write(ref _patrolStatusText, null);
            return;
        }

        _coastalPatrolActive = true;
        Volatile.Write(ref _patrolStatusText, "全海滩循环巡逻准备中...");
        Logger.LogInformation("[BeachcombingPatrol] 启动全海滩循环巡逻 | RequireBlueLocalNameplate={Blue} AutoSwitchClamp={AutoSwitch}",
            _requireBlueLocalNameplate, AutoSwitchClampEnabled);
        ProcessDetector.ActivateGameWindow();
        _patrolTask = Task.Run(() => RunCoastalPatrolAsync(ct), CancellationToken.None);
    }

    protected override bool TryBeginRecovery() => TryBeginTriggerAction(requireWalkStop: true);

    protected override bool TryBeginTriggerAction() => TryBeginTriggerAction(requireWalkStop: false);

    private bool TryBeginTriggerAction(bool requireWalkStop)
    {
        if (!_coastalPatrolActive)
            return true;
        if (!_cooperationGate.TryEnterCatchAction())
            return false;
        bool stopped = BeachcombingPatrolCoordinator.WaitForWalkStop(Volatile.Read(ref _activeSession), timeoutMs: 120);
        if (stopped || !requireWalkStop) return true;
        _cooperationGate.ExitCatchAction();
        return false;
    }

    protected override void EndTriggerAction(int holdAfterMs = 0)
    {
        if (_coastalPatrolActive)
            _cooperationGate.ExitCatchAction(holdAfterMs);
    }

    protected override void OnRequestStopImmediate()
    {
        Volatile.Read(ref _activeSession)?.ReleaseInputs();
        _cooperationGate.Reset();
    }

    protected override void OnLoopFinishing()
    {
        var task = Interlocked.Exchange(ref _patrolTask, null);
        if (task is not null)
        {
            try { task.Wait(TimeSpan.FromSeconds(7)); }
            catch { /* best effort cleanup */ }
        }
        _coastalPatrolActive = false;
        Volatile.Write(ref _patrolStatusText, null);
        _cooperationGate.Reset();
    }

    private async Task RunCoastalPatrolAsync(CancellationToken ct)
    {
        using var session = new UniversalPatrolSession(
            ProcessDetector,
            Logger,
            ownerName: "BeachcombingPatrol",
            requireBlueLocalNameplate: _requireBlueLocalNameplate,
            ocrEngine: _ocrEngine);
        Volatile.Write(ref _activeSession, session);
        try
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            var coordinator = new BeachcombingPatrolCoordinator(session, _cooperationGate, Logger);
            await _patrolGate.RunAsync(
                token => coordinator.RunAsync(token, repeat: true, onStatus: msg =>
                {
                    Volatile.Write(ref _patrolStatusText, msg);
                    NotifyStateChanged();
                }),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Logger.LogInformation("[BeachcombingPatrol] 全海滩循环巡逻已停止 OWNED_KEYS={Count}",
                HardwareInputSimulator.GetOwnedKeys().Count);
            if (!ct.IsCancellationRequested)
                AbortRunFromExtension("全海滩巡逻已停止 · 已安全释放键鼠");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[BeachcombingPatrol] 全海滩循环巡逻中止");
            AbortRunFromExtension($"全海滩巡逻中止：{ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeSession, null, session);
            session.ReleaseInputs();
        }
    }
}
