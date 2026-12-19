using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Coordinates Phase 1 L0/L1 navigation lab tests (pitch lock, yaw calibration/alignment,
/// continuous world-bearing walk with low-frequency M-map reprobe, and in-place world facing)
/// with mutual exclusion, F12/cancellation support, and guaranteed OWNED_KEYS=0 cleanup.
/// </summary>
public sealed class NavLabController : IDisposable
{
    private readonly InputOwner _inputOwner = new("VisionLabNav");
    private readonly V2.Sources.Island.IIslandCacheSessionService? _cache;
    private readonly IslandNavigationContext _islandContext;
    private readonly PoseTracker _poseTracker;
    private readonly CameraServo _cameraServo;
    private readonly VectorMover _vectorMover;
    private readonly StepJumpExecutor _stepJumpExecutor;
    private readonly DynamicObstaclePatcher _obstaclePatcher;
    private readonly CoastalPatrolExecutor _coastalPatrolExecutor;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly ILogger _logger;

    private CancellationTokenSource? _activeCts;
    private volatile bool _isRunning;
    private string _statusText = "就绪 · 建议在空旷平地依次测试「最俯视锁角 -> 标定转镜 -> 连续行走 -> 原地转身」";
    private string _lastDiagnosticDir = string.Empty;

    public bool IsRunning => _isRunning;
    public string StatusText => Volatile.Read(ref _statusText);
    public string LastDiagnosticDir => Volatile.Read(ref _lastDiagnosticDir);
    public NavigationPose CurrentPose => _poseTracker.Current;
    public NavCalibrationProfile Calibration => _cameraServo.Calibration;

    public string TelemetrySummaryText
    {
        get
        {
            var p = _poseTracker.Current;
            var c = _cameraServo.Calibration;
            string cam = p.IsAnchored ? NavigationMath.FormatCompassLabel(p.CameraYawDeg) : "未锚定";
            string body = p.IsAnchored ? NavigationMath.FormatCompassLabel(p.BodyYawDeg) : "未锚定";
            string pitch = p.IsPitchLocked ? "已锁俯视" : "未锁俯视";
            string cal = c.IsYawCalibrated ? $"{c.YawPxPerDeg:F2} px/deg" : $"默认 {c.YawPxPerDeg:F2} px/deg (未标定)";
            int obs = _obstaclePatcher.RememberedObstacleCount;
            int owned = HardwareInputSimulator.GetOwnedKeys().Count;
            string gridPos = p.IsCacheRegistered
                ? $"缓存({p.NearestCell.Col},{p.NearestCell.Row} {p.ElevationM:+0.0;-0.0;0.0}m)"
                : $"高度 {p.ElevationM:+0.0;-0.0;0.0}m";
            return $"镜头: {cam} | 体向: {body} | {gridPos} | {pitch} | 灵敏度: {cal} | 动态障: {obs}格 | OWNED_KEYS={owned}";
        }
    }

    public NavLabController(
        GameProcessDetector processDetector,
        IOcrEngine? ocrEngine,
        ILogger logger,
        PoseTrackingOptions? poseTrackingOptions = null,
        V2.Sources.Island.IIslandCacheSessionService? cache = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _cache = cache;
        _islandContext = new IslandNavigationContext(logger);
        _poseTracker = new PoseTracker(
            processDetector,
            ocrEngine,
            _inputOwner,
            logger,
            _islandContext,
            poseTrackingOptions);
        _cameraServo = new CameraServo(processDetector, _inputOwner, _poseTracker, logger);
        _vectorMover = new VectorMover(processDetector, _inputOwner, _poseTracker, logger, cameraServo: _cameraServo);
        _stepJumpExecutor = new StepJumpExecutor(processDetector, _inputOwner, _poseTracker, _cameraServo, _vectorMover, logger, _islandContext);
        _obstaclePatcher = new DynamicObstaclePatcher(processDetector, _inputOwner, _poseTracker, _vectorMover, logger, _islandContext);
        _coastalPatrolExecutor = new CoastalPatrolExecutor(processDetector, _inputOwner, _poseTracker, _cameraServo, _vectorMover, _stepJumpExecutor, _islandContext, logger);
    }

    public void CancelActive()
    {
        try
        {
            _activeCts?.Cancel();
        }
        catch
        {
            // best effort
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    public Task<string> LockTopDownPitchAsync(
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("最俯视锁角", async ct =>
        {
            var res = await _cameraServo.LockTopDownPitchAsync(
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken);

    public Task<string> CalibrateCameraYawAsync(
        string? targetPlayerName,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("水平转镜标定", async ct =>
        {
            var res = await _cameraServo.CalibrateYawScaleAsync(
                targetPlayerName: targetPlayerName,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken);

    public Task<string> AlignCameraYawAsync(
        double targetWorldYawDeg,
        string? targetPlayerName,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("水平转镜对齐", async ct =>
        {
            var res = await _cameraServo.AlignCameraYawAsync(
                targetWorldYawDeg: targetWorldYawDeg,
                toleranceDeg: 4.0,
                verifyWithMap: true,
                targetPlayerName: targetPlayerName,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken);

    public Task<string> WalkWorldYawAsync(
        double walkWorldYawDeg,
        double grids,
        LabMoveMode mode,
        string? targetPlayerName,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("连续向量行走", async ct =>
        {
            double clampedGrids = double.IsFinite(grids) ? Math.Clamp(grids, 1.0, 40.0) : 10.0;
            double distanceMeters = clampedGrids * NavigationMath.MetersPerCell;
            var res = await _vectorMover.WalkAlongWorldYawAsync(
                walkWorldYawDeg: walkWorldYawDeg,
                distanceMeters: distanceMeters,
                mode: mode,
                enableLowFreqReprobe: true,
                verifyEndpointWithMap: true,
                targetPlayerName: targetPlayerName,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken);

    public Task<string> FaceWorldYawAsync(
        double targetWorldYawDeg,
        string? targetPlayerName,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("原地转身面朝", async ct =>
        {
            var res = await _vectorMover.FaceWorldYawAsync(
                targetWorldYawDeg: targetWorldYawDeg,
                pulseMs: 60,
                verifyWithMap: true,
                targetPlayerName: targetPlayerName,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken);

    public Task<string> StepJumpAsync(
        double edgeNormalYawDeg,
        string? targetPlayerName,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("单次 0.6m 台阶跳", async ct =>
        {
            var res = await _stepJumpExecutor.ExecuteStepJumpAsync(
                edgeNormalYawDeg: edgeNormalYawDeg,
                maxApproachCells: 5.0,
                maxAttempts: 3,
                expectedElevationDeltaM: null,
                targetPlayerName: targetPlayerName,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken);

    public Task<string> MultiStepClimbAsync(
        double climbWorldYawDeg,
        int stepCount,
        string? targetPlayerName,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("多级台阶连续攀爬", async ct =>
        {
            var res = await _stepJumpExecutor.ExecuteMultiStepClimbAsync(
                climbWorldYawDeg: climbWorldYawDeg,
                stepCount: Math.Clamp(stepCount, 1, 6),
                maxApproachCellsPerTier: 12.0,
                targetPlayerName: targetPlayerName,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken);

    public Task<string> WalkWithDynamicDetourAsync(
        double targetWorldYawDeg,
        double grids,
        LabMoveMode mode,
        string? targetPlayerName,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("动态撞障绕行", async ct =>
        {
            double clampedGrids = double.IsFinite(grids) ? Math.Clamp(grids, 3.0, 35.0) : 10.0;
            var res = await _obstaclePatcher.WalkWithDynamicDetourAsync(
                targetWorldYawDeg: targetWorldYawDeg,
                targetGrids: clampedGrids,
                mode: mode,
                targetPlayerName: targetPlayerName,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken);

    public Task<string> PreviewCoastalPatrolAsync(
        int totalLoopStops,
        bool clockwise,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("预览环岛海岸路线", ct =>
        {
            var res = _coastalPatrolExecutor.PreviewRoute(
                totalStops: Math.Clamp(totalLoopStops, 4, 48),
                clockwise: clockwise,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct);
            RecordDiagDir(res.DiagnosticDir);
            return Task.FromResult(res.Message);
        }, onStateChanged, cancellationToken, requiresIsland: true);

    public Task<string> RunCoastalPatrolDryRunAsync(
        int totalLoopStops,
        int maxStopsToVisit,
        LabMoveMode mode,
        bool clockwise,
        string? targetPlayerName,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged,
        CancellationToken cancellationToken = default)
        => RunExclusiveAsync("海岸线空跑巡视", async ct =>
        {
            var res = await _coastalPatrolExecutor.RunDryRunPatrolAsync(
                totalLoopStops: Math.Clamp(totalLoopStops, 4, 48),
                maxStopsToVisit: Math.Clamp(maxStopsToVisit, 0, 48),
                mode: mode,
                clockwise: clockwise,
                targetPlayerName: targetPlayerName,
                onPreview: ev => HandlePreview(ev, onPreview, onStateChanged),
                ct: ct).ConfigureAwait(false);
            RecordDiagDir(res.DiagnosticDir);
            return res.Message;
        }, onStateChanged, cancellationToken, requiresIsland: true);

    public string ClearDynamicObstacles(Action onStateChanged)
    {
        _obstaclePatcher.ClearSessionObstacles();
        const string msg = "已清空当次会话全部临时红障记忆。";
        Volatile.Write(ref _statusText, msg);
        onStateChanged();
        return msg;
    }

    private async Task<string> RunExclusiveAsync(
        string opName,
        Func<CancellationToken, Task<string>> action,
        Action onStateChanged,
        CancellationToken externalCt, bool requiresIsland = false)
    {
        var map = _cache?.State is { Ready: true } ready ? ready.Map : null;
        if (requiresIsland && map?.Evidence is null) return "请先读取岛屿缓存";
        if (!await _opLock.WaitAsync(0, externalCt).ConfigureAwait(false))
            return $"已有导航实验操作正在执行中，请先等待完成或按 F12 停止。";

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _activeCts = linkedCts;
            _isRunning = true;
            Volatile.Write(ref _statusText, $"执行中：{opName}（按 F12 随时急停）...");
            onStateChanged();

            string result = await Task.Run(() =>
            {
                if (_islandContext.BindPreparedMap(map)) _poseTracker.Reset();
                return action(linkedCts.Token);
            }, linkedCts.Token).ConfigureAwait(false);
            Volatile.Write(ref _statusText, result);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[NavLab] {OpName} 异常", opName);
            string err = $"{opName} 异常：{ex.Message}";
            Volatile.Write(ref _statusText, err);
            return err;
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
            _activeCts = null;
            _isRunning = false;
            _opLock.Release();
            onStateChanged();
        }
    }

    private void HandlePreview(
        NavLabPreviewEvent ev,
        Action<NavLabPreviewEvent>? onPreview,
        Action onStateChanged)
    {
        Volatile.Write(ref _statusText, ev.StatusText);
        onPreview?.Invoke(ev);
        onStateChanged();
    }

    private void RecordDiagDir(string? dir)
    {
        if (!string.IsNullOrWhiteSpace(dir))
            Volatile.Write(ref _lastDiagnosticDir, dir);
    }

    public void Dispose()
    {
        CancelActive();
        _poseTracker.Dispose();
        _islandContext.Dispose();
        _opLock.Dispose();
    }
}
