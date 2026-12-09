using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.Navigation;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Woodcutting;

public interface IWoodcuttingActuator
{
    Mat? CaptureFrame();
    IReadOnlyList<YoloDetection> DetectTrees(Mat frameBgr);
    Task<bool> EnsureToolAsync(GameToolKind tool, CancellationToken ct);
    bool TurnCameraByDeg(double deltaDeg, double degPerPx);
    Task HoldMoveAsync(string keyName, int durationMs, bool sprint, bool jumpFirst, CancellationToken ct);
    void TapKey(string keyName, int holdMs = 45);
    void LeftClick(int holdMs = 45);
    Task DelayAsync(int ms, CancellationToken ct);
    WoodcuttingToastKind InspectToast(Mat frameBgr);
}

public sealed class LiveWoodcuttingActuator : IWoodcuttingActuator
{
    private readonly GameProcessDetector _processDetector;
    private readonly YoloModelManager _yoloModels;
    private readonly ToolWheelService _toolWheel;
    private readonly InputOwner _inputOwner;

    public LiveWoodcuttingActuator(
        GameProcessDetector processDetector,
        YoloModelManager yoloModels,
        ToolWheelService toolWheel,
        InputOwner inputOwner)
    {
        _processDetector = processDetector;
        _yoloModels = yoloModels;
        _toolWheel = toolWheel;
        _inputOwner = inputOwner;
    }

    public Mat? CaptureFrame()
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return null;
        return AutomationFrameHelper.CaptureClientFrame(hwnd, out _);
    }

    public IReadOnlyList<YoloDetection> DetectTrees(Mat frameBgr)
    {
        var detector = _yoloModels.GetOrLoad(YoloModelKind.Tree);
        if (!detector.IsAvailable)
            return Array.Empty<YoloDetection>();
        return detector.Detect(frameBgr);
    }

    public async Task<bool> EnsureToolAsync(GameToolKind tool, CancellationToken ct)
    {
        var res = await _toolWheel.EnsureToolEquippedAsync(tool, CaptureFrame, ct).ConfigureAwait(false);
        return res.Success;
    }

    public bool TurnCameraByDeg(double deltaDeg, double degPerPx)
    {
        double clampedDeg = Math.Clamp(deltaDeg, -180.0, 180.0);
        if (Math.Abs(clampedDeg) < 1.5)
            return true;

        double rate = Math.Clamp(degPerPx, 0.03, 1.5);
        int dx = (int)Math.Round(clampedDeg / rate);
        int steps = Math.Clamp((int)Math.Ceiling(Math.Abs(dx) / 36.0), 1, 16);
        return AutomationInputHelper.TryMoveMouseRelative(_processDetector, dx, 0, steps: steps, stepDelayMs: 7);
    }

    public async Task HoldMoveAsync(string keyName, int durationMs, bool sprint, bool jumpFirst, CancellationToken ct)
    {
        int holdMs = Math.Clamp(durationMs, 30, 3500);
        if (jumpFirst)
        {
            AutomationInputHelper.TryTapKey(_processDetector, _inputOwner, "Space", 45);
            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        if (sprint)
            AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, "Shift");

        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, keyName))
        {
            if (sprint) AutomationInputHelper.KeyUpSafe(_inputOwner, "Shift");
            return;
        }

        try
        {
            await Task.Delay(holdMs, ct).ConfigureAwait(false);
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, keyName);
            if (sprint) AutomationInputHelper.KeyUpSafe(_inputOwner, "Shift");
        }
    }

    public void TapKey(string keyName, int holdMs = 45) =>
        AutomationInputHelper.TryTapKey(_processDetector, _inputOwner, keyName, holdMs);

    public void LeftClick(int holdMs = 45) =>
        AutomationInputHelper.TryLeftClick(_processDetector, holdMs);

    public Task DelayAsync(int ms, CancellationToken ct) => Task.Delay(Math.Max(1, ms), ct);

    public WoodcuttingToastKind InspectToast(Mat frameBgr) => WoodcuttingVision.DetectToastBanner(frameBgr);
}

/// <summary>
/// Full auto woodcutting & fruit shaking state machine integrating:
/// - Phase 1 Unified Navigation (WeightedAStar + TspRoutePlanner + PoseEstimator2D + StallOdometry + dynamic edge banning)
/// - Phase 3 Common ToolWheelService (Hand / Axe switching)
/// - tree_v2.onnx 3D visual centering & trunk approach + shake/chop/pickup/auto-eat loop.
/// </summary>
public sealed class WoodcuttingStateMachine
{
    private readonly IWoodcuttingActuator _actuator;
    private readonly StallOdometry _stallOdometry = new();

