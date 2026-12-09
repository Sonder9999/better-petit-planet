using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common.Yolo;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Live YOLO perception service for Tree / Mining / Flower / Crop Farm page.
/// Dynamically runs tree_v2.onnx, flower_v2.onnx, or general_v1.onnx (ore_node) based on the active sub-mode,
/// rendering real-time DirectML bounding boxes in VisionPreviewPanel (read-only preview, zero input injection).
/// </summary>
public sealed class LiveTreeFlowerFarmService : ITreeFlowerFarmService, IDisposable
{
    public const string SubModeTree = "砍树 / 摇果";
    public const string SubModeMining = "挖矿 (T11)";
    public const string SubModeFlower = "收花与浇水 (petit_tree_flower)";
    public const string SubModeCrop = "农田收菜 (3×3 丰硕/奇异)";

    private readonly GameProcessDetector _processDetector;
    private readonly YoloModelManager _yoloModels;
    private readonly ILogger<LiveTreeFlowerFarmService> _logger;
    private readonly AutomationSceneCoordinator? _sceneCoordinator;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Task _completion = Task.CompletedTask;
    private int _closing;

    private volatile bool _isRunning;
    private volatile bool _showRoiOverlay = true;
    private string _activeSubMode = SubModeTree;
    private string _treeBehavior = "摇果 + 砍树";
    private bool _eightNeighborPickupEnabled = true;
    private bool _dedupAndEscUnstuckEnabled = true;
    private bool _flowerBatchWateringEnabled = true;
    private bool _cropHarvestWhitelistEnabled = true;
    private string _statusText = "就绪 · 已接入 tree_v2 / flower_v2 / general_v1 DirectML 模型，点击「启动实时预览」查看实机画框";
    private string _detectionSummaryText = "待机";
    private VisionPreviewSnapshot _previewSnapshot;
    private Mat? _lastFrameClone;
    private IReadOnlyList<VisionOverlayBox> _lastBoxes = Array.Empty<VisionOverlayBox>();
    private string _lastStatusLine = "";

    public BetaModuleDescriptor Descriptor { get; } = new(
        "tree-flower-farm",
        "树木、花田与农田",
        "Beta · 日常自动化",
        "已接入 · YOLO 实时感知",
        "BetterPetitPlanet.GameTask.Common",
        true);

    public bool IsRunning => _isRunning;
    public string StatusText => Volatile.Read(ref _statusText);
    public Task Completion => Volatile.Read(ref _completion);
    public string DetectionSummaryText => Volatile.Read(ref _detectionSummaryText);

    public string ActiveModelBadge => ResolveModelSpec(_activeSubMode) switch
    {
        var spec when spec.Kind == YoloModelKind.Tree => "tree_v2 · 640px · DirectML",
        var spec when spec.Kind == YoloModelKind.Flower => "flower_v2 · 960px · DirectML",
        _ => "general_v1 (矿石) · 640px · DirectML"
    };

    public string ActiveSubMode
    {
        get => Volatile.Read(ref _activeSubMode);
        set
        {
            if (string.IsNullOrWhiteSpace(value) || _activeSubMode == value) return;
            Volatile.Write(ref _activeSubMode, value);
            if (!_isRunning)
            {
                lock (_stateLock)
                    _previewSnapshot = BuildIdlePreview();
            }
            _logger.LogInformation("[TreeFlowerFarm] 切换子模式 -> {SubMode} ({Model})", value, ActiveModelBadge);
            NotifyStateChanged();
        }
    }

    public string TreeBehavior
    {
        get => _treeBehavior;
        set { _treeBehavior = value; NotifyStateChanged(); }
    }

    public bool EightNeighborPickupEnabled
    {
        get => _eightNeighborPickupEnabled;
        set { _eightNeighborPickupEnabled = value; NotifyStateChanged(); }
    }

    public bool DedupAndEscUnstuckEnabled
    {
        get => _dedupAndEscUnstuckEnabled;
        set { _dedupAndEscUnstuckEnabled = value; NotifyStateChanged(); }
    }

    public bool FlowerBatchWateringEnabled
    {
        get => _flowerBatchWateringEnabled;
        set { _flowerBatchWateringEnabled = value; NotifyStateChanged(); }
    }

    public bool CropHarvestWhitelistEnabled
    {
        get => _cropHarvestWhitelistEnabled;
        set { _cropHarvestWhitelistEnabled = value; NotifyStateChanged(); }
    }

    public bool ShowRoiOverlay
    {
        get => _showRoiOverlay;
        set { _showRoiOverlay = value; NotifyStateChanged(); }
    }

    public event EventHandler? StateChanged;

    public LiveTreeFlowerFarmService(
        GameProcessDetector processDetector,
        YoloModelManager yoloModels,
        ILogger<LiveTreeFlowerFarmService> logger,
        AutomationSceneCoordinator? sceneCoordinator = null)
    {
        _processDetector = processDetector;
        _yoloModels = yoloModels;
        _logger = logger;
        _sceneCoordinator = sceneCoordinator;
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
            return "程序正在退出，无法启动树木与花田感知。";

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
            _statusText = $"实时 YOLO 感知运行中 · 当前模式：{ActiveSubMode}（纯只读画框，无键鼠操作）";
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
                _statusText = "已停止 · 树木与花田感知待机中";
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
            _detectionSummaryText = "待机";
            _statusText = "已停止 · 树木与花田实时画框已关闭";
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
                    frameToSave, "tree_flower_farm", boxes, statusLine);
                _logger.LogInformation("[TreeFlowerFarm] 已保存人工 Review 快照: raw={RawPath}, overlay={OverlayPath}", rawPath, annotatedPath);
                return Task.FromResult($"已保存原图与画框快照至 data/snapshots：{System.IO.Path.GetFileName(annotatedPath)}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[TreeFlowerFarm] 保存快照失败");
            return Task.FromResult($"截图失败：{ex.Message}");
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            double emaMs = 0.0;
            string lastLogSig = "";

