using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Navigation;

// Observation is read-only and can run during travel. Only handlers receive input ownership.
public sealed record ShorelineObserver(Func<WaterlineStop, CancellationToken, Task<bool>> ObserveAsync,
    Func<WaterlineStop, CancellationToken, Task> HandleAsync);

public interface IShorelineSession
{
    Task<int> SweepShorelineAsync(bool coastal, IReadOnlyList<ShorelineObserver> observers, CancellationToken ct);
}

public sealed partial class UniversalPatrolSession
{
    public async Task<int> SweepShorelineAsync(bool coastal, IReadOnlyList<ShorelineObserver> observers, CancellationToken ct)
    {
        var diag = NavDiagnosticSession.Create("shoreline_sweep");
        int samples = 0, misses = 0;
        try
        {
            ThrowIfInterrupted(ct, "Shoreline sweep interrupted.");
            if (!_island.EnsureLoaded() || _island.Map is not { Perception: not null } map || !_island.HasAtlas)
                throw new InvalidOperationException("沿岸巡视需要岛屿缓存和地形数据，请先在「地图扫描」中完成扫描。");
            var hwnd = _detector.FindMainWindowHandle();
            if (!_pose.Current.IsPitchLocked)
            {
                var pitch = await _camera.LockTopDownPitchAsync(ct: ct).ConfigureAwait(false);
                if (!pitch.Succeeded) throw new InvalidOperationException(pitch.Message);
            }
            var origin = _pose.Current is { IsCacheRegistered: true, IsAnchored: true, DistanceSinceLastReprobeM: 0 } measured
                ? measured.NearestCell
                : await _inland.PrepareBankStartAsync(map, diag, true, ct).ConfigureAwait(false);
            var route = await Task.Run(() => ShorelinePlanner.Sweep(map, origin, coastal, _island.DynamicObstacles, ct), ct)
                .ConfigureAwait(false);
            if (route.Count == 0) throw new InvalidOperationException("从当前位置无法到达岸边。");
            diag.SaveJson("shoreline.json", route);
            _logger.LogInformation("[Shoreline] Coastal={Coastal} planned={Count}", coastal, route.Count);
            var trail = new List<GridCell> { origin };
            var contacts = new List<GridCell>();
            var avoid = coastal ? null : new HashSet<GridCell>();
            foreach (var stop in route)
            {
                ThrowIfInterrupted(ct, "Shoreline sweep interrupted before movement.");
                var start = _pose.Current;
                double dc = stop.Cell.Col - start.GridCol, dr = stop.Cell.Row - start.GridRow;
                double meters = double.Hypot(dc, dr) * map.Topology.Scope.Grid.MetersPerCell;
                bool local = meters <= 3.2 && ClearShoreChord(map, start, stop.Cell, _island.DynamicObstacles, avoid);
                Task<List<ShorelineObserver>>? scan = null;
                bool stalled = false;
                if (local)
                {
                    await OrientAsync(stop.WaterFacingYawDeg).ConfigureAwait(false);
                    // The calibration pulse can change both the start cell and the safe chord.
                    start = _pose.Current;
                    dc = stop.Cell.Col - start.GridCol;
                    dr = stop.Cell.Row - start.GridRow;
                    meters = double.Hypot(dc, dr) * map.Topology.Scope.Grid.MetersPerCell;
                    local = meters <= 3.2 && ClearShoreChord(map, start, stop.Cell, _island.DynamicObstacles, avoid);
                }
                if (local)
                {
                    if (meters > .25)
                    {
                        // Start inference once travel is underway. Never block a key-up on the model.
                        bool Yield()
                        {
                            if (scan is null && _pose.Current.DistanceSinceLastReprobeM > start.DistanceSinceLastReprobeM + .12)
                                scan = Task.Run(() => ObserveShoreAsync(observers, stop, ct), ct);
                            // Interest belongs to the planned stand. Stopping at first sight can leave it meters away.
                            return scan is { IsCompleted: true, IsCompletedSuccessfully: false };
                        }
                        try
                        {
                            var move = await _mover.WalkAlongWorldYawAsync(WaterlinePatrolPlanner.Yaw(dc, dr), meters,
                                enableLowFreqReprobe: false, verifyEndpointWithMap: false, ct: ct, shouldYieldMove: Yield)
                                .ConfigureAwait(false);
                            if (move.Aborted) throw new OperationCanceledException(move.Message, ct);
                            if (!move.Succeeded && !move.Yielded && !move.Stalled) throw new InvalidOperationException(move.Message);
                            stalled = move.Stalled;
                        }
                        finally { if (scan is not null) await scan.ConfigureAwait(false); }
                    }
                }
                else
                {
                    // Transfers across gaps and between bodies use the normal path and contact recovery.
                    if (start.DistanceSinceLastReprobeM > 0) await MeasureAsync().ConfigureAwait(false);
                    bool HasView() => HasNearbyBankView(map, stop, _pose.Current, _island.DynamicObstacles);
                    if (!HasView())
                    {
                        var leg = await _coast.NavigateToCellAsync(hwnd, _pose.Current.NearestCell, stop.Cell,
                            LabMoveMode.Walk, null, diag, trail, ct, 1, true, coastalGoal: coastal,
                            recentContacts: contacts, canObserve: coastal ? null : HasView, avoid: avoid).ConfigureAwait(false);
                        if (leg.Aborted)
                        {
                            _logger.LogWarning("[Shoreline] Transfer interrupted. {Reason}", leg.Note);
                            throw new OperationCanceledException(leg.Note, ct);
                        }
                        if (!leg.Reached && !HasView())
                        {
                            _logger.LogWarning("[Shoreline] Missed {Cell}: {Reason}", stop.Cell, leg.Note);
                            if (!CanCorrectShoreStand(map, stop, _pose.Current, _island.DynamicObstacles, avoid))
                            {
                                if (++misses >= 3) throw new InvalidOperationException(leg.Note);
                                continue;
                            }
                        }
                    }
                    double viewYaw = stop.Water is { } target ? WaterlinePatrolPlanner.Yaw(
                        target.Col - _pose.Current.GridCol, target.Row - _pose.Current.GridRow) : stop.WaterFacingYawDeg;
                    await OrientAsync(viewYaw).ConfigureAwait(false);
                }
                ReleaseInputs();
                ThrowIfInterrupted(ct, "Shoreline observation interrupted.");
                var interested = await (scan ?? ObserveShoreAsync(observers, stop, ct)).ConfigureAwait(false);
                if (stalled || _pose.ShouldReprobe(distanceThresholdM: coastal ? 6 : 3, maxUncertaintyCells: coastal ? 1.3 : .9) ||
                    (interested.Count > 0 && _pose.Current.DistanceSinceLastReprobeM > 0))
                    await MeasureAsync().ConfigureAwait(false);
                misses = 0;
                int handled = 0;
                int corrections = 0;
                foreach (var observer in interested)
                {
                    ThrowIfInterrupted(ct, "Interrupted before shoreline handoff.");
                    double Margin() => stop.Water is { } w
                        ? WaterlinePatrolPlanner.DistanceToWaterCell(_pose.Current.GridCol, _pose.Current.GridRow, w, map.Topology.Scope.Grid.MetersPerCell)
                        : WaterlinePatrolPlanner.OceanMargin(map, _pose.Current.GridCol, _pose.Current.GridRow);
                    bool Dry() => VerifiedShoreStand(map, stop, _pose.Current, Margin());
                    while (!Dry() && corrections < (coastal ? 2 : 1) &&
                        CanCorrectShoreStand(map, stop, _pose.Current, _island.DynamicObstacles, avoid))
                    {
                        corrections++;
                        var p = _pose.Current;
                        double x = stop.Cell.Col - p.GridCol, y = stop.Cell.Row - p.GridRow;
                        double distance = Math.Min(.75, double.Hypot(x, y) * map.Topology.Scope.Grid.MetersPerCell);
                        var step = await _mover.WalkAlongWorldYawAsync(WaterlinePatrolPlanner.Yaw(x, y), distance,
                            enableLowFreqReprobe: false, verifyEndpointWithMap: false, ct: ct).ConfigureAwait(false);
                        if (step.Aborted) throw new OperationCanceledException(step.Message, ct);
                        await MeasureAsync().ConfigureAwait(false);
                        if (!step.Succeeded || double.Hypot(_pose.Current.GridCol - stop.Cell.Col,
                            _pose.Current.GridRow - stop.Cell.Row) >= double.Hypot(x, y) - .1) break;
                    }
                    if (!Dry())
                    {
                        _logger.LogWarning("[Shoreline] Outside measured stand window. Margin={Margin:F2}m Corrections={Corrections}", Margin(), corrections);
                        break;
                    }
                    // A forward body pulse can push a measured coastal stand outside the narrow water window.
                    if (!coastal)
                    {
                        var face = await _camera.FaceBankAsync(stop.WaterFacingYawDeg, Dry, Margin, diag, ct).ConfigureAwait(false);
                        if (!face.Succeeded || !Dry()) break;
                    }
                    var facing = stop.Water is { } water ? stop with { WaterFacingYawDeg = WaterlinePatrolPlanner.Yaw(
                        water.Col - _pose.Current.GridCol, water.Row - _pose.Current.GridRow) } : stop;
                    await AlignStationaryYawAsync(facing.WaterFacingYawDeg, ct).ConfigureAwait(false);
                    ReleaseInputs();
                    if (!Dry()) break;
                    _logger.LogInformation("[Shoreline] Handoff Margin={Margin:F2}m Corrections={Corrections}", Margin(), corrections);
                    await observer.HandleAsync(facing, ct).ConfigureAwait(false);
                    handled++;
                }
                _logger.LogInformation("[Shoreline] Sample={Index} Moving={Moving} Interested={Count} Handled={Handled} Opens={Opens} Cell={Cell}",
                    ++samples, scan is not null, interested.Count, handled, _pose.TotalMapOpens, _pose.Current.NearestCell);
            }
            return samples;

            async Task OrientAsync(double yaw)
            {
                // Large unmeasured turns can reverse the next leg on a narrow dike.
                if (NeedsSweepCalibration(_camera.HasBankScale, _pose.Current.CameraYawDeg, yaw) ||
                    (!coastal && Math.Abs(NavigationMath.WrapDeg180(yaw - _pose.Current.CameraYawDeg)) >= 90))
                {
                    if (_pose.Current.DistanceSinceLastReprobeM > 0) await MeasureAsync().ConfigureAwait(false);
                    async Task RecoverRimAsync(GridCell? retryExit = null)
                    {
                        var p = _pose.Current;
                        if (coastal || !p.IsCacheRegistered || p.DistanceSinceLastReprobeM != 0 ||
                            map.Topology.IsWalkable(p.NearestCell) || !map.Topology.Contains(p.NearestCell) ||
                            map.Coast?.Ocean[p.NearestCell.Row, p.NearestCell.Col] == true) return;
                        var blocked = _island.DynamicObstacles?.GetBlockedCells(map.Topology);
                        var exit = InlandPatrolExecutor.FindRimExit(map, p.NearestCell, blocked, p.ElevationM)
                            ?? InlandPatrolExecutor.FindStepRetreat(map, p, blocked);
                        if (exit is { } cell && avoid?.Contains(cell) != true && (retryExit is null || retryExit == cell))
                        {
                            double x = cell.Col - p.GridCol, y = cell.Row - p.GridRow;
                            var step = await _mover.WalkAlongWorldYawAsync(WaterlinePatrolPlanner.Yaw(x, y),
                                Math.Min(.9, double.Hypot(x, y) * map.Topology.Scope.Grid.MetersPerCell),
                                enableLowFreqReprobe: false, verifyEndpointWithMap: false, ct: ct).ConfigureAwait(false);
                            if (step.Aborted) throw new OperationCanceledException(step.Message, ct);
                            await MeasureAsync().ConfigureAwait(false);
                            if (!step.Succeeded || _pose.Current.NearestCell.ManhattanDistance(cell) > 1 ||
                                (_pose.Current.NearestCell != p.NearestCell &&
                                 Math.Abs(_pose.Current.ElevationM - map.Topology.GetCell(cell)!.HeightMeters) >= .25))
                                throw new InvalidOperationException("无法确认已回到同层池岸。");
                            // A short hold can end during movement startup. Revalidate the same exit once.
                            if (retryExit is null && _pose.Current.NearestCell == p.NearestCell &&
                                double.Hypot(cell.Col - _pose.Current.GridCol, cell.Row - _pose.Current.GridRow) < double.Hypot(x, y))
                                await RecoverRimAsync(cell).ConfigureAwait(false);
                        }
                    }
                    bool Dry() => CanCalibrateView(map, _pose.Current, _island.DynamicObstacles);
                    await RecoverRimAsync().ConfigureAwait(false);
                    if (!Dry()) throw new InvalidOperationException("无法确认安全站位，已停止镜头校准。");
                    // Use only the reverse pulse while establishing scale, including at a narrow rim.
                    var fix = await _camera.FaceBankAsync(yaw, Dry, margin: null, diag, ct).ConfigureAwait(false);
                    if (fix.Succeeded && fix.RegisteredCacheCell.HasValue) await RecoverRimAsync().ConfigureAwait(false);
                    if (!fix.Succeeded || !Dry()) throw new InvalidOperationException("镜头校准时偏离安全站位。");
                }
                await AlignStationaryYawAsync(yaw, ct).ConfigureAwait(false);
            }

            async Task MeasureAsync()
            {
                var fix = await _pose.ReprobeViaMapAsync(preserveCameraYaw: true, diagnostics: diag, ct: ct).ConfigureAwait(false);
                if (!fix.Succeeded || fix.RegisteredCacheCell is null) throw new InvalidOperationException(fix.Message);
            }
        }
        finally { ReleaseInputs(); }
    }

