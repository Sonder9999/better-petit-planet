using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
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
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Live auto-fishing assistant service (Part 1: Rod detection + Auto-Equip + Bite Hook + Normal/Fast Reeling).
/// Runs a guarded background capture/perception loop with dynamic 33ms/8ms polling and guaranteed input release.
/// </summary>
public sealed class AutoFishingService : IAutoFishingService, IFishingPatrolActions, IDisposable
{
    private const int VkF12 = 0x7B;

    private readonly IConfigService _configService;
    private readonly GameProcessDetector _processDetector;
    private readonly YoloModelManager _yoloModels;
    private readonly INavRunCoordinator? _navigation;
    private readonly IIslandCacheSessionService? _cache;
    private volatile NavRunRequest? _patrolRequest;
    private readonly ILogger<AutoFishingService> _logger;
    private readonly AutomationSceneCoordinator? _sceneCoordinator;
    private readonly InputOwner _inputOwner = new("AutoFishing");
    private readonly StaminaGuardController _stamina;
    private readonly AutomationPriorityGate _patrolGate;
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
    internal const string FishingSceneId = "auto-fishing";
    internal const string NoFoodStatus = "无食物，已暂停自动钓鱼";
    private int _patrolLoop;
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
    private bool _autoCastEnabled;
    private int _autoCastDelayMs;
    private bool _autoHookOnBiteEnabled;
    private bool _enableLineRegionLock;
    private bool _enableShadowDetection;
    private bool _patrolActive;
    private int _roundBaseCount;

    public FishingPatrolMode PatrolMode
    {
        get => FishingPatrolModeExtensions.FromConfig(_configService.Config.AutoFishing.PatrolMode);
        set
        {
            if (_isRunning || !Enum.IsDefined(value)) return;
            _configService.Config.AutoFishing.PatrolMode = value.ToString();
            _configService.Save();
            NotifyStateChanged();
        }
    }

