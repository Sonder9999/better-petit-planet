using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.Navigation;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Read-only preview of flower detection and collectible OCR with manual snapshots.
/// </summary>
public sealed class LiveVisionLabService : IVisionLabService, IDisposable
{
    private readonly NameplateColor _nameplateColor;
    private readonly GameProcessDetector _processDetector;
    private readonly YoloModelManager _yoloModels;
    private readonly ILogger<LiveVisionLabService> _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _stateLock = new();

    private static readonly YoloModelSpec[] LabYoloSpecs =
    [
        YoloModelCatalog.Flower
    ];

    private readonly Dictionary<string, bool> _moduleEnabled = new(StringComparer.Ordinal)
    {
        ["collectible"] = true,
        ["yolo_flower"] = false
    };

    private readonly CollectibleTracker _collectibleTracker = new();
    private readonly InputOwner _moveInputOwner = new("VisionLabMove");
    private readonly InputOwner _mapLocateInputOwner = new("VisionLabMapLocate");
    private readonly GridMovementController _movementController;
    private readonly MapPlayerNavigationController _mapPlayerController;
    private readonly NavLabController _navLabController;
    private readonly SemaphoreSlim _moveLock = new(1, 1);
    private readonly SemaphoreSlim _locateLock = new(1, 1);

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _moveCts;
    private CancellationTokenSource? _locateCts;
    private Task? _loopTask;
    private Task _completion = Task.CompletedTask;
    private int _closing;

    private volatile bool _isRunning;
    private volatile bool _isMovementTestRunning;
    private volatile bool _isPlayerLocateRunning;
    private volatile bool _showRoiOverlay = true;
    private string _statusText = "就绪 · 点击「启动预览」开始监测基础检测模块（纯只读，无键鼠输入）";
    private string _movementTestStatusText = "就绪 · 慢走 686 / 步行 201 / 疾跑 144 ms/格";
    private string _playerLocateStatusText = "就绪 · 打开 M 大地图后点击「定位角色」自动移图并锁定橙色箭头";
    private string _avgFrameLatencyText = "待机";
    private VisionPreviewSnapshot _previewSnapshot;
    private Mat? _lastFrameClone;
    private IReadOnlyList<VisionOverlayBox> _lastBoxes = Array.Empty<VisionOverlayBox>();
    private string _lastStatusLine = "";

    public BetaModuleDescriptor Descriptor { get; } = new(
        "vision-lab",
        "视觉检测实验室",
        "Beta · 百科与实验室",
        "已接入 · 基础检测",
        "BetterPetitPlanet.GameTask.Common",
        true);

    public bool IsRunning => _isRunning;
    public bool IsMovementTestRunning => _isMovementTestRunning;
    public bool IsPlayerLocateRunning => _isPlayerLocateRunning;
    public bool IsNavLabRunning => _navLabController.IsRunning;
    public string StatusText => Volatile.Read(ref _statusText);
    public string MovementTestStatusText => Volatile.Read(ref _movementTestStatusText);
    public string PlayerLocateStatusText => Volatile.Read(ref _playerLocateStatusText);
    public string NavLabStatusText => _navLabController.StatusText;
    public string NavLabTelemetryText => _navLabController.TelemetrySummaryText;
    public string NavLabDiagnosticDir => _navLabController.LastDiagnosticDir;
    public Task Completion => Volatile.Read(ref _completion);
    public string AvgFrameLatencyText => Volatile.Read(ref _avgFrameLatencyText);

    public bool ShowRoiOverlay
    {
        get => _showRoiOverlay;
        set { _showRoiOverlay = value; NotifyStateChanged(); }
    }

    public event EventHandler? StateChanged;

