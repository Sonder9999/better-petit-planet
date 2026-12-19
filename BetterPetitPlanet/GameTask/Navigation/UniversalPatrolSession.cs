using BetterPetitPlanet.Core.Config;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Shared L0-L2 navigation session. Gameplay observers run through arrival and movement callbacks.
/// Owns a single island cache context, dead-reckoning pose tracker, camera servo, vector mover,
/// step jump executor, and inland/coastal patrol executors with guaranteed OWNED_KEYS=0 cleanup.
/// </summary>
public interface IUniversalPatrolSession : IDisposable
{
    bool IsWalking { get; }
    double CameraYawDeg { get; }
    double GetWaterFacingYaw(bool coastal);
    Task AlignStationaryYawAsync(double yaw, CancellationToken ct);
    void ReleaseInputs();
    void ThrowIfInterrupted(CancellationToken ct, string reason);

    Task<InlandPatrolResult> RunInlandLoopAsync(
        Func<CancellationToken, Task>? onArrival = null,
        CancellationToken ct = default);

    Task<CoastalPatrolResult> RunCoastalLoopAsync(
        CoastalPatrolExecutionOptions? options = null,
        Func<CancellationToken, Task>? onArrival = null,
        CancellationToken ct = default);

    Task<CoastalMoveToCellResult> NavigateToCellAsync(
        GridCell goalCell,
        LabMoveMode mode = LabMoveMode.Walk,
        double arrivalToleranceCells = CoastalPatrolExecutor.ArrivalToleranceCells,
        bool requireVerifiedArrival = false,
        CoastalPatrolExecutionOptions? options = null,
        CancellationToken ct = default);

    Task VerifySafeDryStandAsync(
        bool coastal,
        bool reprobeIfInland = true,
        double minOceanMeters = 1.15,
        CancellationToken ct = default);

    Task ResyncAfterCameraAlterationAsync(string logTag, CancellationToken ct = default);
    Task RestoreWorldAsync(string logTag = "UniversalPatrol");
}

public sealed partial class UniversalPatrolSession : IUniversalPatrolSession, IShorelineSession
{
    private readonly GameProcessDetector _detector;
    private readonly InputOwner _owner;
    private readonly IslandNavigationContext _island;
    private readonly PoseTracker _pose;
    private readonly CameraServo _camera;
    private readonly VectorMover _mover;
    private readonly CoastalPatrolExecutor _coast;
    private readonly InlandPatrolExecutor _inland;
    private readonly ILogger _logger;

    public IslandNavigationContext Island => _island;
    public PoseTracker Pose => _pose;
    public bool IsWalking => _mover.IsWalking;
    public double CameraYawDeg => _pose.Current.CameraYawDeg;
    public double GetWaterFacingYaw(bool coastal) => coastal ? _coast.WaterFacingYawDeg : _inland.WaterFacingYawDeg;

    public async Task AlignStationaryYawAsync(double yaw, CancellationToken ct)
    {
        ThrowIfInterrupted(ct, "Stopped before bank camera turn.");
        if (IsWalking) throw new InvalidOperationException("到达巡视点后角色尚未停稳。");
        var turn = await _camera.AlignCameraYawAsync(yaw, toleranceDeg: 1.5, verifyWithMap: false,
            ct: ct, stationary: true).ConfigureAwait(false);
        ThrowIfInterrupted(ct, "Stopped during bank camera turn.");
        if (!turn.Succeeded) throw new InvalidOperationException(turn.Message);
    }

    public UniversalPatrolSession(
        GameProcessDetector detector,
        ILogger logger,
        string ownerName,
        NameplateColor nameplateColor = NameplateColor.White,
        IOcrEngine? ocrEngine = null)
    {
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _owner = new InputOwner(string.IsNullOrWhiteSpace(ownerName) ? "UniversalPatrol" : ownerName);
        _island = new IslandNavigationContext(logger);
        _pose = new PoseTracker(detector, ocrEngine, _owner, logger, _island,
            new PoseTrackingOptions
            {
                NameplateColor = nameplateColor
            });
        _camera = new CameraServo(detector, _owner, _pose, logger);
        _mover = new VectorMover(detector, _owner, _pose, logger, cameraServo: _camera);
        var jump = new StepJumpExecutor(detector, _owner, _pose, _camera, _mover, logger, _island);
        _coast = new CoastalPatrolExecutor(detector, _owner, _pose, _camera, _mover, jump, _island, logger);
        _inland = new InlandPatrolExecutor(detector, _owner, _island, _pose, _camera, _mover, _coast, logger);
    }