    public BetaModuleDescriptor Descriptor { get; } = new(
        FishingSceneId,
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
        AutomationSceneCoordinator? sceneCoordinator = null,
        StaminaGuardController? stamina = null,
        INavRunCoordinator? navigation = null, IIslandCacheSessionService? cache = null)
    {
        _configService = configService;
        _processDetector = processDetector;
        _yoloModels = yoloModels;
        _navigation = navigation;
        _cache = cache;
        _logger = logger;
        _sceneCoordinator = sceneCoordinator;
        _patrolGate = new AutomationPriorityGate(sceneCoordinator, Descriptor.ModuleId);
        _sceneCoordinator?.RegisterScene(Descriptor.ModuleId, this);
        _stamina = stamina ?? StaminaGuardController.Shared(processDetector, configService, logger, sceneCoordinator);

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
        _autoCastDelayMs = Math.Clamp(cfg.AutoCastDelayMs, 0, 10000);
        _autoHookOnBiteEnabled = cfg.AutoHookOnBiteEnabled;
        _enableLineRegionLock = cfg.EnableLineRegionLock;
        _enableShadowDetection = cfg.EnableShadowDetection;
        _landMaskStuckGuardEnabled = false;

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

    public IReadOnlyList<string> AvailableModels =>
        _yoloModels.GetAvailableModels(YoloModelKind.Fishing).Select(m => m.FileName).ToArray();

    public string ModelsDirectoryPath => YoloModelManager.GetYoloModelsDirectory();

    public string SelectedModel
    {
        get => _yoloModels.GetActiveModelFileName(YoloModelKind.Fishing) ?? string.Empty;
        set
        {
            if (_isRunning) return;
            string next = string.IsNullOrWhiteSpace(value) ? string.Empty : Path.GetFileName(value.Trim());
            var available = _yoloModels.GetAvailableModels(YoloModelKind.Fishing);
            if (!string.IsNullOrEmpty(next) &&
                !available.Any(m => string.Equals(m.FileName, next, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            if (string.Equals(_configService.Config.AutoFishing.ModelFileName, next, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_yoloModels.GetActiveModelFileName(YoloModelKind.Fishing), next, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _configService.Config.AutoFishing.ModelFileName = next;
            _configService.Save();
            _yoloModels.SetActiveModel(YoloModelKind.Fishing, next);
            lock (_quickScanLock)
            {
                _quickScanPipeline?.Dispose();
                _quickScanPipeline = null;
            }
            NotifyStateChanged();
        }
    }

    public void RefreshAvailableModels()
    {
        _yoloModels.GetAvailableModels(YoloModelKind.Fishing, forceRefresh: true);
        if (!_isRunning)
        {
            string? active = _yoloModels.GetActiveModelFileName(YoloModelKind.Fishing);
            if (!string.IsNullOrEmpty(active) &&
                !string.Equals(_configService.Config.AutoFishing.ModelFileName, active, StringComparison.OrdinalIgnoreCase))
            {
                _yoloModels.SetActiveModel(YoloModelKind.Fishing, active);
            }
        }
        NotifyStateChanged();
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

    public int AutoCastDelayMs
    {
        get => _autoCastDelayMs;
        set
        {
            int clamped = Math.Clamp(value, 0, 10000);
            if (_autoCastDelayMs == clamped) return;
            _autoCastDelayMs = clamped;
            _configService.Config.AutoFishing.AutoCastDelayMs = clamped;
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

    public bool ShowRoiOverlay
    {
        get => _showRoiOverlay;
        set { _showRoiOverlay = value; NotifyStateChanged(); }
    }

    public string StateMachineStage
    {
        get
        {
            int loop = Volatile.Read(ref _patrolLoop);
            string stage = Volatile.Read(ref _stateMachineStage);
            return loop > 0 ? $"第 {loop} 圈 · {stage}" : stage;
        }
    }

    void IFishingPatrolActions.ReportPatrolStage(string stage, int? loop)
    {
        if (loop.HasValue) Volatile.Write(ref _patrolLoop, loop.Value);
        if (loop.HasValue || _stateMachineStage != stage)
        {
            _stateMachineStage = stage;
            NotifyStateChanged();
        }
    }

    internal static string PatrolStatus(NavRunResult result, int caught) => result.Outcome switch
    {
        "Cancelled" when result.FailureCode == "OutOfFood" => NoFoodStatus,
        "Completed" => $"巡视完成 · 钓获 {caught} 条",
        "Cancelled" => "巡视已停止",
        "Busy" => "导航正在运行，请先停止当前任务。",
        _ => $"巡视中止：{result.FailureCode ?? result.Outcome}"
    };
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

    internal bool OwnsPatrol(Guid runId) => _patrolRequest?.RunId == runId;

    internal static string? PatrolBlockReason(FishingPatrolMode mode, bool hasCache, bool hasModel)
    {
        if (mode == FishingPatrolMode.Stationary) return null;
        if (!hasCache) return "请先读取本地缓存，再开始巡视。";
        if (!hasModel) return "请先安装鱼影模型";
        return null;
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "程序正在退出，无法启动自动钓鱼。";

        if (_isRunning)
            return StatusText;

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isRunning || Volatile.Read(ref _closing) != 0) return StatusText;

            var patrolMode = PatrolMode;
            NavRunRequest? request = null;
            if (patrolMode != FishingPatrolMode.Stationary)
            {
                var state = _cache?.State;
                var island = state?.Map;
                var reason = PatrolBlockReason(patrolMode, island is not null,
                    _yoloModels.IsModelFilePresent(YoloModelKind.Fishing));
                if (state is { Ready: false }) reason = state.Hint ?? reason;
                if (reason is not null || _navigation is null)
                {
                    _statusText = reason ?? "导航服务未就绪。";
                    NotifyStateChanged();
                    return _statusText;
                }
                request = island!.CreateRun(patrolMode.NavigationCase());
            }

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

            if (PatrolMode != patrolMode || request is not null && request.PreparedSource != _cache?.State.Map)
            {
                _sceneCoordinator?.NotifySceneStopped(Descriptor.ModuleId);
                return "模式或缓存已变化，请重试";
            }
            _cts?.Dispose();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _stamina.SuspendConfirmation(recheckFood: true);
            _patrolRequest = request;
            _isRunning = true;
            _caughtCount = 0;
            _goldenShadowCount = 0;
            _statusText = $"运行中 · {_fishingMode} · 按 F12 急停";
            _stateMachineStage = "监测鱼竿与咬钩";
            NotifyStateChanged();

            var token = _cts.Token;
            _loopTask = request is null
                ? Task.Run(() => RunLoopAsync(token), CancellationToken.None)
                : Task.Run(() => RunPatrolAsync(request, token), CancellationToken.None);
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
                await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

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
        ReleaseLeftMouseSafe();
        HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
    }

    public Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            string dir = Path.Combine(AppPathResolver.InstallRoot, "data", "snapshots");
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

    private async Task RunPatrolAsync(NavRunRequest request, CancellationToken ct)
    {
        _patrolActive = true;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!_yoloModels.GetOrLoad(YoloModelKind.Fishing).IsAvailable)
                throw new InvalidOperationException("鱼影模型加载失败");
            _stateMachineStage = PatrolMode.DisplayName();
            _statusText = $"{_stateMachineStage} · 请切回游戏，F12 停止";
            NotifyStateChanged();
            await _patrolGate.RunAsync(async token =>
            {
                var result = await _navigation!.RunAsync(request, token).ConfigureAwait(false);
                _statusText = PatrolStatus(result, _caughtCount);
                _logger.LogInformation("[FishingPatrol] {Status} OWNED_KEYS={Keys} OWNED_BUTTONS={Buttons} IN_FLIGHT={InFlight}",
                    _statusText, result.OwnedKeys, result.OwnedButtons, result.InFlight);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _statusText = "巡视已停止 · 已释放键鼠输入";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "钓鱼巡视中止");
            _statusText = $"巡视中止：{ex.Message}";
        }
        finally
        {
            ((IFishingPatrolActions)this).ReleaseInputs();
            _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
            _patrolRequest = null;
            _patrolActive = false;
            Volatile.Write(ref _patrolLoop, 0);
            _stateMachineStage = "已停止";
            _isRunning = false;
            _logger.LogInformation("[FishingPatrol] Stopped OWNED_KEYS={Count}", HardwareInputSimulator.GetOwnedKeys().Count);
            _sceneCoordinator?.NotifySceneStopped(Descriptor.ModuleId);
            NotifyStateChanged();
        }
    }

    private FishingPerceptionPipeline? _quickScanPipeline;
    private FishingTemplateBank? _sharedTemplates;
    private readonly object _quickScanLock = new();

    private FishingTemplateBank GetOrLoadTemplates()
    {
        lock (_quickScanLock)
            return _sharedTemplates ??= FishingTemplateBank.LoadFromDirectory();
    }

    internal readonly record struct QuickScanResult(
        bool HasCastable,
        bool HasCenteredMoveTarget,
        int RawCount,
        int CastableCount,
        double BestNormX,
        double BestNormY,
        double BestDist,
        float BestConf);

    internal long LastQuickScanElapsedMs { get; private set; }

    internal bool QuickScanFishShadow(Mat frame) => QuickScanFishShadowDetailed(frame).HasCastable;

    internal QuickScanResult QuickScanFishShadowDetailed(Mat frame, FishingSampleContext? sampleContext = null,
        Func<double, double, bool>? targetFilter = null)
    {
        if (frame is null || frame.Empty()) return default;
        long startedAtMs = Environment.TickCount64;

        lock (_quickScanLock)
        {
            try
            {
            _quickScanPipeline ??= new FishingPerceptionPipeline(
                templates: GetOrLoadTemplates(),
                enableLineRegionLock: false,
                yoloModels: _yoloModels, reel: _configService.Config.Fishing.Reel);
            if (!_quickScanPipeline.HasFishingYolo) return new QuickScanResult(true, false, 0, 0, 0, 0, 0, 0);
            _quickScanPipeline.ShadowDetector.PreferGolden = _targetShadowFilter != "五条小鱼群优先";
            _quickScanPipeline.PreferFiveSchool = _targetShadowFilter == "五条小鱼群优先";
            var obs = _quickScanPipeline.Analyze(frame, nowMs: 0, matchWheelSlots: false, detectShadow: true);
            if (obs.ToolWheel.IsOpen || obs.Tension.IsReelIconPresent) return new QuickScanResult(true, false, 0, 0, 0, 0, 0, 0);
            FishingSampleCollector.Shared.TryEnqueueHardLowConf(
                frame,
                _quickScanPipeline.LastRawYoloDetections,
                obs.SafeShadow.DetectorBackend,
                obs.AimRing.State,
                sampleContext);
            FishingSampleCollector.Shared.TryEnqueueEmptyWater(
                frame,
                _quickScanPipeline.LastRawYoloDetections,
                obs.SafeShadow.DetectorBackend,
                obs.AimRing.State,
                sampleContext);
            // Filter out distant ocean-wave false positives (top 14.5% of frame, low-confidence YOLO blobs, or outside 2..6 tile cast annulus)
            // so we only stop to cast on real, castable fish shadows.
            double w = Math.Max(1, frame.Width);
            double h = Math.Max(1, frame.Height);
            int castableCount = 0;
            bool hasCenteredMoveTarget = false;
            double bestNx = 0, bestNy = 0, bestDist = double.MaxValue;
            float bestConf = 0;
            QuickScanResult rawBest = default;
            System.Text.StringBuilder? candSummary = null;
            foreach (var c in obs.SafeShadow.SafeCandidates)
            {
                double normX = c.Center.X / w;
                double normY = c.Center.Y / h;
                double dx = (normX - 0.50) * (16.0 / 9.0) * 0.56;
                double dy = normY - 0.54;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                float minCastConf = normY < 0.145
                    ? 0.40f
                    : FishingReelAssistEngine.BankPatrolMinConfidence;
                bool ok = normX >= FishingReelAssistEngine.BankPatrolMinNormX &&
                          normX <= FishingReelAssistEngine.BankPatrolMaxNormX &&
                          normY >= FishingReelAssistEngine.BankPatrolMinNormY &&
                          normY <= FishingReelAssistEngine.BankPatrolMaxNormY &&
                          dist >= FishingReelAssistEngine.BankPatrolMinDist &&
                          dist <= FishingReelAssistEngine.BankPatrolMaxDist &&
                          c.Confidence >= minCastConf && (targetFilter?.Invoke(normX, normY) ?? true);
                if (ok) castableCount++;
                // Preserve raw geometry for a bounded shoreline approach without relaxing cast eligibility.
                else if (c.Confidence > rawBest.BestConf)
                    rawBest = new(false, false, 0, 0, normX, normY, dist, c.Confidence);
                // For continuous move-and-scan, cover the full forward sea band (including upper deep water
                // where we can nudge 1 step closer to shore) while excluding bottom-edge beach crabs/shells.
                float minMoveConf = normY < 0.15 ? 0.42f : 0.34f;
                if (normX >= 0.16 && normX <= 0.84 && normY >= 0.105 && normY <= 0.64 &&
                    dist >= FishingReelAssistEngine.BankPatrolMinDist && dist <= FishingReelAssistEngine.BankPatrolMaxDist &&
                    c.Confidence >= minMoveConf)
                    hasCenteredMoveTarget = true;
                if (ok && dist < bestDist)
                {
                    bestDist = dist;
                    bestNx = normX;
                    bestNy = normY;
                    bestConf = c.Confidence;
                }
                candSummary ??= new System.Text.StringBuilder();
                if (candSummary.Length > 0) candSummary.Append(';');
                candSummary.Append($"{normX:F2},{normY:F2},d={dist:F2},c={c.Confidence:F2},{(ok ? "Y" : "N")}");
            }
            _logger.LogDebug("[FishingPatrol] QuickScan backend={Backend} raw={Raw} castable={Castable} tool={Tool} tab={Tab} cands=[{Cands}]",
                obs.SafeShadow.DetectorBackend, obs.SafeShadow.SafeCandidates.Count, castableCount, obs.CurrentTool.Tool, obs.CurrentTool.TabVisible,
                candSummary?.ToString() ?? "");
            PublishQuickScanPreview(frame, obs);
            NotifyStateChanged();
            if (castableCount == 0)
                return rawBest with { RawCount = obs.SafeShadow.SafeCandidates.Count, HasCenteredMoveTarget = hasCenteredMoveTarget };
            return new QuickScanResult(
                castableCount > 0,
                hasCenteredMoveTarget,
                obs.SafeShadow.SafeCandidates.Count,
                castableCount,
                bestNx,
                bestNy,
                bestDist == double.MaxValue ? 0 : bestDist,
                bestConf);
            }
            finally
            {
                LastQuickScanElapsedMs = Math.Max(0, Environment.TickCount64 - startedAtMs);
            }
        }
    }

    internal string LastStopRejectReason { get; private set; } = "None";

    Task IFishingPatrolActions.FishAtStopAsync(CancellationToken ct) => FishAtStopAsync(ct, null, null);

    internal async Task<StopResult> FishAtStopAsync(
        CancellationToken ct,
        Func<FishingActionCommand, CancellationToken, Task>? send,
        FishingSampleContext? sampleContext = null,
        Func<double, double, bool>? targetFilter = null)
    {
        LastStopRejectReason = "None";
        _stateMachineStage = "到岸扫鱼 / 钓鱼";
        NotifyStateChanged();
        try
        {
            ct.ThrowIfCancellationRequested();
            var result = await RunLoopAsync(ct, finishAtStop: true, send, sampleContext, targetFilter).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            ((IFishingPatrolActions)this).ReportPatrolStage("巡逻移动中");
        }
    }

    private static bool IsBlockingScene(Mat frame) =>
        FeasibilityEvidence.HasLoadingSpinner(frame) || FeasibilityEvidence.HasBlockingDialog(frame);

    void IFishingPatrolActions.ReleaseInputs()
    {
        ReleaseExclusiveCapture();
        ReleaseLeftMouseSafe();
        HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
    }

    private async Task<StopResult> RunLoopAsync(CancellationToken ct, bool finishAtStop = false,
        Func<FishingActionCommand, CancellationToken, Task>? send = null,
        FishingSampleContext? sampleContext = null,
        Func<double, double, bool>? targetFilter = null)
    {
        Mat? pendingCastFrame = null;
        IReadOnlyList<YoloDetection>? pendingCastDets = null;
        string pendingCastBackend = string.Empty;
        AimRingState pendingCastAimRing = AimRingState.None;
        bool pendingCastHooked = false;
        long? reelStart = null, firstRed = null, firstRelease = null, firstReleaseAfterRed = null;
        int reelFrames = 0, validFrames = 0, missingFrames = 0, maxMissing = 0;
        bool reelPressSent = false;

        void RecordRelease(long nowMs)
        {
            reelPressSent = false;
            if (reelStart is not { } start) return;
            firstRelease ??= nowMs - start;
            if (firstRed.HasValue) firstReleaseAfterRed ??= nowMs - start;
        }

        void FinishReelStatistics()
        {
            if (reelStart is null) return;
            _logger.LogDebug(
                "[AutoFishing] 收线汇总 Frames={Frames} Valid={Valid} MaxMissingFrames={Missing} FirstRedMs={Red} FirstReleaseMs={Release} FirstReleaseAfterRedMs={AfterRed}",
                reelFrames, validFrames, maxMissing, firstRed, firstRelease, firstReleaseAfterRed);
            reelStart = firstRed = firstRelease = firstReleaseAfterRed = null;
            reelFrames = validFrames = missingFrames = maxMissing = 0;
        }

        void ClearPendingCast()
        {
            pendingCastFrame?.Dispose();
            pendingCastFrame = null;
            pendingCastDets = null;
            pendingCastBackend = string.Empty;
            pendingCastAimRing = AimRingState.None;
            pendingCastHooked = false;
        }
        try
        {
            using var pipeline = new FishingPerceptionPipeline(
                templates: GetOrLoadTemplates(),
                enableLineRegionLock: _enableLineRegionLock,
                yoloModels: _yoloModels, reel: _configService.Config.Fishing.Reel);
            using var inputMonitor = new PlayerInputActivityMonitor();
            var engine = new FishingReelAssistEngine(BuildCurrentOptions(finishAtStop, send is not null))
            {
                StopTargetFilter = targetFilter
            };

            var clock = Stopwatch.StartNew();
            async Task HandleMissingFrameAsync(long nowMs)
            {
                if (engine.Stage == FishingAssistStage.Reeling)
                {
                    pipeline.ResetRound();
                    reelFrames++;
                    maxMissing = Math.Max(maxMissing, ++missingFrames);
                }
                foreach (var cmd in engine.StepMissingFrame(nowMs))
                {
                    if (!reelPressSent || cmd is not FishingMouseButtonCommand { ReelOnly: true, Pressed: false }) continue;
                    if (send is null) ReleaseLeftMouseSafe();
                    else await send(cmd, ct).ConfigureAwait(false);
                    RecordRelease(clock.ElapsedMilliseconds);
                }
            }

            _roundBaseCount = _caughtCount;
            int prevCompletedRounds = 0;
            bool scanObserved = false;
            int maxCandidatesObserved = 0;
            long? emptySinceMs = null;
            int pollIntervalMs = 33;
            double emaLatency = 0.0;
            long lastUiNotifyMs = 0;
            long lastWaitShadowCheckMs = 0;
            int dialogueDismissClicks = 0;
            long lastDialogueDismissMs = long.MinValue;
            long dialogueBackoffUntilMs = long.MinValue;
            long? hudAbsentSinceMs = null;
            FishingAssistStage lastLoggedStage = engine.Stage;

            _logger.LogInformation(
                "[AutoFishing] 启动自动钓鱼循环 | Mode={Mode} AutoCast={AutoCast} AutoEquip={AutoEquip} AutoHook={AutoHook} Shadow={Shadow} InputHook={InputHook}",
                _fishingMode, _autoCastEnabled, engine.Options.AutoEquipRodEnabled, _autoHookOnBiteEnabled, _enableShadowDetection, inputMonitor.IsHookActive);

            while (!ct.IsCancellationRequested)
            {
                if (finishAtStop && clock.Elapsed.TotalSeconds >= Math.Clamp(_configService.Config.AutoFishing.PatrolStopTimeoutSeconds, 15, 900))
                    throw new TimeoutException("当前钓点停留超时，已停止巡视。");
                // Global F12 emergency stop check
                if ((GetAsyncKeyState(VkF12) & 0x8000) != 0)
                {
                    _logger.LogInformation("自动钓鱼检测到 F12 急停热键");
                    _statusText = "已急停 (F12) · 已安全释放键鼠";
                    if (finishAtStop) throw new OperationCanceledException("F12", ct);
                    break;
                }

                IntPtr hwnd = _processDetector.FindMainWindowHandle();
                bool isFg = hwnd != IntPtr.Zero && _processDetector.IsGameForeground();

                if (!isFg)
                {
                    if (finishAtStop) throw new OperationCanceledException("Game lost foreground during patrol.", ct);
                    ReleaseExclusiveCapture();
                    if (!_patrolActive) _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
                    if (_mouseLeftHeld)
                        ReleaseLeftMouseSafe();
                    if (reelPressSent) RecordRelease(clock.ElapsedMilliseconds);
                    var resetCmds = engine.Reset();
                    foreach (var c in resetCmds)
                    {
                        if (c is FishingSetIntervalCommand si) pollIntervalMs = si.IntervalMs;
                    }
                    FinishReelStatistics();
                    pipeline.ResetRound();

                    if (clock.ElapsedMilliseconds - lastUiNotifyMs >= 250)
                    {
                        _stateMachineStage = hwnd == IntPtr.Zero ? "等待游戏启动" : "游戏未在前台 (已暂停输入)";
                        _tensionStatusText = "前台守护暂停";
                        lastUiNotifyMs = clock.ElapsedMilliseconds;
                        NotifyStateChanged();
                    }

                    Thread.Sleep(120);
                    continue;
                }

                var currentOpts = BuildCurrentOptions(finishAtStop, send is not null);
                engine.Options = currentOpts;
                pipeline.ShadowDetector.PreferGolden = _targetShadowFilter != "五条小鱼群优先";
                pipeline.PreferFiveSchool = _targetShadowFilter == "五条小鱼群优先";

                long frameStartMs = clock.ElapsedMilliseconds;
                using Mat? frame = CaptureClientFrame(hwnd, out var clientRect);
                if (frame is null || frame.Empty())
                {
                    await HandleMissingFrameAsync(frameStartMs).ConfigureAwait(false);
                    Thread.Sleep(50);
                    continue;
                }

                bool manualBusy = inputMonitor.IsManualControlBusy(currentOpts.ManualMoveSettleMs, currentOpts.ManualMouseSettleMs);
                bool manualMoveHeld = inputMonitor.IsMovementKeyHeldNow();
                bool blockedByOtherScene = _sceneCoordinator?.IsBlockedByOtherTrigger(Descriptor.ModuleId) == true;

                // During rod startup Tab is still visible. Keep checking input and tool guards,
                // but wait for the aiming HUD before running another expensive inference.
                // In WaitingBite, run low-frequency (~450ms) shadow checks so missed casts / swum-away fish
                // can retract early without interrupting normal bobber nibbles.
                bool waitShadowTick = finishAtStop && engine.Stage == FishingAssistStage.WaitingBite &&
                    (frameStartMs - lastWaitShadowCheckMs) >= 450;
                if (waitShadowTick) lastWaitShadowCheckMs = frameStartMs;
                bool shouldDetectShadow = finishAtStop ? engine.Stage == FishingAssistStage.Aiming ||
                    waitShadowTick ||
                    (engine.Stage == FishingAssistStage.Idle && !engine.AwaitingCastHud(frameStartMs))
                    : _enableShadowDetection || _autoCastEnabled;
                long analyzeStartMs = clock.ElapsedMilliseconds;
                var obs = pipeline.Analyze(
                    frame,
                    frameStartMs,
                    skipAimWhileTabVisible: finishAtStop && engine.Stage == FishingAssistStage.Aiming,
                    detectShadow: shouldDetectShadow,
                    detectAimRing: engine.Stage is FishingAssistStage.Aiming or FishingAssistStage.Cancelling) with
                {
                    IsManualInputBusy = manualBusy || blockedByOtherScene,
                    IsManualMoveHeld = manualMoveHeld
                };
                if (shouldDetectShadow && obs.SafeShadow.DetectorBackend.StartsWith("YOLO", StringComparison.Ordinal))
                {
                    double analyzeMs = clock.ElapsedMilliseconds - analyzeStartMs;
                    _slowInferenceMs = _slowInferenceMs <= 0 ? analyzeMs : (_slowInferenceMs * 0.6 + analyzeMs * 0.4);
                }
                if (finishAtStop && IsBlockingScene(frame))
                {
                    await HandleMissingFrameAsync(frameStartMs).ConfigureAwait(false);
                    if (SceneStateDetector.Detect(frame, obs.ToolWheel).State == GameSceneState.WorldMap)
                        return StopResult.Interrupted;
                    bool isLoading = FeasibilityEvidence.HasLoadingSpinner(frame);
                    bool isDialog = FeasibilityEvidence.HasBlockingDialog(frame);
                    hudAbsentSinceMs ??= frameStartMs;
                    long blockedMs = frameStartMs - hudAbsentSinceMs.Value;
                    if (isLoading && blockedMs < 15000)
                    {
                        _logger.LogInformation("[AutoFishing] 检测到游戏加载中 ({Elapsed}ms)，等待恢复", blockedMs);
                        await Task.Delay(350, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (isDialog && dialogueDismissClicks < 6)
                    {
                        FishingActionCommand dismiss = (dialogueDismissClicks % 2 == 0)
                            ? new FishingKeyTapCommand("Space", 65)
                            : new FishingKeyTapCommand("Escape", 65);
                        if (send is null) ExecuteActionCommand(dismiss, clientRect);
                        else await send(dismiss, ct).ConfigureAwait(false);
                        dialogueDismissClicks++;
                        _logger.LogWarning("[AutoFishing] 检测到弹窗遮挡 ({Elapsed}ms)，自动尝试关闭 #{Attempt}", blockedMs, dialogueDismissClicks);
                        await Task.Delay(350, ct).ConfigureAwait(false);
                        continue;
                    }
                    throw new InvalidOperationException("游戏正在加载或有弹窗遮挡，自动恢复超时。");
                }

                // Automatically dismiss new-species / post-catch dialogue boxes when HUD is hidden
                // (especially during Nav V2 fishing patrol where AutoDialogueTrigger does not own input).
                bool allowDialogueSkip = finishAtStop || _configService.Config.AutoDialogue.SkipNewSpeciesPopup;
                if (allowDialogueSkip &&
                    engine.Stage is FishingAssistStage.Settling or FishingAssistStage.Idle &&
                    !engine.AwaitingCastHud(frameStartMs) &&
                    !obs.CurrentTool.TabVisible && !obs.CurrentTool.HasFishingActionUi &&
                    !obs.ToolWheel.IsOpen && !obs.Tension.IsReelIconPresent && !obs.Bite.IsBiting &&
                    !obs.IsManualInputBusy && !obs.IsManualMoveHeld && !_mouseLeftHeld)
                {
                    hudAbsentSinceMs ??= frameStartMs;
                    var scene = SceneStateDetector.Detect(frame, obs.ToolWheel);
                    if (scene.State is GameSceneState.MenuOrConfig or GameSceneState.WorldMap)
                        _stamina.SuspendConfirmation(recheckFood: true);
                    if (finishAtStop && frameStartMs - hudAbsentSinceMs.Value >= 9000)
                    {
                        _logger.LogWarning("[AutoFishing] HUD 长时间未恢复 ({Elapsed}ms, state={State})，结束当前钓点以避免卡死",
                            frameStartMs - hudAbsentSinceMs.Value, scene.State);
                        _caughtCount = _roundBaseCount + engine.CompletedRounds;
                        return engine.CompletedRounds > 0 ? StopResult.Caught : StopResult.Interrupted;
                    }
                    // HUD loss alone is not evidence of a dismissible dialogue.
                    if (scene.State == GameSceneState.DialogueOrNewSpecies ||
                        (finishAtStop && (engine.Stage == FishingAssistStage.Settling || engine.CompletedRounds > 0) &&
                         SceneStateDetector.IsCatchCard(frame, scene)))
                    {
                        if (finishAtStop) ((IFishingPatrolActions)this).ReportPatrolStage("确认渔获中");
                        if (dialogueBackoffUntilMs != long.MinValue && frameStartMs >= dialogueBackoffUntilMs)
                        {
                            dialogueBackoffUntilMs = long.MinValue;
                            dialogueDismissClicks = 0;
                        }
                        if (dialogueBackoffUntilMs == long.MinValue &&
                            (lastDialogueDismissMs == long.MinValue || frameStartMs - lastDialogueDismissMs >= 500))
                        {
                            if (dialogueDismissClicks >= 12)
                            {
                                dialogueBackoffUntilMs = frameStartMs + 3000;
                                _logger.LogWarning("[AutoFishing] 连续跳过新品种弹窗 {Clicks} 次仍未关闭 (state={State}, ratio={Ratio:P0})，退避 3000ms",
                                    dialogueDismissClicks, scene.State, scene.DialogueBoxRatio);
                            }
                            else
                            {
                                // Prefer Space so closing a popup never fires a stray LMB cast into empty water;
                                // only fall back to Click on every 3rd attempt if Space alone cannot dismiss it.
                                FishingActionCommand dismissCmd = (dialogueDismissClicks % 3 != 2)
                                    ? new FishingKeyTapCommand("Space", 65)
                                    : new FishingMouseClickCommand(45);
                                if (send is null) ExecuteActionCommand(dismissCmd, clientRect);
                                else await send(dismissCmd, ct).ConfigureAwait(false);
                                dialogueDismissClicks++;
                                lastDialogueDismissMs = frameStartMs;
                                _logger.LogInformation("[AutoFishing] 检测到新品种/捕获弹窗或HUD隐藏 (state={State}, ratio={Ratio:P0})，自动跳过 #{Attempt} ({Cmd})",
                                    scene.State, scene.DialogueBoxRatio, dialogueDismissClicks, dismissCmd is FishingKeyTapCommand ? "Space" : "Click");
                            }
                        }
                        await Task.Delay(120, ct).ConfigureAwait(false);
                        continue;
                    }
                    else if (dialogueDismissClicks > 0)
                    {
                        _logger.LogInformation("[AutoFishing] 新品种/捕获对话弹窗已关闭 (共跳过 {Attempts} 次)", dialogueDismissClicks);
                        dialogueDismissClicks = 0;
                        dialogueBackoffUntilMs = long.MinValue;
                    }
                }
                else
                {
                    hudAbsentSinceMs = null;
                    if (dialogueDismissClicks > 0 && obs.CurrentTool.TabVisible)
                    {
                        _logger.LogInformation("[AutoFishing] 新品种/捕获对话弹窗已关闭并恢复钓鱼 HUD (共跳过 {Attempts} 次)", dialogueDismissClicks);
                        dialogueDismissClicks = 0;
                        dialogueBackoffUntilMs = long.MinValue;
                    }
                }

                var recovery = StaminaGuardResult.Ready;
                // Once settled the next patrol check owns Z through the navigation input session.
                if ((!finishAtStop || engine.CompletedRounds == 0) &&
                    engine.Stage == FishingAssistStage.Idle && !engine.AwaitingCastHud(frameStartMs) &&
                    obs.CurrentTool.TabVisible && !obs.ToolWheel.IsOpen && !obs.Tension.IsReelIconPresent &&
                    !blockedByOtherScene && !_mouseLeftHeld)
                {
                    recovery = _stamina.ProcessFrame(Descriptor.ModuleId, hwnd, frame,
                        !manualMoveHeld && !manualBusy, ct);
                    if (finishAtStop && recovery == StaminaGuardResult.OutOfFoodAbort)
                        throw new InvalidOperationException("没有可用食物，无法恢复力气。");
                    if (recovery != StaminaGuardResult.Ready)
                        obs = obs with { IsManualInputBusy = true };
                }
                if (finishAtStop)
                {
                    if (obs.SafeShadow.SafeCandidates.Count > maxCandidatesObserved)
                        maxCandidatesObserved = obs.SafeShadow.SafeCandidates.Count;
                    if (!scanObserved && !obs.ToolWheel.IsOpen && !obs.Tension.IsReelIconPresent &&
                        (obs.CurrentTool.TabVisible || clock.Elapsed.TotalSeconds >= 2.0))
                    {
                        scanObserved = true;
                        _logger.LogDebug("[FishingPatrol] Arrival scan backend={Backend} candidates={Count} tool={Tool} tab={Tab}",
                            obs.SafeShadow.DetectorBackend, obs.SafeShadow.SafeCandidates.Count,
                            obs.CurrentTool.Tool, obs.CurrentTool.TabVisible);
                    }
                    var cfg = _configService.Config.AutoFishing;
                    bool hasTarget = engine.Stage == FishingAssistStage.Idle &&
                        engine.SelectTargetShadow(obs, frameStartMs) is not null;
                    // Require multiple fresh, unobstructed scans. Never leave during a delayed cast or food recovery.
                    bool emptyScan = send is not null && engine.Stage == FishingAssistStage.Idle &&
                        !engine.AwaitingCastHud(frameStartMs) && !hasTarget && obs.CurrentTool.TabVisible &&
                        !obs.ToolWheel.IsOpen && !obs.Tension.IsReelIconPresent && recovery == StaminaGuardResult.Ready &&
                        !obs.IsManualInputBusy && !obs.IsManualMoveHeld;
                    emptySinceMs = emptyScan ? emptySinceMs ?? frameStartMs : null;
                    bool confirmedEmpty = emptySinceMs is long start && frameStartMs - start >= 260;
                    var decision = FishingPatrolStopPolicy.Evaluate(engine.Stage, engine.CompletedRounds,
                        clock.Elapsed.TotalSeconds, cfg.PatrolNoFishTimeoutSeconds, cfg.PatrolStopTimeoutSeconds,
                        obs.CurrentTool.TabVisible, confirmingTarget: hasTarget && currentOpts.AutoCastEnabled &&
                        obs.CurrentTool.Tool == FishingToolType.FishingRod && !obs.IsManualInputBusy && !obs.IsManualMoveHeld,
                        bankCastRejected: engine.BankCastRejected, confirmedEmpty: confirmedEmpty);
                    if (decision == FishingPatrolStopDecision.NextStop && scanObserved && !engine.AwaitingCastHud(frameStartMs))
                    {
                        LastStopRejectReason = engine.CompletedRounds > 0
                            ? "None"
                            : engine.LastRejectReason != "None"
                                ? engine.LastRejectReason
                                : (engine.BankCastRejected || maxCandidatesObserved > 0 ? "AimFailed" : "NoFish");
                        _logger.LogInformation("[FishingPatrol] NextStop rounds={Rounds} maxCandidates={MaxCand} elapsed={Seconds:F2}s tool={Tool} tab={Tab} rejected={Rejected} rejectReason={RejectReason}",
                            engine.CompletedRounds, maxCandidatesObserved, clock.Elapsed.TotalSeconds,
                            obs.CurrentTool.Tool, obs.CurrentTool.TabVisible, engine.BankCastRejected, LastStopRejectReason);
                        _caughtCount = _roundBaseCount + engine.CompletedRounds;
                        return engine.CompletedRounds > 0 ? StopResult.Caught :
                            engine.BankCastRejected || maxCandidatesObserved > 0 ? StopResult.Rejected : StopResult.NoFish;
                    }
                    if (decision == FishingPatrolStopDecision.Abort)
                        throw new TimeoutException("当前钓点停留超时，已停止巡视。");
                }
                var cmds = finishAtStop ? engine.Step(obs, clock.ElapsedMilliseconds) : engine.Step(obs);
                if (finishAtStop && engine.Stage == FishingAssistStage.Aiming)
                {
                    var drag = cmds.OfType<FishingMouseMoveRelativeCommand>().FirstOrDefault();
                    _logger.LogDebug("[FishingPatrol] Aim ring={Ring} center={Center} shadow={Shadow} drag={Drag} latency={Latency}ms",
                        obs.AimRing.State, obs.AimRing.NormalizedCenter, obs.SafeShadow.Center, drag, clock.ElapsedMilliseconds - frameStartMs);
                }

                // 提竿 / 收线属于毫秒级关键阶段：先置位独占采集闸门再执行键鼠指令，
                // 让赶海 / 捉虫等后台循环在下一轮开头直接跳过 GDI 截图与视觉推理。
                UpdateExclusiveCapture(engine.Stage);

                bool hasActionCmd = cmds.Any(c => c is not FishingSetIntervalCommand);
                bool canExecuteAction = true;
                if (engine.Stage != FishingAssistStage.Idle || hasActionCmd)
                {
                    canExecuteAction = _sceneCoordinator is null ||
                        _sceneCoordinator.TryAcquireTriggerLease(Descriptor.ModuleId, ttlMs: 1200);
                }
                else
                {
                    if (!_patrolActive) _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
                }

                if (shouldDetectShadow && obs.SafeShadow.DetectorBackend.StartsWith("YOLO", StringComparison.Ordinal))
                {
                    FishingSampleCollector.Shared.TryEnqueueHardLowConf(
                        frame,
                        pipeline.LastRawYoloDetections,
                        obs.SafeShadow.DetectorBackend,
                        obs.AimRing.State,
                        sampleContext);
                }

                if (engine.Stage == FishingAssistStage.Reeling)
                {
                    reelStart ??= frameStartMs;
                    reelFrames++;
                    if (obs.Tension.HasLineEvidence)
                    {
                        validFrames++;
                        missingFrames = 0;
                        if (obs.Tension.Level == TensionLevel.RedDanger)
                            firstRed ??= frameStartMs - reelStart.Value;
                    }
                    else
                        maxMissing = Math.Max(maxMissing, ++missingFrames);
                }

                if (engine.Stage != lastLoggedStage)
                {
                    var fromStage = lastLoggedStage;
                    var toStage = engine.Stage;
                    _logger.LogDebug(
                        "[AutoFishing] 阶段切换: {From} -> {To} | Tool={Tool}(Tab={Tab},ActionUi={ActionUi}) Shadows={Shadows} AimRing={AimRing} ManualBusy={ManualBusy} Bite={Bite} Tension={Tension} Raw={Raw} WheelPx={WheelPx} Evidence={Evidence} Stations={Stations} Path={Path} Failure={Failure}",
                        fromStage,
                        toStage,
                        obs.CurrentTool.Tool,
                        obs.CurrentTool.TabVisible,
                        obs.CurrentTool.HasFishingActionUi,
                        obs.SafeShadow.SafeCandidates.Count,
                        obs.AimRing.State,
                        obs.IsManualInputBusy,
                        obs.Bite.IsBiting,
                        obs.Tension.Level, obs.Tension.RawLevel, obs.Tension.WheelWhitePx1080p,
                        obs.Tension.HasLineEvidence, obs.Tension.SupportStations,
                        obs.Tension.DetectionPath, obs.Tension.Failure);

                    if (toStage == FishingAssistStage.Aiming)
                    {
                        ClearPendingCast();
                        pendingCastFrame = frame.Clone();
                        var rawDets = pipeline.LastRawYoloDetections;
                        pendingCastDets = rawDets.Count > 0
                            ? new List<YoloDetection>(rawDets)
                            : new List<YoloDetection>(obs.SafeShadow.SafeYoloDetections);
                        pendingCastBackend = obs.SafeShadow.DetectorBackend;
                        pendingCastAimRing = obs.AimRing.State;
                        pendingCastHooked = false;
                    }
                    else if (fromStage == FishingAssistStage.Aiming && toStage is FishingAssistStage.Casting or FishingAssistStage.WaitingBite)
                    {
                        pendingCastAimRing = obs.AimRing.State;
                    }
                    else if (toStage == FishingAssistStage.Hooking)
                    {
                        pendingCastHooked = true;
                    }
                    else if (fromStage == FishingAssistStage.WaitingBite && toStage == FishingAssistStage.Settling)
                    {
                        if (pendingCastFrame is not null)
                        {
                            FishingSampleCollector.Shared.TryEnqueue(
                                FishingSampleBucket.NegWaitTimeout,
                                "wait_bite_timeout",
                                pendingCastFrame,
                                pendingCastDets,
                                pendingCastBackend,
                                pendingCastAimRing,
                                sampleContext);
                            ClearPendingCast();
                        }
                    }
                    else if (fromStage == FishingAssistStage.Aiming && toStage == FishingAssistStage.Cancelling)
                    {
                        if (pendingCastFrame is not null)
                        {
                            FishingSampleCollector.Shared.TryEnqueue(
                                FishingSampleBucket.NegCancelOor,
                                "aim_cancel_oor",
                                pendingCastFrame,
                                pendingCastDets,
                                pendingCastBackend,
                                obs.AimRing.State,
                                sampleContext);
                            ClearPendingCast();
                        }
                    }
                    else if (fromStage == FishingAssistStage.Aiming && toStage == FishingAssistStage.Idle)
                    {
                        if (pendingCastFrame is not null &&
                            (obs.AimRing.State == AimRingState.InvalidTerrain || engine.BankCastRejected))
                        {
                            FishingSampleCollector.Shared.TryEnqueue(
                                FishingSampleBucket.NegCancelOor,
                                obs.AimRing.State == AimRingState.InvalidTerrain ? "invalid_terrain_cancel" : "aim_rejected",
                                pendingCastFrame,
                                pendingCastDets,
                                pendingCastBackend,
                                obs.AimRing.State,
                                sampleContext);
                        }
                        ClearPendingCast();
                    }
                    else if (fromStage is FishingAssistStage.Casting or FishingAssistStage.WaitingBite && toStage == FishingAssistStage.Idle)
                    {
                        if (pendingCastFrame is not null && engine.BankCastRejected)
                        {
                            FishingSampleCollector.Shared.TryEnqueue(
                                FishingSampleBucket.NegCancelOor,
                                "bank_cast_rejected",
                                pendingCastFrame,
                                pendingCastDets,
                                pendingCastBackend,
                                pendingCastAimRing,
                                sampleContext);
                        }
                        ClearPendingCast();
                    }

                    if (finishAtStop && fromStage == FishingAssistStage.Settling && toStage == FishingAssistStage.Idle)
                        ((IFishingPatrolActions)this).ReportPatrolStage("体力检查中");
                    lastLoggedStage = toStage;
                }

                if (engine.CompletedRounds > prevCompletedRounds)
                {
                    prevCompletedRounds = engine.CompletedRounds;
                    if (pendingCastFrame is not null)
                    {
                        FishingSampleCollector.Shared.TryEnqueue(
                            FishingSampleBucket.PosCaught,
                            pendingCastHooked ? "hooked_caught" : "caught",
                            pendingCastFrame,
                            pendingCastDets,
                            pendingCastBackend,
                            pendingCastAimRing,
                            sampleContext);
                        ClearPendingCast();
                    }
                }

                foreach (var cmd in cmds)
                {
                    if (cmd is FishingSetIntervalCommand si)
                    {
                        pollIntervalMs = Math.Clamp(si.IntervalMs, 8, 100);
                    }
                    // Lease loss must never suppress the release of our own earlier reel press.
                    else if (canExecuteAction || (reelPressSent && cmd is FishingMouseButtonCommand { ReelOnly: true, Pressed: false }))
                    {
                        if (send is null) ExecuteActionCommand(cmd, clientRect);
                        else await send(cmd, ct).ConfigureAwait(false);
                        if (cmd is FishingMouseButtonCommand { ReelOnly: true } reel)
                        {
                            if (reel.Pressed) reelPressSent = send is not null || _mouseLeftHeld;
                            else if (reelPressSent) RecordRelease(clock.ElapsedMilliseconds);
                        }
                        if (finishAtStop && engine.Stage == FishingAssistStage.Aiming && cmd is FishingMouseMoveRelativeCommand)
                            await Task.Delay(send is null ? 140 : 20, ct).ConfigureAwait(false);
                    }
                }

                if (engine.Stage != FishingAssistStage.Reeling)
                    FinishReelStatistics();

                double frameMs = clock.ElapsedMilliseconds - frameStartMs;
                emaLatency = emaLatency <= 0.01 ? frameMs : (emaLatency * 0.85 + frameMs * 0.15);

                if (clock.ElapsedMilliseconds - lastUiNotifyMs >= 100)
                {
                    UpdateLiveTelemetry(frame, obs, engine, recovery, emaLatency, pollIntervalMs);
                    lastUiNotifyMs = clock.ElapsedMilliseconds;
                    NotifyStateChanged();
                }

                int sleepMs = Math.Max(1, pollIntervalMs - (int)(clock.ElapsedMilliseconds - frameStartMs));
                Thread.Sleep(sleepMs);
            }
        }
        catch (Exception ex)
        {
            if (finishAtStop) throw;
            _logger.LogError(ex, "自动钓鱼运行循环异常");
            _statusText = $"运行异常：{ex.Message}";
        }
        finally
        {
            FinishReelStatistics();
            if (pendingCastFrame is not null && pendingCastHooked)
            {
                FishingSampleCollector.Shared.TryEnqueue(
                    FishingSampleBucket.PosCaught,
                    "hooked_exit",
                    pendingCastFrame,
                    pendingCastDets,
                    pendingCastBackend,
                    pendingCastAimRing,
                    sampleContext);
            }
            ClearPendingCast();
            ReleaseExclusiveCapture();
            if (!_patrolActive) _sceneCoordinator?.ReleaseTriggerLease(Descriptor.ModuleId);
            ReleaseLeftMouseSafe();
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            if (!finishAtStop) _isRunning = false;
            NotifyStateChanged();
        }
        return StopResult.Interrupted;
    }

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

    private double _slowInferenceMs;

    private FishingControlOptions BuildCurrentOptions(bool finishAtStop, bool navigationStop)
    {
        double slowMs = _slowInferenceMs > 200 ? _slowInferenceMs : 0;
        int aimingTimeoutMs = navigationStop
            ? (slowMs > 0 ? Math.Clamp((int)Math.Round(slowMs * 7.5), 4200, 12000) : 4200)
            : finishAtStop ? 6500 : 4500;
        int outOfRangeTimeoutMs = navigationStop
            ? (slowMs > 0 ? Math.Clamp((int)Math.Round(slowMs * 5.0), 2400, 7500) : 2400)
            : 2400;
        int cancelDragTimeoutMs = navigationStop
            ? (slowMs > 0 ? Math.Clamp((int)Math.Round(slowMs * 3.0), 1800, 5000) : 1800)
            : 900;
        return new()
        {
            Algorithm = FishingReelAlgorithmRegistry.ParseDisplayName(_fishingMode),
            AutoEquipRodEnabled = navigationStop && _autoCastEnabled,
            AllowIdleYaw = !navigationStop,
            AutoCastEnabled = _autoCastEnabled,
            // On slow CPU inference where a single frame takes >200ms, default 45ms delay would force an extra
            // full-second wait before releasing LMB; release immediately unless the user configured a larger delay.
            SolidLockConfirmMs = (finishAtStop && slowMs > 0 && _autoCastDelayMs <= 45) ? 0 : _autoCastDelayMs,
            ShadowConfirmFrames = (finishAtStop && (navigationStop || slowMs > 200)) ? 1 : 2,
            AutoHookOnBiteEnabled = _autoHookOnBiteEnabled,
            BankPatrol = finishAtStop,
            AimingTimeoutMs = aimingTimeoutMs,
            OutOfRangeTimeoutMs = outOfRangeTimeoutMs,
            CancelDragTimeoutMs = cancelDragTimeoutMs,
            WaitBiteTimeoutMs = navigationStop ? 16000 : 18000,
            Reel = _configService.Config.Fishing.Reel,
            EnableLineRegionLock = _enableLineRegionLock,
            // Sea-facing top-down patrol places castable ocean shadows in BankPatrolMinNormY..BankPatrolMaxNormY;
            // shared constants keep QuickScan and FishingReelAssistEngine strictly aligned.
            MinCastNormY = finishAtStop ? FishingReelAssistEngine.BankPatrolMinNormY : 0.06,
            MaxCastNormY = finishAtStop ? FishingReelAssistEngine.BankPatrolMaxNormY : 0.76,
            MaxCastDistFromPlayer = finishAtStop ? FishingReelAssistEngine.BankPatrolMaxDist : 0.56
        };
    }

    private void UpdateLiveTelemetry(
        Mat frame,
        FishingFrameObservation obs,
        FishingReelAssistEngine engine,
        StaminaGuardResult recovery,
        double latencyMs,
        int intervalMs)
    {
        _avgFrameLatencyMs = latencyMs;
        _caughtCount = _roundBaseCount + engine.CompletedRounds;
        _detectedToolText = FormatToolName(obs.CurrentTool);
        _stateMachineStage = StaminaGuardController.StatusText(recovery) ??
            (_patrolActive && engine.Stage == FishingAssistStage.Idle && engine.CompletedRounds > 0
                ? "体力检查中"
                : engine.Stage == FishingAssistStage.Idle && obs.IsManualInputBusy && _autoCastEnabled
                    ? "待机 · 玩家操作中已让权"
                    : FormatStage(engine.Stage));
        _tensionStatusText = FormatTensionStatus(obs.Tension, engine);

        var shadow = obs.SafeShadow;
        var boxes = new List<VisionOverlayBox>();
        double w = Math.Max(1, obs.FrameWidth);
        double h = Math.Max(1, obs.FrameHeight);
        UpdateShadowTelemetryAndBoxes(shadow, w, h, boxes, includeShadows: _enableShadowDetection || _patrolActive);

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
                "鱼线检测区",
                lockRoi.X / w, lockRoi.Y / h, lockRoi.Width / w, lockRoi.Height / h,
                "#F59E0B",
                IsDashed: true));
        }

        if (obs.Tension.PrimaryLine is { } line)
        {
            int lx = Math.Min(line.X1, line.X2);
            int ly = Math.Min(line.Y1, line.Y2);
            int lw = Math.Max(12, Math.Abs(line.X2 - line.X1));
            int lh = Math.Max(12, Math.Abs(line.Y2 - line.Y1));
            (string color, string levelText) = obs.Tension.Level switch
            {
                TensionLevel.RedDanger => ("#F43F5E", "危险"),
                TensionLevel.YellowCaution => ("#F59E0B", "警戒"),
                _ => ("#38BDF8", "安全")
            };
            boxes.Add(new VisionOverlayBox(
                "tension-line",
                $"鱼线 · {levelText}",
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
            "钓鱼识别预览",
            $"实时识别 · {modeTag} · {_stateMachineStage}{(_exclusiveCaptureEngaged ? " · 独占采集" : "")}",
            $"工具：{_detectedToolText} · 张力：{_tensionStatusText}",
            boxes,
            previewImage);

        lock (_stateLock)
        {
            _previewSnapshot = snap;
            _lastFrameClone?.Dispose();
            _lastFrameClone = frame.Clone();
        }
    }

    private void PublishQuickScanPreview(Mat frame, FishingFrameObservation obs)
    {
        _detectedToolText = FormatToolName(obs.CurrentTool);
        var boxes = new List<VisionOverlayBox>();
        double w = Math.Max(1, frame.Width);
        double h = Math.Max(1, frame.Height);
        UpdateShadowTelemetryAndBoxes(obs.SafeShadow, w, h, boxes, includeShadows: true);

        ImageSource? previewImage = CreateFrozenPreviewImage(frame);
        var snap = new VisionPreviewSnapshot(
            "钓鱼识别预览",
            $"巡视扫鱼 · {_stateMachineStage}",
            $"工具：{_detectedToolText} · 鱼影：{_shadowStatusText}",
            boxes,
            previewImage);

        lock (_stateLock)
        {
            _previewSnapshot = snap;
            _lastFrameClone?.Dispose();
            _lastFrameClone = frame.Clone();
        }
    }

    private void UpdateShadowTelemetryAndBoxes(
        ShadowResult shadow,
        double w,
        double h,
        List<VisionOverlayBox> boxes,
        bool includeShadows)
    {
        bool hasGoldenNow = shadow.ShadowType == ShadowType.GoldenShadow;
        if (hasGoldenNow && !_lastFrameHadGolden)
            _goldenShadowCount++;
        _lastFrameHadGolden = hasGoldenNow;
        string backendTag = shadow.DetectorBackend.StartsWith("YOLO", StringComparison.Ordinal) ? "YOLO" : "CV";
        int extraFishingObjs = shadow.SafeYoloDetections.Count(d => d.ClassId >= 3);
        _shadowStatusText = !includeShadows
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

        if (!includeShadows)
            return;

        if (shadow.SafeYoloDetections.Count > 0)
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
        else if (shadow.SafeCandidates.Count > 0)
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

        if (!tension.HasLineEvidence || tension.Level == TensionLevel.None)
            return "收线失线 · 等待重新识别";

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
        string motionTag = !tension.HasMotionEvidence ? "运动未知" : tension.IsFishStalled ? $"停滞({tension.FishVel1080PerSec:0})" : $"拉近({tension.FishVel1080PerSec:0})";
        return $"{levelLabel} · {phaseLabel} · {motionTag}";
    }

    private VisionPreviewSnapshot BuildIdlePreview() => new(
        "钓鱼识别预览",
        $"待机 · {_fishingMode}",
        "装备鱼竿后自动抛竿、提竿并控线收杆",
        Array.Empty<VisionOverlayBox>());

    private void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        RequestStop(Environment.TickCount64 + 500);
        lock (_quickScanLock)
        {
            _quickScanPipeline?.Dispose();
            _quickScanPipeline = null;
            _sharedTemplates?.Dispose();
            _sharedTemplates = null;
        }
        lock (_stateLock)
        {
            _lastFrameClone?.Dispose();
            _lastFrameClone = null;
        }
        _lifecycleLock.Dispose();
    }

    private static Mat? CaptureClientFrame(IntPtr hwnd, out NativeClientRect clientRect)
    {
        var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out var helperRect);
        clientRect = new NativeClientRect(helperRect.Left, helperRect.Top, helperRect.Width, helperRect.Height);
        return frame;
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
