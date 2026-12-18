using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// L1 dynamic obstacle patcher, reverse-retreat recovery, local/topology A* replanner, and detour route renderer.
/// - Bridges runtime background optical-flow stalls to both session-memory local A* (zero manual calibration Lab mode)
///   and topology-backed DynamicObstacleStore (full island patrol mode).
/// - Marks a 1.8m x 1.8m (3x3 cell) obstacle patch ahead of the stall point while keeping confirmed free/retreat cells open,
///   executes a bounded reverse unstick pulse, and replans around the obstacle (proactively avoiding it on subsequent passes).
/// </summary>
public sealed class DynamicObstaclePatcher
{
    private const int ReverseRetreatHoldMs = 340;
    private const int RoofUnstickRetreatHoldMs = 380;
    private const int MaxDetourReplans = 8;
    private const int LocalWindowMarginCells = 18;

    private static readonly (int DCol, int DRow, double Cost)[] AStarNeighbors =
    [
        (0, -1, 1.0),
        (1, 0, 1.0),
        (0, 1, 1.0),
        (-1, 0, 1.0)
    ];

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly PoseTracker _poseTracker;
    private readonly VectorMover _vectorMover;
    private readonly IslandNavigationContext? _islandContext;
    private readonly ILogger _logger;
    private readonly object _obstacleGate = new();
    private readonly HashSet<GridCell> _sessionObstacles = [];

    public int RememberedObstacleCount
    {
        get
        {
            int dyn = _islandContext?.DynamicObstacleCount ?? 0;
            lock (_obstacleGate) return _sessionObstacles.Count + dyn;
        }
    }