    private int _shakeCount;
    private int _chopSwingCount;
    private int _autoEatCount;
    private int _stuckRecoveryCount;
    private int _completedCount;
    private int _totalTargets;
    private int _visibleCount;
    private string _currentTargetId = string.Empty;

    public WoodcuttingStateMachine(IWoodcuttingActuator actuator)
    {
        _actuator = actuator;
    }

    public async Task<WoodcuttingRunStats> RunRouteAsync(
        WeightedNavigationGrid grid,
        PoseEstimator2D pose,
        MotionCalibrationProfile calibration,
        IReadOnlyList<IslandPoi> treePois,
        WoodcuttingOptions options,
        string mapKey,
        DailyWoodcuttingProgressStore progressStore,
        Action<WoodcuttingRunStats>? onStats = null,
        Action<PlayerPose2D>? onPoseUpdated = null,
        Action<IReadOnlyList<NavWaypoint>>? onActiveRouteUpdated = null,
        CancellationToken ct = default)
    {
        var completedIds = progressStore.GetCompletedIds(mapKey);
        var pending = treePois
            .Where(p => !p.Excluded && !p.Completed && !completedIds.Contains(p.Id))
            .ToList();

        _totalTargets = pending.Count;
        _completedCount = 0;

        if (pending.Count == 0)
        {
            var done = BuildStats(WoodcuttingStage.Completed, "今日可砍树木已全部完成");
            onStats?.Invoke(done);
            return done;
        }

        var initialSnap = pose.GetSnapshot();
        var startPt = initialSnap is not null ? new Point2D(initialSnap.X, initialSnap.Y) : new Point2D(0, 0);
        var route = TspRoutePlanner.PlanRoute(grid, startPt, pending);
        var allWaypoints = route.Segments.SelectMany(s => s.Path.Waypoints).ToList();
        onActiveRouteUpdated?.Invoke(allWaypoints);

        var poiById = pending.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        pose.CameraLocked = true;

        foreach (var seg in route.Segments)
        {
            ct.ThrowIfCancellationRequested();
            if (!poiById.TryGetValue(seg.TargetId, out var targetPoi))
                continue;

            _currentTargetId = targetPoi.Id;

            bool reached = await NavigateToTreeAsync(
                grid, pose, calibration, targetPoi, options, onStats, onPoseUpdated, onActiveRouteUpdated, ct)
                .ConfigureAwait(false);

            if (!reached)
                continue;

            bool bagFull = await ProcessTreeAtCurrentSpotAsync(options, onStats, ct).ConfigureAwait(false);
            if (bagFull)
            {
                var stopped = BuildStats(WoodcuttingStage.Stopped, "检测到背包已满，已安全停止");
                onStats?.Invoke(stopped);
                return stopped;
            }

            progressStore.MarkCompleted(mapKey, targetPoi.Id);
            _completedCount++;
            onStats?.Invoke(BuildStats(WoodcuttingStage.Navigating, $"已完成 {_completedCount}/{_totalTargets} 棵"));
        }

        var finalStats = BuildStats(WoodcuttingStage.Completed, $"路线完成：共处理 {_completedCount}/{_totalTargets} 棵");
        onStats?.Invoke(finalStats);
        return finalStats;
    }

    /// <summary>
    /// Runs a single local visual-only align + shake/chop + pickup pass when no stitched map is loaded.
    /// </summary>
    public async Task<bool> RunLocalVisualPassAsync(
        WoodcuttingOptions options,
        Action<WoodcuttingRunStats>? onStats = null,
        CancellationToken ct = default)
    {
        _currentTargetId = "local-visual";
        bool bagFull = await ProcessTreeAtCurrentSpotAsync(options, onStats, ct).ConfigureAwait(false);
        return !bagFull;
    }

