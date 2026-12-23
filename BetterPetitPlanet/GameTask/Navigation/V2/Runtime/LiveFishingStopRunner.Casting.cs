using System;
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
    // Navigation owns exclusive input admission for the entire route. Borrow its leases
    // for a single round, including the hold that spans aiming or reeling frames.
    internal sealed class FishingInputs(INavInput input, Action? onProgress) : IAsyncDisposable
    {
        private IAsyncDisposable? _left;
        private Uv? _slot;

        public async Task SendAsync(FishingActionCommand command, CancellationToken ct)
        {
            switch (command)
            {
                case FishingKeyTapCommand { KeyName: "Tab" } key:
                    await input.HoldAsync(KeyMask.Tab, TimeSpan.FromMilliseconds(key.HoldMs), ct).ConfigureAwait(false);
                    Log.Debug("NavV2 Fishing Tab submitted");
                    break;
                case FishingKeyTapCommand { KeyName: "Space" } key:
                    await input.HoldAsync(KeyMask.Space, TimeSpan.FromMilliseconds(key.HoldMs), ct).ConfigureAwait(false);
                    Log.Debug("NavV2 Fishing Space submitted");
                    break;
                case FishingKeyTapCommand { KeyName: "Escape" } key:
                    await input.HoldAsync(KeyMask.Esc, TimeSpan.FromMilliseconds(key.HoldMs), ct).ConfigureAwait(false);
                    Log.Debug("NavV2 Fishing Escape submitted");
                    break;
                case FishingMouseMoveNormalizedCommand move:
                    _slot = new Uv(move.NormX, move.NormY);
                    break;
                case FishingMouseClickCommand when _slot is { } slot:
                    _slot = null;
                    try
                    {
                        await input.ClickAsync(slot, ct).ConfigureAwait(false);
                        Log.Debug("NavV2 Fishing rod slot clicked {Slot}", slot);
                    }
                    catch (InvalidOperationException ex) when (ex.Message.StartsWith("CursorMismatch", StringComparison.Ordinal))
                    {
                        Log.Warning("NavV2 Fishing rod slot click skipped (wheel closed / cursor locked): {Msg}", ex.Message);
                    }
                    break;
                case FishingMouseClickCommand click:
                    await input.HoldAsync(KeyMask.LeftMouse, TimeSpan.FromMilliseconds(click.HoldMs), ct).ConfigureAwait(false);
                    break;
                case FishingMouseButtonCommand button:
                    if (button.Pressed)
                        _left ??= await input.PressAsync(KeyMask.LeftMouse, ct).ConfigureAwait(false);
                    else
                    {
                        await DisposeAsync().ConfigureAwait(false);
                    }
                    break;
                case FishingMouseMoveRelativeCommand drag:
                    var viewport = input.Viewport;
                    int count = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(drag.Dx) / 60.0, Math.Abs(drag.Dy) / 60.0)));
                    for (int i = 1; i <= count; i++)
                    {
                        double dx = Math.Round((double)drag.Dx * i / count) - Math.Round((double)drag.Dx * (i - 1) / count);
                        double dy = Math.Round((double)drag.Dy * i / count) - Math.Round((double)drag.Dy * (i - 1) / count);
                        await input.MoveRelativeAsync(dx / viewport.Width, dy / viewport.Height, ct).ConfigureAwait(false);
                        if (i != count) await Task.Delay(2, ct).ConfigureAwait(false);
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported fishing input: {command}");
            }
            // Only completed input events refresh the deadline, including hook and reel transitions.
            onProgress?.Invoke();
        }

        public async ValueTask DisposeAsync()
        {
            if (_left is null) return;
            await _left.DisposeAsync().ConfigureAwait(false);
            _left = null;
        }
    }

    private bool CanFishFrom(Arrival stand, PatrolStop stop, bool allowNearCoastFallback) =>
        stand.IsSafeStand && stand.Goal.Cell == stop.Goal.Cell && StillDry(stand, allowNearCoastFallback);

    private bool StillDry(Arrival stand, bool allowNearCoastFallback = false)
    {
        var pose = _twin?.Current ?? stand.Pose;
        var s = pose.State;
        double error = NavMath.Distance(s.Col - stand.Goal.Cell.Col, s.Row - stand.Goal.Cell.Row);
        double maxErr = IsInland ? Math.Max(stand.Goal.ToleranceCells + 0.35, 1.15) : Math.Max(stand.Goal.ToleranceCells, 2.0);
        if (!IsInland && allowNearCoastFallback) maxErr = Approach.MaxOffsetCells;
        if (pose.Phase != MotionPhase.Idle || !pose.PositionValid || s.ActiveKeys != KeyMask.None ||
            s.SpeedMps != 0 || s.Layer != stand.Goal.Cell.Layer ||
            !(error <= maxErr) ||
            !double.IsFinite(s.EstimatedDriftCells) || s.EstimatedDriftCells > MaxDriftCells)
            return false;
        if (grid is null) return true;
        var currentCell = CoastSweepRunner.StartCell(grid, s);
        if (_recovery.IsSafeDryStandingCell(grid, currentCell, expectedElevationM: null, allowPerimeterStop: true))
            return true;
        if (stand.IsSafeStand && error <= maxErr &&
            _recovery.IsSafeDryStandingCell(grid, stand.Goal.Cell, expectedElevationM: null, allowPerimeterStop: true))
        {
            // When standing flush against a pond lip or shoreline (especially after a water-edge bump),
            // dead-reckoning can round slightly past .5 into the adjacent water cell even though the
            // character is physically blocked on dry land.
            if (grid.TryGet(currentCell, out var c) && (c.Tags & (Region.Water | Region.Ocean)) != 0 &&
                (IsInland || !allowNearCoastFallback || IsNearCoastWater(grid, s)))
                return true;
        }
        // During move_scan opportunistic stops, the player is already physically stopped on live 3D shoreline;
        // allow casting even if dead-reckoning drift maps pose onto an adjacent coast water cell.
        return allowNearCoastFallback && stand.IsSafeStand && IsNearCoastWater(grid, s);
    }

    private async Task<StopResult> TryRecoverAndRetryCastAsync(
        AutoFishingService fishing,
        FishingInputs controls,
        Arrival stand,
        PatrolStop stop,
        int round,
        bool allowNearCoast,
        bool alreadySteppedCloser,
        FishingSampleContext roundSampleCtx,
        Func<double, double, bool>? targetFilter,
        CancellationToken ct)
    {
        using var recovery = Telemetry?.Measure(FishingActivity.Recovery);
        var result = StopResult.Rejected;
        bool isEntryRejected = string.Equals(fishing.LastStopRejectReason, "CastEntryRejected", StringComparison.Ordinal);
        int maxAttempts = isEntryRejected ? 2 : 1;
        bool stepped = alreadySteppedCloser;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct()) return StopResult.Interrupted;

            using var retryShot = await frames!.CaptureAsync(ct).ConfigureAwait(false);
            if (retryShot is null || retryShot.Image.Empty()) break;

            AutoFishingService.QuickScanResult retryScan;
            using (Telemetry?.Measure(FishingActivity.Scan))
                retryScan = fishing.QuickScanFishShadowDetailed(retryShot.Image, roundSampleCtx, targetFilter);
            bool inlandLateralHint = IsInland && !isEntryRejected && !retryScan.HasCastable &&
                retryScan.RawCount > 0 && retryScan.BestConf >= 0.65f &&
                retryScan.BestNormX is (> 0.14 and < 0.38) or (> 0.62 and < 0.86) &&
                retryScan.BestNormY is > 0.18 and < 0.56;
            if (!retryScan.HasCastable && !inlandLateralHint) break;

            bool moved = false;
            if (isEntryRejected)
            {
                // Character shook head (too far from water edge): walk straight toward the water lip.
                // Water edges in-game have solid dry-land collision, so allowWaterEdgeBump safely walks flush to the lip.
                int holdMs = IsInland ? (attempt == 0 ? 140 : 160) : (attempt == 0 ? 400 : 460);
                moved = await TryStepTowardWaterAsync(stop.WaterYawDeg, holdMs, $"cast-entry-reject-{attempt + 1}", ct, allowWaterEdgeBump: true)
                    .ConfigureAwait(false);
                if (moved) stepped = true;
            }
            else if (!IsInland)
            {
                moved = await RetryCoastAimAsync(stop, retryScan, stepped, ct).ConfigureAwait(false);
            }
            else
            {
                if (inlandLateralHint || retryScan.BestNormX is (> 0 and < 0.38) or (> 0.62 and < 1))
                {
                    moved = await TrySidestepTowardFishAsync(stop.WaterYawDeg, retryScan.BestNormX, 220,
                        "inland-aim-lateral", ct).ConfigureAwait(false);
                }
                if (!moved && !stepped && retryScan.HasCastable && retryScan.BestNormY is > 0.14 and < 0.38)
                {
                    moved = await TryStepTowardWaterAsync(stop.WaterYawDeg, 130, "inland-aim-closer", ct, allowWaterEdgeBump: true)
                        .ConfigureAwait(false);
                    if (moved) stepped = true;
                }
            }

            if (!moved || !SafeToAct()) break;
            if (!isEntryRejected && !StillDry(stand, !IsInland || allowNearCoast)) break;

            // Only an actual retry consumes the previous rejection. FishAsync reports the final result separately.
            OnRejectedRetry?.Invoke(fishing.LastStopRejectReason);
            Log.Debug("Fishing round {Round} retrying FishAtStopAsync after {Reason} reposition #{Attempt}",
                round + 1, fishing.LastStopRejectReason, attempt + 1);
            using (Telemetry?.Measure(FishingActivity.Fish))
                result = await fishing.FishAtStopAsync(ct, controls.SendAsync, roundSampleCtx, targetFilter).ConfigureAwait(false);
            if (result != StopResult.Rejected) break;
            isEntryRejected = string.Equals(fishing.LastStopRejectReason, "CastEntryRejected", StringComparison.Ordinal);
            if (!isEntryRejected) break;
        }

        return result;
    }

    internal async Task<bool> RetryCoastAimAsync(PatrolStop stop, AutoFishingService.QuickScanResult target,
        bool stepped, CancellationToken ct)
    {
        bool lateral = target.BestNormX is > 0 and < .38 or > .62 and < 1;
        if (lateral && await TrySidestepTowardFishAsync(stop.WaterYawDeg, target.BestNormX, 400,
            "retry-aim-lateral", ct).ConfigureAwait(false)) return true;
        ct.ThrowIfCancellationRequested();
        if (!SafeToAct() || !lateral && (stepped || target.BestNormY is <= .08 or >= .48)) return false;
        return await TryStepTowardWaterAsync(stop.WaterYawDeg, Approach.AimRetryMs, "retry-aim-failed", ct,
            allowWaterEdgeBump: true).ConfigureAwait(false);
    }

    // At most one lateral and one forward step. A raw hint always needs a fresh castable scan.
    private async Task<(bool Moved, bool Forward)> ApproachFishAsync(PatrolStop stop,
        AutoFishingService.QuickScanResult target, bool requireApproach, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!SafeToAct()) return default;
        bool lateral = false, forward = false;
        if (target.BestNormX is > 0 and < .34 or > .66 and < 1)
            lateral = await TrySidestepTowardFishAsync(stop.WaterYawDeg, target.BestNormX, Approach.LateralMs,
                "pre-cast-lateral", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (SafeToAct() && (requireApproach || target.BestNormY is > 0 and < .26 || target.BestDist > .34))
        {
            int holdMs = target.BestNormY is > 0 and < .16 ? Approach.FarForwardMs : Approach.ForwardMs;
            forward = await TryStepTowardWaterAsync(stop.WaterYawDeg, holdMs, "pre-cast-far", ct,
                allowWaterEdgeBump: true).ConfigureAwait(false);
        }
        return (lateral || forward, forward);
    }

    private async Task<bool> TryStepTowardWaterAsync(double waterYawDeg, int holdMs, string reason, CancellationToken ct,
        bool allowWaterEdgeBump = false)
    {
        if (_twin is null || _ground is null || grid is null) return false;
        var pose = _twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(waterYawDeg - state.CameraYawDeg)) > 55) return false;
        if (!await FaceAsync(state.CameraYawDeg, ct, toleranceDeg: IsInland ? 12 : 25).ConfigureAwait(false)) return false;

        var (ux, uy) = NavMath.Unit(state.CameraYawDeg);
        double aheadCol = state.Col + ux, aheadRow = state.Row + uy;
        var spec = grid.Metadata.Spec;
        if (aheadCol < 0 || aheadCol >= spec.Width || aheadRow < 0 || aheadRow >= spec.Height)
            return false;
        var ahead = NavMath.Round(new(aheadCol, aheadRow), state.Layer, spec);
        bool hasAheadCell = grid.TryGet(ahead, out var aheadCell);
        if (IsInland && !allowWaterEdgeBump && !_recovery.IsSafeDryStandingCell(grid, ahead, state.ElevationM, allowPerimeterStop: true))
            return false;
        if (hasAheadCell && (aheadCell.Tags & (Region.Dock | Region.Cliff)) != 0)
            return false;

        bool aheadIsWater = hasAheadCell && (aheadCell.Tags & (Region.Water | Region.Ocean)) != 0;
        try
        {
            // When the digital twin already places water directly ahead, physically bumping flush to the
            // bank/waterline via input.HoldAsync closes inland drift without pushing the twin into water.
            if (allowWaterEdgeBump && aheadIsWater && input is not null)
            {
                await input.HoldAsync(KeyMask.W, TimeSpan.FromMilliseconds(holdMs), ct).ConfigureAwait(false);
                Log.Debug("Fishing lip-bump toward water reason={Reason} holdMs={HoldMs} twinKept=({C0:F2},{R0:F2})",
                    reason, holdMs, state.Col, state.Row);
                return true;
            }
            await _ground.NudgeAsync(KeyMask.W, holdMs, ct).ConfigureAwait(false);
            var after = _twin.Current.State;
            Log.Debug("Fishing step toward water reason={Reason} holdMs={HoldMs} bump={Bump} from=({C0:F2},{R0:F2}) to=({C1:F2},{R1:F2})",
                reason, holdMs, allowWaterEdgeBump, state.Col, state.Row, after.Col, after.Row);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug("Fishing step toward water skipped reason={Reason} error={Error}", reason, ex.Message);
            return false;
        }
    }

    private async Task<bool> TryAlignCoastWaterlineAsync(PatrolStop stop, CancellationToken ct, Mat? arrivalFrame = null)
    {
        if (frames is null || input is null || _twin is null || _ground is null || grid is null || !SafeToAct()) return false;
        var pose = _twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(stop.WaterYawDeg - state.CameraYawDeg)) > 55) return false;

        using var firstShot = arrivalFrame is null ? await frames.CaptureAsync(ct).ConfigureAwait(false) : null;
        var image = arrivalFrame ?? firstShot?.Image;
        if (image is null || image.Empty()) return false;
        var (edgeY, topOcean) = MeasureCoastWaterline(image, TourSettings?.Watchdog);
        // Already flush on the waterline (or no ocean visible ahead to safely approach).
        double aligned = TourSettings?.Watchdog.AlignedWaterEdgeY ?? 0.36;
        if (edgeY >= aligned)
        {
            ConfirmWaterline(stop.WaterYawDeg);
            return false;
        }
        if (topOcean < 0.06 && edgeY < 0.04) return false;
        // Avoid blind forward marching when near-field waterline is absent and drift is already elevated.
        if (edgeY <= 0.02 && state.EstimatedDriftCells >= 2.0) return false;

        var (ux, uy) = NavMath.Unit(state.CameraYawDeg);
        if (IsNearDockOrBlockedAhead(grid, state, ux, uy))
            return false;

        if (!await FaceAsync(state.CameraYawDeg, ct, toleranceDeg: 25).ConfigureAwait(false)) return false;

        double startEdge = edgeY;
        double prevEdge = edgeY;
        int stagnant = 0;
        int stepsTaken = 0;
        for (int step = 0; step < 3; step++)
        {
            ct.ThrowIfCancellationRequested();
            if (!SafeToAct()) break;
            try
            {
                await input.HoldAsync(KeyMask.W, TimeSpan.FromMilliseconds(240), ct).ConfigureAwait(false);
                stepsTaken++;
            }
            catch (InvalidOperationException ex)
            {
                Log.Debug(ex, "Waterline alignment stopped at {Cell}", stop.Goal.Cell);
                break;
            }
            await Task.Delay(90, ct).ConfigureAwait(false);
            using var check = await frames.CaptureAsync(ct).ConfigureAwait(false);
            if (check is null || check.Image.Empty()) break;
            var (curEdge, curTop) = MeasureCoastWaterline(check.Image, TourSettings?.Watchdog);
            if (curEdge >= aligned)
            {
                ConfirmWaterline(stop.WaterYawDeg);
                edgeY = curEdge;
                break;
            }
            if (stepsTaken >= 2 && curEdge <= 0.02)
            {
                edgeY = curEdge;
                break;
            }
            if (curEdge <= prevEdge + 0.02 && curTop <= topOcean + 0.05)
            {
                if (++stagnant >= 2)
                {
                    edgeY = curEdge;
                    break;
                }
            }
            else
            {
                stagnant = 0;
            }
            prevEdge = curEdge;
            topOcean = Math.Max(topOcean, curTop);
            edgeY = curEdge;
        }
        Log.Debug("Coast waterline visual align stop={Cell} steps={Steps} waterEdgeY={Start:F2}->{End:F2} topOcean={Top:F2}",
            stop.Goal.Cell, stepsTaken, startEdge, edgeY, topOcean);
        return stepsTaken > 0;
    }

    private static bool IsNearDockOrBlockedAhead(INavGridProvider grid, TwinState state, double ux, double uy)
    {
        var spec = grid.Metadata.Spec;
        int baseCol = (int)Math.Round(state.Col);
        int baseRow = (int)Math.Round(state.Row);
        // Guard a 4-cell buffer around Region.Dock so shoreline visual alignment never walks onto a pier bridge.
        for (int dr = -4; dr <= 4; dr++)
        for (int dc = -4; dc <= 4; dc++)
        {
            int c = baseCol + dc, r = baseRow + dr;
            if ((uint)c >= spec.Width || (uint)r >= spec.Height) continue;
            if (grid.TryGet(new CellId(c, r, state.Layer), out var nearby) && nearby.Tags.HasFlag(Region.Dock))
                return true;
        }
        for (int depth = 1; depth <= 5; depth++)
        {
            double c = state.Col + ux * depth, r = state.Row + uy * depth;
            if (c < 0 || c >= spec.Width || r < 0 || r >= spec.Height) break;
            var ahead = NavMath.Round(new(c, r), state.Layer, spec);
            if (grid.TryGet(ahead, out var aheadCell) && (aheadCell.Tags & (Region.Dock | Region.Cliff)) != 0)
                return true;
        }
        return false;
    }

    private async Task<bool> TrySidestepTowardFishAsync(double waterYawDeg, double fishNormX, int holdMs, string reason, CancellationToken ct)
    {
        if (_twin is null || _ground is null || grid is null) return false;
        var pose = _twin.Current;
        if (!pose.PositionValid || !pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        if (Math.Abs(NavMath.Wrap180(waterYawDeg - state.CameraYawDeg)) > 55) return false;

        bool goLeft = fishNormX < 0.5;
        KeyMask key = goLeft ? KeyMask.A : KeyMask.D;
        double moveYaw = NavMath.Wrap360(state.CameraYawDeg + (goLeft ? -90.0 : 90.0));
        var (ux, uy) = NavMath.Unit(moveYaw);
        double targetCol = state.Col + ux, targetRow = state.Row + uy;
        var spec = grid.Metadata.Spec;
        if (targetCol < 0 || targetCol >= spec.Width || targetRow < 0 || targetRow >= spec.Height)
            return false;
        var targetId = NavMath.Round(new(targetCol, targetRow), state.Layer, spec);
        if (!grid.TryGet(targetId, out var targetCell) || (targetCell.Tags & (Region.Dock | Region.Cliff)) != 0)
            return false;
        bool water = !IsInland && input is not null && (targetCell.Tags & (Region.Water | Region.Ocean)) != 0;
        if (!water && !CoastContour.Dry(targetCell)) return false;

        try
        {
            if (!await FaceAsync(moveYaw, ct).ConfigureAwait(false)) return false;
            if (water)
                await input!.HoldAsync(key, TimeSpan.FromMilliseconds(holdMs), ct).ConfigureAwait(false);
            else
                await _ground.NudgeAsync(key, holdMs, ct).ConfigureAwait(false);
            if (!await FaceAsync(state.CameraYawDeg, ct).ConfigureAwait(false)) return false;
            var after = _twin.Current.State;
            Log.Debug("Fishing sidestep toward fish reason={Reason} key={Key} nx={Nx:F2} holdMs={HoldMs} from=({C0:F2},{R0:F2}) to=({C1:F2},{R1:F2})",
                reason, key, fishNormX, holdMs, state.Col, state.Row, after.Col, after.Row);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug("Fishing sidestep toward fish skipped reason={Reason} error={Error}", reason, ex.Message);
            return false;
        }
    }

    private async Task<bool> FaceAsync(double yaw, CancellationToken ct, double toleranceDeg = 25)
    {
        if (_twin is null || _ground is null) return true;
        var pose = _twin.Current;
        if (!pose.BodyKnown || !pose.NorthTrusted || !pose.PitchLocked) return false;
        var state = pose.State;
        double error = Math.Abs(NavMath.Wrap180(yaw - state.BodyYawDeg));
        if (error <= toleranceDeg)
        {
            Log.Debug("Fishing facing within tolerance, no pulse needed, error={Error:F1}", error);
            return true;
        }
        double relative = NavMath.Wrap360(yaw - state.CameraYawDeg);
        int sector = ((int)Math.Round(relative / 45.0)) % 8;
        var keys = Directions[sector];
        double target = MotionModel.Heading(keys, state.CameraYawDeg);
        if (!MotionModel.IsPulseAngle(Math.Abs(NavMath.Wrap180(target - state.BodyYawDeg)))) return false;
        await _ground.ExecuteTurnPulseIfNeededAsync(keys, _profile.PulseMs, ct).ConfigureAwait(false);
        error = Math.Abs(NavMath.Wrap180(yaw - _twin.Current.State.BodyYawDeg));
        Log.Debug("Fishing facing pulse keys={Keys} target={Target:F1} error={Error:F1}", keys, target, error);
        return error <= 25;
    }
}