    internal static bool NeedsSweepCalibration(bool calibrated, double current, double target) =>
        !calibrated && Math.Abs(NavigationMath.WrapDeg180(target - current)) >= 45;

    internal static bool CanCalibrateView(OfflineNavigationMap map, NavigationPose p, DynamicObstacleStore? obstacles)
    {
        var c = p.NearestCell;
        return p.IsCacheRegistered && p.DistanceSinceLastReprobeM == 0 && map.Topology.GetCell(c) is { } ground &&
            Math.Abs(p.ElevationM - ground.HeightMeters) < .25 && !map.Topology.IsStairProtected(c) &&
            InlandPatrolExecutor.IsSafeDryInlandBank(map, c, p.ElevationM) && map.Coast?.Ocean[c.Row, c.Col] != true &&
            obstacles?.GetBlockedCells(map.Topology).Contains(c) != true;
    }

    internal static async Task<List<ShorelineObserver>> ObserveShoreAsync(IReadOnlyList<ShorelineObserver> observers,
        WaterlineStop stop, CancellationToken ct)
    {
        var interested = new List<ShorelineObserver>();
        foreach (var observer in observers)
        {
            ct.ThrowIfCancellationRequested();
            if (await observer.ObserveAsync(stop, ct).ConfigureAwait(false)) interested.Add(observer);
        }
        return interested;
    }