    private async Task<bool> NavigateToTreeAsync(
        WeightedNavigationGrid grid,
        PoseEstimator2D pose,
        MotionCalibrationProfile calibration,
        IslandPoi targetPoi,
        WoodcuttingOptions options,
        Action<WoodcuttingRunStats>? onStats,
        Action<PlayerPose2D>? onPoseUpdated,
        Action<IReadOnlyList<NavWaypoint>>? onActiveRouteUpdated,
        CancellationToken ct)
    {
        _stallOdometry.Reset();
        int replans = 0;

        while (replans <= options.MaxStuckRecoveriesPerSegment)
        {
            ct.ThrowIfCancellationRequested();
            var snapStart = pose.GetSnapshot();
            if (snapStart is null)
                return false;

            var curStartPt = new Point2D(snapStart.X, snapStart.Y);
            var approachPt = targetPoi.ApproachX > 0 && targetPoi.ApproachY > 0
                ? new Point2D(targetPoi.ApproachX, targetPoi.ApproachY)
                : grid.ChooseTreeApproachPoint(targetPoi.X, targetPoi.Y);
            var path = WeightedAStarPlanner.PlanPixels(grid, curStartPt, approachPt);
            if (!path.Reachable || path.Waypoints.Count == 0)
                return false;

            onActiveRouteUpdated?.Invoke(path.Waypoints);
            bool segmentBlocked = false;

            for (int i = 1; i < path.Waypoints.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var wp = path.Waypoints[i];

                int subSteps = 0;
                while (subSteps++ < 16)
                {
                    ct.ThrowIfCancellationRequested();
                    var curSnap = pose.GetSnapshot();
                    if (curSnap is null)
                        return false;

                    double distMeters = pose.Metric.WorldDistanceMeters(curSnap.X, curSnap.Y, wp.X, wp.Y);
                    if (distMeters < 0.45)
                        break;

                    double bearingDeg = pose.Metric.BearingWorldDeg(curSnap.X, curSnap.Y, wp.X, wp.Y);
                    double turnDeg = MetricField.ShortestAngleDiffDeg(curSnap.YawDeg, bearingDeg);

                    onStats?.Invoke(BuildStats(WoodcuttingStage.Navigating, $"寻路前往 {targetPoi.Id} ({distMeters:F1}m)"));

                    if (Math.Abs(turnDeg) > 6.0)
                    {
                        _actuator.TurnCameraByDeg(turnDeg, calibration.DegPerPx);
                        double mouseDx = turnDeg / Math.Max(1e-4, calibration.DegPerPx);
                        pose.CameraLocked = false;
                        pose.PredictCameraTurn(mouseDx);
                        pose.CameraLocked = true;
                        if (pose.GetSnapshot() is { } turnedSnap)
                            onPoseUpdated?.Invoke(turnedSnap);
                    }

                    bool sprint = distMeters >= 3.2 && !wp.RequiresJump;
                    double speed = sprint ? calibration.SprintCruiseSpeedMps : calibration.WalkSpeedMps;
                    int stepMs = Math.Clamp((int)Math.Round((distMeters / Math.Max(0.5, speed)) * 1000.0), 120, 1000);

                    await _actuator.HoldMoveAsync("W", stepMs, sprint, wp.RequiresJump, ct).ConfigureAwait(false);
                    pose.PredictMotion(forwardAxis: 1.0, rightAxis: 0.0, isSprinting: sprint, isSlowWalking: false, dtSec: stepMs / 1000.0);
                    if (pose.GetSnapshot() is { } movedSnap)
                        onPoseUpdated?.Invoke(movedSnap);

                    using var frame = _actuator.CaptureFrame();
                    if (frame is not null && !frame.Empty())
                    {
                        bool stalled = _stallOdometry.Update(frame, expectingMovement: true, cameraTurning: Math.Abs(turnDeg) > 15.0);
                        if (stalled)
                        {
                            _stuckRecoveryCount++;
                            onStats?.Invoke(BuildStats(WoodcuttingStage.RecoveringStuck, "检测到卡住，执行多向脱困并封边重规划"));
                            await PerformMultiDirectionUnstuckAsync(ct).ConfigureAwait(false);

                            // Dynamically ban the failing directed edge so A* routes around the obstacle.
                            var fromCell = grid.PixelToCell(curSnap.X, curSnap.Y);
                            var toCell = grid.PixelToCell(wp.X, wp.Y);
                            grid.BlockEdge(fromCell, toCell, bidirectional: false);
                            _stallOdometry.Reset();
                            segmentBlocked = true;
                            replans++;
                            break;
                        }
                    }
                }

                if (segmentBlocked)
                    break;
            }

            if (!segmentBlocked)
                return true;
        }

        return false;
    }

    private async Task PerformMultiDirectionUnstuckAsync(CancellationToken ct)
    {
        await _actuator.HoldMoveAsync("S", 320, sprint: false, jumpFirst: false, ct).ConfigureAwait(false);
        string sideKey = (_stuckRecoveryCount % 2 == 0) ? "A" : "D";
        await _actuator.HoldMoveAsync(sideKey, 360, sprint: false, jumpFirst: false, ct).ConfigureAwait(false);
        await _actuator.HoldMoveAsync("W", 420, sprint: false, jumpFirst: true, ct).ConfigureAwait(false);
    }

