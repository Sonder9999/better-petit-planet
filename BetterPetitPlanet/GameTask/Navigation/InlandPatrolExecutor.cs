using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Navigation;

public sealed record InlandPatrolResult(int PlannedStops, int VisitedStops, string DiagnosticDir, int OwnedKeysCount);

/// <summary>Visits measured dry pond banks using the same bounded navigation as the coast patrol.</summary>
public sealed class InlandPatrolExecutor(
    GameProcessDetector detector, InputOwner owner, IslandNavigationContext island,
    PoseTracker pose, CameraServo camera, VectorMover mover, CoastalPatrolExecutor navigation,
    ILogger? logger = null)
{
    internal double WaterFacingYawDeg { get; private set; }

    internal async Task<GridCell> PrepareBankStartAsync(OfflineNavigationMap map, NavDiagnosticSession diag,
        bool recoverBlocked, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (AutomationFrameHelper.IsF12Pressed() || !detector.IsGameForeground() ||
            !await pose.EnsureWorldScreenAsync(detector.FindMainWindowHandle(), ct).ConfigureAwait(false) ||
            !AutomationInputHelper.TryTapKey(detector, owner, "W", holdMs: 110))
            throw new OperationCanceledException("Inland heading alignment interrupted.", ct);
        await Task.Delay(250, ct).ConfigureAwait(false);
        var anchor = await pose.AnchorPatrolAsync(true, null, diag, ct).ConfigureAwait(false);
        if (!anchor.Succeeded || anchor.RegisteredCacheCell is null) throw new InvalidOperationException(anchor.Message);
        var planStart = pose.Current.NearestCell;
        if (recoverBlocked && island.DynamicObstacles?.GetBlockedCells(map.Topology) is { } blocked &&
            blocked.Contains(planStart))
        {
            // Obstacle inflation can cover the measured start. Leave via one clear ground edge only.
            var exit = FindBankExit(map, planStart, blocked, pose.Current.ElevationM)
                ?? throw new InvalidOperationException("池边起点受阻，未找到可通行的出口。");
            int dc = exit.Col - planStart.Col, dr = exit.Row - planStart.Row;
            double meters = BankExitDistance(map, blocked, pose.Current.ElevationM, planStart, exit,
                pose.Current.GridCol, pose.Current.GridRow);
            logger?.LogInformation("[InlandPatrol] Leaving blocked start by one dry ground edge ({Meters:F2}m).", meters);
            var move = await mover.WalkAlongWorldYawAsync(WaterlinePatrolPlanner.Yaw(dc, dr),
                meters, enableLowFreqReprobe: false,
                verifyEndpointWithMap: false, ct: ct).ConfigureAwait(false);
            if (move.Aborted || !move.Succeeded) throw new InvalidOperationException(move.Message);
            var check = await pose.ReprobeViaMapAsync(preserveCameraYaw: true, diagnostics: diag, ct: ct).ConfigureAwait(false);
            planStart = pose.Current.NearestCell;
            if (!check.Succeeded || check.RegisteredCacheCell is null || blocked.Contains(planStart) ||
                !map.Topology.IsWalkable(planStart) || planStart.ManhattanDistance(exit) > 1 ||
                !IsSafeDryInlandBank(map, planStart, pose.Current.ElevationM))
                throw new InvalidOperationException("无法确认已离开池边障碍区。");
        }
        if (!map.Topology.IsWalkable(planStart))
        {
            var exclusions = island.DynamicObstacles?.GetBlockedCells(map.Topology);
            var rimExit = FindRimExit(map, planStart, exclusions, pose.Current.ElevationM)
                ?? FindStepRetreat(map, pose.Current, exclusions);
            var dry = rimExit ?? island.FindNearestWalkable(planStart, maxRadius: 32, avoidBuildingPerimeter: false)
                ?? throw new InvalidOperationException("附近没有可用的陆地起点。");
            if (map.Coast?.DockMask.Contains(dry) == true) throw new InvalidOperationException("返回陆地的路线会经过码头。");
            if (rimExit.HasValue)
            {
                logger?.LogInformation("[InlandPatrol] Start cell ({StartCol},{StartRow}) is on pond/terrain rim; stepping onto adjacent dry cell ({DryCol},{DryRow}).",
                    planStart.Col, planStart.Row, dry.Col, dry.Row);
                double stepDistM = Math.Max(NavigationMath.MetersPerCell,
                    double.Hypot(dry.Col - pose.Current.GridCol, dry.Row - pose.Current.GridRow) * NavigationMath.MetersPerCell);
                var stepOff = await mover.WalkAlongWorldYawAsync(
                    WaterlinePatrolPlanner.Yaw(dry.Col - pose.Current.GridCol, dry.Row - pose.Current.GridRow),
                    Math.Min(1.5, stepDistM),
                    enableLowFreqReprobe: false,
                    verifyEndpointWithMap: false,
                    ct: ct).ConfigureAwait(false);
                if (stepOff.Aborted) throw new OperationCanceledException("Rim recovery interrupted.", ct);
                if (!stepOff.Succeeded) throw new InvalidOperationException(stepOff.Message);
                var check = await pose.ReprobeViaMapAsync(preserveCameraYaw: true, diagnostics: diag, ct: ct).ConfigureAwait(false);
                planStart = pose.Current.NearestCell;
                if (!check.Succeeded || check.RegisteredCacheCell is null || !map.Topology.IsWalkable(planStart) ||
                    map.Coast?.DockMask.Contains(planStart) == true || planStart.ManhattanDistance(dry) > 1 ||
                    exclusions?.Contains(planStart) == true ||
                    !(Math.Abs(pose.Current.ElevationM - map.Topology.GetCell(dry)!.HeightMeters) <= NavigationTopology.MinimumJumpMeters))
                    throw new InvalidOperationException("无法确认已离开池边。");
            }
            else
            {
                var start = planStart;
                int samples = Math.Max(1, start.ManhattanDistance(dry) * 2);
                for (int i = 0; i <= samples; i++)
                {
                    var c = new GridCell((int)Math.Round(start.Col + (dry.Col - start.Col) * i / (double)samples),
                        (int)Math.Round(start.Row + (dry.Row - start.Row) * i / (double)samples));
                    var raw = map.Topology.GetRawEvidence(c);
                    if (!map.Topology.Contains(c) || map.Coast?.DockMask.Contains(c) == true || exclusions?.Contains(c) == true ||
                        map.Perception is not { } mask || mask.HardColliders[c.Row, c.Col] || mask.InlandWater[c.Row, c.Col] ||
                        !(raw.Coverage >= .8) || !float.IsFinite(raw.HeightMeters) || raw.HeightMeters < -.7 || raw.HeightMeters > .2)
                        throw new InvalidOperationException($"无法确认返回陆地的路线经过安全浅滩 (start={start}, dry={dry}, failCell={c}, cov={raw.Coverage:F2}, h={raw.HeightMeters:F2}).");
                }
                for (int attempt = 0; attempt < 8 && !map.Topology.IsWalkable(pose.Current.NearestCell); attempt++)
                {
                    double distance = double.Hypot(dry.Col - pose.Current.GridCol, dry.Row - pose.Current.GridRow);
                    var recovery = await mover.WalkAlongWorldYawAsync(WaterlinePatrolPlanner.Yaw(
                        dry.Col - pose.Current.GridCol, dry.Row - pose.Current.GridRow),
                        Math.Min(6, distance) * NavigationMath.MetersPerCell,
                        verifyEndpointWithMap: true, ct: ct).ConfigureAwait(false);
                    diag.SaveJson($"dry_recovery_{attempt}.json", new { pose.Current, recovery });
                    if (recovery.Aborted || !pose.Current.IsCacheRegistered ||
                        double.Hypot(dry.Col - pose.Current.GridCol, dry.Row - pose.Current.GridRow) > distance + 1)
                        throw new InvalidOperationException("定位结果未显示角色向内陆移动。");
                }
                if (!map.Topology.IsWalkable(pose.Current.NearestCell)) throw new InvalidOperationException("返回陆地的尝试次数已达上限。");
                planStart = pose.Current.NearestCell;
            }
        }
        return planStart;
    }

    public async Task<InlandPatrolResult> RunDryRunAsync(CancellationToken ct = default,
        Func<CancellationToken, Task>? onArrival = null, bool preserveCameraPitch = false)
    {
        var diag = NavDiagnosticSession.Create("inland_patrol_dryrun");
        int visited = 0, planned = 0;
        try
        {
            if (!island.EnsureLoaded() || island.Map is not { } map)
                throw new InvalidOperationException("未加载本地只读岛屿缓存，无法执行内陆多池巡视。");
            if (!island.HasAtlas)
                throw new InvalidOperationException("缺少 1:1 对齐底图 live_stitched_square.png（请在「地图扫描」页完成一次大地图扫描，同步缓存不生成该底图）。");
            if (!preserveCameraPitch)
            {
                var pitch = await camera.LockTopDownPitchAsync(ct: ct).ConfigureAwait(false);
                if (!pitch.Succeeded) throw new InvalidOperationException(pitch.Message);
            }
            var planStart = await PrepareBankStartAsync(map, diag, onArrival is not null, ct).ConfigureAwait(false);
            var ponds = PondPlanner.Cluster(map).Where(p => p.Stands.Count > 0).ToArray();
            if (ponds.Length == 0) throw new InvalidOperationException("未找到安全的池边停靠点。");
            var tour = PondPlanner.Tour(new NavigationPlanner(map.Topology, island.DynamicObstacles),
                planStart, ponds, ponds.Length, ct);
            planned = tour.Count;
            if (planned == 0) throw new InvalidOperationException("未找到可以到达的池岸。");
            if (tour.Count < ponds.Length)
                logger?.LogWarning("[InlandPatrol] {Reachable}/{Total} ponds reachable from ({Col},{Row}); patrolling reachable ponds.",
                    tour.Count, ponds.Length, planStart.Col, planStart.Row);
            else
                logger?.LogInformation("[InlandPatrol] Planned {Count} inland pond legs from ({Col},{Row}).",
                    tour.Count, planStart.Col, planStart.Row);
            diag.SaveJson("inland_plan.json", tour);
            var currentStart = planStart;
            foreach (var leg in tour)
            {
                MapReprobeObservation? fix = null;
                GridCell current = default;
                double bankErrCells = double.PositiveInfinity;
                bool dry = false;
                async Task CorrectStandAsync()
                {
                    double corrDistM = Math.Min(bankErrCells * map.Topology.Scope.Grid.MetersPerCell, .75);
                    var nudge = await mover.WalkAlongWorldYawAsync(
                        WaterlinePatrolPlanner.Yaw(leg.Stand.Cell.Col - pose.Current.GridCol, leg.Stand.Cell.Row - pose.Current.GridRow),
                        corrDistM, enableLowFreqReprobe: false, verifyEndpointWithMap: false, ct: ct).ConfigureAwait(false);
                    if (nudge.Aborted) throw new OperationCanceledException("Pond arrival correction interrupted.", ct);
                    if (!nudge.Succeeded) throw new InvalidOperationException(nudge.Message);
                }

                for (int arrivalAttempt = 0; arrivalAttempt < 2; arrivalAttempt++)
                {
                    if (arrivalAttempt == 0)
                    {
                        var navStart = map.Topology.IsWalkable(pose.Current.NearestCell) ? pose.Current.NearestCell : currentStart;
                        var result = await navigation.NavigateToCellAsync(detector.FindMainWindowHandle(),
                            navStart, leg.Stand.Cell, LabMoveMode.Walk, null, diag, [], ct,
                            arrivalToleranceCells: 1.0, requireVerifiedArrival: true).ConfigureAwait(false);
                        if (result.Aborted) throw new OperationCanceledException(result.Note, ct);
                        if (!result.Reached) throw new InvalidOperationException(result.Note);
                    }

                    // A verified final segment or initial anchor already measured this stand.
                    if (arrivalAttempt > 0 || !pose.Current.IsCacheRegistered || pose.Current.DistanceSinceLastReprobeM > 0)
                    {
                        fix = await pose.ReprobeViaMapAsync(preserveCameraYaw: true, diagnostics: diag, ct: ct,
                            centerPlayerForElevation: true).ConfigureAwait(false);
                        if (!fix.Succeeded || fix.RegisteredCacheCell is null)
                            throw new InvalidOperationException("无法确认池边到达位置。");
                    }

                    current = pose.Current.NearestCell;
                    bankErrCells = double.Hypot(pose.Current.GridCol - leg.Stand.Cell.Col, pose.Current.GridRow - leg.Stand.Cell.Row);
                    double standH = map.Topology.GetCell(leg.Stand.Cell)!.HeightMeters;
                    bool onDryBank = IsSafeDryInlandBank(map, current, standH);
                    dry = onDryBank && bankErrCells <= WaterlinePatrolPlanner.BankToleranceCells &&
                        Math.Abs(pose.Current.ElevationM - standH) < .25;

                    if (dry || arrivalAttempt > 0 || !onDryBank || bankErrCells > 1.8 || bankErrCells <= .25)
                        break;

                    logger?.LogInformation("[InlandPatrol] Pond #{Id} arrival check needs correction (cell={Cell}, elev={Elev:F2}m, err={Err:F2}c); stepping toward stand ({StandCol},{StandRow}).",
                        leg.BodyId, current, pose.Current.ElevationM, bankErrCells, leg.Stand.Cell.Col, leg.Stand.Cell.Row);
                    await CorrectStandAsync().ConfigureAwait(false);
                    if (map.Topology.IsWalkable(current)) currentStart = current;
                }

                diag.SaveJson($"pond_{leg.BodyId}_arrival.json", new { fix, pose.Current, leg.Stand, BankErrCells = bankErrCells, Dry = dry });
                if (!dry) throw new InvalidOperationException($"池边定位结果不符合安全要求 (err={bankErrCells:F2}c, cell={current}, elev={pose.Current.ElevationM:F2}m).");
                double bankYaw = WaterlinePatrolPlanner.Yaw(leg.Stand.Water.Col - pose.Current.GridCol,
                    leg.Stand.Water.Row - pose.Current.GridRow);
                if (onArrival is not null)
                {
                    double height = map.Topology.GetCell(leg.Stand.Cell)!.HeightMeters;
                    double Margin() => WaterlinePatrolPlanner.DistanceToWaterCell(pose.Current.GridCol, pose.Current.GridRow,
                        leg.Stand.Water, map.Topology.Scope.Grid.MetersPerCell);
                    bool Dry() => IsSafeDryInlandBank(map, pose.Current.NearestCell, height) &&
                        Math.Abs(pose.Current.ElevationM - height) < .25 && Margin() > .25;
                    if (!Dry()) throw new InvalidOperationException("转向前与水面的距离不足。");
                    await camera.FaceBankAsync(bankYaw, Dry, Margin, diag, ct).ConfigureAwait(false);
                    bankErrCells = double.Hypot(pose.Current.GridCol - leg.Stand.Cell.Col, pose.Current.GridRow - leg.Stand.Cell.Row);
                    bool closerToWater = (pose.Current.GridCol - leg.Stand.Cell.Col) * (leg.Stand.Water.Col - leg.Stand.Cell.Col) +
                        (pose.Current.GridRow - leg.Stand.Cell.Row) * (leg.Stand.Water.Row - leg.Stand.Cell.Row) > 0;
                    if (Dry() && bankErrCells is > WaterlinePatrolPlanner.BankToleranceCells and <= 1.8 &&
                        (closerToWater || Margin() > 1.0))
                    {
                        logger?.LogInformation("[InlandPatrol] Facing drift {Error:F2}c, correcting once.", bankErrCells);
                        await CorrectStandAsync().ConfigureAwait(false);
                        // The short WASD correction changes the body bearing only. Keep the measured camera yaw.
                        var corrected = await pose.ReprobeViaMapAsync(preserveCameraYaw: true, diagnostics: diag, ct: ct,
                            centerPlayerForElevation: true).ConfigureAwait(false);
                        if (!corrected.Succeeded || corrected.RegisteredCacheCell is null || !Dry())
                            throw new InvalidOperationException("池边站位调整不安全。");
                    }
                    current = pose.Current.NearestCell;
                    bankErrCells = double.Hypot(pose.Current.GridCol - leg.Stand.Cell.Col, pose.Current.GridRow - leg.Stand.Cell.Row);
                    double margin = Margin();
                    logger?.LogInformation("[InlandPatrol] Bank err={Error:F2}c margin={Margin:F2}m", bankErrCells, margin);
                    if (!Dry() || !(bankErrCells <= WaterlinePatrolPlanner.BankToleranceCells) || !(margin <= 1.35))
                        throw new InvalidOperationException("转向后偏离池边安全站位。");
                }
                else
                {
                    var facing = await mover.FaceWorldYawAsync(bankYaw, pulseMs: 55, verifyWithMap: false,
                        allowCameraMicroNudge: false, ct: ct).ConfigureAwait(false);
                    if (!facing.Succeeded) throw new InvalidOperationException(facing.Message);
                }
                using var frame = AutomationFrameHelper.CaptureClientFrame(detector.FindMainWindowHandle(), out _);
                diag.SaveFrame(frame, $"pond_{leg.BodyId}_facing_water");
                visited++;
                currentStart = current;
                logger?.LogInformation("[InlandPatrol] Arrived pond #{Id} ({Visited}/{Planned}) at ({Col},{Row}) elev={Elev:F2}m err={Err:F2}c",
                    leg.BodyId, visited, planned, current.Col, current.Row, pose.Current.ElevationM, bankErrCells);
                diag.SaveJson($"pond_{leg.BodyId}.json", new { leg.BodyId, Target = leg.Stand, Actual = current,
                    pose.Current.ElevationM, BankErrCells = bankErrCells, Dry = dry, Succeeded = true });
                WaterFacingYawDeg = WaterlinePatrolPlanner.Yaw(leg.Stand.Water.Col - pose.Current.GridCol,
                    leg.Stand.Water.Row - pose.Current.GridRow);
                if (onArrival is not null) await onArrival(ct).ConfigureAwait(false);
                if (map.Topology.IsWalkable(pose.Current.NearestCell)) currentStart = pose.Current.NearestCell;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "[InlandPatrol] Aborted with error after {Visited}/{Planned} ponds.", visited, planned);
            throw;
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(owner);
            diag.SaveJson("inland_summary.json", new { PlannedStops = planned, VisitedStops = visited,
                OwnedKeysCount = HardwareInputSimulator.GetOwnedKeys().Count });
        }
        return new(planned, visited, diag.DirectoryPath, HardwareInputSimulator.GetOwnedKeys().Count);
    }

    // Registration can round a position just inside the lower terrace onto the step face.
    // Retreat only toward that nearby lower landing, never across the step.
    internal static GridCell? FindStepRetreat(OfflineNavigationMap map, NavigationPose pose, IReadOnlySet<GridCell>? blocked)
    {
        var t = map.Topology;
        var start = pose.NearestCell;
        if (!pose.IsCacheRegistered || pose.DistanceSinceLastReprobeM != 0 || !t.Contains(start) || t.IsWalkable(start) ||
            map.Perception is not { } mask || map.Surface1Coverage is not { } surface) return null;
        bool Clear(GridCell c) => t.Contains(c) && !t.IsStairProtected(c) && blocked?.Contains(c) != true &&
            !mask.HardColliders[c.Row, c.Col] && !mask.InlandWater[c.Row, c.Col] &&
            mask.BuildingPerimeter?[c.Row, c.Col] != true && mask.Surface1Clearance?[c.Row, c.Col] != true &&
            map.Coast?.Ocean[c.Row, c.Col] != true && map.Coast?.DockMask.Contains(c) != true;
        var raw = t.GetRawEvidence(start);
        if (!Clear(start) || !(raw.Coverage >= .4f && surface[start.Row, start.Col] >= .25f &&
            Math.Abs(raw.HeightMeters - pose.ElevationM) < .1)) return null;
        foreach (var (dx, dy) in new[] { (0, 1), (0, -1), (1, 0), (-1, 0) })
        {
            if ((pose.GridCol - start.Col) * dx + (pose.GridRow - start.Row) * dy < .3) continue;
            var low = new GridCell(start.Col + dx, start.Row + dy);
            var high = new GridCell(start.Col - dx, start.Row - dy);
            if (Clear(low) && Clear(high) && t.GetCell(low) is { } a && t.GetCell(high) is { } b &&
                surface[low.Row, low.Col] >= .85f && surface[high.Row, high.Col] >= .85f &&
                b.HeightMeters - a.HeightMeters is > NavigationTopology.MinimumJumpMeters and <= NavigationTopology.MaximumJumpMeters &&
                Math.Abs((a.HeightMeters + b.HeightMeters) / 2 - raw.HeightMeters) < .08 &&
                t.GetEdges(low).Any(e => e.Kind == NavigationEdgeKind.Ground &&
                    e.To == new GridCell(low.Col + dx, low.Row + dy) && Clear(e.To))) return low;
        }
        return null;
    }

    internal static GridCell? FindRimExit(OfflineNavigationMap map, GridCell start, IReadOnlySet<GridCell>? blocked, double height)
    {
        var t = map.Topology;
        if (!t.Contains(start) || map.Perception is not { } mask || mask.InlandWater[start.Row, start.Col] ||
            mask.HardColliders[start.Row, start.Col] || map.Coast?.DockMask.Contains(start) == true ||
            !double.IsFinite(height) || blocked?.Contains(start) == true) return null;
        // A half-height cell can sit between two terraces. Neither landing is a verified walking edge.
        var raw = t.GetRawEvidence(start);
        if (!(raw.Coverage > 0) || !float.IsFinite(raw.HeightMeters)) return null;
        GridCell[] adjacent = [new(start.Col, start.Row - 1), new(start.Col + 1, start.Row),
            new(start.Col, start.Row + 1), new(start.Col - 1, start.Row)];
        return adjacent.Where(c => t.GetCell(c) is { } node && !t.IsStairProtected(c) &&
                blocked?.Contains(c) != true && map.Coast?.DockMask.Contains(c) != true &&
                map.Coast?.Ocean[c.Row, c.Col] != true && !mask.HardColliders[c.Row, c.Col] && !mask.InlandWater[c.Row, c.Col] &&
                Math.Abs(height - node.HeightMeters) <= NavigationTopology.MinimumJumpMeters &&
                Math.Abs(raw.HeightMeters - node.HeightMeters) <= NavigationTopology.MinimumJumpMeters)
            .OrderBy(c => t.GetSoftCost(c)).Select(c => (GridCell?)c).FirstOrDefault();
    }

    internal static GridCell? FindBankExit(OfflineNavigationMap map, GridCell start, IReadOnlySet<GridCell> blocked, double height)
    {
        if (!IsSafeDryInlandBank(map, start, height) || !double.IsFinite(height)) return null;
        bool Clear(NavigationEdge e) => IsClearGroundEdge(map, blocked, height, e);
        return map.Topology.GetEdges(start).Where(Clear)
            .OrderByDescending(e => map.Topology.GetEdges(e.To).Count(Clear))
            .ThenBy(e => map.Topology.GetSoftCost(e.To))
            .Select(e => (GridCell?)e.To).FirstOrDefault();
    }

    private static bool IsClearGroundEdge(OfflineNavigationMap map, IReadOnlySet<GridCell> blocked, double height,
        NavigationEdge e) => e.Kind == NavigationEdgeKind.Ground && !blocked.Contains(e.To) &&
        e.To.ManhattanDistance(e.From) == 1 && IsSafeDryInlandBank(map, e.To, height) &&
        map.Topology.GetCell(e.To) is { } node && Math.Abs(node.HeightMeters - height) < .25;

    internal static double BankExitDistance(OfflineNavigationMap map, IReadOnlySet<GridCell> blocked, double height,
        GridCell start, GridCell exit, double col, double row)
    {
        int dc = exit.Col - start.Col, dr = exit.Row - start.Row;
        double cells = (exit.Col - col) * dc + (exit.Row - row) * dr;
        // Keep a straight hold through movement startup only if the next cell is also clear.
        var beyond = new GridCell(exit.Col + dc, exit.Row + dr);
        if (map.Topology.GetEdges(exit).Any(e => e.To == beyond && IsClearGroundEdge(map, blocked, height, e)))
            cells += 1;
        return Math.Min(.8, cells * map.Topology.Scope.Grid.MetersPerCell);
    }

    internal static bool IsSafeDryInlandBank(OfflineNavigationMap map, GridCell cell, double expectedHeightM)
    {
        if (!map.Topology.Contains(cell) || map.Perception is null) return false;
        if (map.Perception.InlandWater[cell.Row, cell.Col] ||
            map.Perception.HardColliders[cell.Row, cell.Col] ||
            map.Coast?.DockMask.Contains(cell) == true)
            return false;
        if (map.Topology.IsWalkable(cell)) return true;

        // A 1-cell sloped RiverBank rim immediately next to walkable same-tier ground is physically
        // dry grass at the pond rim; allow it if non-water, non-collider, and same elevation.
        var raw = map.Topology.GetRawEvidence(cell);
        if (float.IsFinite(raw.HeightMeters) && double.IsFinite(expectedHeightM) &&
            Math.Abs(raw.HeightMeters - expectedHeightM) > 0.35)
            return false;
        for (int dr = -1; dr <= 1; dr++)
            for (int dc = -1; dc <= 1; dc++)
            {
                if (Math.Abs(dr) + Math.Abs(dc) != 1) continue;
                var n = new GridCell(cell.Col + dc, cell.Row + dr);
                if (map.Topology.GetCell(n) is { } node &&
                    (!double.IsFinite(expectedHeightM) || Math.Abs(node.HeightMeters - expectedHeightM) < 0.25))
                    return true;
            }
        return false;
    }
}