    // A stationary camera can see across a sloped bank even when cutting that corner on foot is unsafe.
    internal static bool HasNearbyBankView(OfflineNavigationMap map, WaterlineStop stop, NavigationPose p,
        DynamicObstacleStore? obstacles)
    {
        var t = map.Topology;
        if (stop.Water is not { } w || !p.IsCacheRegistered || p.DistanceSinceLastReprobeM != 0 ||
            map.Perception is not { } mask || !t.Contains(w) || !mask.InlandWater[w.Row, w.Col] ||
            !t.IsWalkable(p.NearestCell) || t.IsStairProtected(p.NearestCell) ||
            t.GetCell(stop.Cell) is not { } stand || !(Math.Abs(p.ElevationM - stand.HeightMeters) < .25) ||
            double.Hypot(p.GridCol - stop.Cell.Col, p.GridRow - stop.Cell.Row) > 2.5 ||
            WaterlinePatrolPlanner.DistanceToWaterCell(p.GridCol, p.GridRow, w, t.Scope.Grid.MetersPerCell) is not (> .25 and <= 1.8))
            return false;
        var blocked = obstacles?.GetBlockedCells(t);
        double dx = w.Col - p.GridCol, dy = w.Row - p.GridRow;
        int steps = (int)Math.Ceiling(double.Hypot(dx, dy) * 4);
        for (int i = 0; i < steps; i++)
        {
            var c = new GridCell((int)Math.Round(p.GridCol + dx * i / steps), (int)Math.Round(p.GridRow + dy * i / steps));
            if (mask.HardColliders[c.Row, c.Col] || blocked?.Contains(c) == true || map.Coast?.DockMask.Contains(c) == true ||
                map.Coast?.Ocean[c.Row, c.Col] == true) return false;
            if (mask.InlandWater[c.Row, c.Col]) return i > 0;
            var raw = t.GetRawEvidence(c);
            if (!(raw.Coverage > 0) || !(Math.Abs(raw.HeightMeters - stand.HeightMeters) < .25)) return false;
        }
        return true;
    }