    private async Task<bool> ProcessTreeAtCurrentSpotAsync(
        WoodcuttingOptions options,
        Action<WoodcuttingRunStats>? onStats,
        CancellationToken ct)
    {
        // Step 1: 3D visual alignment via tree_v2.onnx
        onStats?.Invoke(BuildStats(WoodcuttingStage.Aligning, "视觉对准树干中..."));
        for (int alignIter = 0; alignIter < 5; alignIter++)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = _actuator.CaptureFrame();
            if (frame is null || frame.Empty())
                break;

            var dets = _actuator.DetectTrees(frame);
            _visibleCount = dets.Count(d => WoodcuttingVision.IsChoppableClass(d.Key));
            var target = WoodcuttingVision.SelectBestTreeTarget(dets, frame.Width, frame.Height);
            var lockBadge = WoodcuttingVision.DetectShakeLockBadge(frame);

            if (lockBadge.IsLocked)
                break;

            if (target is null)
            {
                await _actuator.DelayAsync(120, ct).ConfigureAwait(false);
                continue;
            }

            bool centered = Math.Abs(target.CenterErrorNorm) <= options.AlignCenterToleranceNorm;
            if (!centered)
            {
                double yawNudgeDeg = target.CenterErrorNorm * 46.0;
                _actuator.TurnCameraByDeg(yawNudgeDeg, 0.14);
                await _actuator.DelayAsync(90, ct).ConfigureAwait(false);
            }

            if (target.BaseYNorm < options.ApproachBaseYNorm)
            {
                await _actuator.HoldMoveAsync("W", 240, sprint: false, jumpFirst: false, ct).ConfigureAwait(false);
            }
            else if (centered)
            {
                break;
            }
        }

        // Step 2: Fruit shake (Hand tool)
        bool shouldShake = options.Mode == WoodcuttingMode.ShakeOnly
            || (options.Mode == WoodcuttingMode.ChopAndShake && options.ShakeBeforeChop);

        if (shouldShake)
        {
            onStats?.Invoke(BuildStats(WoodcuttingStage.Shaking, "切换空手摇树收果..."));
            await _actuator.EnsureToolAsync(GameToolKind.Hand, ct).ConfigureAwait(false);
            _actuator.LeftClick(55);
            _shakeCount++;
            await _actuator.DelayAsync(650, ct).ConfigureAwait(false);
        }

        // Step 3: Axe chop loop
        bool shouldChop = options.Mode is WoodcuttingMode.ChopAndShake or WoodcuttingMode.ChopOnly;
        if (shouldChop)
        {
            onStats?.Invoke(BuildStats(WoodcuttingStage.Chopping, "切换斧头砍树..."));
            await _actuator.EnsureToolAsync(GameToolKind.Axe, ct).ConfigureAwait(false);

            int missStreak = 0;
            int maxSwings = Math.Clamp(options.MaxChopSwingsPerTree, 1, 8);
            for (int swing = 0; swing < maxSwings; swing++)
            {
                ct.ThrowIfCancellationRequested();

                using var before = _actuator.CaptureFrame();
                _actuator.LeftClick(60);
                _chopSwingCount++;
                await _actuator.DelayAsync(520, ct).ConfigureAwait(false);
                using var after = _actuator.CaptureFrame();

                if (after is not null && !after.Empty())
                {
                    var toast = _actuator.InspectToast(after);
                    if (toast == WoodcuttingToastKind.BagFull)
                        return true;

                    if (toast == WoodcuttingToastKind.LowStamina && options.AutoEatEnabled)
                    {
                        onStats?.Invoke(BuildStats(WoodcuttingStage.Eating, "体力不足，按 Z 吃食物恢复..."));
                        _actuator.TapKey("Z", 55);
                        _autoEatCount++;
                        await _actuator.DelayAsync(Math.Clamp(options.AutoEatDelayMs, 800, 8000), ct).ConfigureAwait(false);
                        continue;
                    }

                    if (toast == WoodcuttingToastKind.TreeExhausted)
                        break;

                    if (before is not null && !before.Empty())
                    {
                        var hit = WoodcuttingVision.DetectChopHitFeedback(before, after);
                        if (hit.HitConfirmed)
                            missStreak = 0;
                        else if (++missStreak >= 2 && swing >= 2)
                            break;
                    }
                }
            }
        }

        // Step 4: Pickup sweep around trunk
        if (options.EnablePickupSweep)
        {
            onStats?.Invoke(BuildStats(WoodcuttingStage.PickingUp, "拾取周边木材与果实..."));
            string[] dirs = ["W", "D", "S", "A"];
            foreach (string dir in dirs)
            {
                ct.ThrowIfCancellationRequested();
                _actuator.TapKey("F", 40);
                await _actuator.HoldMoveAsync(dir, 140, sprint: false, jumpFirst: false, ct).ConfigureAwait(false);
                _actuator.TapKey("F", 40);
            }
        }

        return false;
    }

    private WoodcuttingRunStats BuildStats(WoodcuttingStage stage, string label) => new(
        stage,
        label,
        _visibleCount,
        _completedCount,
        _totalTargets,
        _shakeCount,
        _chopSwingCount,
        _autoEatCount,
        _stuckRecoveryCount,
        _currentTargetId);
}
