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
/// L2 dry-run coastal patrol executor (Phase 3):
/// - Automatically plans a cross-island closed loop of dry beach stops
///   with zero hardcoded coordinates and strict wooden dock exclusion (CoastGeometry.DockMask).
/// - Supports start_on_dock one-way centerline departure off the pier ramp without ever re-entering DockMask.
/// - Walks smooth LOS beach chords with low-frequency M-map reprobing, textured-sand stall verification,
///   runtime dynamic obstacle patching for uncached beach furniture, dry-margin pullback before sea-facing,
///   and 3D world-frame verification at every stop.
/// </summary>
public sealed class CoastalPatrolExecutor
{
    private const int MaxReplansPerStop = 5;
    private const int ReverseRetreatHoldMs = 340;
    private const int WaterlinePullbackHoldMs = 270;
    private const int StopFacingPulseMs = 55;
    private const int DryRunDwellMs = 450;
    public const double ArrivalToleranceCells = 2.8;
    internal double WaterFacingYawDeg { get; private set; }
    public const double ReprobeDistanceMeters = 20.0;
    public const double ReprobeUncertaintyCells = 3.5;
    private const double MinDrySeaMarginMeters = WaterlinePatrolPlanner.MinSeaMarginM;

    private readonly GameProcessDetector _processDetector;
    private readonly InputOwner _inputOwner;
    private readonly PoseTracker _poseTracker;
    private readonly CameraServo _cameraServo;
    private readonly VectorMover _vectorMover;
    private readonly StepJumpExecutor _stepJumpExecutor;
    private readonly IslandNavigationContext _islandContext;
    private readonly ILogger _logger;