    internal static bool CanCorrectShoreStand(OfflineNavigationMap map, WaterlineStop stop, NavigationPose p,
        DynamicObstacleStore? obstacles, IReadOnlySet<GridCell>? avoid = null)
    {
        double error = double.Hypot(p.GridCol - stop.Cell.Col, p.GridRow - stop.Cell.Row);
        return p.IsCacheRegistered && p.DistanceSinceLastReprobeM == 0 && error > .25 &&
            error <= (stop.Water is null ? 3.5 : 1.8) &&
            map.Topology.GetCell(stop.Cell) is { } node && Math.Abs(p.ElevationM - node.HeightMeters) < .25 &&
            ClearShoreChord(map, p, stop.Cell, obstacles, avoid, allowApron: stop.Water.HasValue);
    }

    internal static bool VerifiedShoreStand(OfflineNavigationMap map, WaterlineStop stop, NavigationPose p, double margin)
    {
        if (!p.IsCacheRegistered || p.DistanceSinceLastReprobeM != 0 || map.Perception is null ||
            !map.Topology.IsWalkable(p.NearestCell) || map.Coast?.DockMask.Contains(p.NearestCell) == true ||
            map.Coast?.Ocean[p.NearestCell.Row, p.NearestCell.Col] == true ||
            map.Perception.InlandWater[p.NearestCell.Row, p.NearestCell.Col] ||
            map.Perception.HardColliders[p.NearestCell.Row, p.NearestCell.Col]) return false;
        double error = double.Hypot(p.GridCol - stop.Cell.Col, p.GridRow - stop.Cell.Row);
        return stop.Water is null ? WaterlinePatrolPlanner.WithinCoastalArrivalWindow(error, margin) :
            error <= WaterlinePatrolPlanner.BankToleranceCells && margin is > .25 and <= 1.35 &&
            Math.Abs(p.ElevationM - map.Topology.GetCell(stop.Cell)!.HeightMeters) < .25;
    }

