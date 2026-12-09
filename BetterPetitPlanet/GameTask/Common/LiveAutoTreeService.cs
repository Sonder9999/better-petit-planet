using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.Navigation;
using BetterPetitPlanet.GameTask.Woodcutting;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Full AutoTree service combining:
/// - tree_v2.onnx DirectML real-time YOLO perception & annotated preview
/// - Phase 1 Unified Navigation (WeightedAStar + TSP + PoseEstimator2D + StallOdometry)
/// - Phase 3 Common Tab ToolWheelService (Hand / Axe)
/// - Phase 4 WoodcuttingStateMachine (align, shake fruit, chop, pickup sweep, Z auto-eat, 06:00 daily reset).
/// </summary>
public sealed class LiveAutoTreeService : IAutoTreeService, IDisposable
{
    private readonly GameProcessDetector _processDetector;
    private readonly YoloModelManager _yoloModels;
    private readonly ILogger<LiveAutoTreeService> _logger;
    private readonly AutomationSceneCoordinator? _sceneCoordinator;
    private readonly IMinimapNavigationService? _minimapNav;
    private readonly ToolWheelService? _toolWheel;
    private readonly IConfigService? _configService;
    private readonly DailyWoodcuttingProgressStore _progressStore = new();
    private readonly InputOwner _inputOwner = new("AutoTree");
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Task _completion = Task.CompletedTask;
    private int _closing;

    private volatile bool _isRunning;
    private volatile bool _showRoiOverlay = true;
    private string _executionMode = "PreviewOnly";
    private volatile bool _shakeBeforeChop = true;
    private volatile bool _enablePickupSweep = true;
    private volatile bool _autoEatEnabled = true;
    private int _autoEatDelayMs = 3000;

    private int _detectedTreeCount;
    private int _completedTreeCount;
    private int _totalTargetCount;
    private double _avgFrameLatencyMs;
    private string _stageText = "待机";
    private string _statusText = "就绪 · 可选择「仅视觉预览」或「自动摇果+砍树」启动";
    private VisionPreviewSnapshot _previewSnapshot;
    private Mat? _lastFrameClone;
    private IReadOnlyList<VisionOverlayBox> _lastBoxes = Array.Empty<VisionOverlayBox>();
    private string _lastStatusLine = "";

    public BetaModuleDescriptor Descriptor { get; } = new(
        "auto-tree",
        "自动砍树",
        "Beta · 日常自动化",
        "已接入 · 寻路 + 轮盘 + 摇果砍树",
        "BetterPetitPlanet.GameTask.Common",
        true);

    public bool IsRunning => _isRunning;
    public string StatusText => Volatile.Read(ref _statusText);
    public string StageText => Volatile.Read(ref _stageText);
    public string ModelBadge => IsRunning
        ? (ParseMode(_executionMode) == WoodcuttingMode.PreviewOnly ? "预览中" : "自动执行中")
        : "待机";
    public int DetectedTreeCount => Volatile.Read(ref _detectedTreeCount);
    public int CompletedTreeCount => Volatile.Read(ref _completedTreeCount);
    public int TotalTargetCount => Volatile.Read(ref _totalTargetCount);
    public double AvgFrameLatencyMs => Volatile.Read(ref _avgFrameLatencyMs);
    public Task Completion => Volatile.Read(ref _completion);

    public bool ShowRoiOverlay
    {
        get => _showRoiOverlay;
        set { _showRoiOverlay = value; NotifyStateChanged(); }
    }

    public string ExecutionMode
    {
        get => Volatile.Read(ref _executionMode);
        set
        {
            string normalized = NormalizeMode(value);
            Volatile.Write(ref _executionMode, normalized);
            SaveConfig();
            NotifyStateChanged();
        }
    }

    public bool ShakeBeforeChop
    {
        get => _shakeBeforeChop;
        set { _shakeBeforeChop = value; SaveConfig(); NotifyStateChanged(); }
    }

    public bool EnablePickupSweep
    {
        get => _enablePickupSweep;
        set { _enablePickupSweep = value; SaveConfig(); NotifyStateChanged(); }
    }

    public bool AutoEatEnabled
    {
        get => _autoEatEnabled;
        set { _autoEatEnabled = value; SaveConfig(); NotifyStateChanged(); }
    }

    public event EventHandler? StateChanged;