    public LiveVisionLabService(
        GameProcessDetector processDetector,
        YoloModelManager yoloModels,
        IOcrEngine ocrEngine,
        ILogger<LiveVisionLabService> logger,
        IConfigService? config = null,
        IIslandCacheSessionService? cache = null)
    {
        _processDetector = processDetector;
        _yoloModels = yoloModels;
        _logger = logger;
        _movementController = new GridMovementController(processDetector, _moveInputOwner, logger);
        _mapPlayerController = new MapPlayerNavigationController(processDetector, ocrEngine, _mapLocateInputOwner, logger);
        _nameplateColor = config?.Config.General.NameplateColor ?? NameplateColor.White;
        _navLabController = new NavLabController(processDetector, ocrEngine, logger,
            new PoseTrackingOptions { NameplateColor = _nameplateColor }, cache);
        _previewSnapshot = BuildIdlePreview();
    }

    public IReadOnlyList<LabModuleToggleItem> GetModules()
    {
        lock (_stateLock)
        {
            var list = new List<LabModuleToggleItem>
            {
                new("collectible", "L1 底座", "收集物入账弹窗与 OCR", "检测左侧入账弹窗并异步识别收集物中文名与计数", _moduleEnabled["collectible"], "collectible_roi"),
            };

            foreach (var spec in LabYoloSpecs)
            {
                bool filePresent = _yoloModels.IsModelFilePresent(spec.Kind);
                string desc = filePresent
                    ? spec.Description
                    : $"[未找到 {spec.FileName}] {spec.Description}";
                list.Add(new LabModuleToggleItem(
                    spec.LabModuleId,
                    "YOLO 模型",
                    spec.Title,
                    desc,
                    _moduleEnabled[spec.LabModuleId],
                    spec.LabModuleId));
            }

            return list;
        }
    }

    public void SetModuleEnabled(string moduleId, bool isEnabled)
    {
        lock (_stateLock)
        {
            if (_moduleEnabled.ContainsKey(moduleId))
                _moduleEnabled[moduleId] = isEnabled;
        }
        _logger.LogInformation("[VisionLab] 模块开关变更: {ModuleId} -> {Enabled}", moduleId, isEnabled);
        NotifyStateChanged();
    }

    public VisionPreviewSnapshot GetPreviewSnapshot()
    {
        lock (_stateLock)
            return _previewSnapshot;
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "程序正在退出，无法启动视觉检测实验室。";

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isRunning)
                return StatusText;