    internal static bool ClearShoreChord(OfflineNavigationMap map, NavigationPose p, GridCell goal, DynamicObstacleStore? obstacles,
        IReadOnlySet<GridCell>? avoid = null, bool allowApron = false)
    {
        var t = map.Topology;
        var blocked = obstacles?.GetBlockedCells(t);
        bool Ground(GridCell c) => t.IsWalkable(c) && blocked?.Contains(c) != true && map.Coast?.DockMask.Contains(c) != true &&
            map.Perception is { } mask && !mask.InlandWater[c.Row, c.Col] && !mask.HardColliders[c.Row, c.Col] &&
            map.Coast?.Ocean[c.Row, c.Col] != true && !t.IsStairProtected(c) && avoid?.Contains(c) != true &&
            (t.GetSoftCost(c) < 1.5 || (allowApron && map.Surface1Coverage is not null &&
                mask.BuildingPerimeter?[c.Row, c.Col] != true && mask.Surface1Clearance?[c.Row, c.Col] != true &&
                Math.Abs(t.GetRawEvidence(c).HeightMeters - p.ElevationM) < .25 && PondPlanner.ClearPavedApron(map, c)));
        bool Edge(GridCell a, GridCell b) => t.GetEdges(a).Any(e => e.To == b && e.Kind == NavigationEdgeKind.Ground);
        var prev = p.NearestCell;
        if (!Ground(prev)) return false;
        double dx = goal.Col - p.GridCol, dy = goal.Row - p.GridRow;
        int sx = Math.Sign(dx), sy = Math.Sign(dy);
        // Compare grid crossing times directly. Rounding a corner sample to even can hide one blocked side.
        while (prev != goal)
        {
            double tx = prev.Col == goal.Col ? double.PositiveInfinity : (prev.Col + .5 * sx - p.GridCol) / dx;
            double ty = prev.Row == goal.Row ? double.PositiveInfinity : (prev.Row + .5 * sy - p.GridRow) / dy;
            var c = new GridCell(prev.Col + (tx <= ty + 1e-9 ? sx : 0), prev.Row + (ty <= tx + 1e-9 ? sy : 0));
            if (!Ground(c)) return false;
            if (prev.Col != c.Col && prev.Row != c.Row)
            {
                var a = new GridCell(prev.Col, c.Row);
                var b = new GridCell(c.Col, prev.Row);
                if (!Ground(a) || !Ground(b) || !Edge(prev, a) || !Edge(a, c) || !Edge(prev, b) || !Edge(b, c)) return false;
            }
            else if (!Edge(prev, c)) return false;
            prev = c;
        }
        return true;
    }
}