    public LiveAutoTreeService(
        GameProcessDetector processDetector,
        YoloModelManager yoloModels,
        ILogger<LiveAutoTreeService> logger,
        AutomationSceneCoordinator? sceneCoordinator = null,
        IMinimapNavigationService? minimapNav = null,
        ToolWheelService? toolWheel = null,
        IConfigService? configService = null)
    {
        _processDetector = processDetector;
        _yoloModels = yoloModels;
        _logger = logger;
        _sceneCoordinator = sceneCoordinator;
        _minimapNav = minimapNav;
        _toolWheel = toolWheel;
        _configService = configService;

        if (_configService is not null)
        {
            var cfg = _configService.Config.AutoTree;
            _executionMode = NormalizeMode(cfg.ExecutionMode);
            _shakeBeforeChop = cfg.ShakeBeforeChop;
            _enablePickupSweep = cfg.EnablePickupSweep;
            _autoEatEnabled = cfg.AutoEatEnabled;
            _autoEatDelayMs = Math.Clamp(cfg.AutoEatDelayMs, 800, 8000);
        }

        _previewSnapshot = BuildIdlePreview();
        _sceneCoordinator?.RegisterScene(Descriptor.ModuleId, this);
    }

    public VisionPreviewSnapshot GetPreviewSnapshot()
    {
        lock (_stateLock)
            return _previewSnapshot;
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "程序正在退出，无法启动自动砍树。";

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

            var mode = ParseMode(_executionMode);
            _stageText = mode == WoodcuttingMode.PreviewOnly ? "视觉预览" : "启动自动砍树";
            _statusText = mode == WoodcuttingMode.PreviewOnly
                ? "实时树木检测运行中（tree_v2 · 纯只读画框，无键鼠输入）"
                : $"自动砍树运行中（模式：{FormatModeLabel(mode)}）";
            NotifyStateChanged();

            var token = _cts.Token;
            _loopTask = mode == WoodcuttingMode.PreviewOnly
                ? Task.Run(() => RunPreviewLoop(token), CancellationToken.None)
                : Task.Run(() => RunAutomationLoopAsync(mode, token), CancellationToken.None);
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
                _stageText = "待机";
                _statusText = "已停止 · 自动砍树待机中";
                NotifyStateChanged();
                return _statusText;
            }