    public void ReleaseInputs() => HardwareInputSimulator.ReleaseOwnedKeys(_owner);

    public void ThrowIfInterrupted(CancellationToken ct, string reason)
    {
        ct.ThrowIfCancellationRequested();
        if (AutomationFrameHelper.IsF12Pressed() || !_detector.IsGameForeground())
            throw new OperationCanceledException(reason, ct);
    }

    public Task<InlandPatrolResult> RunInlandLoopAsync(
        Func<CancellationToken, Task>? onArrival = null,
        CancellationToken ct = default)
        => _inland.RunDryRunAsync(ct, onArrival);

    public Task<CoastalPatrolResult> RunCoastalLoopAsync(
        CoastalPatrolExecutionOptions? options = null,
        Func<CancellationToken, Task>? onArrival = null,
        CancellationToken ct = default)
    {
        var opt = options ?? new CoastalPatrolExecutionOptions();
        return _coast.RunDryRunPatrolAsync(
            totalLoopStops: opt.TotalLoopStops,
            maxStopsToVisit: opt.MaxStopsToVisit,
            mode: opt.MoveMode,
            clockwise: opt.Clockwise,
            targetPlayerName: opt.TargetPlayerName,
            onPreview: opt.OnPreview,
            ct: ct,
            onArrival: onArrival,
            executionOptions: opt);
    }

    public async Task<CoastalMoveToCellResult> NavigateToCellAsync(
        GridCell goalCell,
        LabMoveMode mode = LabMoveMode.Walk,
        double arrivalToleranceCells = CoastalPatrolExecutor.ArrivalToleranceCells,
        bool requireVerifiedArrival = false,
        CoastalPatrolExecutionOptions? options = null,
        CancellationToken ct = default)
    {
        IntPtr hwnd = _detector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero || !_detector.IsGameForeground())
            return new CoastalMoveToCellResult(false, true, _pose.Current.NearestCell, 0, 0, 0,
                "Game window unavailable or not foreground.", HardwareInputSimulator.GetOwnedKeys().Count);

        if (!_island.EnsureLoaded() || _island.Map is null)
            return new CoastalMoveToCellResult(false, false, _pose.Current.NearestCell, 0, 0, 0,
                "Read-only island cache is not loaded.", HardwareInputSimulator.GetOwnedKeys().Count);
        if (!_island.HasAtlas)
            return new CoastalMoveToCellResult(false, false, _pose.Current.NearestCell, 0, 0, 0,
                "Aligned atlas live_stitched_square.png is required.", HardwareInputSimulator.GetOwnedKeys().Count);

        var diag = NavDiagnosticSession.Create("universal_nav_cell");
        if (!_pose.Current.IsPitchLocked)
        {
            var pitch = await _camera.LockTopDownPitchAsync(ct: ct).ConfigureAwait(false);
            if (!pitch.Succeeded)
                return new CoastalMoveToCellResult(false, true, _pose.Current.NearestCell, 0, 0, 0,
                    pitch.Message, HardwareInputSimulator.GetOwnedKeys().Count);
        }

        int extraOpens = 0;
        if (!_pose.Current.IsAnchored || !_pose.Current.IsCacheRegistered || !_pose.IsPoseFresh(TimeSpan.FromSeconds(3)))
        {
            if (AutomationInputHelper.TryTapKey(_detector, _owner, "W", holdMs: 70))
                await Task.Delay(200, ct).ConfigureAwait(false);
            int opensBefore = _pose.TotalMapOpens;
            var anchor = await _pose.AnchorPatrolAsync(
                true,
                options?.TargetPlayerName,
                diag,
                ct).ConfigureAwait(false);
            extraOpens = _pose.TotalMapOpens - opensBefore;
            if (!anchor.Succeeded || anchor.RegisteredCacheCell is null)
                return new CoastalMoveToCellResult(false, false, _pose.Current.NearestCell, extraOpens, 0, 0,
                    anchor.Message, HardwareInputSimulator.GetOwnedKeys().Count);
        }

