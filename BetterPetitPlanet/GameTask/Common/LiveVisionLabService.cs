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
/// Live Vision Detection Lab service: runs base L1 detectors read-only on live game frames,
/// renders real-time ROI overlay boxes in VisionPreviewPanel, saves annotated review snapshots,
/// and logs every state transition to Serilog.
/// </summary>
public sealed class LiveVisionLabService : IVisionLabService, IDisposable
{
    private readonly NameplateColor _nameplateColor;
    private readonly GameProcessDetector _processDetector;
    private readonly StaminaGuardController? _stamina;
    private readonly YoloModelManager _yoloModels;
    private readonly IOcrEngine? _ocrEngine;
    private readonly ILogger<LiveVisionLabService> _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _stateLock = new();

    private static readonly YoloModelSpec[] LabYoloSpecs =
    [
        YoloModelCatalog.Fishing,
        YoloModelCatalog.Tree,
        YoloModelCatalog.Flower
    ];

    private readonly Dictionary<string, bool> _moduleEnabled = new(StringComparer.Ordinal)
    {
        ["tool"] = true,
        ["wheel"] = true,
        ["pin"] = true,
        ["stamina"] = true,
        ["sprint"] = true,
        ["jump"] = true,
        ["scene"] = true,
        ["collectible"] = true,
        ["multiplayer"] = false,
        ["map_player"] = true,
        ["yolo_fishing"] = false,
        ["yolo_tree"] = false,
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
    private volatile bool _autoSaveAnomalySnapshots;
    private string _statusText = "就绪 · 点击「启动实时预览」开始监测基础检测模块（纯只读，无键鼠输入）";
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
    public string RegressionSummaryText => "基础 10 模块 + 3 YOLO 模型";
    public string AvgFrameLatencyText => Volatile.Read(ref _avgFrameLatencyText);

    public bool ShowRoiOverlay
    {
        get => _showRoiOverlay;
        set { _showRoiOverlay = value; NotifyStateChanged(); }
    }

    public bool AutoSaveAnomalySnapshots
    {
        get => _autoSaveAnomalySnapshots;
        set { _autoSaveAnomalySnapshots = value; NotifyStateChanged(); }
    }

    public event EventHandler? StateChanged;

    public LiveVisionLabService(
        GameProcessDetector processDetector,
        YoloModelManager yoloModels,
        IOcrEngine ocrEngine,
        ILogger<LiveVisionLabService> logger,
        StaminaGuardController? stamina = null, IConfigService? config = null,
        IIslandCacheSessionService? cache = null)
    {
        _stamina = stamina;
        _processDetector = processDetector;
        _yoloModels = yoloModels;
        _ocrEngine = ocrEngine;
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
                new("tool", "L1 底座", "当前工具检测", "右下角 Tab 圆标 + 工具/动作图标模板识别", _moduleEnabled["tool"], "tool"),
                new("wheel", "L1 底座", "工具轮盘 9 槽识别", "按住 Tab 时动态匹配 9 槽位图标（抗雪地反光）", _moduleEnabled["wheel"], "wheel"),
                new("pin", "L1 感知", "世界黄色高亮标", "实时识别昆虫 / 赶海生物 / 鱼钩水滴高亮标", _moduleEnabled["pin"], "highlight_pin"),
                new("stamina", "L1 守护", "力气归零与无食物提示", "监测 Z 键红 0 及顶部无食物黑条提示", _moduleEnabled["stamina"], "stamina_zero"),
                new("sprint", "L1 底座", "疾跑 / 步行光晕检测", "识别右下角右键暖黄光晕（仅检测显示，不自动切换）", _moduleEnabled["sprint"], "sprint"),
                new("jump", "L2 导航", "黄色 Space 跳跃提示", "监测 Tab 上方跨河/翻越跳跃提示图标", _moduleEnabled["jump"], "jump"),
                new("scene", "L1 守护", "场景与新品种弹窗检测", "区分世界态 / 轮盘 / 对话或新品种弹窗 / 菜单", _moduleEnabled["scene"], "scene_hud"),
                new("collectible", "L1 底座", "收集物入账弹窗与 OCR", "检测左侧入账弹窗并异步识别收集物中文名与计数", _moduleEnabled["collectible"], "collectible_roi"),
                new("multiplayer", "L1 底座", "联机状态横幅检测", "识别左上角联机横幅供防误判门控", _moduleEnabled["multiplayer"], "multiplayer"),
                new("map_player", "L2 地图", "大地图角色定位", "M 大地图下实时识别角色名牌、橙色朝向箭头与视野外白箭头", _moduleEnabled["map_player"], "map_player")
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

    public Task<string> LoadTestVideoAsync(CancellationToken cancellationToken = default)
        => Task.FromResult("离线视频批量回归请在 lab/src/VisionDetectionLab 运行（当前页面已接通真机实时检测预览）。");

    private void RunLoop(CancellationToken ct)
    {
        try
        {
            using var pipeline = new CommonPerceptionPipeline();
            var sw = Stopwatch.StartNew();
            double emaMs = 0.0;
            string lastLogSignature = "";
            long lastAnomalySaveMs = -10000;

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
                var result = pipeline.Detect(frame, mask, mask.HasFlag(CommonPerceptionMask.Stamina)
                    ? _stamina?.Observe(hwnd, frame).Observation : null);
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

                string mapPlayerTag = "";
                bool mapPlayerEnabled;
                lock (_stateLock) { mapPlayerEnabled = _moduleEnabled.TryGetValue("map_player", out bool mp) && mp; }
                if (mapPlayerEnabled && MapUiInspector.InspectMapUi(frame, new MapUiConfig()).IsMapScreen)
                {
                    var mapRes = MapPlayerLocator.Locate(frame, targetName: null, ocrEngine: _ocrEngine, applyHudMask: true,
                        nameplateColor: _nameplateColor);
                    boxes.AddRange(MapPlayerLocator.BuildOverlayBoxes(mapRes));
                    if (mapRes.Primary is { } p)
                    {
                        string pName = string.IsNullOrWhiteSpace(p.NameText) ? "角色" : p.NameText!;
                        mapPlayerTag = p.State == MapPlayerLocateState.InView
                            ? $" | 地图:{pName}({p.PlayerPos.X:F0},{p.PlayerPos.Y:F0}) {p.OrangeArrow?.FacingAngleDeg:+0;-0}°"
                            : $" | 地图:{pName}(视野外 {p.WhiteArrow?.CardinalDirection})";
                    }
                    else
                    {
                        mapPlayerTag = " | 地图:未检出角色";
                    }
                }

                var activeYoloKinds = GetEnabledYoloKinds();
                var yoloSummaryParts = new List<string>();
                var yoloAsciiParts = new List<string>();
                string yoloProviderTag = "";
                int totalYoloBoxes = 0;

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
                    totalYoloBoxes += dets.Count;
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

                string strip = $"工具:{CommonPerceptionPipeline.FormatToolShort(result.Tool.Tool)} | " +
                               $"高亮标:{CommonPerceptionPipeline.FormatPinShort(result.HighlightPin.PinType)}" +
                               (result.HighlightPin.PinType != HighlightPinType.None ? $"({result.HighlightPin.Confidence:P0})" : "") +
                               $" | 场景:{CommonPerceptionPipeline.FormatSceneShort(result.Scene.State)} | " +
                               $"力气:{(result.Stamina.IsNoFoodToast ? "无食物!" : result.Stamina.IsPouchEmptyIcon ? "归零(0)!" : "正常")} | " +
                               $"疾跑:{(result.Sprint.IsSprintHighlighted ? "开" : "关")} | " +
                               $"跳跃:{(result.Jump.CanJump ? "可跳" : "无")}{itemTag}{mapPlayerTag}{yoloTag}";

                string yoloAscii = yoloAsciiParts.Count > 0 ? $" YOLO={string.Join(";", yoloAsciiParts)}" : "";
                string asciiStatus = $"Tool={result.Tool.Tool} Pin={result.HighlightPin.PinType}({result.HighlightPin.Confidence:F2}) " +
                                     $"Scene={result.Scene.State} StaminaZero={result.Stamina.IsPouchEmptyIcon} NoFood={result.Stamina.IsNoFoodToast} " +
                                     $"Sprint={result.Sprint.IsSprintHighlighted} Jump={result.Jump.CanJump}{yoloAscii} {emaMs:F1}ms";

                // Log only on meaningful state transitions so review logs stay crisp and readable
                string sig = $"{result.Tool.Tool}|{result.ToolWheel.IsOpen}|{result.HighlightPin.PinType}|" +
                             $"{result.Stamina.IsPouchEmptyIcon}|{result.Stamina.IsNoFoodToast}|" +
                             $"{result.Sprint.IsSprintHighlighted}|{result.Jump.CanJump}|{result.Scene.State}|{result.Multiplayer.IsMultiplayerActive}|{yoloAscii}";
                if (sig != lastLogSignature)
                {
                    lastLogSignature = sig;
                    _logger.LogInformation(
                        "[VisionLab] 状态变化 | Tool={Tool}({ToolConf:P0},Tab={Tab}) Wheel={Wheel} Pin={Pin}({PinConf:P0}) " +
                        "StaminaZero={Zero}({RedPx}px) NoFood={NoFood}({NoFoodScore:P0}) Sprint={Sprint}({SprintPx}px) Jump={Jump}({JumpPx}px) Scene={Scene} MP={Mp} YoloBoxes={YoloCnt}{YoloInfo}",
                        result.Tool.Tool, result.Tool.Confidence, result.Tool.TabVisible,
                        result.ToolWheel.IsOpen,
                        result.HighlightPin.PinType, result.HighlightPin.Confidence,
                        result.Stamina.IsPouchEmptyIcon, result.Stamina.RedZeroPixels1080p,
                        result.Stamina.IsNoFoodToast, result.Stamina.NoFoodMatchScore,
                        result.Sprint.IsSprintHighlighted, result.Sprint.YellowHaloPixels1080p,
                        result.Jump.CanJump, result.Jump.YellowPixels1080p,
                        result.Scene.State, result.Multiplayer.IsMultiplayerActive,
                        totalYoloBoxes, yoloAscii);

                    if (_autoSaveAnomalySnapshots &&
                        (result.Stamina.IsPouchEmptyIcon || result.Stamina.IsNoFoodToast || result.HighlightPin.PinType != HighlightPinType.None) &&
                        sw.ElapsedMilliseconds - lastAnomalySaveMs >= 3000)
                    {
                        lastAnomalySaveMs = sw.ElapsedMilliseconds;
                        AutomationFrameHelper.SaveReviewSnapshot(frame, "vision_event", boxes, asciiStatus);
                    }
                }

                lock (_stateLock)
                {
                    _lastFrameClone?.Dispose();
                    _lastFrameClone = frame.Clone();
                    _lastBoxes = boxes;
                    _lastStatusLine = asciiStatus;
                    _previewSnapshot = new VisionPreviewSnapshot(
                        $"实时基础检测预览 ({frame.Width}×{frame.Height})",
                        strip,
                        $"平均耗时 {emaMs:F1}ms · 状态变化自动写入 data/logs/better_petit_planet.log，点击「截图留档」可保存原图+画框图供 Review",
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
            var m = CommonPerceptionMask.None;
            if (_moduleEnabled["tool"]) m |= CommonPerceptionMask.CurrentTool;
            if (_moduleEnabled["wheel"]) m |= CommonPerceptionMask.ToolWheel;
            if (_moduleEnabled["pin"]) m |= CommonPerceptionMask.HighlightPin;
            if (_moduleEnabled["stamina"]) m |= CommonPerceptionMask.Stamina;
            if (_moduleEnabled["sprint"]) m |= CommonPerceptionMask.Sprint;
            if (_moduleEnabled["jump"]) m |= CommonPerceptionMask.Jump;
            if (_moduleEnabled["scene"]) m |= CommonPerceptionMask.Scene;
            if (_moduleEnabled["collectible"]) m |= CommonPerceptionMask.CollectiblePopup;
            if (_moduleEnabled["multiplayer"]) m |= CommonPerceptionMask.Multiplayer;
            return m;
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
        "待机 · 点击左侧「启动实时预览」查看当前工具 / 高亮标 / 力气食物 / 疾跑 / 跳跃 / 场景实时画框",
        "纯只读画面监测 · 所有状态变化写入 data/logs/better_petit_planet.log，截图同时保存原图与标注图",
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
