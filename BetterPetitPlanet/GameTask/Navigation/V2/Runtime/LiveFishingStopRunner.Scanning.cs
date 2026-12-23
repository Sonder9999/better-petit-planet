using System;
using BetterPetitPlanet.Core.Config;
using QuickScanResult = BetterPetitPlanet.GameTask.AutoFishing.AutoFishingService.QuickScanResult;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using OpenCvSharp;
using Serilog;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed partial class LiveFishingStopRunner
{
    private static readonly CoastApproachConfig DefaultApproach = new();
    private CoastApproachConfig Approach => TourSettings?.CoastApproach ?? DefaultApproach;
    private bool _confirmingApproach;
    private QuickScanResult? _approachHint;
    internal Func<Mat, FishingSampleContext, Func<double, double, bool>?, QuickScanResult>? QuickScan { get; init; } =
        actions is AutoFishingService service ? service.QuickScanFishShadowDetailed : null;

    private bool CanApproach(QuickScanResult scan) => !IsInland && scan.RawCount > 0 &&
        scan.BestConf >= Approach.MinConfidence && scan.BestNormX >= Approach.MinX && scan.BestNormX <= Approach.MaxX &&
        scan.BestNormY >= Approach.MinY && scan.BestNormY <= Approach.MaxY &&
        scan.BestDist >= FishingReelAssistEngine.BankPatrolMinDist && scan.BestDist <= Approach.MaxDistance;

    internal bool TryMoveScan(Mat frame)
    {
        if (_inOpportunisticFish || fishRound is not null || QuickScan is null)
            return false;
        long now = Environment.TickCount64;
        if (now < _moveScanCooldownUntilMs) return false;
        if (_twin?.Current is not { } pose || !pose.PositionValid || !pose.NorthTrusted || !pose.PitchLocked) return false;
        if (MoveScanStop is null && grid is not null && !IsNearCoastWater(grid, pose.State)) return false;
        double waterYaw = MoveScanStop?.WaterYawDeg ?? pose.State.CameraYawDeg;

        var sampleCtx = new FishingSampleContext(
            grid?.Metadata.Key.ToString() ?? "unknown",
            pose.State.Col, pose.State.Row, pose.State.Layer,
            waterYaw, pose.State.CameraYawDeg,
            "move_scan");
        using var scanning = Telemetry?.Measure(FishingActivity.Scan);
        long scanStartMs = Environment.TickCount64;
        Func<double, double, bool>? filter = IsInland && MoveScanStop is { } target
            ? (x, y) => InCastWindow(target, pose.State, x, y, grid, SideCastAllowed) : null;
        var scan = QuickScan(frame, sampleCtx, filter);
        long scanElapsedMs = Environment.TickCount64 - scanStartMs;
        if (scanElapsedMs > 420)
        {
            _consecutiveSlowMoveScans++;
            // Dynamically throttle cadence instead of permanently disabling MoveScan on a transient spike.
            long throttleMs = Math.Min(2500, scanElapsedMs * (1 + Math.Min(_consecutiveSlowMoveScans, 3)));
            _moveScanCooldownUntilMs = Environment.TickCount64 + throttleMs;
            if (_consecutiveSlowMoveScans == 3)
                Log.Debug("[MoveScan] Throttling mid-walk scan cadence to {ThrottleMs}ms due to inference latency ({LatencyMs}ms)",
                    throttleMs, scanElapsedMs);
        }
        else
        {
            _consecutiveSlowMoveScans = 0;
        }
        if (scan.RawCount > 0 && actions is AutoFishingService)
        {
            FishingHotspotRecorder.RecordShadow(
                grid?.Metadata.Key.ToString() ?? "unknown",
                pose.State.Col, pose.State.Row, pose.State.Layer,
                waterYaw, pose.State.CameraYawDeg,
                scan.RawCount, scan.CastableCount,
                scan.BestNormX, scan.BestNormY, scan.BestDist, scan.BestConf,
                "move_scan");
        }
        OnMoveScanSample?.Invoke(scan.HasCastable);
        bool approach = !scan.HasCenteredMoveTarget && CanApproach(scan);
        if (!scan.HasCenteredMoveTarget && !approach)
        {
            _moveScanConsecutiveHits = 0;
            return false;
        }
        bool immediate = scan.HasCenteredMoveTarget && scan.BestConf >= 0.58f &&
            scan.BestNormX is >= 0.14 and <= 0.86 && scan.BestNormY is >= 0.10 and <= 0.64;
        if (_confirmingApproach != approach || _lastMoveScanHitMs == long.MinValue ||
            now - _lastMoveScanHitMs > Approach.ConfirmWindowMs) _moveScanConsecutiveHits = 0;
        _confirmingApproach = approach;
        _lastMoveScanHitMs = now;
        if (!immediate && ++_moveScanConsecutiveHits < (approach ? Math.Max(2, Approach.ConfirmFrames) : 2)) return false;
        _moveScanConsecutiveHits = 0;
        _approachHint = approach ? scan : null;
        Log.Debug("[MoveScan] confirmed approach={Approach} nx={Nx:F2} ny={Ny:F2} dist={Dist:F2} conf={Conf:F2}",
            approach, scan.BestNormX, scan.BestNormY, scan.BestDist, scan.BestConf);
        return true;
    }

    internal async Task FishOpportunisticAsync(TwinFrame pose, CancellationToken ct)
    {
        if (_inOpportunisticFish || grid is null) return;
        _inOpportunisticFish = true;
        long moveScanStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var cell = CoastSweepRunner.StartCell(grid, pose.State);
            double waterYaw = MoveScanStop?.WaterYawDeg ?? pose.State.CameraYawDeg;
            var goal = new NavGoal(cell, 2.0, false, null) { AllowPerimeterStop = true };
            // During move-scan, the player is already physically stopped on live 3D shoreline;
            // allow casting even if 3-4 cells of dead-reckoning drift map pose onto an adjacent coast cell.
            bool safe = _recovery.IsSafeDryStandingCell(grid, cell, pose.State.ElevationM, allowPerimeterStop: true)
                        || (!IsInland && IsNearCoastWater(grid, pose.State));
            var arrival = new Arrival(goal, pose, null, 0, safe);
            var stop = MoveScanStop is { } target ? target with { Goal = goal }
                : new PatrolStop(goal, waterYaw, 0, ImmutableHashSet<CellId>.Empty, 0, waterYaw);
            using var opportunity = Telemetry?.BeginOpportunity(stop);
            var res = await FishAsync(arrival, stop, ct, source: "move_scan").ConfigureAwait(false);
            Telemetry?.Record(arrival, res, LastCaughtCount);
            double totalMs = System.Diagnostics.Stopwatch.GetElapsedTime(moveScanStartTs).TotalMilliseconds;
            Log.Information("[MoveScanDone] result={Result} catches={Catches} totalMs={Elapsed:F1}", res, LastCaughtCount, totalMs);
            OnOpportunisticStop?.Invoke(res, LastCaughtCount);
            long cooldownMs = res == StopResult.Caught ? 1200 : 2500;
            _moveScanCooldownUntilMs = Environment.TickCount64 + cooldownMs;
        }
        finally
        {
            _inOpportunisticFish = false;
        }
    }

    private static bool IsNearCoastWater(INavGridProvider navGrid, TwinState state)
    {
        var center = CoastSweepRunner.StartCell(navGrid, state);
        if (navGrid.TryGet(center, out var cur) && (cur.Tags & CoastContour.Band) != 0)
            return true;
        for (int dx = -3; dx <= 3; dx++)
        for (int dy = -3; dy <= 3; dy++)
        {
            var n = new CellId(center.Col + dx, center.Row + dy, center.Layer);
            if (navGrid.TryGet(n, out var cell) && (cell.Tags & CoastContour.Band) != 0)
                return true;
        }
        return false;
    }

    // At locked pitch the near lip of a flush pond bank sits around normY = 0.44..0.55 (y = 88..110 in 200px).
    // Only flag DistantBank when the horizontal water/land edge recedes far up the screen (y <= 82, normY <= 0.41)
    // with no closer bank edge in y = 86..122.
    internal static bool DistantBank(Mat frame)
    {
        if (frame.Width < 200 || frame.Height < 200 || frame.Channels() is not (3 or 4)) return false;
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(200, 200), interpolation: InterpolationFlags.Area);
        using var bgr = new Mat();
        if (small.Channels() == 4) Cv2.CvtColor(small, bgr, ColorConversionCodes.BGRA2BGR);
        var pixels = (bgr.Empty() ? small : bgr).GetGenericIndexer<Vec3b>();
        int near = 0, far = 0;
        for (int y = 46; y <= 122; y++)
        {
            int votes = 0;
            for (int x = 70; x <= 130; x++)
            {
                if (x is > 90 and < 110) continue;
                var above = pixels[y - 2, x];
                var below = pixels[y + 2, x];
                if (above.Item0 - above.Item2 < 12 || above.Item1 - above.Item2 < 12) continue;
                if (Math.Abs(above.Item0 - below.Item0) > 14 || Math.Abs(above.Item1 - below.Item1) > 14 ||
                    Math.Abs(above.Item2 - below.Item2) > 14) votes++;
            }
            if (y >= 86) near = Math.Max(near, votes);
            else if (y <= 82) far = Math.Max(far, votes);
        }
        return near < 16 && far >= 21;
    }

    // Measures how far down the 3D frame (normY in [0..0.56]) the ocean water reaches across the
    // central horizontal band x in [0.22..0.78]. When flush against the shoreline, water extends
    // down to normY >= 0.36..0.50; when 3-5 cells inland, water retreats to normY <= 0.14..0.24.
    // Distinguishes deep blue ocean & bright turquoise shoals from green grass, brown mud, and white snow.
    internal static (double WaterEdgeNormY, double TopOceanRatio) MeasureCoastWaterline(Mat frame, FishingWatchdogConfig? limits = null)
    {
        if (frame is null || frame.Empty() || frame.Width < 200 || frame.Height < 200 || frame.Channels() is not (3 or 4))
            return (0, 0);
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(200, 200), interpolation: InterpolationFlags.Area);
        using var bgr = new Mat();
        if (small.Channels() == 4) Cv2.CvtColor(small, bgr, ColorConversionCodes.BGRA2BGR);
        var bgrMat = bgr.Empty() ? small : bgr;
        limits ??= DefaultWatchdog;
        var bgrIdx = bgrMat.GetGenericIndexer<Vec3b>();

        const int x0 = 44, x1 = 156; // x in [0.22..0.78]
        const int bandW = x1 - x0;
        double topSum = 0;
        int topBands = 0;
        double edgeY = 0;
        for (int y0 = 12; y0 < 112; y0 += 4) // y in [0.06..0.56] in 2% bands
        {
            int oceanPx = 0;
            for (int y = y0; y < y0 + 4; y++)
            for (int x = x0; x < x1; x++)
            {
                if (WaterColor(bgrIdx[y, x], limits)) oceanPx++;
            }
            double ratio = oceanPx / (double)(4 * bandW);
            if (y0 <= 36)
            {
                topSum += ratio;
                topBands++;
            }
            if (ratio >= 0.35)
                edgeY = (y0 + 4) / 200.0;
        }
        return (edgeY, topBands > 0 ? topSum / topBands : 0);
    }

    // Fixed overhead pitch before aiming. Accept shadows belonging to the current pond without
    // casting across a dry dike or into a neighbouring pond.
    internal static bool CanViewWater(double bodyYaw, double cameraYaw, bool sideCastAllowed)
    {
        double angle = Math.Abs(NavMath.Wrap180(bodyYaw - cameraYaw));
        return angle <= MotionProfile.TurnToleranceDeg ||
            sideCastAllowed && Math.Abs(angle - 90) <= MotionProfile.TurnToleranceDeg;
    }

    internal static bool InCastWindow(PatrolStop stop, TwinState pose, double nx, double ny,
        INavGridProvider? grid = null, bool sideCastAllowed = false)
    {
        if (stop.WaterBodyId is not int bodyId) return false;
        double yaw = pose.CameraYawDeg;
        if (sideCastAllowed)
        {
            // The intended casting heading is independent of the walking direction during a scan.
            if (!CanViewWater(stop.WaterYawDeg, yaw, true)) return false;
            double angle = NavMath.Wrap180(stop.WaterYawDeg - yaw);
            if (Math.Abs(angle) > MotionProfile.TurnToleranceDeg)
            {
                // Rotate in cell units about the character, preserving the calibrated projection.
                double sign = Math.Sign(angle);
                double lateral = (nx - .5) / .067, ahead = (.63 - ny) / .085;
                nx = .5 - sign * ahead * .067;
                ny = .63 - sign * lateral * .085;
                yaw = NavMath.Wrap360(yaw + sign * 90);
            }
        }
        if (grid is null)
        {
            if (ny is < .24 or > .56 || Math.Abs(nx - .5) > .18) return false;
            double side0 = (nx - .5) / .067, forward0 = (.63 - ny) / .085;
            var (x0, y0) = NavMath.Unit(yaw);
            double col0 = pose.Col + forward0 * x0 - side0 * y0;
            double row0 = pose.Row + forward0 * y0 + side0 * x0;
            foreach (var cell in stop.Covered)
                if (NavMath.Distance(cell.Col - col0, cell.Row - row0) <= .9) return true;
            return false;
        }

        var (ux, uy) = NavMath.Unit(yaw);
        bool adjacentOtherPond = HasAdjacentOtherPond(grid, pose, bodyId, ux, uy);
        double maxHalfWidth = adjacentOtherPond ? 0.22 : 0.28;
        if (ny is < .18 or > .58 || Math.Abs(nx - .5) > maxHalfWidth) return false;
        double side = (nx - .5) / .067, forward = (.63 - ny) / .085;
        if (forward is < 0.7 or > 5.8) return false;
        double col = pose.Col + forward * ux - side * uy;
        double row = pose.Row + forward * uy + side * ux;
        double distCells = NavMath.Distance(col - pose.Col, row - pose.Row);
        if (distCells is < 0.8 or > 6.2) return false;

        // Immediately reject if the exact projected cell belongs to a different pond.
        int tc = (int)Math.Round(col), tr = (int)Math.Round(row);
        foreach (var exact in grid.At(tc, tr))
        {
            if ((exact.Tags & Region.Water) != 0 && exact.WaterBodyId != bodyId)
                return false;
        }

        // Trace the cast ray from the standing pose to the projected fish cell.
        // Reject if we cross another pond, a cliff, or a dry dike separating two ponds.
        int steps = Math.Max(4, (int)Math.Ceiling(distCells * 2.5));
        bool enteredTargetPond = false;
        double dryRunBeforeWater = 0;
        double maxDryRun = adjacentOtherPond ? 1.8 : 2.3;
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps;
            int sc = (int)Math.Round(pose.Col + (col - pose.Col) * t);
            int sr = (int)Math.Round(pose.Row + (row - pose.Row) * t);
            var cells = grid.At(sc, sr);
            if (cells.IsEmpty) return false;
            bool hasTargetWater = false, hasOtherWater = false, hasDryLand = false;
            foreach (var c in cells)
            {
                if ((c.Tags & (Region.Cliff | Region.Waterfall | Region.Ocean)) != 0)
                    return false;
                if ((c.Tags & Region.Water) != 0)
                {
                    if (c.WaterBodyId == bodyId) hasTargetWater = true;
                    else hasOtherWater = true;
                }
                else if (c.Id.Layer == pose.Layer)
                {
                    hasDryLand = true;
                }
            }
            if (hasOtherWater && !hasTargetWater) return false;
            if (hasTargetWater)
            {
                enteredTargetPond = true;
            }
            else if (enteredTargetPond && hasDryLand && i < steps)
            {
                // Left the target pond and crossed onto a dry dike before reaching the shadow.
                return false;
            }
            else if (!enteredTargetPond)
            {
                // Measure dry bank clearance along the forward casting axis so diagonal casts
                // across a 1-cell pond rim to the same pond's corner are not falsely rejected.
                dryRunBeforeWater = forward * t;
                if (dryRunBeforeWater > maxDryRun) return false;
            }
        }

        // Confirm the projected landing point hits this pond and is strictly closer to this pond than any neighbour.
        double minTargetDist = double.PositiveInfinity;
        double minOtherDist = double.PositiveInfinity;
        for (int dr = -1; dr <= 1; dr++)
        for (int dc = -1; dc <= 1; dc++)
        {
            double d = NavMath.Distance(tc + dc - col, tr + dr - row);
            if (d > 1.15) continue;
            foreach (var c in grid.At(tc + dc, tr + dr))
            {
                if ((c.Tags & Region.Water) == 0) continue;
                if (c.WaterBodyId == bodyId)
                    minTargetDist = Math.Min(minTargetDist, d);
                else
                    minOtherDist = Math.Min(minOtherDist, d);
            }
        }
        return double.IsFinite(minTargetDist) && minTargetDist + 0.15 < minOtherDist;
    }

    private static bool HasAdjacentOtherPond(INavGridProvider grid, TwinState pose, int targetBodyId, double ux, double uy)
    {
        int pc = (int)Math.Round(pose.Col), pr = (int)Math.Round(pose.Row);
        for (int dr = -3; dr <= 3; dr++)
        for (int dc = -3; dc <= 3; dc++)
        {
            if (dc * ux + dr * uy < 0) continue;
            foreach (var c in grid.At(pc + dc, pr + dr))
            {
                if ((c.Tags & Region.Water) != 0 && c.WaterBodyId is int id && id != targetBodyId)
                    return true;
            }
        }
        return false;
    }
}