        var startCell = _pose.Current.NearestCell;
        var trail = new List<GridCell> { startCell };
        var res = await _coast.NavigateToCellAsync(
            hwnd: hwnd,
            startCell: startCell,
            goalCell: goalCell,
            mode: mode,
            targetPlayerName: options?.TargetPlayerName,
            diag: diag,
            walkedTrail: trail,
            ct: ct,
            arrivalToleranceCells: arrivalToleranceCells,
            requireVerifiedArrival: requireVerifiedArrival,
            executionOptions: options).ConfigureAwait(false);

        return new CoastalMoveToCellResult(
            Reached: res.Reached,
            Aborted: res.Aborted,
            FinalCell: res.FinalCell,
            MapOpens: res.MapOpens + extraOpens,
            Stalls: res.Stalls,
            NewlyPatched: res.NewlyPatched,
            Note: res.Note,
            OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
    }

    public async Task VerifySafeDryStandAsync(
        bool coastal,
        bool reprobeIfInland = true,
        double minOceanMeters = 1.15,
        CancellationToken ct = default)
    {
        ReleaseInputs();
        if (!coastal && reprobeIfInland)
        {
            var arrival = await _pose.ReprobeViaMapAsync(preserveCameraYaw: true, ct: ct).ConfigureAwait(false);
            if (!arrival.Succeeded || arrival.RegisteredCacheCell is null)
                throw new InvalidOperationException("未能重新确认内陆岸边位置。");
        }

        var map = _island.Map;
        var current = _pose.Current.NearestCell;
        bool safeGround = map is not null && (coastal
            ? map.Topology.IsWalkable(current)
            : InlandPatrolExecutor.IsSafeDryInlandBank(map, current, _pose.Current.ElevationM));
        if (!_pose.Current.IsCacheRegistered || map is null ||
            !safeGround || map.Perception is null ||
            map.Perception.InlandWater[current.Row, current.Col] || map.Coast?.DockMask.Contains(current) == true ||
            (coastal && WaterlinePatrolPlanner.OceanMargin(map, _pose.Current.GridCol, _pose.Current.GridRow) < minOceanMeters))
        {
            throw new InvalidOperationException(
                $"交接前无法确认岸边站位安全 (cell={current}, walkable={map?.Topology.IsWalkable(current)}).");
        }
    }

    public async Task ResyncAfterCameraAlterationAsync(string logTag, CancellationToken ct = default)
    {
        ThrowIfInterrupted(ct, "Patrol interrupted before camera synchronization.");
        var pitch = await _camera.LockTopDownPitchAsync(ct: ct).ConfigureAwait(false);
        if (!pitch.Succeeded)
            throw new InvalidOperationException(pitch.Message);

        if (AutomationFrameHelper.IsF12Pressed() || !_detector.IsGameForeground() ||
            !await _pose.EnsureWorldScreenAsync(_detector.FindMainWindowHandle(), ct).ConfigureAwait(false) ||
            !AutomationInputHelper.TryTapKey(_detector, _owner, "S", holdMs: 55))
        {
            throw new OperationCanceledException("Patrol camera synchronization interrupted.", ct);
        }

        // The camera faces water. Measure the opposite body bearing with a short landward step.
        _pose.PredictAfterFaceTurn(180);
        await Task.Delay(250, ct).ConfigureAwait(false);
        bool Confirmed(MapReprobeObservation sample) => sample.Succeeded && sample.RegisteredCacheCell is not null &&
            sample.HeadingSource == MapHeadingSource.OrangeArrow &&
            Math.Abs(NavigationMath.WrapDeg180(sample.ArrowWorldYawDeg - sample.TrueCameraYawDeg - 180)) < 1;
        var fix = await _pose.ReprobeViaMapAsync(ct: ct).ConfigureAwait(false);
        if (!Confirmed(fix) && fix.RegisteredCacheCell is not null)
        {
            var first = fix;
            await Task.Delay(250, ct).ConfigureAwait(false);
            _pose.PredictAfterFaceTurn(180);
            fix = await _pose.ReprobeViaMapAsync(ct: ct, centerPlayerForElevation: true).ConfigureAwait(false);
            // A real aim rotation can exceed the single-frame blurred-arrow guard. Require
            // two matching registrations before correcting the old predicted camera yaw.
            if (!Confirmed(fix) && first.Succeeded && fix.Succeeded &&
                first.HeadingSource == MapHeadingSource.OrangeArrow && fix.HeadingSource == MapHeadingSource.OrangeArrow &&
                fix.RegisteredCacheCell is not null && fix.MeasuredDeltaCol is double dc && fix.MeasuredDeltaRow is double dr &&
                double.Hypot(dc, dr) <= .6 &&
                ConfirmedReverseYaw(first.ArrowWorldYawDeg, fix.ArrowWorldYawDeg, CameraYawDeg) is double yaw)
            {
                _pose.ApplyMeasuredBearingCorrection(yaw - CameraYawDeg, maxStepDeg: 75);
                _logger.LogInformation("[{Tag}] Resynced yaw={Yaw:F1} from two landward readings", logTag, CameraYawDeg);
                return;
            }
        }
        if (!Confirmed(fix))
            throw new InvalidOperationException("镜头调整后无法重新定位，请检查地图缓存。");
        _logger.LogInformation("[{Tag}] Resynced yaw={Yaw:F1} after landward alignment", logTag, CameraYawDeg);
    }

