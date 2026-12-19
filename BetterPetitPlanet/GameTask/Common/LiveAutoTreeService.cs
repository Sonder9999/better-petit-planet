using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common.Yolo;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Standalone AutoTree YOLO perception service (tree_v1.onnx, 640px, DirectML).
/// Read-only real-time tree detection preview and annotated snapshot capture.
/// </summary>
public sealed class LiveAutoTreeService : IAutoTreeService, IDisposable
{
    private readonly IIslandCacheSessionService? _cache;
    private readonly INavRunCoordinator? _navigation;
    private readonly AutomationPriorityGate _patrolGate;
    private bool _autoHarvest;
    public bool AutoHarvest
    {
        get => _autoHarvest;
        set
        {
            if (_isRunning || value == _autoHarvest) return;
            _autoHarvest = value;
            _detectedTreeCount = 0;
            lock (_stateLock) _previewSnapshot = BuildIdlePreview();
            NotifyStateChanged();
        }
    }

    private readonly GameProcessDetector _processDetector;
    private readonly YoloModelManager _yoloModels;
    private readonly ILogger<LiveAutoTreeService> _logger;
    private readonly AutomationSceneCoordinator? _sceneCoordinator;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Task _completion = Task.CompletedTask;
    private int _closing;

    private volatile bool _isRunning;
    private volatile bool _showRoiOverlay = true;
    private int _detectedTreeCount;
    private double _avgFrameLatencyMs;
    private string _statusText = "就绪 · 点击「启动预览」查看树木识别";
    private VisionPreviewSnapshot _previewSnapshot;
    private Mat? _lastFrameClone;
    private IReadOnlyList<VisionOverlayBox> _lastBoxes = Array.Empty<VisionOverlayBox>();
    private string _lastStatusLine = "";

    public BetaModuleDescriptor Descriptor { get; } = new(
        "auto-tree",
        "树木识别",
        "日常辅助",
        "识别预览",
        "BetterPetitPlanet.GameTask.Common",
        true);

    public bool IsRunning => _isRunning;
    public string StatusText => Volatile.Read(ref _statusText);
    public string ModelBadge => IsRunning ? "运行中" : "待机";
    public int DetectedTreeCount => Volatile.Read(ref _detectedTreeCount);
    public double AvgFrameLatencyMs => Volatile.Read(ref _avgFrameLatencyMs);
    public Task Completion => Volatile.Read(ref _completion);

    public bool ShowRoiOverlay
    {
        get => _showRoiOverlay;
        set { _showRoiOverlay = value; NotifyStateChanged(); }
    }

    public event EventHandler? StateChanged;

    public LiveAutoTreeService(
        GameProcessDetector processDetector,
        YoloModelManager yoloModels,
        ILogger<LiveAutoTreeService> logger,
        AutomationSceneCoordinator? sceneCoordinator = null,
        IIslandCacheSessionService? cache = null, INavRunCoordinator? navigation = null)
    {
        _processDetector = processDetector;
        _yoloModels = yoloModels;
        _logger = logger;
        _sceneCoordinator = sceneCoordinator;
        _patrolGate = new AutomationPriorityGate(sceneCoordinator, Descriptor.ModuleId);
        _cache = cache;
        _navigation = navigation;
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
            return "程序正在退出，无法启动树木识别。";

        if (_isRunning)
            return StatusText;

        var harvest = AutoHarvest;
        var state = _cache?.State;
        if (harvest && (state?.Ready != true || _navigation is null))
            return state?.Hint ?? "请先读取岛屿缓存";
        if (harvest && !_yoloModels.IsModelFilePresent(YoloModelKind.Tree))
            return "请先安装树木识别模型";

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

            if (harvest != AutoHarvest || harvest && !ReferenceEquals(state, _cache?.State))
                return "模式或缓存已变化，请重试";
            var request = harvest ? state!.Map!.CreateRun(NavCase.HarvestTrees) : null;
            _cts?.Dispose();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _isRunning = true;
            _statusText = harvest ? "伐木巡逻中" : "识别预览中";
            NotifyStateChanged();

            var token = _cts.Token;
            _loopTask = request is null ? Task.Run(() => RunLoop(token))
                : Task.Run(() => HarvestAsync(request, token));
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
                _statusText = "已停止 · 树木识别待机中";
                NotifyStateChanged();
                return _statusText;
            }

            _cts?.Cancel();
            if (_loopTask is { } task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
                catch (TimeoutException) { return "正在停止"; }
            }

            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
            _isRunning = false;
            _detectedTreeCount = 0;
            _statusText = "已停止";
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

    private async Task HarvestAsync(NavRunRequest request, CancellationToken ct)
    {
        try
        {
            await _patrolGate.RunAsync(async token =>
            {
                var result = await _navigation!.RunAsync(request, token).ConfigureAwait(false);
                _statusText = result.Outcome switch
                {
                    "Completed" => $"巡逻完成 · 处理 {result.CompletedGoals} 棵",
                    "Cancelled" => "已停止",
                    "Busy" => "其他导航任务运行中",
                    _ => "伐木中止，请检查地图与工具"
                };
                if (result.FailureCode is not null)
                    _logger.LogWarning("Tree patrol stopped: {Reason}", result.FailureCode);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { _statusText = "已停止"; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tree patrol failed");
            _statusText = "伐木巡逻失败";
        }
        finally
        {
            _isRunning = false;
            _sceneCoordinator?.NotifySceneStopped(Descriptor.ModuleId);
            NotifyStateChanged();
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            double emaMs = 0.0;
            int lastLoggedCount = -1;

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
                    _detectedTreeCount = 0;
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

                var detector = _yoloModels.GetOrLoad(YoloModelKind.Tree);
                var boxes = new List<VisionOverlayBox>();
                int mature = 0;
                int medium = 0;
                int bamboo = 0;
                int cactus = 0;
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
                    ? $"可砍 {count}（大树 {mature} / 竹 {bamboo} / 仙人掌 {cactus}）· 中树 {medium}"
                    : "树木识别模型未就绪";
                string asciiLine = $"Choppable={count} Mature={mature} Bamboo={bamboo} Cactus={cactus} Medium={medium} Provider={provider} {emaMs:F1}ms";

                if (count != lastLoggedCount)
                {
                    lastLoggedCount = count;
                    _logger.LogInformation("[AutoTree] {Line}", asciiLine);
                }

                lock (_stateLock)
                {
                    _lastFrameClone?.Dispose();
                    _lastFrameClone = frame.Clone();
                    _lastBoxes = boxes;
                    _lastStatusLine = asciiLine;
                    _previewSnapshot = new VisionPreviewSnapshot(
                        "树木实时识别预览",
                        strip,
                        "仅识别标注树木目标，不自动操作",
                        boxes,
                        previewBmp);
                }

                _detectedTreeCount = count;
                _avgFrameLatencyMs = emaMs;
                _statusText = strip;
                NotifyStateChanged();

                int sleepMs = Math.Max(10, 50 - (int)elapsedMs);
                Thread.Sleep(sleepMs);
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
            _sceneCoordinator?.NotifySceneStopped(Descriptor.ModuleId);
            NotifyStateChanged();
        }
    }

    private static VisionPreviewSnapshot BuildIdlePreview() => new(
        "树木实时识别预览",
        "待机 · 点击「启动预览」查看树木识别",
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