    public DynamicObstaclePatcher(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        PoseTracker poseTracker,
        VectorMover vectorMover,
        ILogger logger,
        IslandNavigationContext? islandContext = null)
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _inputOwner = inputOwner ?? throw new ArgumentNullException(nameof(inputOwner));
        _poseTracker = poseTracker ?? throw new ArgumentNullException(nameof(poseTracker));
        _vectorMover = vectorMover ?? throw new ArgumentNullException(nameof(vectorMover));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _islandContext = islandContext;
    }

    public void ClearSessionObstacles()
    {
        lock (_obstacleGate)
        {
            _sessionObstacles.Clear();
        }
        _islandContext?.ClearDynamicObstacles();
        _logger.LogInformation("[DynamicObstaclePatcher] 已清空当次会话全部临时障碍记忆（含缓存动态障碍层）。");
    }

    public IReadOnlyCollection<GridCell> GetSessionObstaclesSnapshot()
    {
        lock (_obstacleGate)
        {
            return _sessionObstacles.ToArray();
        }
    }

    /// <summary>
    /// Topology-backed stall patching for Phase 3/4 full-island patrol:
    /// records a 3x3 (radius=1) temporary obstacle ahead of currentCell in DynamicObstacleStore
    /// without blocking currentCell or stair-protected cells, and returns an updated A* path.
    /// </summary>
    public static NavigationReplanResult RecordStallAndReplanOnTopology(
        NavigationTopology topology,
        DynamicObstacleStore store,
        GridCell currentCell,
        GridCell blockedAheadCell,
        GridCell goalCell,
        int inflationRadius = 1,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(store);
        var planner = new NavigationPlanner(topology, store);
        return planner.ReplanAfterObstacle(
            start: currentCell,
            goal: goalCell,
            contactCell: blockedAheadCell,
            inflationRadius: inflationRadius,
            reason: "background_flow_stall",
            cancellationToken: ct);
    }

    /// <summary>
    /// Walks targetGrids along targetWorldYawDeg with live stall detection, 3x3 obstacle patching,
    /// reverse retreat, local A* detour replanning, and visual route preview rendering.
    /// Second pass from the same area proactively routes around remembered session obstacles without collision.
    /// </summary>
    public async Task<DetourWalkResult> WalkWithDynamicDetourAsync(
        double targetWorldYawDeg,
        double targetGrids,
        LabMoveMode mode = LabMoveMode.Walk,
        string? targetPlayerName = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default)
    {
        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail("未检测到《星布谷地》游戏窗口。");
        if (!EnsureGameForeground(ct))
            return Fail("无法将《星布谷地》切换至前台或已触发急停。");

        double clampedGrids = Math.Clamp(targetGrids, 3.0, 35.0);
        double headingYaw = NavigationMath.NormalizeDeg360(targetWorldYawDeg);
        var diag = NavDiagnosticSession.Create("dynamic_detour");
        var walkedTrail = new List<GridCell>();
        int stalls = 0;
        int newlyPatched = 0;
        int replans = 0;

        try
        {
            if (!await _poseTracker.EnsureWorldScreenAsync(hwnd, ct).ConfigureAwait(false))
                return Fail("当前仍停留在 M 大地图界面且未能关闭回到 3D 世界。", diag.DirectoryPath);

            // 1. Anchor start pose & real camera yaw on M-map.
            // Whenever the pose is stale (>3s since last automated motion), ALWAYS tap W + assumeZeroBodyOffset=true
            // so manual user camera rotations are immediately picked up (never reusing an old body offset).
            bool stale = !_poseTracker.IsPoseFresh(TimeSpan.FromSeconds(3));
            onPreview?.Invoke(new NavLabPreviewEvent("动态绕障准备：正在同步镜头朝向与真实岛屿缓存地图坐标...", null, null));

            if (stale)
                await TapKeySafeAsync("W", 110, ct).ConfigureAwait(false);

            var startObs = await _poseTracker.ReprobeViaMapAsync(
                targetPlayerName: targetPlayerName,
                assumeZeroBodyOffset: stale,
                closeMapAfter: true,
                diagnostics: diag,
                onPreview: null,
                ct: ct).ConfigureAwait(false);

            for (int unstick = 0; unstick < 2 && !startObs.Succeeded; unstick++)
            {
                // Character started wedged deep under a building roof (occluding both arrow and nameplate): back out cleanly first!
                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"起点被屋檐/建筑物遮挡，正在后退脱困（第 {unstick + 1}/2 次）并重新定位...",
                    null, null));
                await ExecuteReverseRetreatAsync(hwnd, headingYaw, RoofUnstickRetreatHoldMs, ct).ConfigureAwait(false);
                await TapKeySafeAsync("W", 55, ct).ConfigureAwait(false);
                startObs = await _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName: targetPlayerName,
                    assumeZeroBodyOffset: true,
                    closeMapAfter: true,
                    diagnostics: diag,
                    onPreview: null,
                    ct: ct).ConfigureAwait(false);
            }

            if (!startObs.Succeeded)
                return Fail($"起点 M 图重锚失败：{startObs.Message}", diag.DirectoryPath);

            bool useCacheTopology = _islandContext?.IsLoaded == true && _poseTracker.Current.IsCacheRegistered;
            var startCell = _poseTracker.Current.NearestCell;
            var (uCol, uRow) = NavigationMath.WorldYawToUnitVector(headingYaw);
            var rawGoalCell = new GridCell(
                (int)Math.Round(_poseTracker.Current.GridCol + uCol * clampedGrids),
                (int)Math.Round(_poseTracker.Current.GridRow + uRow * clampedGrids));

            if (rawGoalCell == startCell)
                rawGoalCell = new GridCell(startCell.Col + Math.Sign(uCol), startCell.Row + Math.Sign(uRow));

            var goalCell = useCacheTopology
                ? (_islandContext!.FindNearestWalkable(rawGoalCell, maxRadius: 8) ?? rawGoalCell)
                : rawGoalCell;

            if (!useCacheTopology)
            {
                RemoveObstacleCell(goalCell);
                RemoveObstacleCell(startCell);
            }

            _logger.LogInformation(
                "[DynamicObstaclePatcher] 绕障起点=({Sc},{Sr}) 目标=({Gc},{Gr}) 模式={Mode} 镜头={Cam:F1}°",
                startCell.Col, startCell.Row, goalCell.Col, goalCell.Row,
                useCacheTopology ? "真实缓存拓扑(房屋/水域/悬崖已加载)" : "纯局部网格",
                _poseTracker.Current.CameraYawDeg);

            var currentCell = startCell;
            walkedTrail.Add(currentCell);
            string? latestPreviewPath = null;
            int realignCount = 0;

            while (currentCell.ManhattanDistance(goalCell) > 1)
            {
                CheckAbort(ct);

                IReadOnlyList<GridCell> cellPath;
                IReadOnlyCollection<GridCell> blockedSnapshot = GetSessionObstaclesSnapshot();
                if (useCacheTopology)
                {
                    var cachePlan = _islandContext!.PlanPathOnCache(currentCell, goalCell);
                    cellPath = cachePlan is { Success: true } ? cachePlan.Cells : Array.Empty<GridCell>();
                }
                else
                {
                    cellPath = PlanLocalGridPath(currentCell, goalCell, blockedSnapshot);
                }

                if (cellPath.Count < 2)
                {
                    using var noPathImg = RenderPreviewForMode(useCacheTopology, startCell, currentCell, goalCell, [], walkedTrail, blockedSnapshot,
                        "绕障规划失败：路径被障碍封死");
                    latestPreviewPath = diag.SaveFrame(noPathImg, $"replan{replans}_nopath");
                    onPreview?.Invoke(new NavLabPreviewEvent("绕障规划失败：路径被封死，可点击「清空临时红障」重试。", noPathImg.Clone(), null));
                    return Fail("A* 无可用绕行路径（可清空临时障碍后重试）。", diag.DirectoryPath, stalls, newlyPatched, replans, latestPreviewPath);
                }

                var waypoints = useCacheTopology
                    ? _islandContext!.SimplifyCacheWaypoints(cellPath)
                    : CompressCollinearWaypoints(cellPath);
                bool proactiveAvoidance = replans == 0 && (useCacheTopology || blockedSnapshot.Count > 0) && waypoints.Count > 2;

                string planCaption = useCacheTopology
                    ? (proactiveAvoidance
                        ? $"已结合缓存碰撞图（提前绕开房屋/水域，共 {waypoints.Count - 1} 段正交绕行）"
                        : $"已结合缓存碰撞图（第 {replans} 次规划，共 {waypoints.Count - 1} 段）")
                    : (proactiveAvoidance
                        ? $"已启用记忆绕障（共 {blockedSnapshot.Count} 格红障，直接绕行 {waypoints.Count - 1} 段）"
                        : $"A* 路径规划完成（第 {replans} 次重规划，共 {waypoints.Count - 1} 段，记忆红障 {blockedSnapshot.Count} 格）");

                using (var planImg = RenderPreviewForMode(useCacheTopology, startCell, currentCell, goalCell, cellPath, walkedTrail, blockedSnapshot, planCaption))
                {
                    latestPreviewPath = diag.SaveFrame(planImg, $"plan_r{replans}");
                    onPreview?.Invoke(new NavLabPreviewEvent(planCaption, planImg.Clone(), null));
                }

                bool segmentStalled = false;
                bool needRealignPlan = false;
                for (int segIdx = 1; segIdx < waypoints.Count; segIdx++)
                {
                    CheckAbort(ct);
                    var segFrom = currentCell;
                    var segTo = waypoints[segIdx];
                    double dCol = segTo.Col - segFrom.Col;
                    double dRow = segTo.Row - segFrom.Row;
                    double segCells = double.Hypot(dCol, dRow);
                    if (segCells < 0.35)
                    {
                        currentCell = segTo;
                        continue;
                    }

                    double segYaw = NavigationMath.DeltaCellToWorldYawDeg(dCol, dRow);
                    var moveRes = await _vectorMover.WalkAlongWorldYawAsync(
                        walkWorldYawDeg: segYaw,
                        distanceMeters: segCells * NavigationMath.MetersPerCell,
                        mode: mode,
                        enableLowFreqReprobe: false,
                        verifyEndpointWithMap: false,
                        targetPlayerName: targetPlayerName,
                        onPreview: null,
                        ct: ct).ConfigureAwait(false);

                    if (moveRes.Aborted)
                    {
                        return Fail($"动态绕障已中断：{moveRes.Message}", diag.DirectoryPath, stalls, newlyPatched, replans, latestPreviewPath, aborted: true);
                    }

                    bool tailFlowLow = moveRes.MotionSamples.Count > 0 &&
                        moveRes.MotionSamples[^1].BackgroundTranslationPixels is { } lastFlow &&
                        lastFlow < (mode == LabMoveMode.SlowWalk ? 1.3 : 3.4);

                    // LAN Finding #5: NEVER trust optical-flow stall blindly on textured ground — always reprobe M-map
                    // and confirm real physical displacement before declaring a wall collision or patching obstacles!
                    bool hitObstacle = false;
                    bool cameraRecalibrated = false;
                    GridCell observedCell = segTo;
                    if (moveRes.Stalled || tailFlowLow || segCells >= 2.0 || segIdx == waypoints.Count - 1)
                    {
                        var segObs = await _poseTracker.ReprobeViaMapAsync(
                            targetPlayerName: targetPlayerName,
                            assumeZeroBodyOffset: false,
                            preserveCameraYaw: true,
                            closeMapAfter: true,
                            diagnostics: diag,
                            onPreview: null,
                            ct: ct).ConfigureAwait(false);

                        if (segObs.Succeeded)
                        {
                            observedCell = _poseTracker.Current.NearestCell;
                            double actDCol = segObs.MeasuredDeltaCol ?? (observedCell.Col - segFrom.Col);
                            double actDRow = segObs.MeasuredDeltaRow ?? (observedCell.Row - segFrom.Row);
                            double actDist = double.Hypot(actDCol, actDRow);
                            double actualProj = (actDCol * dCol + actDRow * dRow) / Math.Max(segCells, 1e-6);
                            double remainingToSegEnd = double.Hypot(segTo.Col - observedCell.Col, segTo.Row - observedCell.Row);

                            // LAN Finding #4: if character walked cleanly (>=3.5 cells) in the WRONG direction (>25 deg off),
                            // recalibrate camera yaw basis directly from floating-point displacement instead of patching phantom walls!
                            if (actDist >= 3.5)
                            {
                                double actualBearing = NavigationMath.DeltaCellToWorldYawDeg(actDCol, actDRow);
                                double bearingErr = NavigationMath.WrapDeg180(actualBearing - segYaw);
                                if (Math.Abs(bearingErr) >= 25.0)
                                {
                                    _poseTracker.RecalibrateCameraYawFromMeasuredBearing(segYaw, actualBearing);
                                    _logger.LogWarning(
                                        "[DynamicObstaclePatcher] 检测到相机朝向偏差 {Err:+0.0;-0.0}° (期望 {Exp:F0}° 实测 {Act:F0}°)，已校正镜头至 {Cam:F1}° 并重算路径。",
                                        bearingErr, segYaw, actualBearing, _poseTracker.Current.CameraYawDeg);
                                    cameraRecalibrated = true;
                                }
                            }

                            if (!cameraRecalibrated && segCells >= 1.8 && actualProj < segCells * 0.55 && remainingToSegEnd >= 1.5)
                            {
                                hitObstacle = true;
                                _logger.LogInformation(
                                    "[DynamicObstaclePatcher] M图确认真实撞障: 请求 {Req:F1} 格，实测推进 {Act:F1} 格 (残余 {Rem:F1} 格，光流卡死={FlowStall})",
                                    segCells, actualProj, remainingToSegEnd, moveRes.Stalled);
                            }
                            else if (!cameraRecalibrated && moveRes.Stalled)
                            {
                                _logger.LogInformation(
                                    "[DynamicObstaclePatcher] 光流疑似纹理地砖误判卡死，但 M 图确认已推进 {Act:F1}/{Req:F1} 格，继续前进。",
                                    actualProj, segCells);
                            }
                        }
                        else
                        {
                            // Arrow & nameplate both occluded: treat as physical collision!
                            hitObstacle = true;
                            observedCell = new GridCell(
                                (int)Math.Round(segFrom.Col + (dCol / segCells) * Math.Max(0.5, Math.Min(segCells - 1.0, moveRes.EstimatedDistanceMeters / NavigationMath.MetersPerCell * 0.5))),
                                (int)Math.Round(segFrom.Row + (dRow / segCells) * Math.Max(0.5, Math.Min(segCells - 1.0, moveRes.EstimatedDistanceMeters / NavigationMath.MetersPerCell * 0.5))));
                            _logger.LogInformation(
                                "[DynamicObstaclePatcher] 段末 M 图被遮挡 ({Msg})，触发后退脱困与绕障。",
                                segObs.Message);
                        }
                    }

                    if (cameraRecalibrated)
                    {
                        currentCell = observedCell;
                        walkedTrail.Add(currentCell);
                        realignCount++;
                        needRealignPlan = realignCount < 8;
                        break;
                    }

                    if (hitObstacle)
                    {
                        stalls++;
                        segmentStalled = true;

                        int stepCol = Math.Sign(dCol);
                        int stepRow = Math.Sign(dRow);
                        if (stepCol == 0 && stepRow == 0) stepRow = -1;

                        onPreview?.Invoke(new NavLabPreviewEvent(
                            $"检测到未入缓存阻挡（第 {stalls} 次），正在反向后退脱困并更新动态障碍补丁...",
                            null, null));

                        await ExecuteReverseRetreatAsync(hwnd, segYaw, ReverseRetreatHoldMs, ct).ConfigureAwait(false);

                        var retreatObs = await _poseTracker.ReprobeViaMapAsync(
                            targetPlayerName: targetPlayerName,
                            assumeZeroBodyOffset: false,
                            preserveCameraYaw: true,
                            closeMapAfter: true,
                            diagnostics: diag,
                            onPreview: null,
                            ct: ct).ConfigureAwait(false);

                        if (!retreatObs.Succeeded)
                        {
                            await ExecuteReverseRetreatAsync(hwnd, segYaw, RoofUnstickRetreatHoldMs, ct).ConfigureAwait(false);
                            retreatObs = await _poseTracker.ReprobeViaMapAsync(
                                targetPlayerName: targetPlayerName,
                                assumeZeroBodyOffset: false,
                                preserveCameraYaw: true,
                                closeMapAfter: true,
                                diagnostics: diag,
                                onPreview: null,
                                ct: ct).ConfigureAwait(false);
                        }

                        var retreatCell = retreatObs.Succeeded
                            ? _poseTracker.Current.NearestCell
                            : new GridCell(observedCell.Col - stepCol, observedCell.Row - stepRow);

                        var obstacleCenter = new GridCell(retreatCell.Col + 2 * stepCol, retreatCell.Row + 2 * stepRow);
                        int added = useCacheTopology
                            ? _islandContext!.PatchDynamic3x3(obstacleCenter, [retreatCell, startCell, goalCell], "runtime_flow_stall")
                            : Patch3x3Obstacle(obstacleCenter, freeExclusions: [retreatCell, startCell, goalCell]);
                        newlyPatched += added;

                        currentCell = retreatCell;
                        if (!useCacheTopology) RemoveObstacleCell(currentCell);
                        walkedTrail.Add(currentCell);

                        _logger.LogInformation(
                            "[DynamicObstaclePatcher] 第 {Stalls} 次绕障补丁: retreat=({Rc},{Rr}), patchCenter=({Pc},{Pr}), added={Added}, total={Total}",
                            stalls, retreatCell.Col, retreatCell.Row, obstacleCenter.Col, obstacleCenter.Row, added, RememberedObstacleCount);

                        replans++;
                        if (replans > MaxDetourReplans)
                        {
                            using var limitImg = RenderPreviewForMode(useCacheTopology, startCell, currentCell, goalCell, [], walkedTrail, GetSessionObstaclesSnapshot(),
                                $"达到最大重规划次数 ({MaxDetourReplans} 次)");
                            latestPreviewPath = diag.SaveFrame(limitImg, $"replan{replans}_limit");
                            onPreview?.Invoke(new NavLabPreviewEvent($"动态绕障达到最大重规划次数 ({MaxDetourReplans})。", limitImg.Clone(), null));
                            return Fail($"动态绕障超过最大重规划次数 ({MaxDetourReplans} 次)。",
                                diag.DirectoryPath, stalls, newlyPatched, replans, latestPreviewPath);
                        }
                        break;
                    }

                    currentCell = observedCell;
                    walkedTrail.Add(currentCell);

                    // Only re-plan mid-route if observed position drifted off the planned waypoint by >= 2 cells
                    // (1-cell jitter should NOT trigger choppy stop-and-replan zigzags on clean L-bends).
                    if (segIdx < waypoints.Count - 1 && observedCell.ManhattanDistance(segTo) >= 2 && realignCount < 6)
                    {
                        realignCount++;
                        needRealignPlan = true;
                        break;
                    }
                }

                if (!segmentStalled && !needRealignPlan)
                    break;
            }

            // Final M-map verification & final route overlay render.
            var endObs = await _poseTracker.ReprobeViaMapAsync(
                targetPlayerName: targetPlayerName,
                assumeZeroBodyOffset: false,
                preserveCameraYaw: true,
                closeMapAfter: true,
                diagnostics: diag,
                onPreview: null,
                ct: ct).ConfigureAwait(false);
            if (endObs.Succeeded)
            {
                currentCell = _poseTracker.Current.NearestCell;
                walkedTrail.Add(currentCell);
            }

            var finalObstacles = GetSessionObstaclesSnapshot();
            int totalMemObs = RememberedObstacleCount;
            int owned = HardwareInputSimulator.GetOwnedKeys().Count;
            double goalErrCells = double.Hypot(currentCell.Col - goalCell.Col, currentCell.Row - goalCell.Row);
            bool arrived = endObs.Succeeded && goalErrCells <= 3.0;
            string statusWord = arrived ? "完成" : "未到达目标";
            string modeTag = useCacheTopology ? "缓存拓扑" : "局部网格";
            string summaryMsg =
                $"动态绕障{statusWord}（{modeTag}）：终点残差 {goalErrCells:F1} 格 · 撞障 {stalls} 次 · 重规划 {replans} 次 · " +
                $"新增红障 {newlyPatched} 格（累计记忆 {totalMemObs} 格）· OWNED_KEYS={owned}";

            using (var finalImg = RenderPreviewForMode(useCacheTopology, startCell, currentCell, goalCell, [], walkedTrail, finalObstacles, summaryMsg))
            {
                latestPreviewPath = diag.SaveFrame(finalImg, "final_detour_route");
                onPreview?.Invoke(new NavLabPreviewEvent(summaryMsg, finalImg.Clone(), null));
            }

            diag.SaveJson("dynamic_detour_summary.json", new
            {
                Succeeded = arrived,
                UsedCacheTopology = useCacheTopology,
                EndReprobeSucceeded = endObs.Succeeded,
                StartCell = startCell,
                GoalCell = goalCell,
                FinalCell = currentCell,
                GoalResidualCells = Math.Round(goalErrCells, 2),
                StallsEncountered = stalls,
                ReplansUsed = replans,
                NewlyPatchedCells = newlyPatched,
                TotalRememberedObstacles = totalMemObs,
                RoutePreviewPath = latestPreviewPath,
                OwnedKeysAfterExit = owned
            });

            _logger.LogInformation("[DynamicObstaclePatcher] {Message}", summaryMsg);
            return new DetourWalkResult(
                Succeeded: arrived,
                Aborted: false,
                StallsEncountered: stalls,
                PatchedObstacleCells: newlyPatched,
                TotalRememberedObstacles: totalMemObs,
                ReplansUsed: replans,
                Message: summaryMsg,
                RoutePreviewPath: latestPreviewPath,
                DiagnosticDir: diag.DirectoryPath,
                OwnedKeysCount: owned);
        }
        catch (OperationCanceledException)
        {
            return Fail("动态绕障已取消或触发 F12 急停。", diag.DirectoryPath, stalls, newlyPatched, replans, aborted: true);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    internal int Patch3x3Obstacle(GridCell center, IReadOnlyCollection<GridCell> freeExclusions)
    {
        int added = 0;
        lock (_obstacleGate)
        {
            for (int dr = -1; dr <= 1; dr++)
            {
                for (int dc = -1; dc <= 1; dc++)
                {
                    var c = new GridCell(center.Col + dc, center.Row + dr);
                    if (freeExclusions.Contains(c)) continue;
                    if (_sessionObstacles.Add(c)) added++;
                }
            }
        }
        return added;
    }

    private void RemoveObstacleCell(GridCell cell)
    {
        lock (_obstacleGate)
        {
            _sessionObstacles.Remove(cell);
        }
    }

    internal static IReadOnlyList<GridCell> PlanLocalGridPath(
        GridCell start,
        GridCell goal,
        IReadOnlyCollection<GridCell> blocked)
    {
        if (start == goal) return [start];

        var blockedSet = blocked is HashSet<GridCell> hs ? hs : blocked.ToHashSet();
        int minCol = Math.Min(start.Col, goal.Col) - LocalWindowMarginCells;
        int maxCol = Math.Max(start.Col, goal.Col) + LocalWindowMarginCells;
        int minRow = Math.Min(start.Row, goal.Row) - LocalWindowMarginCells;
        int maxRow = Math.Max(start.Row, goal.Row) + LocalWindowMarginCells;

        if (blockedSet.Count > 0)
        {
            minCol = Math.Min(minCol, blockedSet.Min(b => b.Col) - 4);
            maxCol = Math.Max(maxCol, blockedSet.Max(b => b.Col) + 4);
            minRow = Math.Min(minRow, blockedSet.Min(b => b.Row) - 4);
            maxRow = Math.Max(maxRow, blockedSet.Max(b => b.Row) + 4);
        }

        var gScore = new Dictionary<GridCell, double> { [start] = 0.0 };
        var cameFrom = new Dictionary<GridCell, GridCell>();
        var open = new PriorityQueue<GridCell, double>();
        open.Enqueue(start, start.ManhattanDistance(goal));

        while (open.TryDequeue(out var current, out _))
        {
            if (current == goal)
            {
                var path = new List<GridCell> { current };
                while (cameFrom.TryGetValue(current, out var prev))
                {
                    current = prev;
                    path.Add(current);
                }
                path.Reverse();
                return path;
            }

            double curG = gScore[current];
            foreach (var (dc, dr, stepCost) in AStarNeighbors)
            {
                var next = new GridCell(current.Col + dc, current.Row + dr);
                if (next.Col < minCol || next.Col > maxCol || next.Row < minRow || next.Row > maxRow)
                    continue;
                if (next != goal && blockedSet.Contains(next))
                    continue;

                // Strong 1-cell clearance penalty (1.5) around blocked patches so detours keep >=2-cell berth
                // and never scrape building eaves/doors where M-map arrows get occluded.
                double clearancePenalty = 0.0;
                for (int oy = -1; oy <= 1; oy++)
                {
                    for (int ox = -1; ox <= 1; ox++)
                    {
                        if (ox == 0 && oy == 0) continue;
                        if (blockedSet.Contains(new GridCell(next.Col + ox, next.Row + oy)))
                        {
                            clearancePenalty = 1.5;
                            break;
                        }
                    }
                    if (clearancePenalty > 0) break;
                }

                double nextG = curG + stepCost + clearancePenalty;
                if (!gScore.TryGetValue(next, out double oldG) || nextG < oldG - 1e-6)
                {
                    gScore[next] = nextG;
                    cameFrom[next] = current;
                    open.Enqueue(next, nextG + next.ManhattanDistance(goal));
                }
            }
        }

        return Array.Empty<GridCell>();
    }

    internal static IReadOnlyList<GridCell> CompressCollinearWaypoints(IReadOnlyList<GridCell> cells)
    {
        if (cells.Count <= 2) return cells;
        var result = new List<GridCell> { cells[0] };
        int prevDc = cells[1].Col - cells[0].Col;
        int prevDr = cells[1].Row - cells[0].Row;

        for (int i = 2; i < cells.Count; i++)
        {
            int dc = cells[i].Col - cells[i - 1].Col;
            int dr = cells[i].Row - cells[i - 1].Row;
            if (dc != prevDc || dr != prevDr)
            {
                result.Add(cells[i - 1]);
                prevDc = dc;
                prevDr = dr;
            }
        }
        result.Add(cells[^1]);
        return result;
    }

    private Mat RenderPreviewForMode(
        bool useCacheTopology,
        GridCell start,
        GridCell current,
        GridCell goal,
        IReadOnlyList<GridCell> plannedPath,
        IReadOnlyList<GridCell> walkedTrail,
        IReadOnlyCollection<GridCell> obstacles,
        string caption)
    {
        if (useCacheTopology && _islandContext is not null)
        {
            var cacheImg = _islandContext.RenderCacheLocalPreview(start, current, goal, plannedPath, walkedTrail, caption);
            if (cacheImg is not null) return cacheImg;
        }
        return RenderDetourPreview(start, current, goal, plannedPath, walkedTrail, obstacles, caption);
    }

    private static Mat RenderDetourPreview(
        GridCell start,
        GridCell current,
        GridCell goal,
        IReadOnlyList<GridCell> plannedPath,
        IReadOnlyList<GridCell> walkedTrail,
        IReadOnlyCollection<GridCell> obstacles,
        string caption)
    {
        var allPoints = new List<GridCell> { start, current, goal };
        allPoints.AddRange(plannedPath);
        allPoints.AddRange(walkedTrail);
        allPoints.AddRange(obstacles);

        int minCol = allPoints.Min(p => p.Col) - 5;
        int maxCol = allPoints.Max(p => p.Col) + 5;
        int minRow = allPoints.Min(p => p.Row) - 5;
        int maxRow = allPoints.Max(p => p.Row) + 5;

        int cols = Math.Max(16, maxCol - minCol + 1);
        int rows = Math.Max(12, maxRow - minRow + 1);
        int cellPx = Math.Clamp(Math.Min(720 / cols, 460 / rows), 14, 34);
        int headerH = 54;
        int imgW = Math.Max(700, cols * cellPx);
        int imgH = headerH + rows * cellPx;

        var img = new Mat(imgH, imgW, MatType.CV_8UC3, new Scalar(28, 32, 30));
        int xPad = (imgW - cols * cellPx) / 2;

        Point Center(GridCell c) => new(
            xPad + (c.Col - minCol) * cellPx + cellPx / 2,
            headerH + (c.Row - minRow) * cellPx + cellPx / 2);

        // Grid cells
        for (int r = 0; r <= rows; r++)
        {
            int y = headerH + r * cellPx;
            Cv2.Line(img, new Point(xPad, y), new Point(xPad + cols * cellPx, y), new Scalar(48, 56, 52), 1);
        }
        for (int c = 0; c <= cols; c++)
        {
            int x = xPad + c * cellPx;
            Cv2.Line(img, new Point(x, headerH), new Point(x, headerH + rows * cellPx), new Scalar(48, 56, 52), 1);
        }

        // Red temporary obstacles
        foreach (var obs in obstacles)
        {
            int x = xPad + (obs.Col - minCol) * cellPx + 1;
            int y = headerH + (obs.Row - minRow) * cellPx + 1;
            Cv2.Rectangle(img, new Rect(x, y, Math.Max(2, cellPx - 2), Math.Max(2, cellPx - 2)), new Scalar(48, 52, 238), -1);
        }

        // Walked trail (soft white-gray)
        for (int i = 1; i < walkedTrail.Count; i++)
        {
            Cv2.Line(img, Center(walkedTrail[i - 1]), Center(walkedTrail[i]), new Scalar(190, 200, 205), 2, LineTypes.AntiAlias);
        }

        // Planned detour A* path (bright cyan-magenta)
        for (int i = 1; i < plannedPath.Count; i++)
        {
            Cv2.Line(img, Center(plannedPath[i - 1]), Center(plannedPath[i]), new Scalar(240, 220, 40), 3, LineTypes.AntiAlias);
        }

        // Start (green), Current (white), Goal (gold)
        Cv2.Circle(img, Center(start), Math.Max(5, cellPx / 3), new Scalar(90, 215, 110), -1, LineTypes.AntiAlias);
        Cv2.Circle(img, Center(goal), Math.Max(6, cellPx / 3 + 1), new Scalar(40, 205, 250), 2, LineTypes.AntiAlias);
        Cv2.Circle(img, Center(current), Math.Max(4, cellPx / 4), new Scalar(250, 250, 250), -1, LineTypes.AntiAlias);

        Cv2.Rectangle(img, new Rect(0, 0, imgW, headerH), new Scalar(20, 23, 22), -1);
        Cv2.PutText(img,
            $"Dynamic Detour A* | Start({start.Col},{start.Row}) -> Goal({goal.Col},{goal.Row}) | Obstacles: {obstacles.Count}",
            new Point(12, 22), HersheyFonts.HersheySimplex, 0.50, new Scalar(238, 242, 245), 1, LineTypes.AntiAlias);
        Cv2.PutText(img,
            "Legend: [Green]=Start  [White]=Current/Walked  [Gold Ring]=Goal  [Red]=Patched 3x3 Obstacle  [Cyan]=Planned Detour",
            new Point(12, 43), HersheyFonts.HersheySimplex, 0.40, new Scalar(175, 190, 198), 1, LineTypes.AntiAlias);

        return img;
    }

    private async Task ExecuteReverseRetreatAsync(IntPtr hwnd, double blockedForwardYawDeg, int holdMs, CancellationToken ct)
    {
        if (!await _poseTracker.EnsureWorldScreenAsync(hwnd, ct).ConfigureAwait(false))
            return;

        double camYaw = _poseTracker.Current.CameraYawDeg;
        double reverseYaw = NavigationMath.NormalizeDeg360(blockedForwardYawDeg + 180.0);
        double relReverseDeg = NavigationMath.WrapDeg180(reverseYaw - camYaw);
        var (revKeys, exactOffset) = VectorMoveModulator.Quantize8Way(relReverseDeg);

        var held = new List<string>(2);
        try
        {
            foreach (string k in revKeys)
            {
                if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, k))
                    return;
                held.Add(k);
            }
            await DelayGuardedAsync(holdMs, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (string k in held)
                AutomationInputHelper.KeyUpSafe(_inputOwner, k);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }

        double estMeters = NavigationMath.MetersPerCell * Math.Max(0.8, holdMs / 240.0);
        _poseTracker.PredictAfterMove(reverseYaw, estMeters, exactOffset);
        await DelayGuardedAsync(120, ct).ConfigureAwait(false);
    }

    private async Task TapKeySafeAsync(string key, int holdMs, CancellationToken ct)
    {
        CheckAbort(ct);
        if (!AutomationInputHelper.TryKeyDown(_processDetector, _inputOwner, key))
            return;
        try
        {
            await DelayGuardedAsync(holdMs, ct).ConfigureAwait(false);
        }
        finally
        {
            AutomationInputHelper.KeyUpSafe(_inputOwner, key);
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
        await DelayGuardedAsync(80, ct).ConfigureAwait(false);
    }

    private async Task DelayGuardedAsync(int totalMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < totalMs)
        {
            CheckAbort(ct);
            int step = (int)Math.Min(40, Math.Max(1, totalMs - sw.ElapsedMilliseconds));
            await Task.Delay(step, ct).ConfigureAwait(false);
        }
    }

    private bool EnsureGameForeground(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed())
            return false;

        if (!_processDetector.IsGameForeground())
        {
            _processDetector.ActivateGameWindow();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1200)
            {
                if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed())
                    return false;
                if (_processDetector.IsGameForeground())
                {
                    Thread.Sleep(160);
                    return true;
                }
                Thread.Sleep(40);
            }
            return _processDetector.IsGameForeground();
        }
        return true;
    }

    private void CheckAbort(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (AutomationFrameHelper.IsF12Pressed())
            throw new OperationCanceledException("F12 急停触发。");
        if (!_processDetector.IsGameForeground())
            throw new OperationCanceledException("游戏窗口失去焦点。");
    }

    private DetourWalkResult Fail(
        string message,
        string? diagDir = null,
        int stalls = 0,
        int patched = 0,
        int replans = 0,
        string? previewPath = null,
        bool aborted = false) => new(
        Succeeded: false,
        Aborted: aborted,
        StallsEncountered: stalls,
        PatchedObstacleCells: patched,
        TotalRememberedObstacles: RememberedObstacleCount,
        ReplansUsed: replans,
        Message: message,
        RoutePreviewPath: previewPath,
        DiagnosticDir: diagDir,
        OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
}