            _cts?.Cancel();
            if (_loopTask is { } task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(2.5), cancellationToken).ConfigureAwait(false); }
                catch { /* best effort */ }
            }

            ReleaseAllMovementKeys();
            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
            _isRunning = false;
            _detectedTreeCount = 0;
            _stageText = "已停止";
            _statusText = "已停止 · 自动砍树已关闭";
            NotifyStateChanged();
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
            _sceneCoordinator?.NotifySceneStopped(Descriptor.ModuleId);
        }
    }

    public Task<string> ResetDailyProgressAsync(CancellationToken cancellationToken = default)
    {
        _progressStore.ResetAll();
        _completedTreeCount = 0;
        _statusText = "已重置今日砍树进度（下次启动将重新覆盖全部树木）";
        NotifyStateChanged();
        return Task.FromResult(_statusText);
    }

    public void RequestStop(long deadlineMs)
    {
        Interlocked.Exchange(ref _closing, 1);
        _cts?.Cancel();
        ReleaseAllMovementKeys();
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
                    frameToSave, "auto_tree", boxes, statusLine);
                _logger.LogInformation("[AutoTree] 已保存 Review 快照: raw={RawPath}, overlay={OverlayPath}", rawPath, annotatedPath);
                return Task.FromResult($"已保存原图与画框快照至 data/snapshots：{System.IO.Path.GetFileName(annotatedPath)}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AutoTree] 保存快照失败");
            return Task.FromResult($"截图失败：{ex.Message}");
        }
    }

    private async Task RunAutomationLoopAsync(WoodcuttingMode mode, CancellationToken ct)
    {
        try
        {
            if (_toolWheel is null)
            {
                _statusText = "未注册 ToolWheelService，自动切换为仅视觉预览模式";
                NotifyStateChanged();
                RunPreviewLoop(ct);
                return;
            }

            var options = new WoodcuttingOptions
            {
                Mode = mode,
                ShakeBeforeChop = _shakeBeforeChop,
                EnablePickupSweep = _enablePickupSweep,
                AutoEatEnabled = _autoEatEnabled,
                AutoEatDelayMs = _autoEatDelayMs
            };

            var actuator = new LiveWoodcuttingActuator(_processDetector, _yoloModels, _toolWheel, _inputOwner);
            var sm = new WoodcuttingStateMachine(actuator);

            // Start a background preview refresh task so the UI stays live during automation.
            using var previewCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var previewTask = Task.Run(() => RunPreviewRefreshTickLoop(previewCts.Token), CancellationToken.None);

            try
            {
                var grid = _minimapNav?.ActiveGrid;
                var pose = _minimapNav?.ActivePoseEstimator;

                if (grid is not null && pose is not null && _minimapNav is not null)
                {
                    var snapshot = _minimapNav.CurrentSnapshot;
                    var treePois = snapshot.Pois
                        .Where(p => string.Equals(p.Kind, "tree", StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    string mapKey = string.IsNullOrWhiteSpace(_minimapNav.LoadedMapName)
                        ? "default_island"
                        : _minimapNav.LoadedMapName;

                    if (treePois.Count > 0)
                    {
                        var stats = await sm.RunRouteAsync(
                            grid,
                            pose,
                            _minimapNav.CalibrationProfile,
                            treePois,
                            options,
                            mapKey,
                            _progressStore,
                            onStats: ApplyRunStats,
                            onPoseUpdated: p => _minimapNav.UpdatePoseFromExternal(p),
                            onActiveRouteUpdated: wps => _minimapNav.UpdateActiveRoute(wps),
                            ct: ct).ConfigureAwait(false);

                        ApplyRunStats(stats);
                        return;
                    }
                }

                // Fallback when no stitched map / tree POIs are loaded: run local visual-only passes.
                while (!ct.IsCancellationRequested)
                {
                    bool keepGoing = await sm.RunLocalVisualPassAsync(options, ApplyRunStats, ct).ConfigureAwait(false);
                    if (!keepGoing)
                        break;
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                previewCts.Cancel();
                try { await previewTask.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false); }
                catch { /* best effort */ }
            }
        }
        catch (OperationCanceledException)
        {
            _stageText = "已停止";
            _statusText = "自动砍树已取消";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AutoTree] 自动砍树执行异常");
            _stageText = "异常";
            _statusText = $"自动砍树异常：{ex.Message}";
        }
        finally
        {
            ReleaseAllMovementKeys();
            _isRunning = false;
            NotifyStateChanged();
        }
    }

    private void RunPreviewRefreshTickLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        double emaMs = 0.0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_sceneCoordinator?.IsYieldRequiredForExclusiveCapture(Descriptor.ModuleId) == true)
                {
                    Thread.Sleep(50);
                    continue;
                }
                UpdatePreviewOnce(sw, ref emaMs);
            }
            catch
            {
                // keep preview loop resilient
            }
            Thread.Sleep(120);
        }
    }

    private void RunPreviewLoop(CancellationToken ct)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            double emaMs = 0.0;

            while (!ct.IsCancellationRequested)
            {
                if (_sceneCoordinator?.IsYieldRequiredForExclusiveCapture(Descriptor.ModuleId) == true)
                {
                    Thread.Sleep(30);
                    continue;
                }

                if (!UpdatePreviewOnce(sw, ref emaMs))
                {
                    Thread.Sleep(200);
                    continue;
                }

                Thread.Sleep(50);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AutoTree] 实时感知循环异常");
            _statusText = $"检测异常：{ex.Message}";
        }
        finally
        {
            _isRunning = false;
            NotifyStateChanged();
        }
    }

    private bool UpdatePreviewOnce(Stopwatch sw, ref double emaMs)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
        {
            _statusText = "等待《星布谷地》游戏启动...";
            _detectedTreeCount = 0;
            NotifyStateChanged();
            return false;
        }

        long t0 = sw.ElapsedMilliseconds;
        using Mat? frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
        if (frame is null || frame.Empty())
            return false;

        var detector = _yoloModels.GetOrLoad(YoloModelKind.Tree);
        var boxes = new List<VisionOverlayBox>();
        int mature = 0, medium = 0, bamboo = 0, cactus = 0;
        string provider = detector.ExecutionProviderName;

        if (detector.IsAvailable)
        {
            var dets = detector.Detect(frame);
            for (int i = 0; i < dets.Count; i++)
            {
                var d = dets[i];
                if (d.Key == "tree_mature") mature++;
                else if (d.Key == "tree_medium") medium++;
                else if (d.Key == "bamboo") bamboo++;
                else if (d.Key == "cactus") cactus++;
                boxes.Add(d.ToOverlayBox("tree", i + 1));
            }
        }

        int count = mature + bamboo + cactus;
        double elapsedMs = Math.Max(0.1, sw.ElapsedMilliseconds - t0);
        emaMs = emaMs <= 0 ? elapsedMs : emaMs * 0.8 + elapsedMs * 0.2;

        var previewBmp = AutomationFrameHelper.ToPreviewBitmapSource(frame, maxWidth: 960);
        string strip = detector.IsAvailable
            ? $"LIVE · {frame.Width}×{frame.Height} · 可砍:{count} (大树:{mature}/竹:{bamboo}/仙人掌:{cactus}) · 中树:{medium} · {emaMs:F1}ms ({provider})"
            : "未找到 Assets/Models/Yolo/tree_v2.onnx";
        string asciiLine = $"Choppable={count} Mature={mature} Bamboo={bamboo} Cactus={cactus} Medium={medium} Provider={provider} {emaMs:F1}ms";

        lock (_stateLock)
        {
            _lastFrameClone?.Dispose();
            _lastFrameClone = frame.Clone();
            _lastBoxes = boxes;
            _lastStatusLine = asciiLine;
            _previewSnapshot = new VisionPreviewSnapshot(
                $"实时树木识别画框预览 ({frame.Width}×{frame.Height})",
                strip,
                $"tree_v2.onnx (640px · DirectML) · 阶段：{_stageText} · 平均耗时 {emaMs:F1}ms",
                boxes,
                previewBmp);
        }

        _detectedTreeCount = count;
        _avgFrameLatencyMs = emaMs;
        if (ParseMode(_executionMode) == WoodcuttingMode.PreviewOnly)
            _statusText = strip;
        NotifyStateChanged();
        return true;
    }

    private void ApplyRunStats(WoodcuttingRunStats stats)
    {
        _stageText = stats.StageLabel;
        _completedTreeCount = stats.CompletedTreeCount;
        _totalTargetCount = stats.TotalTargetCount;
        _statusText = $"{stats.StageLabel} · 进度 {stats.CompletedTreeCount}/{stats.TotalTargetCount} · 摇果 {stats.ShakeCount} · 挥斧 {stats.ChopSwingCount}";
        NotifyStateChanged();
    }

    private void ReleaseAllMovementKeys()
    {
        foreach (string k in new[] { "W", "A", "S", "D", "Shift", "Space", "Tab" })
            AutomationInputHelper.KeyUpSafe(_inputOwner, k);
    }

    private void SaveConfig()
    {
        if (_configService is null)
            return;
        var cfg = _configService.Config.AutoTree;
        cfg.ExecutionMode = _executionMode;
        cfg.ShakeBeforeChop = _shakeBeforeChop;
        cfg.EnablePickupSweep = _enablePickupSweep;
        cfg.AutoEatEnabled = _autoEatEnabled;
        cfg.AutoEatDelayMs = _autoEatDelayMs;
        _configService.Save();
    }

    private static string NormalizeMode(string? mode) => mode?.Trim() switch
    {
        "ChopAndShake" => "ChopAndShake",
        "ChopOnly" => "ChopOnly",
        "ShakeOnly" => "ShakeOnly",
        _ => "PreviewOnly"
    };

    private static WoodcuttingMode ParseMode(string mode) => mode switch
    {
        "ChopAndShake" => WoodcuttingMode.ChopAndShake,
        "ChopOnly" => WoodcuttingMode.ChopOnly,
        "ShakeOnly" => WoodcuttingMode.ShakeOnly,
        _ => WoodcuttingMode.PreviewOnly
    };

    private static string FormatModeLabel(WoodcuttingMode mode) => mode switch
    {
        WoodcuttingMode.ChopAndShake => "自动摇果+砍树",
        WoodcuttingMode.ChopOnly => "仅自动砍树",
        WoodcuttingMode.ShakeOnly => "仅自动摇果",
        _ => "仅视觉预览"
    };

    private static VisionPreviewSnapshot BuildIdlePreview() => new(
        "实时树木识别画框预览",
        "待机 · 点击左侧「启动」查看树木检测或执行全自动砍树",
        string.Empty,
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
}