    internal static double? ConfirmedReverseYaw(double first, double second, double predicted)
    {
        double delta = NavigationMath.WrapDeg180(second - first);
        double yaw = NavigationMath.NormalizeDeg360(first + delta / 2 + 180);
        return Math.Abs(delta) <= 12 &&
            Math.Abs(NavigationMath.WrapDeg180(yaw - predicted)) <= 75 ? yaw : null;
    }

    public async Task RestoreWorldAsync(string logTag = "UniversalPatrol")
    {
        ReleaseInputs();
        // F12 is only observed, never synthesized. Allow release before map cleanup.
        for (int i = 0; i < 100 && AutomationFrameHelper.IsF12Pressed(); i++)
            await Task.Delay(40).ConfigureAwait(false);

        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var hwnd = _detector.FindMainWindowHandle();
        if (!_detector.IsGameForeground() ||
            !await _pose.EnsureWorldScreenAsync(hwnd, cleanup.Token).ConfigureAwait(false))
        {
            throw new InvalidOperationException("巡视结束后无法确认已返回游戏场景。");
        }

        string lastReason = "EmptyFrame";
        bool confirmedWorld = false;
        for (int attempt = 0; attempt < 15; attempt++)
        {
            using var frame = AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
            if (frame is not null && !frame.Empty())
            {
                if (MapUiInspector.InspectMapUi(frame, new()).IsMapScreen)
                {
                    lastReason = "MapScreenOpen";
                    await _pose.EnsureWorldScreenAsync(hwnd, cleanup.Token).ConfigureAwait(false);
                    await Task.Delay(120).ConfigureAwait(false);
                    continue;
                }
                if (FeasibilityEvidence.HasLoadingSpinner(frame) || FeasibilityEvidence.HasBlockingDialog(frame))
                {
                    lastReason = "LoadingOrBlockingDialog";
                    break;
                }
                var sceneState = SceneStateDetector.Detect(frame, new()).State;
                lastReason = sceneState.ToString();
                if (sceneState == GameSceneState.WorldPlayable)
                {
                    confirmedWorld = true;
                    break;
                }
            }
            await Task.Delay(100).ConfigureAwait(false);
        }

        if (!confirmedWorld)
            throw new InvalidOperationException($"巡视结束后无法确认游戏处于可操作状态 (lastState={lastReason}).");

        _logger.LogInformation("[{Tag}] FINAL_SCENE=WorldPlayable OWNED_KEYS={Count}",
            logTag, HardwareInputSimulator.GetOwnedKeys().Count);
    }

    public void Dispose()
    {
        ReleaseInputs();
        _pose.Dispose();
        _island.Dispose();
    }
}