            _cts = new CancellationTokenSource();
            _isRunning = true;
            _statusText = "实时检测运行中（纯只读画框，无任何键鼠操作）";
            _logger.LogInformation("[VisionLab] 启动基础检测实时预览，启用掩码: {Mask}", BuildActiveMask());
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
                _statusText = "已停止 · 视觉检测实验室待机中";
                NotifyStateChanged();
                return _statusText;
            }

            _cts?.Cancel();
            if (_loopTask is { } task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
                catch { /* best effort */ }
            }

            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
            _isRunning = false;
            _avgFrameLatencyText = "待机";
            _statusText = "已停止 · 实时检测预览已关闭";
            _logger.LogInformation("[VisionLab] 停止基础检测实时预览");
            NotifyStateChanged();
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void RequestStop(long deadlineMs)
    {
        Interlocked.Exchange(ref _closing, 1);
        _cts?.Cancel();
        CancelMovementTest();
        CancelPlayerLocate();
        CancelNavLab();
    }

    public void CancelNavLab() => _navLabController.CancelActive();

    public Task<string> RunNavLockTopDownPitchAsync(CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.LockTopDownPitchAsync(OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavCalibrateYawAsync(string? targetName = null, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.CalibrateCameraYawAsync(targetName, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavAlignCameraYawAsync(double targetWorldYawDeg, string? targetName = null, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.AlignCameraYawAsync(targetWorldYawDeg, targetName, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavWalkWorldYawAsync(double walkWorldYawDeg, double grids, LabMoveMode mode, string? targetName = null, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.WalkWorldYawAsync(walkWorldYawDeg, grids, mode, targetName, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavFaceWorldYawAsync(double targetWorldYawDeg, string? targetName = null, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.FaceWorldYawAsync(targetWorldYawDeg, targetName, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavStepJumpAsync(double edgeNormalYawDeg, string? targetName = null, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.StepJumpAsync(edgeNormalYawDeg, targetName, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavMultiStepClimbAsync(double climbWorldYawDeg, int stepCount, string? targetName = null, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.MultiStepClimbAsync(climbWorldYawDeg, stepCount, targetName, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavDynamicDetourAsync(double targetWorldYawDeg, double grids, LabMoveMode mode, string? targetName = null, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.WalkWithDynamicDetourAsync(targetWorldYawDeg, grids, mode, targetName, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavPreviewCoastalPatrolAsync(int totalLoopStops = 28, bool clockwise = false, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.PreviewCoastalPatrolAsync(totalLoopStops, clockwise, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public Task<string> RunNavCoastalPatrolDryRunAsync(int totalLoopStops = 28, int maxStopsToVisit = 6, LabMoveMode mode = LabMoveMode.Walk, bool clockwise = false, string? targetName = null, CancellationToken cancellationToken = default)
        => Volatile.Read(ref _closing) != 0
            ? Task.FromResult("程序正在退出，无法执行导航实验。")
            : _navLabController.RunCoastalPatrolDryRunAsync(totalLoopStops, maxStopsToVisit, mode, clockwise, targetName, OnNavLabPreview, NotifyStateChanged, cancellationToken);

    public string ClearNavDynamicObstacles() => _navLabController.ClearDynamicObstacles(NotifyStateChanged);

    private void OnNavLabPreview(NavLabPreviewEvent ev)
    {
        if (ev.FrameClone is null) return;
        using (ev.FrameClone)
        {
            var boxes = ev.OverlayBoxes ?? Array.Empty<VisionOverlayBox>();
            var bmp = AutomationFrameHelper.ToPreviewBitmapSource(ev.FrameClone, maxWidth: 960);
            lock (_stateLock)
            {
                _lastFrameClone?.Dispose();
                _lastFrameClone = ev.FrameClone.Clone();
                _lastBoxes = boxes;
                _lastStatusLine = ev.StatusText;
                _previewSnapshot = new VisionPreviewSnapshot(
                    $"导航实验预览 ({ev.FrameClone.Width}×{ev.FrameClone.Height})",
                    ev.StatusText,
                    _navLabController.TelemetrySummaryText,
                    boxes,
                    bmp);
            }
        }
    }

    public void CancelPlayerLocate()
    {
        try
        {
            _locateCts?.Cancel();
        }
        catch
        {
            // best effort
        }
    }

    public async Task<string> RunPlayerLocateAsync(
        string? targetName = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "程序正在退出，无法执行地图角色定位。";

        if (!await _locateLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return "已有地图角色定位任务正在执行中，请先等待完成或点击停止定位。";

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _locateCts = linkedCts;
            _isPlayerLocateRunning = true;
            Volatile.Write(ref _playerLocateStatusText, "正在启动大地图角色定位...");
            NotifyStateChanged();

            var summary = await Task.Run(() => _mapPlayerController.ExecuteLocate(
                targetName,
                progress =>
                {
                    Volatile.Write(ref _playerLocateStatusText, progress.StatusText);
                    if (progress.FrameClone is not null)
                    {
                        using (progress.FrameClone)
                        {
                            var boxes = progress.FrameResult is not null
                                ? MapPlayerLocator.BuildOverlayBoxes(progress.FrameResult)
                                : Array.Empty<VisionOverlayBox>();
                            var bmp = AutomationFrameHelper.ToPreviewBitmapSource(progress.FrameClone, maxWidth: 960);
                            lock (_stateLock)
                            {
                                _lastFrameClone?.Dispose();
                                _lastFrameClone = progress.FrameClone.Clone();
                                _lastBoxes = boxes;
                                _lastStatusLine = progress.StatusText;
                                _previewSnapshot = new VisionPreviewSnapshot(
                                    $"大地图角色定位 ({progress.FrameClone.Width}×{progress.FrameClone.Height})",
                                    progress.StatusText,
                                    "自动跟踪白箭头 / 拉清边缘模糊 / 边界停滞检测 · 按 F12 可随时急停",
                                    boxes,
                                    bmp);
                            }
                        }
                    }
                    NotifyStateChanged();
                },
                linkedCts.Token, _nameplateColor), CancellationToken.None).ConfigureAwait(false);

            Volatile.Write(ref _playerLocateStatusText, summary.Message);
            return summary.Message;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[VisionLab] 大地图角色定位异常");
            string err = $"地图角色定位异常：{ex.Message}";
            Volatile.Write(ref _playerLocateStatusText, err);
            return err;
        }
        finally
        {
            _locateCts = null;
            _isPlayerLocateRunning = false;
            _locateLock.Release();
            NotifyStateChanged();
        }
    }

    public void CancelMovementTest()
    {
        try
        {
            _moveCts?.Cancel();
        }
        catch
        {
            // best effort
        }
    }

    public async Task<string> RunMovementTestAsync(
        LabMoveDirection direction,
        double grids,
        LabMoveMode mode,
        int? netOffsetMsOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "程序正在退出，无法执行移动测试。";

        if (!await _moveLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return "已有移动测试正在执行中，请先等待完成或点击停止移动。";

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _moveCts = linkedCts;
            _isMovementTestRunning = true;
            NotifyStateChanged();

            string result = await Task.Run(() => _movementController.ExecuteMove(
                direction,
                grids,
                mode,
                netOffsetMsOverride,
                progress =>
                {
                    Volatile.Write(ref _movementTestStatusText, progress);
                    NotifyStateChanged();
                },
                linkedCts.Token), CancellationToken.None).ConfigureAwait(false);

            Volatile.Write(ref _movementTestStatusText, result);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[VisionLab] 移动测试异常");
            string err = $"移动测试异常：{ex.Message}";
            Volatile.Write(ref _movementTestStatusText, err);
            return err;
        }
        finally
        {
            _moveCts = null;
            _isMovementTestRunning = false;
            _moveLock.Release();
            NotifyStateChanged();
        }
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
                    frameToSave, "vision_lab", boxes, statusLine);
                _logger.LogInformation("[VisionLab] 已保存人工 Review 快照: raw={RawPath}, overlay={OverlayPath}", rawPath, annotatedPath);
                return Task.FromResult($"已保存原图与画框快照至 data/snapshots：{System.IO.Path.GetFileName(annotatedPath)}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[VisionLab] 保存快照失败");
            return Task.FromResult($"截图失败：{ex.Message}");
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        try
        {
            using var pipeline = new CommonPerceptionPipeline();
            var sw = Stopwatch.StartNew();
            double emaMs = 0.0;

            while (!ct.IsCancellationRequested)
            {
                IntPtr hwnd = _processDetector.FindMainWindowHandle();
                if (hwnd == IntPtr.Zero)
                {
                    _statusText = "等待《星布谷地》游戏启动...";
                    _avgFrameLatencyText = "等待游戏";
                    NotifyStateChanged();
                    Thread.Sleep(250);
                    continue;
                }

                long t0 = sw.ElapsedMilliseconds;
                using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
                if (frame is null || frame.Empty())
                {
                    Thread.Sleep(150);
                    continue;
                }

                var mask = BuildActiveMask();
                var result = pipeline.Detect(frame, mask);
                if (mask.HasFlag(CommonPerceptionMask.CollectiblePopup))
                {
                    _collectibleTracker.ObserveNonBlocking(frame, result.CollectiblePopup, sw.ElapsedMilliseconds, ct, entry =>
                    {
                        _logger.LogInformation("[VisionLab] 收集物入账 OCR: {Name} (累计 {Total} 件, 去重 {Unique} 种)",
                            entry.Name, _collectibleTracker.TotalCount, _collectibleTracker.UniqueCount);
                    });
                }

                string lastItem = _collectibleTracker.LastRecognizedName;
                var boxes = new List<VisionOverlayBox>(
                    CommonPerceptionPipeline.BuildOverlayBoxes(result, mask, showIdleRois: true, lastCollectibleName: lastItem));

                var activeYoloKinds = GetEnabledYoloKinds();
                var yoloSummaryParts = new List<string>();
                var yoloAsciiParts = new List<string>();
                string yoloProviderTag = "";

                foreach (var kind in activeYoloKinds)
                {
                    var detector = _yoloModels.GetOrLoad(kind);
                    if (!detector.IsAvailable)
                    {
                        yoloSummaryParts.Add($"{detector.Spec.Id}:未加载");
                        continue;
                    }

                    yoloProviderTag = detector.ExecutionProviderName;
                    var dets = detector.Detect(frame);
                    for (int i = 0; i < dets.Count; i++)
                    {
                        boxes.Add(dets[i].ToOverlayBox($"yolo-{detector.Spec.Id}", i + 1));
                    }

                    if (dets.Count > 0)
                    {
                        var grouped = dets
                            .GroupBy(d => d.DisplayName)
                            .Select(g => $"{g.Key}×{g.Count()}");
                        yoloSummaryParts.Add(string.Join("/", grouped));

                        var asciiGrouped = dets
                            .GroupBy(d => d.Key)
                            .Select(g => $"{g.Key}:{g.Count()}");
                        yoloAsciiParts.Add($"{detector.Spec.Id}[{string.Join(",", asciiGrouped)}]");
                    }
                }

                double elapsedMs = Math.Max(0.1, sw.ElapsedMilliseconds - t0);
                emaMs = emaMs <= 0 ? elapsedMs : emaMs * 0.8 + elapsedMs * 0.2;

                var previewBmp = AutomationFrameHelper.ToPreviewBitmapSource(frame, maxWidth: 960);

                string itemTag = string.IsNullOrEmpty(lastItem)
                    ? ""
                    : $" | 入账:{lastItem}(共{_collectibleTracker.TotalCount})";
                string yoloTag = activeYoloKinds.Count == 0
                    ? ""
                    : yoloSummaryParts.Count > 0
                        ? $" | YOLO({yoloProviderTag}): {string.Join(" · ", yoloSummaryParts)}"
                        : $" | YOLO({yoloProviderTag}): 无目标";

                bool trackItems = mask.HasFlag(CommonPerceptionMask.CollectiblePopup);
                string strip = (trackItems ? $"入账识别中{itemTag}" : "入账识别已关闭") + yoloTag;
                string asciiStatus = $"OCR={trackItems} YOLO={string.Join(";", yoloAsciiParts)} {emaMs:F1}ms";

                lock (_stateLock)
                {
                    _lastFrameClone?.Dispose();
                    _lastFrameClone = frame.Clone();
                    _lastBoxes = boxes;
                    _lastStatusLine = asciiStatus;
                    _previewSnapshot = new VisionPreviewSnapshot(
                        $"实时基础检测预览 ({frame.Width}×{frame.Height})",
                        strip,
                        $"平均耗时 {emaMs:F1}ms · 点击「截图留档」可保存原图与标注图",
                        boxes,
                        previewBmp);
                }

                _avgFrameLatencyText = $"{emaMs:F1}ms";
                _statusText = strip;
                NotifyStateChanged();

                Thread.Sleep(50);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[VisionLab] 实时检测循环异常中止");
            _statusText = $"检测异常：{ex.Message}";
        }
        finally
        {
            _isRunning = false;
            NotifyStateChanged();
        }
    }

    private CommonPerceptionMask BuildActiveMask()
    {
        lock (_stateLock)
        {
            return _moduleEnabled["collectible"] ? CommonPerceptionMask.CollectiblePopup : CommonPerceptionMask.None;
        }
    }

    private List<YoloModelKind> GetEnabledYoloKinds()
    {
        lock (_stateLock)
        {
            var kinds = new List<YoloModelKind>(LabYoloSpecs.Length);
            foreach (var spec in LabYoloSpecs)
            {
                if (_moduleEnabled.TryGetValue(spec.LabModuleId, out bool enabled) && enabled)
                    kinds.Add(spec.Kind);
            }
            return kinds;
        }
    }

    private static VisionPreviewSnapshot BuildIdlePreview() => new(
        "实时基础检测画框预览 (Vision Lab)",
        "待机 · 点击左侧「启动预览」查看花卉、农作物与收集物入账识别结果",
        "纯只读画面监测 · 截图同时保存原图与标注图",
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
        _navLabController.Dispose();
        _lifecycleLock.Dispose();
    }
}