    public CoastalPatrolExecutor(
        GameProcessDetector processDetector,
        InputOwner inputOwner,
        PoseTracker poseTracker,
        CameraServo cameraServo,
        VectorMover vectorMover,
        StepJumpExecutor stepJumpExecutor,
        IslandNavigationContext islandContext,
        ILogger logger)
    {
        _processDetector = processDetector ?? throw new ArgumentNullException(nameof(processDetector));
        _inputOwner = inputOwner ?? throw new ArgumentNullException(nameof(inputOwner));
        _poseTracker = poseTracker ?? throw new ArgumentNullException(nameof(poseTracker));
        _cameraServo = cameraServo ?? throw new ArgumentNullException(nameof(cameraServo));
        _vectorMover = vectorMover ?? throw new ArgumentNullException(nameof(vectorMover));
        _stepJumpExecutor = stepJumpExecutor ?? throw new ArgumentNullException(nameof(stepJumpExecutor));
        _islandContext = islandContext ?? throw new ArgumentNullException(nameof(islandContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Pure read-only offline/cache coastal route preview (zero game input).
    /// Renders the full-island coastal loop, numbered stops, sea-facing arrows, and red DockMask overlay.
    /// </summary>
    public CoastalPatrolResult PreviewRoute(
        int totalStops = 28,
        bool clockwise = false,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default)
    {
        var diag = NavDiagnosticSession.Create("coast_preview");
        if (!_islandContext.EnsureLoaded() || _islandContext.Map is not { } map)
            return Fail("未加载本地只读岛屿缓存，无法生成环岛海岸预览。", diag.DirectoryPath);

        GridCell? anchoredOrigin = _poseTracker.Current.IsCacheRegistered
            ? _poseTracker.Current.NearestCell
            : null;

        int clampedStops = Math.Clamp(totalStops, 4, 48);
        var plan = _islandContext.PlanCoastalPatrol(anchoredOrigin, clampedStops, clockwise, ct);
        if (plan is null || plan.Stops.Count == 0)
            return Fail("未在当前岛屿缓存中识别到可达的外海沙滩停靠点。", diag.DirectoryPath);

        int dockCells = map.Coast?.DockMask.Count ?? 0;
        int dockOverlap = plan.Legs.SelectMany(l => l.Cells).Count(c => map.Coast is not null && map.Coast.DockMask.Contains(c));
        int totalEdges = plan.Legs.Sum(l => l.Edges.Count);
        double minWaterM = plan.Stops.Min(s => s.WaterlineMeters);
        double maxWaterM = plan.Stops.Max(s => s.WaterlineMeters);

        string msg =
            $"环岛海岸路线预览：共 {plan.Stops.Count} 个贴岸点（水距 {minWaterM:F2}-{maxWaterM:F2}m）· " +
            $"总路程 {totalEdges} 格（{(plan.ClosedLoop ? "完整闭环" : "开放段")}）· " +
            $"屏蔽码头 {dockCells} 格（重叠 {dockOverlap} 格）· 起点({plan.LoopEntryCell.Col},{plan.LoopEntryCell.Row})";

        string? previewPath;
        using (var img = CoastalPatrolRenderer.Render(map, plan, _islandContext.DynamicObstacles, anchoredOrigin))
        {
            previewPath = diag.SaveFrame(img, "coastal_patrol_preview");
            onPreview?.Invoke(new NavLabPreviewEvent(msg, img.Clone(), null));
        }

        diag.SaveJson("coastal_patrol_plan.json", new
        {
            Origin = plan.Origin,
            LoopEntryCell = plan.LoopEntryCell,
            plan.StartedOnDock,
            DockExitSteps = plan.DockExitPath.Count,
            StopCount = plan.Stops.Count,
            plan.ClosedLoop,
            TotalLoopEdges = totalEdges,
            DockMaskCells = dockCells,
            DockOverlapCells = dockOverlap,
            MinWaterlineM = Math.Round(minWaterM, 3),
            MaxWaterlineM = Math.Round(maxWaterM, 3),
            Stops = plan.Stops.Select((s, idx) => new
            {
                Index = idx + 1,
                s.Cell.Col,
                s.Cell.Row,
                SeaFacingYawDeg = Math.Round(s.WaterFacingYawDeg, 1),
                WaterlineMeters = Math.Round(s.WaterlineMeters, 2)
            }).ToArray()
        });

        _logger.LogInformation("[CoastalPatrol] {Message}", msg);
        return new CoastalPatrolResult(
            Succeeded: true,
            Aborted: false,
            PlannedTotalStops: plan.Stops.Count,
            RequestedVisitStops: 0,
            VisitedStops: 0,
            SkippedStops: 0,
            TotalMapOpens: 0,
            TotalStalls: 0,
            NewlyPatchedObstacles: 0,
            ReturnedToStart: false,
            Message: msg,
            RoutePreviewPath: previewPath,
            DiagnosticDir: diag.DirectoryPath,
            OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
    }

    /// <summary>
    /// Executes live dry-run coastal patrol around the island beaches.
    /// Set maxStopsToVisit = 0 to run the entire closed loop back to LoopEntryCell.
    /// </summary>
    public async Task<CoastalPatrolResult> RunDryRunPatrolAsync(
        int totalLoopStops = 28,
        int maxStopsToVisit = 6,
        LabMoveMode mode = LabMoveMode.Walk,
        bool clockwise = false,
        string? targetPlayerName = null,
        Action<NavLabPreviewEvent>? onPreview = null,
        CancellationToken ct = default,
        Func<CancellationToken, Task>? onArrival = null,
        CoastalPatrolExecutionOptions? executionOptions = null)
    {
        if (executionOptions is not null)
        {
            totalLoopStops = executionOptions.TotalLoopStops;
            maxStopsToVisit = executionOptions.MaxStopsToVisit;
            mode = executionOptions.MoveMode;
            clockwise = executionOptions.Clockwise;
            targetPlayerName ??= executionOptions.TargetPlayerName;
            onPreview ??= executionOptions.OnPreview;
        }
        bool requireStopFacing = executionOptions?.RequireStopFacing ?? true;
        bool verifyDryBankOnArrival = executionOptions?.VerifyDryBankOnArrival ?? true;
        int stopDwellMs = Math.Clamp(executionOptions?.StopDwellMs ?? DryRunDwellMs, 0, 5000);

        IntPtr hwnd = _processDetector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero)
            return Fail("未检测到《星布谷地》游戏窗口。");
        if (!EnsureGameForeground(ct))
            return Fail("无法将《星布谷地》切换至前台或已触发急停。");

        var diag = NavDiagnosticSession.Create("coast_patrol_dryrun");
        var stopRecords = new List<CoastalStopTelemetry>();
        var walkedTrail = new List<GridCell>();
        int totalMapOpens = 0;
        int totalStalls = 0;
        int newlyPatched = 0;
        int visitedStops = 0;
        int skippedStops = 0;
        int plannedTotal = 0;
        int requestedVisits = 0;
        bool returnedToStart = false;
        string? latestPreviewPath = null;

        try
        {
            if (!_islandContext.EnsureLoaded() || _islandContext.Map is not { } map)
                return Fail("未加载本地只读岛屿缓存，无法执行环岛海岸巡视。", diag.DirectoryPath);
            if (!_islandContext.HasAtlas)
                return Fail("缺少 1:1 对齐底图 live_stitched_square.png，请先完成地图扫描再执行环岛巡视。", diag.DirectoryPath);

            if (!await RunNonWalkAsync(executionOptions, ct,
                () => _poseTracker.EnsureWorldScreenAsync(hwnd, ct)).ConfigureAwait(false))
                return Fail("当前仍停留在 M 大地图界面且未能关闭回到 3D 世界。", diag.DirectoryPath);

            // Check network spinner before sending any movement.
            using (var preWorld = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
            {
                if (preWorld is not null && !preWorld.Empty() &&
                    (FeasibilityEvidence.HasLoadingSpinner(preWorld) || FeasibilityEvidence.HasBlockingDialog(preWorld)))
                {
                    return Fail("检测到网络加载/重连弹窗，已安全中止环岛巡视。", diag.DirectoryPath, aborted: true);
                }
            }

            // 1. Lock top-down pitch once if not yet locked (SDD §2 [流程 C]).
            if (!_poseTracker.Current.IsPitchLocked)
            {
                onPreview?.Invoke(new NavLabPreviewEvent("环岛准备：正在压低视角至最俯视...", null, null));
                var pitchRes = await RunNonWalkAsync(executionOptions, ct,
                    () => _cameraServo.LockTopDownPitchAsync(onPreview: null, ct: ct)).ConfigureAwait(false);
                if (!pitchRes.Succeeded)
                    return Fail($"最俯视锁角失败：{pitchRes.Message}", diag.DirectoryPath);
            }

            // 2. Anchor start pose & exact cache (Col, Row) on M-map.
            bool stale = !_poseTracker.IsPoseFresh(TimeSpan.FromSeconds(3));
            onPreview?.Invoke(new NavLabPreviewEvent("环岛准备：正在通过 M 图校准当前缓存坐标与镜头朝向...", null, null));
            int opensBefore = _poseTracker.TotalMapOpens;
            var startObs = await RunNonWalkAsync(executionOptions, ct, async () =>
            {
                if (stale)
                    await TapKeySafeAsync("W", 110, ct).ConfigureAwait(false);
                return await _poseTracker.AnchorPatrolAsync(stale, targetPlayerName, diag, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
            totalMapOpens += _poseTracker.TotalMapOpens - opensBefore;

            if (!startObs.Succeeded || startObs.RegisteredCacheCell is null)
                return Fail($"起点 M 图缓存配准失败：{startObs.Message}", diag.DirectoryPath);

            var startCell = _poseTracker.Current.NearestCell;
            walkedTrail.Add(startCell);

            // 3. Plan universal closed-loop coastal patrol from current island cache cell.
            int clampedTotal = Math.Clamp(totalLoopStops, 4, 48);
            var plan = _islandContext.PlanCoastalPatrol(startCell, clampedTotal, clockwise, ct);
            if (plan is null || plan.Stops.Count == 0)
                return Fail("当前位置未规划出可达的海岸巡视停靠点。", diag.DirectoryPath);

            plannedTotal = plan.Stops.Count;
            bool runFullLoop = maxStopsToVisit <= 0 || maxStopsToVisit >= plannedTotal;
            requestedVisits = runFullLoop ? plannedTotal : Math.Clamp(maxStopsToVisit, 1, plannedTotal);

            string initMsg =
                $"环岛海岸路线就绪：共 {plannedTotal} 点，本次计划巡视 {requestedVisits} 点" +
                (runFullLoop ? "（完整闭环）" : "") +
                $" · 码头禁区 {map.Coast?.DockMask.Count ?? 0} 格" +
                (plan.StartedOnDock ? " · 检测到位于码头，先单向离港" : "");

            string asciiSub = $"Plan Ready | Start({startCell.Col},{startCell.Row}) | Run {requestedVisits}/{plannedTotal} stops | DockMask={map.Coast?.DockMask.Count ?? 0}";
            using (var planImg = CoastalPatrolRenderer.Render(
                map, plan, _islandContext.DynamicObstacles, startCell, walkedTrail, 0, 0, asciiSub))
            {
                latestPreviewPath = diag.SaveFrame(planImg, "plan_overview");
                onPreview?.Invoke(new NavLabPreviewEvent(initMsg, planImg.Clone(), null));
            }

            var currentCell = startCell;

            // 4. Optional start_on_dock one-way centerline departure (SDD §6.3 & §7 Phase 4).
            if (plan.StartedOnDock && plan.DockExitPath.Count >= 2)
            {
                onPreview?.Invoke(new NavLabPreviewEvent("检测到起点位于木码头，沿码头中线单向直退离港中...", null, null));
                var dockWaypoints = DynamicObstaclePatcher.CompressCollinearWaypoints(plan.DockExitPath);
                for (int wi = 1; wi < dockWaypoints.Count; wi++)
                {
                    CheckAbort(ct);
                    var from = currentCell;
                    var to = dockWaypoints[wi];
                    double segCells = double.Hypot(to.Col - from.Col, to.Row - from.Row);
                    if (segCells < 0.35) continue;
                    double yaw = NavigationMath.DeltaCellToWorldYawDeg(to.Col - from.Col, to.Row - from.Row);
                    var mv = await _vectorMover.WalkAlongWorldYawAsync(
                        yaw, segCells * NavigationMath.MetersPerCell, LabMoveMode.Walk,
                        enableLowFreqReprobe: false, verifyEndpointWithMap: false,
                        targetPlayerName: targetPlayerName, onPreview: null, ct: ct).ConfigureAwait(false);
                    if (mv.Aborted)
                        return Fail($"离港途中中断：{mv.Message}", diag.DirectoryPath, plannedTotal, requestedVisits, visitedStops, skippedStops, totalMapOpens, totalStalls, newlyPatched, aborted: true);
                    currentCell = to;
                    walkedTrail.Add(currentCell);
                }

                var exitObs = await RunNonWalkAsync(executionOptions, ct, () => _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName, assumeZeroBodyOffset: false, preserveCameraYaw: true,
                    closeMapAfter: true, diagnostics: diag, onPreview: null, ct: ct)).ConfigureAwait(false);
                totalMapOpens++;
                if (exitObs.Succeeded && _poseTracker.Current.IsCacheRegistered)
                {
                    currentCell = _poseTracker.Current.NearestCell;
                    walkedTrail.Add(currentCell);
                }
            }

            // 5. Execute coastal stop sequence (dry-run: walk -> verify arrival -> keep dry -> face sea -> dwell).
            bool prevStopReached = true;
            var recentContacts = new List<GridCell>();
            for (int stopIdx = 0; stopIdx < requestedVisits; stopIdx++)
            {
                CheckAbort(ct);
                var stop = plan.Stops[stopIdx];
                var stopSw = Stopwatch.StartNew();
                int stopMapOpens = 0;
                int stopStalls = 0;

                onPreview?.Invoke(new NavLabPreviewEvent(
                    $"环岛巡视 [{stopIdx + 1}/{requestedVisits}]：前往海岸点 ({stop.Cell.Col},{stop.Cell.Row}) " +
                    $"面海 {NavigationMath.FormatCompassLabel(stop.WaterFacingYawDeg)}...",
                    null, null));

                bool verifyBankForObserver = onArrival is not null && verifyDryBankOnArrival;
                var legOutcome = await NavigateToCellAsync(
                    hwnd, currentCell, stop.Cell, mode, targetPlayerName, diag, walkedTrail, ct,
                    arrivalToleranceCells: verifyBankForObserver ? 1.0 : ArrivalToleranceCells,
                    requireVerifiedArrival: verifyBankForObserver || !prevStopReached,
                    executionOptions: executionOptions, coastalGoal: true, recentContacts: recentContacts).ConfigureAwait(false);
                prevStopReached = legOutcome.Reached;
                stopMapOpens += legOutcome.MapOpens;
                stopStalls += legOutcome.Stalls;
                totalMapOpens += legOutcome.MapOpens;
                totalStalls += legOutcome.Stalls;
                newlyPatched += legOutcome.NewlyPatched;
                currentCell = legOutcome.FinalCell;

                if (legOutcome.Aborted)
                {
                    return SaveAndFail(diag, map, plan, walkedTrail, stopRecords, currentCell,
                        $"环岛巡视在第 {stopIdx + 1} 点中断：{legOutcome.Note}",
                        plannedTotal, requestedVisits, visitedStops, skippedStops, totalMapOpens, totalStalls, newlyPatched, aborted: true);
                }

                if (!legOutcome.Reached)
                {
                    skippedStops++;
                    stopRecords.Add(new CoastalStopTelemetry(
                        stopIdx + 1, stop.Cell, currentCell,
                        Math.Round(double.Hypot(currentCell.Col - stop.Cell.Col, currentCell.Row - stop.Cell.Row), 2),
                        Math.Round(stop.WaterFacingYawDeg, 1), Math.Round(stop.WaterlineMeters, 2),
                        Reached: false, Skipped: true, stopMapOpens, stopStalls,
                        Math.Round(stopSw.Elapsed.TotalSeconds, 2), null, legOutcome.Note));
                    _logger.LogWarning("[CoastalPatrol] 跳过被阻挡停靠点 #{Idx} ({Col},{Row}): {Note}",
                        stopIdx + 1, stop.Cell.Col, stop.Cell.Row, legOutcome.Note);
                    continue;
                }

                double SeaMargin() => WaterlinePatrolPlanner.OceanMargin(map, _poseTracker.Current.GridCol, _poseTracker.Current.GridRow);
                bool didPullback = false;
                double seaDistM = SeaMargin();
                for (int pullback = 0; seaDistM < MinDrySeaMarginMeters && pullback < 4; pullback++)
                {
                    didPullback = true;
                    double inlandYaw = NavigationMath.NormalizeDeg360(stop.WaterFacingYawDeg + 180.0);
                    await StepAlongWorldYawAsync(hwnd, inlandYaw, WaterlinePullbackHoldMs, ct).ConfigureAwait(false);
                    currentCell = _poseTracker.Current.NearestCell;
                    walkedTrail.Add(currentCell);
                    seaDistM = SeaMargin();
                    _logger.LogInformation("[CoastalPatrol] 第 {Idx} 点向内回退后距水线 {Dist:F2}m。", stopIdx + 1, seaDistM);
                }
                if (seaDistM < MinDrySeaMarginMeters || map.Coast?.DockMask.Contains(currentCell) == true)
                    return SaveAndFail(diag, map, plan, walkedTrail, stopRecords, currentCell,
                        "未能确认干燥岸边安全距离，停止巡视。", plannedTotal, requestedVisits, visitedStops, skippedStops,
                        totalMapOpens, totalStalls, newlyPatched, aborted: true);

                bool DryBank() => SeaMargin() is >= MinDrySeaMarginMeters and < double.PositiveInfinity && map.Topology.IsWalkable(_poseTracker.Current.NearestCell) &&
                    map.Coast?.DockMask.Contains(_poseTracker.Current.NearestCell) != true;
                async Task MeasureBankAsync()
                {
                    int before = _poseTracker.TotalMapOpens;
                    await RunNonWalkAsync(executionOptions, ct, () => _cameraServo.FaceBankAsync(stop.WaterFacingYawDeg, DryBank, SeaMargin,
                        diag, ct, targetPlayerName)).ConfigureAwait(false);
                    int opens = _poseTracker.TotalMapOpens - before;
                    stopMapOpens += opens;
                    totalMapOpens += opens;
                    currentCell = _poseTracker.Current.NearestCell;
                }
                CameraOperationResult? faceRes = null;
                if (requireStopFacing && verifyBankForObserver)
                {
                    if (!DryBank()) throw new InvalidOperationException("转向前未能确认岸边站位安全。");
                    await MeasureBankAsync().ConfigureAwait(false);
                }
                else if (requireStopFacing)
                {
                    faceRes = await RunNonWalkAsync(executionOptions, ct, () => _vectorMover.FaceWorldYawAsync(
                        targetWorldYawDeg: stop.WaterFacingYawDeg,
                        pulseMs: StopFacingPulseMs,
                        verifyWithMap: false,
                        targetPlayerName: targetPlayerName,
                        onPreview: null,
                        ct: ct,
                        allowCameraMicroNudge: false)).ConfigureAwait(false);
                }

                if (stopDwellMs > 0)
                    await DelayGuardedAsync(stopDwellMs, ct).ConfigureAwait(false);

                string? worldFramePath = null;
                using (var stopWorld = AutomationFrameHelper.CaptureClientFrame(hwnd, out _))
                {
                    worldFramePath = diag.SaveFrame(stopWorld, $"stop_{stopIdx + 1:00}_facing_sea");
                }

                visitedStops++;
                double arrivalErr = double.Hypot(currentCell.Col - stop.Cell.Col, currentCell.Row - stop.Cell.Row);
                stopRecords.Add(new CoastalStopTelemetry(
                    stopIdx + 1, stop.Cell, currentCell, Math.Round(arrivalErr, 2),
                    Math.Round(stop.WaterFacingYawDeg, 1), Math.Round(stop.WaterlineMeters, 2),
                    Reached: true, Skipped: false, stopMapOpens, stopStalls,
                    Math.Round(stopSw.Elapsed.TotalSeconds, 2), worldFramePath,
                    faceRes is { Succeeded: false } ? faceRes.Message : "OK"));

                string progressMsg =
                    $"环岛巡视进度 {visitedStops}/{requestedVisits}：已到点 #{stopIdx + 1} ({currentCell.Col},{currentCell.Row}，" +
                    $"误差 {arrivalErr:F1} 格) 并面海 {NavigationMath.FormatCompassLabel(stop.WaterFacingYawDeg)}";
                string progressAscii = $"Progress {visitedStops}/{requestedVisits} | Stop #{stopIdx + 1} ({currentCell.Col},{currentCell.Row}) err={arrivalErr:F1}c | SeaYaw={stop.WaterFacingYawDeg:F0}deg";
                using (var progImg = CoastalPatrolRenderer.Render(
                    map, plan, _islandContext.DynamicObstacles, currentCell, walkedTrail,
                    completedStopCount: stopIdx + 1,
                    activeStopIndex: stopIdx + 1 < requestedVisits ? stopIdx + 1 : null,
                    subtitleOverride: progressAscii))
                {
                    latestPreviewPath = diag.SaveFrame(progImg, $"progress_stop_{stopIdx + 1:00}");
                    onPreview?.Invoke(new NavLabPreviewEvent(progressMsg, progImg.Clone(), null));
                }
                if (onArrival is not null)
                {
                    if (verifyDryBankOnArrival)
                    {
                        // FaceBankAsync has already measured the position after its last pulse.
                        bool needPostFaceVerify = !requireStopFacing && (didPullback ||
                            !_poseTracker.Current.IsCacheRegistered ||
                            _poseTracker.Current.DistanceSinceLastReprobeM >= 0.05);
                        if (needPostFaceVerify)
                        {
                            var arrival = await RunNonWalkAsync(executionOptions, ct, () => _poseTracker.ReprobeViaMapAsync(
                                targetPlayerName, preserveCameraYaw: true, diagnostics: diag, ct: ct)).ConfigureAwait(false);
                            stopMapOpens++;
                            totalMapOpens++;
                            if (!arrival.Succeeded || arrival.RegisteredCacheCell is null)
                                throw new InvalidOperationException("无法确认已到达海岸停靠点。");
                        }

                        currentCell = _poseTracker.Current.NearestCell;
                        double postFaceSeaM = SeaMargin();
                        for (int adjust = 0; postFaceSeaM < MinDrySeaMarginMeters && adjust < 3; adjust++)
                        {
                            double inlandYaw = NavigationMath.NormalizeDeg360(stop.WaterFacingYawDeg + 180.0);
                            int pullbackMs = WaterlinePullbackHoldMs + adjust * 35;
                            await StepAlongWorldYawAsync(hwnd, inlandYaw, pullbackMs, ct).ConfigureAwait(false);
                            // Pullback changes body direction only. Avoid another forward pulse on a narrow rim.
                            if (requireStopFacing && DryBank() && Math.Abs(NavigationMath.WrapDeg180(
                                stop.WaterFacingYawDeg - _poseTracker.Current.CameraYawDeg)) > CameraServo.BankTrimLimitDeg)
                            {
                                await MeasureBankAsync().ConfigureAwait(false);
                            }
                            else
                            {
                                var arrival = await RunNonWalkAsync(executionOptions, ct, () => _poseTracker.ReprobeViaMapAsync(
                                    targetPlayerName, preserveCameraYaw: true, diagnostics: diag, ct: ct)).ConfigureAwait(false);
                                stopMapOpens++;
                                totalMapOpens++;
                                if (!arrival.Succeeded || arrival.RegisteredCacheCell is null)
                                    throw new InvalidOperationException("后退后无法确认已到达海岸停靠点。");
                                currentCell = _poseTracker.Current.NearestCell;
                            }
                            postFaceSeaM = SeaMargin();
                            _logger.LogInformation("[CoastalPatrol] 第 {Idx} 点面海后回退尝试 #{Attempt} ({HoldMs}ms) -> ({Col},{Row}) 距水线 {Dist:F2}m。",
                                stopIdx + 1, adjust + 1, pullbackMs, currentCell.Col, currentCell.Row, postFaceSeaM);
                        }

                        double postDist = double.Hypot(_poseTracker.Current.GridCol - stop.Cell.Col, _poseTracker.Current.GridRow - stop.Cell.Row);
                        if (postFaceSeaM > WaterlinePatrolPlanner.MaxSeaMarginM && postDist is > 0 and <= 2.5 && DryBank())
                        {
                            var stand = _poseTracker.Current;
                            double yaw = WaterlinePatrolPlanner.Yaw(stop.Cell.Col - stand.GridCol, stop.Cell.Row - stand.GridRow);
                            double meters = Math.Min(.55, Math.Min(postFaceSeaM - 1.15, postDist * map.Topology.Scope.Grid.MetersPerCell));
                            if (Math.Abs(NavigationMath.WrapDeg180(yaw - stop.WaterFacingYawDeg)) <= 45 &&
                                CanApproachBank(map, _islandContext.DynamicObstacles, stand.GridCol, stand.GridRow, yaw, meters))
                            {
                                _logger.LogInformation("[CoastalPatrol] Correcting inland drift {Distance:F2}m with one {Step:F2}m approach.", postFaceSeaM, meters);
                                var nudge = await _vectorMover.WalkAlongWorldYawAsync(yaw, meters, enableLowFreqReprobe: false,
                                    verifyEndpointWithMap: false, ct: ct).ConfigureAwait(false);
                                if (!nudge.Succeeded || nudge.Aborted) throw new InvalidOperationException(nudge.Message);
                                var arrival = await RunNonWalkAsync(executionOptions, ct, () => _poseTracker.ReprobeViaMapAsync(
                                    targetPlayerName, preserveCameraYaw: true, diagnostics: diag, ct: ct)).ConfigureAwait(false);
                                stopMapOpens++;
                                totalMapOpens++;
                                if (!arrival.Succeeded || arrival.RegisteredCacheCell is null || !DryBank())
                                    throw new InvalidOperationException("靠岸后无法确认陆地站位。");
                                currentCell = _poseTracker.Current.NearestCell;
                                postFaceSeaM = SeaMargin();
                                postDist = double.Hypot(_poseTracker.Current.GridCol - stop.Cell.Col, _poseTracker.Current.GridRow - stop.Cell.Row);
                            }
                        }
                        if (!double.IsFinite(postFaceSeaM) || !double.IsFinite(postDist))
                            throw new InvalidOperationException("缺少海岸定位数据。");
                        stopRecords[^1] = stopRecords[^1] with { ActualCell = currentCell, ArrivalErrorCells = Math.Round(postDist, 2),
                            MapOpens = stopMapOpens, WaterlineMeters = Math.Round(postFaceSeaM, 2), ElapsedSeconds = Math.Round(stopSw.Elapsed.TotalSeconds, 2) };
                        bool safeForHandoff = (!requireStopFacing || Math.Abs(NavigationMath.WrapDeg180(
                            stop.WaterFacingYawDeg - _poseTracker.Current.CameraYawDeg)) <= CameraServo.BankTrimLimitDeg) && map.Topology.IsWalkable(currentCell) &&
                            map.Perception is not null &&
                            !map.Perception.InlandWater[currentCell.Row, currentCell.Col] &&
                            map.Coast?.DockMask.Contains(currentCell) != true &&
                            WaterlinePatrolPlanner.WithinCoastalArrivalWindow(postDist, postFaceSeaM);
                        _logger.LogInformation("[CoastalPatrol] Bank err={Error:F2}c margin={Margin:F2}m target={Yaw:F1} safe={Safe}",
                            postDist, postFaceSeaM, stop.WaterFacingYawDeg, safeForHandoff);
                        if (!safeForHandoff)
                        {
                            visitedStops = Math.Max(0, visitedStops - 1);
                            skippedStops++;
                            if (stopRecords.Count > 0)
                            {
                                stopRecords[^1] = stopRecords[^1] with
                                {
                                    Reached = false,
                                    Skipped = true,
                                    Note = $"Post-face bank unsafe (seaDist={postFaceSeaM:F2}m, err={postDist:F1}c)"
                                };
                            }
                            _logger.LogWarning(
                                "[CoastalPatrol] 跳过第 {Idx} 点 ({Col},{Row})：面海后位置 ({CurCol},{CurRow}) 距水线 {Dist:F2}m / 偏差 {Err:F1} 格，继续下一点。",
                                stopIdx + 1, stop.Cell.Col, stop.Cell.Row, currentCell.Col, currentCell.Row, postFaceSeaM, postDist);
                            continue;
                        }
                    }

                    WaterFacingYawDeg = stop.WaterFacingYawDeg;
                    await onArrival(ct).ConfigureAwait(false);
                    currentCell = _poseTracker.Current.NearestCell;
                }
            }

            // 6. Full-loop closed return to LoopEntryCell (strictly outside DockMask).
            if (runFullLoop && visitedStops > 0)
            {
                onPreview?.Invoke(new NavLabPreviewEvent("已完成全部海岸点，正在沿闭环返回起点沙滩（绝不误入码头）...", null, null));
                var retOutcome = await NavigateToCellAsync(
                    hwnd, currentCell, plan.LoopEntryCell, mode, targetPlayerName, diag, walkedTrail, ct,
                    executionOptions: executionOptions, coastalGoal: true).ConfigureAwait(false);
                totalMapOpens += retOutcome.MapOpens;
                totalStalls += retOutcome.Stalls;
                newlyPatched += retOutcome.NewlyPatched;
                currentCell = retOutcome.FinalCell;
                var closure = await RunNonWalkAsync(executionOptions, ct, () => _poseTracker.ReprobeViaMapAsync(
                    targetPlayerName, preserveCameraYaw: true, diagnostics: diag, ct: ct)).ConfigureAwait(false);
                totalMapOpens++;
                returnedToStart = retOutcome.Reached && closure.Succeeded && _poseTracker.Current.IsCacheRegistered &&
                    IsLoopClosureConfirmed(_poseTracker.Current.GridCol, _poseTracker.Current.GridRow, plan.LoopEntryCell);
            }

            int ownedAfter = HardwareInputSimulator.GetOwnedKeys().Count;
            bool ok = visitedStops == requestedVisits && skippedStops == 0 && (!runFullLoop || returnedToStart);
            string doneMsg =
                $"海岸线空跑巡视{(ok ? "完成" : "未完成")}：到点 {visitedStops}/{requestedVisits}（跳过 {skippedStops}）· " +
                $"开图 {totalMapOpens} 次 · 撞障 {totalStalls} 次 · 新增红障 {newlyPatched} 格" +
                (runFullLoop ? (returnedToStart ? " · 闭环回起点" : " · 未闭合回起点") : "") +
                $" · OWNED_KEYS={ownedAfter}";

            string doneAscii = $"Done | Visited {visitedStops}/{requestedVisits} (Skipped {skippedStops}) | MapOpens={totalMapOpens} Stalls={totalStalls} DynObs={newlyPatched} | OWNED_KEYS={ownedAfter}";
            using (var finalImg = CoastalPatrolRenderer.Render(
                map, plan, _islandContext.DynamicObstacles, currentCell, walkedTrail,
                completedStopCount: requestedVisits, activeStopIndex: null, subtitleOverride: doneAscii))
            {
                latestPreviewPath = diag.SaveFrame(finalImg, "final_coastal_patrol");
                onPreview?.Invoke(new NavLabPreviewEvent(doneMsg, finalImg.Clone(), null));
            }

            SaveSummaryJson(diag, ok, false, plan, plannedTotal, requestedVisits, visitedStops, skippedStops,
                totalMapOpens, totalStalls, newlyPatched, returnedToStart, stopRecords, latestPreviewPath, ownedAfter);

            _logger.LogInformation("[CoastalPatrol] {Message}", doneMsg);
            return new CoastalPatrolResult(
                Succeeded: ok,
                Aborted: false,
                PlannedTotalStops: plannedTotal,
                RequestedVisitStops: requestedVisits,
                VisitedStops: visitedStops,
                SkippedStops: skippedStops,
                TotalMapOpens: totalMapOpens,
                TotalStalls: totalStalls,
                NewlyPatchedObstacles: newlyPatched,
                ReturnedToStart: returnedToStart,
                Message: doneMsg,
                RoutePreviewPath: latestPreviewPath,
                DiagnosticDir: diag.DirectoryPath,
                OwnedKeysCount: ownedAfter);
        }
        catch (OperationCanceledException)
        {
            return Fail("海岸线空跑巡视已取消或触发 F12 急停。", diag.DirectoryPath,
                plannedTotal, requestedVisits, visitedStops, skippedStops, totalMapOpens, totalStalls, newlyPatched, aborted: true);
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(_inputOwner);
        }
    }

    internal async Task<(bool Reached, bool Aborted, GridCell FinalCell, int MapOpens, int Stalls, int NewlyPatched, string Note)>
        NavigateToCellAsync(
            IntPtr hwnd,
            GridCell startCell,
            GridCell goalCell,
            LabMoveMode mode,
            string? targetPlayerName,
            NavDiagnosticSession diag,
            List<GridCell> walkedTrail,
            CancellationToken ct,
            double arrivalToleranceCells = ArrivalToleranceCells,
            bool requireVerifiedArrival = false,
            CoastalPatrolExecutionOptions? executionOptions = null,
            bool coastalGoal = false,
            List<GridCell>? recentContacts = null, Func<bool>? canObserve = null, HashSet<GridCell>? avoid = null)
    {
        var current = startCell;
        int mapOpens = 0;
        int stalls = 0;
        int patched = 0;
        int replans = 0;
        int realigns = 0;
        var contacts = recentContacts ?? new List<GridCell>();
        contacts.RemoveAll(c => c.ManhattanDistance(startCell) > 6);
        bool bankApproach = requireVerifiedArrival && arrivalToleranceCells <= 1.0;

        var effectiveGoal = goalCell;
        while (double.Hypot(current.Col - effectiveGoal.Col, current.Row - effectiveGoal.Row) > arrivalToleranceCells)
        {
            CheckAbort(ct);
            var path = _islandContext.PlanPathOnCache(current, effectiveGoal, ct, avoid);
            if (path is null || !path.Success || path.Edges.Count == 0)
            {
                // If an uncached dynamic obstacle sits directly on goalCell, shift to an adjacent safe coastal stand within 2.5 cells.
                if (coastalGoal && effectiveGoal == goalCell && TryFindFallbackCoastalGoal(current, goalCell, out var altGoal, out var altPath, ct) && altPath is not null)
                {
                    effectiveGoal = altGoal;
                    path = altPath;
                    _logger.LogInformation("[CoastalPatrol] 目标 ({Col},{Row}) 被局部障碍遮挡，改道邻近干岸点 ({AltCol},{AltRow})。",
                        goalCell.Col, goalCell.Row, altGoal.Col, altGoal.Row);
                }
                else
                {
                    return (false, false, current, mapOpens, stalls, patched, "缓存拓扑无可达绕行路径");
                }
            }

            bool needReplan = false;
            var chunks = SplitIntoGroundAndJumpChunks(path);
            for (int ci = 0; ci < chunks.Count && !needReplan; ci++)
            {
                var chunk = chunks[ci];
                if (chunk.IsJump)
                {
                    double jumpYaw = NavigationMath.DeltaCellToWorldYawDeg(
                        chunk.JumpTo.Col - chunk.JumpFrom.Col, chunk.JumpTo.Row - chunk.JumpFrom.Row);
                    var jumpRes = await RunNonWalkAsync(executionOptions, ct, () => _stepJumpExecutor.ExecuteStepJumpAsync(
                        edgeNormalYawDeg: jumpYaw,
                        maxApproachCells: 3.5,
                        maxAttempts: 2,
                        expectedElevationDeltaM: _islandContext.Map!.Topology.GetCell(chunk.JumpTo)!.HeightMeters -
                            _islandContext.Map.Topology.GetCell(chunk.JumpFrom)!.HeightMeters,
                        targetPlayerName: targetPlayerName,
                        sharedDiagnostics: diag,
                        onPreview: null,
                        ct: ct)).ConfigureAwait(false);
                    mapOpens += 2;
                    if (jumpRes.Aborted)
                        return (false, true, current, mapOpens, stalls, patched, jumpRes.Message);
                    if (_poseTracker.Current.IsCacheRegistered)
                    {
                        current = _poseTracker.Current.NearestCell;
                        walkedTrail.Add(current);
                    }
                    if (!jumpRes.Succeeded)
                    {
                        replans++;
                        if (replans > MaxReplansPerStop)
                            return (false, false, current, mapOpens, stalls, patched, $"跨越台阶失败：{jumpRes.Message}");
                        needReplan = true;
                    }
                    continue;
                }

                // Smooth ground path into long obstacle-free diagonal/orthogonal beach chords with 3x3 clearance.
                bool inlandBank = bankApproach && !coastalGoal;
                var waypoints = _islandContext.SimplifyCacheLineOfSight(chunk.GroundCells, inlandBank ? 6 : 30, avoid).ToList();
                var lastAnchoredCell = current;
                int segmentsSinceAnchor = 0;
                bool hadYieldSinceAnchor = false;

                for (int wi = 1; wi < waypoints.Count; wi++)
                {
                    CheckAbort(ct);
                    if (executionOptions?.ShouldYieldMove?.Invoke() == true && executionOptions.OnMoveYielded is not null)
                    {
                        await executionOptions.OnMoveYielded(ct).ConfigureAwait(false);
                        hadYieldSinceAnchor = true;
                        CheckAbort(ct);
                    }

                    var segFrom = current;
                    var segTo = waypoints[wi];
                    double dCol = segTo.Col - segFrom.Col;
                    double dRow = segTo.Row - segFrom.Row;
                    bool isFinalWaypoint = ci == chunks.Count - 1 && wi == waypoints.Count - 1;
                    // Keep fractional offsets, but never steer from a different topology cell.
                    if (_poseTracker.Current is { IsCacheRegistered: true } measured &&
                        measured.NearestCell == segFrom)
                    {
                        dCol = segTo.Col - measured.GridCol;
                        dRow = segTo.Row - measured.GridRow;
                    }
                    double segCells = double.Hypot(dCol, dRow);
                    if (segCells < 0.35)
                    {
                        current = segTo;
                        continue;
                    }

                    double corridorClearance = _islandContext.Map is { } clearMap
                        ? DeadReckoningKinematics.ComputeCorridorClearanceCells(clearMap, _islandContext.DynamicObstacles, segFrom, segTo)
                        : 1.5;

                    bool narrowBank = inlandBank && corridorClearance < 1.5;
                    if (narrowBank && segFrom.ManhattanDistance(segTo) > 3 &&
                        (segFrom.Col == segTo.Col || segFrom.Row == segTo.Row))
                    {
                        waypoints.Insert(wi, new GridCell(segFrom.Col + 3 * Math.Sign(segTo.Col - segFrom.Col),
                            segFrom.Row + 3 * Math.Sign(segTo.Row - segFrom.Row)));
                        wi--;
                        continue;
                    }
                    double segYaw = NavigationMath.DeltaCellToWorldYawDeg(dCol, dRow);
                    var segmentStart = _poseTracker.Current;
                    var moveRes = await _vectorMover.WalkAlongWorldYawAsync(
                        walkWorldYawDeg: segYaw,
                        distanceMeters: segCells * NavigationMath.MetersPerCell,
                        mode: mode,
                        enableLowFreqReprobe: false,
                        verifyEndpointWithMap: false,
                        targetPlayerName: targetPlayerName,
                        onPreview: null,
                        ct: ct,
                        shouldYieldMove: executionOptions?.ShouldYieldMove).ConfigureAwait(false);
                    segmentsSinceAnchor++;

                    if (moveRes.Aborted)
                        return (false, true, current, mapOpens, stalls, patched, moveRes.Message);

                    if (moveRes.Yielded)
                    {
                        current = _poseTracker.Current.NearestCell;
                        walkedTrail.Add(current);
                        hadYieldSinceAnchor = true;
                        if (executionOptions?.OnMoveYielded is not null)
                            await executionOptions.OnMoveYielded(ct).ConfigureAwait(false);
                        CheckAbort(ct);
                        // Resume the remaining distance to segTo unless already within 0.35 cells.
                        if (double.Hypot(segTo.Col - current.Col, segTo.Row - current.Row) >= 0.35)
                            wi--;
                        continue;
                    }

                    var (adaptiveDistM, adaptiveUncCells) = DeadReckoningKinematics.ComputeAdaptiveReprobeBudget(
                        corridorClearance, _poseTracker.Current.IsBearingTrimmed);

                    bool safeOpenDryStop = !requireVerifiedArrival &&
                        _islandContext.Map is { } correctionMap &&
                        WaterlinePatrolPlanner.DistanceToOceanMeters(correctionMap, segTo) >= 1.50 &&
                        ((mapOpens > 0 && segCells < 4.0 && _poseTracker.Current.UncertaintyCells < 1.5) ||
                         (waypoints.Count == 2 && _poseTracker.Current.IsBearingTrimmed && corridorClearance >= 2.5 &&
                          _poseTracker.Current.DistanceSinceLastReprobeM < adaptiveDistM &&
                          _poseTracker.Current.UncertaintyCells < 2.2));
                    // A folded route can cancel its predicted displacement while sliding along a wall.
                    bool doublesBack = !isFinalWaypoint && wi + 1 < waypoints.Count && segmentsSinceAnchor >= 2 &&
                        NeedsBendFix(lastAnchoredCell, segTo, waypoints[wi + 1], _poseTracker.Current.DistanceSinceLastReprobeM);
                    bool shouldReprobe = moveRes.Stalled || doublesBack || (isFinalWaypoint && !safeOpenDryStop) ||
                        (narrowBank && (_poseTracker.Current.DistanceSinceLastReprobeM >= 1.5 || wi == waypoints.Count - 1)) ||
                        _poseTracker.ShouldReprobe(distanceThresholdM: adaptiveDistM,
                            maxUncertaintyCells: adaptiveUncCells);

                    if (!shouldReprobe)
                    {
                        current = segTo;
                        walkedTrail.Add(current);
                        continue;
                    }

                    var predicted = _poseTracker.Current;
                    var segObs = await RunNonWalkAsync(executionOptions, ct, () => _poseTracker.ReprobeViaMapAsync(
                        targetPlayerName: targetPlayerName,
                        assumeZeroBodyOffset: false,
                        preserveCameraYaw: true,
                        closeMapAfter: true,
                        diagnostics: diag,
                        onPreview: null,
                        ct: ct)).ConfigureAwait(false);
                    mapOpens++;

                    // A weak beach crop can match a distant section of the same coastline.
                    bool Jumped() => bankApproach && !hadYieldSinceAnchor && predicted.IsCacheRegistered &&
                        predicted.DistanceSinceLastReprobeM < 6 && segObs.RegisteredCacheCell is not null &&
                        double.Hypot(_poseTracker.Current.GridCol - predicted.GridCol,
                            _poseTracker.Current.GridRow - predicted.GridRow) > 7;
                    if (Jumped() || (bankApproach && segObs.Succeeded && segObs.RegisteredCacheCell is null))
                    {
                        _logger.LogWarning("[CoastalPatrol] Missing or implausible fix, checking centered map once.");
                        await DelayGuardedAsync(350, ct).ConfigureAwait(false);
                        segObs = await RunNonWalkAsync(executionOptions, ct, () => _poseTracker.ReprobeViaMapAsync(
                            targetPlayerName, preserveCameraYaw: true, diagnostics: diag, ct: ct,
                            centerPlayerForElevation: true)).ConfigureAwait(false);
                        mapOpens++;
                        if (Jumped()) return (false, true, current, mapOpens, stalls, patched, "Inconsistent short-leg registration.");
                        // The retry delta is relative to the rejected fix, not the previous walk.
                        segObs = segObs with { MeasuredDeltaCol = null, MeasuredDeltaRow = null };
                    }

                    bool hitObstacle = false;
                    bool cameraRecalibrated = false;
                    GridCell observed = segTo;

                    if (segObs.Succeeded && segObs.RegisteredCacheCell is not null)
                    {
                        observed = _poseTracker.Current.NearestCell;
                        // Large inconsistent transfers cannot locate a contact along the commanded path.
                        double driftM = double.Hypot(predicted.GridCol - _poseTracker.Current.GridCol,
                            predicted.GridRow - _poseTracker.Current.GridRow) * NavigationMath.MetersPerCell;
                        if (!hadYieldSinceAnchor && predicted.IsCacheRegistered &&
                            HasSevereTravelDrift(predicted.DistanceSinceLastReprobeM, driftM))
                        {
                            walkedTrail.Add(observed);
                            return (false, true, observed, mapOpens, stalls, patched,
                                $"Travel heading unreliable ({driftM:F2} m drift). Restart from a fresh heading.");
                        }
                        if (canObserve?.Invoke() == true)
                        {
                            walkedTrail.Add(observed);
                            return (false, false, observed, mapOpens, stalls, patched, "Observation point in view.");
                        }
                        double cmdDCol = segTo.Col - lastAnchoredCell.Col;
                        double cmdDRow = segTo.Row - lastAnchoredCell.Row;
                        double cmdDist = double.Hypot(cmdDCol, cmdDRow);

                        double actDCol = segObs.MeasuredDeltaCol ?? (observed.Col - lastAnchoredCell.Col);
                        double actDRow = segObs.MeasuredDeltaRow ?? (observed.Row - lastAnchoredCell.Row);
                        double actDist = double.Hypot(actDCol, actDRow);
                        double actualProj = (actDCol * cmdDCol + actDRow * cmdDRow) / Math.Max(cmdDist, 1e-6);
                        double remToSegEnd = double.Hypot(segTo.Col - observed.Col, segTo.Row - observed.Row);

                        // LAN Finding #4 + Round 10B: recalibrate/trim camera yaw ONLY when a single straight chord was walked
                        // since the last M-map anchor. Tightening gentle trim to >= 2.0 deg eliminates ~2.5 deg static bias.
                        // A few cells of shoreline registration jitter can rotate a short leg by a quadrant.
                        bool nearBoundary = corridorClearance <= 2 || bankApproach;
                        bool slide = !hadYieldSinceAnchor && segmentsSinceAnchor == 1 && nearBoundary &&
                            IsBoundarySlide(cmdDist, actDist, actualProj, remToSegEnd);
                        bool reliableBearing = !slide && !moveRes.Stalled && (!nearBoundary ||
                            (cmdDist >= 6 && actualProj >= cmdDist * .75 &&
                             segObs.MeasuredDeltaCol.HasValue && segObs.MeasuredDeltaRow.HasValue));
                        if (nearBoundary && !hadYieldSinceAnchor && segmentsSinceAnchor == 1 &&
                            moveRes.Succeeded && !moveRes.Stalled && moveRes.ReprobeCount == 0 &&
                            CorroboratedTurnError(segmentStart, segYaw, segCells, segObs) is double yawError)
                        {
                            _poseTracker.RecalibrateCameraYawFromMeasuredBearing(segObs.ArrowWorldYawDeg - yawError, segObs.ArrowWorldYawDeg);
                            _logger.LogInformation("[Navigation] Corrected travel yaw by {Error:F1} deg from arrow and displacement.", yawError);
                            cameraRecalibrated = true;
                        }
                        else if (reliableBearing && !hadYieldSinceAnchor && segmentsSinceAnchor == 1 && actDist >= 3.5)
                        {
                            double actualBearing = NavigationMath.DeltaCellToWorldYawDeg(actDCol, actDRow);
                            double bearingErr = NavigationMath.WrapDeg180(actualBearing - segYaw);
                            if (Math.Abs(bearingErr) >= 25.0)
                            {
                                _poseTracker.RecalibrateCameraYawFromMeasuredBearing(segYaw, actualBearing);
                                cameraRecalibrated = true;
                            }
                            else if (actDist >= 4.0 && Math.Abs(bearingErr) >= 2.0)
                            {
                                _poseTracker.ApplyMeasuredBearingCorrection(bearingErr, maxStepDeg: 10.0);
                            }
                            else if (actDist >= 4.0)
                            {
                                _poseTracker.ConfirmBearingTrimmed();
                            }
                        }

                        // LAN Finding #5 + Phase 7 phantom-patch fix: declare a true furniture/terrain obstacle when
                        // optical flow corroborated a stall, a single straight segment made < 50% physical progress,
                        // OR physical travel was near zero (< 1.0 cell) despite commanding >= 2.5 cells.
                        bool singleStraightShortfall = !hadYieldSinceAnchor && segmentsSinceAnchor == 1 && cmdDist >= 2.0 &&
                            actualProj < cmdDist * 0.50 && remToSegEnd >= 2.0;
                        bool stalledShortfall = moveRes.Stalled && cmdDist >= 1.8 &&
                            actualProj < cmdDist * 0.65 && remToSegEnd >= 1.5;
                        bool zeroProgressBlock = cmdDist >= 2.5 && actDist < 1.0 && remToSegEnd >= 2.0;
                        if (!cameraRecalibrated && (slide || singleStraightShortfall || stalledShortfall || zeroProgressBlock))
                        {
                            hitObstacle = true;
                        }
                    }
                    else
                        return (false, true, current, mapOpens, stalls, patched, $"Lost patrol registration: {segObs.Message}");

                    if (cameraRecalibrated)
                    {
                        current = observed;
                        walkedTrail.Add(current);
                        if (++realigns > 6)
                            return (false, false, current, mapOpens, stalls, patched, "Unstable travel bearing.");
                        needReplan = true;
                        break;
                    }

                    if (hitObstacle)
                    {
                        stalls++;
                        walkedTrail.Add(observed);
                        // A missed dike entrance is weak evidence for a permanent obstacle. Detour for this sweep only.
                        if (narrowBank && avoid is not null && !hadYieldSinceAnchor &&
                            (observed.Col == segTo.Col || observed.Row == segTo.Row) && observed != segTo)
                        {
                            var ahead = new GridCell(observed.Col + Math.Sign(segTo.Col - observed.Col),
                                observed.Row + Math.Sign(segTo.Row - observed.Row));
                            if (chunk.GroundCells.Contains(ahead) && avoid.Add(ahead) && ++replans <= MaxReplansPerStop)
                            {
                                _logger.LogInformation("[Navigation] Dike detour around {Cell}", ahead);
                                current = observed;
                                needReplan = true;
                                break;
                            }
                        }
                        if (contacts.Any(c => double.Hypot(c.Col - observed.Col, c.Row - observed.Row) <= 2))
                            return (false, false, observed, mapOpens, stalls, patched, "Repeated boundary contact after detour.");
                        contacts.Add(observed);
                        double? retreatYaw = ChooseSafeRetreatYaw(_islandContext.Map!, observed, segYaw,
                            _poseTracker.Current.CameraYawDeg, _islandContext.DynamicObstacles);
                        if (retreatYaw is null)
                            return (false, false, observed, mapOpens, stalls, patched, "No clear retreat corridor.");
                        _logger.LogInformation("[Navigation] Contact={Cell} travel={Travel:F1} escape={Escape:F1} clearance={Clearance:F1}",
                            observed, segYaw, retreatYaw, corridorClearance);
                        await StepAlongWorldYawAsync(hwnd, retreatYaw.Value, ReverseRetreatHoldMs, ct).ConfigureAwait(false);

                        var retreatObs = await RunNonWalkAsync(executionOptions, ct, () => _poseTracker.ReprobeViaMapAsync(
                            targetPlayerName, assumeZeroBodyOffset: false, preserveCameraYaw: true,
                            closeMapAfter: true, diagnostics: diag, onPreview: null, ct: ct)).ConfigureAwait(false);
                        mapOpens++;

                        if (!retreatObs.Succeeded || retreatObs.RegisteredCacheCell is null)
                            return (false, true, observed, mapOpens, stalls, patched, "Lost registration during retreat.");
                        var retreatCell = _poseTracker.Current.NearestCell;
                        if (!HasMeasuredEscape(retreatYaw.Value, retreatObs.MeasuredDeltaCol, retreatObs.MeasuredDeltaRow))
                        {
                            walkedTrail.Add(retreatCell);
                            return (false, false, retreatCell, mapOpens, stalls, patched, "Retreat unconfirmed. Contact left unpatched.");
                        }
                        // The obstruction is ahead of contact, independent of the direction of escape.
                        if (!narrowBank && segmentsSinceAnchor == 1 && !hadYieldSinceAnchor)
                            patched += _islandContext.PatchDynamic3x3(ContactPatch(observed, segYaw),
                                [observed, retreatCell, effectiveGoal, goalCell], "route_contact");
                        current = retreatCell;
                        walkedTrail.Add(current);

                        if (++replans > MaxReplansPerStop)
                            return (false, false, current, mapOpens, stalls, patched, $"海岸局部撞障超过 {MaxReplansPerStop} 次，跳过本点");

                        needReplan = true;
                        break;
                    }

                    lastAnchoredCell = current = observed;
                    segmentsSinceAnchor = 0;
                    hadYieldSinceAnchor = false;
                    walkedTrail.Add(current);

                    // Never follow stale waypoints after exceeding the correction budget.
                    if (!isFinalWaypoint && double.Hypot(segTo.Col - observed.Col, segTo.Row - observed.Row) >= (narrowBank ? 1 : 2.5))
                    {
                        if (++realigns > (bankApproach && !narrowBank ? 2 : 6))
                            return (false, false, current, mapOpens, stalls, patched, "Repeated drift on route.");
                        needReplan = true;
                        break;
                    }
                }
            }

            if (!needReplan)
            {
                // One short arrival correction pass if under-travel left residual > ArrivalToleranceCells.
                double residual = double.Hypot(current.Col - effectiveGoal.Col, current.Row - effectiveGoal.Row);
                if (residual <= arrivalToleranceCells)
                    return (true, false, current, mapOpens, stalls, patched, "OK");

                // A diagonal grid rounding can put a verified stand outside the one-cell radius.
                var pose = _poseTracker.Current;
                if (coastalGoal && bankApproach && pose.IsCacheRegistered && pose.DistanceSinceLastReprobeM == 0 &&
                    pose.NearestCell == current && _islandContext.Map is { } bank && bank.Topology.IsWalkable(current) &&
                    WaterlinePatrolPlanner.WithinCoastalArrivalWindow(double.Hypot(pose.GridCol - goalCell.Col, pose.GridRow - goalCell.Row),
                        WaterlinePatrolPlanner.OceanMargin(bank, pose.GridCol, pose.GridRow)))
                    return (true, false, current, mapOpens, stalls, patched, "OK");

                if (++realigns > (bankApproach ? 2 : 5))
                    return (false, false, current, mapOpens, stalls, patched, $"到点残差 {residual:F1} 格");
            }
        }

        return (true, false, current, mapOpens, stalls, patched, "OK");
    }

    internal static bool CanApproachBank(OfflineNavigationMap map, DynamicObstacleStore? obstacles,
        double col, double row, double yaw, double meters)
    {
        if (map.Perception is null || map.Coast is null || !(meters is > 0 and <= .55)) return false;
        var blocked = obstacles?.GetBlockedCells(map.Topology);
        var (dc, dr) = NavigationMath.WorldYawToUnitVector(yaw);
        double cells = meters / map.Topology.Scope.Grid.MetersPerCell;
        int samples = (int)Math.Ceiling(cells * 4);
        for (int i = 0; i <= samples; i++)
        {
            double x = col + dc * cells * i / samples, y = row + dr * cells * i / samples;
            var cell = new GridCell((int)Math.Round(x), (int)Math.Round(y));
            if (!map.Topology.IsWalkable(cell) || blocked?.Contains(cell) == true || map.Coast.DockMask.Contains(cell) ||
                map.Perception.InlandWater[cell.Row, cell.Col] || map.Perception.HardColliders[cell.Row, cell.Col] ||
                WaterlinePatrolPlanner.OceanMargin(map, x, y) is not (>= MinDrySeaMarginMeters and < double.PositiveInfinity)) return false;
        }
        return true;
    }

    internal static bool NeedsBendFix(GridCell anchor, GridCell turn, GridCell next, double travelM) =>
        travelM >= 6 && (turn.Col - anchor.Col) * (next.Col - turn.Col) +
            (turn.Row - anchor.Row) * (next.Row - turn.Row) < 0;

    internal static bool HasSevereTravelDrift(double travelM, double driftM) =>
        travelM >= 8 && driftM >= travelM * .8;

    // A slide alone cannot establish the camera basis. Require independent body and travel headings.
    internal static double? CorroboratedTurnError(NavigationPose start, double yaw, double cells, MapReprobeObservation fix)
    {
        if (!start.IsCacheRegistered || start.DistanceSinceLastReprobeM != 0 || !fix.Succeeded ||
            fix.RegisteredCacheCell is null || fix.ArrowOccluded || fix.HeadingSource != MapHeadingSource.OrangeArrow ||
            !(fix.PhaseCorrelationResponse >= .45) || fix.MeasuredDeltaCol is not double x || fix.MeasuredDeltaRow is not double y ||
            !(cells >= 3.5 && double.Hypot(x, y) / cells is >= .8 and <= 1.2)) return null;
        var keys = new VectorMoveModulator(yaw - start.CameraYawDeg);
        if (!keys.IsConstantHold) return null;
        double heldYaw = start.CameraYawDeg + keys.ExactHoldOffsetDeg;
        double travel = NavigationMath.DeltaCellToWorldYawDeg(x, y);
        double error = NavigationMath.WrapDeg180(fix.ArrowWorldYawDeg - heldYaw);
        return Math.Abs(error) >= 30 && Math.Abs(NavigationMath.WrapDeg180(travel - heldYaw)) >= 30 &&
            Math.Abs(NavigationMath.WrapDeg180(travel - fix.ArrowWorldYawDeg)) <= 15 ? error : null;
    }

    internal static bool IsBoundarySlide(double commanded, double moved, double projected, double remaining) =>
        commanded >= 2 && remaining >= 2 && moved >= 1 && projected < .75 * commanded &&
        (projected <= 0 || projected < .86 * moved);

    internal static bool HasMeasuredEscape(double yaw, double? deltaCol, double? deltaRow)
    {
        if (deltaCol is not double x || deltaRow is not double y) return false;
        var (dc, dr) = NavigationMath.WorldYawToUnitVector(yaw);
        // A short retreat predicts about one cell. Reject registration jitter and sideways slides.
        double projected = x * dc + y * dr;
        return projected is >= .5 and <= 2.5 && Math.Abs(x * dr - y * dc) <= projected;
    }

    internal static GridCell ContactPatch(GridCell contact, double yaw)
    {
        var (dc, dr) = NavigationMath.WorldYawToUnitVector(yaw);
        return new(contact.Col + (int)Math.Round(2 * dc), contact.Row + (int)Math.Round(2 * dr));
    }

    internal static double? ChooseSafeRetreatYaw(OfflineNavigationMap map, GridCell from, double blockedForwardYawDeg,
        double cameraYaw, DynamicObstacleStore? obstacles = null)
    {
        var topo = map.Topology;
        var blocked = obstacles?.GetBlockedCells(topo);
        var layer = topo.GetCell(from)?.Layer;
        var coast = map.Coast;
        var perception = map.Perception;

        bool Dry(GridCell c) => topo.Contains(c) && topo.IsWalkable(c) && topo.GetCell(c)?.Layer == layer &&
            blocked?.Contains(c) != true && (coast is null || (!coast.Ocean[c.Row, c.Col] && !coast.DockMask.Contains(c))) &&
            (perception is null || (!perception.HardColliders[c.Row, c.Col] && !perception.InlandWater[c.Row, c.Col]));

        double ScoreDirection(double yawDeg)
        {
            var (uc, ur) = NavigationMath.WorldYawToUnitVector(yawDeg);
            double score = 0.0;
            var previous = from;
            for (int step = 1; step <= 3; step++)
            {
                var c = new GridCell((int)Math.Round(from.Col + uc * step), (int)Math.Round(from.Row + ur * step));
                if (!Dry(c) || (previous.Col != c.Col && previous.Row != c.Row &&
                    (!Dry(new(previous.Col, c.Row)) || !Dry(new(c.Col, previous.Row))))) break;
                previous = c;
                score += 1.0 + .45 * DeadReckoningKinematics.ComputeCorridorClearanceCells(map, null, c, c, 3);
                double seaM = WaterlinePatrolPlanner.DistanceToOceanMeters(map, c);
                if (double.IsFinite(seaM)) score += Math.Min(seaM, 3.0) * 0.25;
            }
            if (score <= 0) return double.NegativeInfinity;
            double away = Math.Abs(NavigationMath.WrapDeg180(yawDeg - blockedForwardYawDeg)) / 180.0;
            return score - away * 0.6;
        }

        double? bestYaw = null;
        double bestScore = double.NegativeInfinity;

        for (int k = 0; k < 8; k++)
        {
            double cand = NavigationMath.NormalizeDeg360(cameraYaw + k * 45.0);
            if (Math.Abs(NavigationMath.WrapDeg180(cand - blockedForwardYawDeg)) < 85.0) continue;
            double s = ScoreDirection(cand);
            if (s > bestScore)
            {
                bestScore = s;
                bestYaw = cand;
            }
        }
        return bestYaw;
    }

    internal static bool IsLoopClosureConfirmed(double col, double row, GridCell entry) =>
        double.IsFinite(col) && double.IsFinite(row) &&
        double.Hypot(col - entry.Col, row - entry.Row) <= ArrivalToleranceCells;

    private bool TryFindFallbackCoastalGoal(GridCell from, GridCell blockedGoal, out GridCell fallbackGoal, out NavigationPathResult? fallbackPath, CancellationToken ct)
    {
        fallbackGoal = blockedGoal;
        fallbackPath = null;
        if (_islandContext.Map is not { } map) return false;
        var topo = map.Topology;
        var blocked = _islandContext.DynamicObstacles?.GetBlockedCells(topo);

        var candidates = new List<(GridCell Cell, double Dist)>();
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                var c = new GridCell(blockedGoal.Col + dx, blockedGoal.Row + dy);
                if (!topo.Contains(c) || !topo.IsWalkable(c)) continue;
                if (map.Coast?.DockMask.Contains(c) == true) continue;
                if (map.Perception?.InlandWater[c.Row, c.Col] == true) continue;
                if (blocked is not null && blocked.Contains(c)) continue;
                if (WaterlinePatrolPlanner.DistanceToOceanMeters(map, c) < MinDrySeaMarginMeters) continue;
                candidates.Add((c, double.Hypot(dx, dy)));
            }
        }

        foreach (var (cand, _) in candidates.OrderBy(x => x.Dist))
        {
            var p = _islandContext.PlanPathOnCache(from, cand, ct);
            if (p is { Success: true, Edges.Count: > 0 })
            {
                fallbackGoal = cand;
                fallbackPath = p;
                return true;
            }
        }
        return false;
    }

    private sealed record PathChunk(bool IsJump, IReadOnlyList<GridCell> GroundCells, GridCell JumpFrom, GridCell JumpTo);

    private static List<PathChunk> SplitIntoGroundAndJumpChunks(NavigationPathResult path)
    {
        var chunks = new List<PathChunk>();
        var ground = new List<GridCell>();
        foreach (var edge in path.Edges)
        {
            if (edge.Kind == NavigationEdgeKind.Jump)
            {
                if (ground.Count >= 2)
                    chunks.Add(new PathChunk(false, ground.ToArray(), default, default));
                ground.Clear();
                chunks.Add(new PathChunk(true, Array.Empty<GridCell>(), edge.From, edge.To));
            }
            else
            {
                if (ground.Count == 0) ground.Add(edge.From);
                ground.Add(edge.To);
            }
        }
        if (ground.Count >= 2)
            chunks.Add(new PathChunk(false, ground.ToArray(), default, default));
        return chunks;
    }

    private async Task StepAlongWorldYawAsync(IntPtr hwnd, double worldYawDeg, int holdMs, CancellationToken ct)
    {
        if (!await _poseTracker.EnsureWorldScreenAsync(hwnd, ct).ConfigureAwait(false))
            return;

        double camYaw = _poseTracker.Current.CameraYawDeg;
        double relDeg = NavigationMath.WrapDeg180(worldYawDeg - camYaw);
        var (keys, exactOffset) = VectorMoveModulator.Quantize8Way(relDeg);

        var held = new List<string>(2);
        try
        {
            foreach (string k in keys)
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

        double estMeters = NavigationMath.MetersPerCell * Math.Max(0.15, (holdMs - 100.0) / 220.0);
        _poseTracker.PredictAfterMove(worldYawDeg, estMeters, exactOffset);
        await DelayGuardedAsync(100, ct).ConfigureAwait(false);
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
        await DelayGuardedAsync(90, ct).ConfigureAwait(false);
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
        if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed()) return false;
        if (!_processDetector.IsGameForeground())
        {
            _processDetector.ActivateGameWindow();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1200)
            {
                if (ct.IsCancellationRequested || AutomationFrameHelper.IsF12Pressed()) return false;
                if (_processDetector.IsGameForeground()) { Thread.Sleep(160); return true; }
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

    private CoastalPatrolResult SaveAndFail(
        NavDiagnosticSession diag,
        OfflineNavigationMap map,
        CoastalPatrolPlan plan,
        IReadOnlyList<GridCell> walkedTrail,
        IReadOnlyList<CoastalStopTelemetry> stopRecords,
        GridCell currentCell,
        string message,
        int plannedTotal,
        int requestedVisits,
        int visitedStops,
        int skippedStops,
        int mapOpens,
        int stalls,
        int patched,
        bool aborted)
    {
        int owned = HardwareInputSimulator.GetOwnedKeys().Count;
        string? previewPath;
        string abortAscii = $"Aborted | Visited {visitedStops}/{requestedVisits} | Cur({currentCell.Col},{currentCell.Row}) | OWNED_KEYS={owned}";
        using (var img = CoastalPatrolRenderer.Render(map, plan, _islandContext.DynamicObstacles, currentCell, walkedTrail, visitedStops, null, abortAscii))
        {
            previewPath = diag.SaveFrame(img, "aborted_coastal_patrol");
        }
        SaveSummaryJson(diag, false, aborted, plan, plannedTotal, requestedVisits, visitedStops, skippedStops,
            mapOpens, stalls, patched, false, stopRecords, previewPath, owned);
        return Fail(message, diag.DirectoryPath, plannedTotal, requestedVisits, visitedStops, skippedStops, mapOpens, stalls, patched, previewPath, aborted);
    }

    private void SaveSummaryJson(
        NavDiagnosticSession diag,
        bool succeeded,
        bool aborted,
        CoastalPatrolPlan plan,
        int plannedTotal,
        int requestedVisits,
        int visitedStops,
        int skippedStops,
        int mapOpens,
        int stalls,
        int patched,
        bool returnedToStart,
        IReadOnlyList<CoastalStopTelemetry> stops,
        string? previewPath,
        int ownedKeys)
    {
        diag.SaveJson("coastal_patrol_summary.json", new
        {
            Succeeded = succeeded,
            Aborted = aborted,
            Origin = plan.Origin,
            LoopEntryCell = plan.LoopEntryCell,
            plan.StartedOnDock,
            PlannedTotalStops = plannedTotal,
            RequestedVisitStops = requestedVisits,
            VisitedStops = visitedStops,
            SkippedStops = skippedStops,
            TotalMapOpens = mapOpens,
            TrackerMapOpens = _poseTracker.TotalMapOpens,
            AvgSecondsPerMapOpen = _poseTracker.TotalMapOpenSeconds / Math.Max(1, _poseTracker.TotalMapOpens),
            _poseTracker.ZoomClicks,
            _poseTracker.Step0NotFoundCount,
            DockEntrySamples = stops.Count(s => _islandContext.Map?.Coast?.DockMask.Contains(s.ActualCell) == true),
            PlannedDockOverlapCells = plan.Legs.SelectMany(l => l.Cells).Count(c => _islandContext.Map?.Coast?.DockMask.Contains(c) == true),
            ActualStopMarginsM = stops.Where(s => s.Reached).Select(s =>
                WaterlinePatrolPlanner.DistanceToOceanMeters(_islandContext.Map!, s.ActualCell)).ToArray(),
            ClosureErrorCells = double.Hypot(_poseTracker.Current.GridCol - plan.LoopEntryCell.Col,
                _poseTracker.Current.GridRow - plan.LoopEntryCell.Row),
            TotalStalls = stalls,
            NewlyPatchedObstacles = patched,
            ReturnedToStart = returnedToStart,
            RoutePreviewPath = previewPath,
            OwnedKeysAfterExit = ownedKeys,
            Stops = stops
        });
    }

    private static async Task<T> RunNonWalkAsync<T>(
        CoastalPatrolExecutionOptions? options,
        CancellationToken ct,
        Func<Task<T>> action)
    {
        if (options?.BeforeNonWalkActionAsync is not null)
            await options.BeforeNonWalkActionAsync(ct).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            options?.AfterNonWalkAction?.Invoke();
        }
    }

    private static CoastalPatrolResult Fail(
        string message,
        string? diagDir = null,
        int plannedTotal = 0,
        int requestedVisits = 0,
        int visited = 0,
        int skipped = 0,
        int mapOpens = 0,
        int stalls = 0,
        int patched = 0,
        string? previewPath = null,
        bool aborted = false) => new(
        Succeeded: false,
        Aborted: aborted,
        PlannedTotalStops: plannedTotal,
        RequestedVisitStops: requestedVisits,
        VisitedStops: visited,
        SkippedStops: skipped,
        TotalMapOpens: mapOpens,
        TotalStalls: stalls,
        NewlyPatchedObstacles: patched,
        ReturnedToStart: false,
        Message: message,
        RoutePreviewPath: previewPath,
        DiagnosticDir: diagDir,
        OwnedKeysCount: HardwareInputSimulator.GetOwnedKeys().Count);
}