            while (!ct.IsCancellationRequested)
            {
                if (_sceneCoordinator?.IsYieldRequiredForExclusiveCapture(Descriptor.ModuleId) == true)
                {
                    Thread.Sleep(30);
                    continue;
                }

                IntPtr hwnd = _processDetector.FindMainWindowHandle();
                if (hwnd == IntPtr.Zero)
                {
                    _statusText = "等待《星布谷地》游戏启动...";
                    _detectionSummaryText = "等待游戏";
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

                string subMode = ActiveSubMode;
                var spec = ResolveModelSpec(subMode);
                var detector = _yoloModels.GetOrLoad(spec.Kind);
                var boxes = new List<VisionOverlayBox>();
                string summary;
                string asciiSummary;

                if (!detector.IsAvailable)
                {
                    summary = $"未找到模型 {spec.FileName}";
                    asciiSummary = $"{spec.Id}=unavailable";
                }
                else
                {
                    var allDets = detector.Detect(frame);
                    var filtered = FilterBySubMode(subMode, allDets);
                    for (int i = 0; i < filtered.Count; i++)
                    {
                        boxes.Add(filtered[i].ToOverlayBox($"tff-{spec.Id}", i + 1));
                    }

                    if (filtered.Count == 0)
                    {
                        summary = $"未检测到目标 ({spec.Id} · {detector.ExecutionProviderName})";
                        asciiSummary = $"{spec.Id}[0]";
                    }
                    else
                    {
                        var cnGroups = filtered.GroupBy(d => d.DisplayName).Select(g => $"{g.Key}×{g.Count()}");
                        var enGroups = filtered.GroupBy(d => d.Key).Select(g => $"{g.Key}:{g.Count()}");
                        summary = $"{string.Join(" / ", cnGroups)} ({detector.ExecutionProviderName})";
                        asciiSummary = $"{spec.Id}[{string.Join(",", enGroups)}]";
                    }
                }

                double elapsedMs = Math.Max(0.1, sw.ElapsedMilliseconds - t0);
                emaMs = emaMs <= 0 ? elapsedMs : emaMs * 0.8 + elapsedMs * 0.2;

                var previewBmp = AutomationFrameHelper.ToPreviewBitmapSource(frame, maxWidth: 960);
                string strip = $"模式: {subMode} | {summary} | {emaMs:F1}ms";
                string asciiLine = $"SubMode={subMode} {asciiSummary} {emaMs:F1}ms";

                string sig = $"{subMode}|{asciiSummary}";
                if (sig != lastLogSig)
                {
                    lastLogSig = sig;
                    _logger.LogInformation("[TreeFlowerFarm] {Line}", asciiLine);
                }

                lock (_stateLock)
                {
                    _lastFrameClone?.Dispose();
                    _lastFrameClone = frame.Clone();
                    _lastBoxes = boxes;
                    _lastStatusLine = asciiLine;
                    _previewSnapshot = new VisionPreviewSnapshot(
                        $"实时 YOLO 画框预览 ({subMode} · {frame.Width}×{frame.Height})",
                        strip,
                        $"模型 {spec.FileName} ({spec.InputSize}px) · 平均耗时 {emaMs:F1}ms · 点击「截图留档」可保存原图+画框图",
                        boxes,
                        previewBmp);
                }

                _detectionSummaryText = summary;
                _statusText = strip;
                NotifyStateChanged();

                Thread.Sleep(50);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TreeFlowerFarm] 实时感知循环异常");
            _statusText = $"检测异常：{ex.Message}";
        }
        finally
        {
            _isRunning = false;
            NotifyStateChanged();
        }
    }

    private static YoloModelSpec ResolveModelSpec(string subMode) => subMode switch
    {
        SubModeFlower => YoloModelCatalog.Flower,
        SubModeCrop => YoloModelCatalog.Flower,
        SubModeMining => YoloModelCatalog.General,
        _ => YoloModelCatalog.Tree
    };

    private static List<YoloDetection> FilterBySubMode(string subMode, IReadOnlyList<YoloDetection> detections)
    {
        if (detections.Count == 0)
            return [];

        return subMode switch
        {
            SubModeMining => detections.Where(d => d.Key == "ore_node").ToList(),
            SubModeFlower => detections.Where(d => d.Key != "crop").ToList(),
            SubModeCrop => detections.Where(d => d.Key == "crop").ToList(),
            _ => detections.ToList()
        };
    }

    private VisionPreviewSnapshot BuildIdlePreview()
    {
        var spec = ResolveModelSpec(_activeSubMode);
        return new VisionPreviewSnapshot(
            $"实时 YOLO 画框预览 ({_activeSubMode})",
            $"待机 · 当前绑定模型 {spec.FileName} ({spec.InputSize}px · DirectML)",
            "切换上方模式芯片将自动切换对应 YOLO 模型（砍树→tree_v2，收花/农田→flower_v2，挖矿→general_v1）",
            Array.Empty<VisionOverlayBox>());
    }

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
