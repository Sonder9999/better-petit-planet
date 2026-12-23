using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed partial class RouteExecutor
{
    private async Task RestoreRouteTurnsAsync(Dictionary<int, CameraReceipt> activeTurns, int outerDepth, CancellationToken ct)
    {
        // A failed segment can exit before its paired Restore. Never counter-rotate after cancellation.
        if (!ct.IsCancellationRequested && (activeTurns.Count > 0 || _camera.PendingDepth > outerDepth))
        {
            foreach (var receipt in activeTurns.Values.OrderByDescending(r => r.Id))
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    var restoreReceipt = await _camera.RestoreAsync(receipt, ct).ConfigureAwait(false);
                    RecordCamera(restoreReceipt, "Restore");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceWarning("Camera restore failed for receipt {0}: {1}", receipt.Id, ex);
                    break;
                }
            }

            if (!ct.IsCancellationRequested && _camera.PendingDepth > outerDepth)
            {
                try
                {
                    await _camera.RestoreToDepthAsync(outerDepth, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceWarning("Camera cleanup failed on route exit: {0}", ex);
                }
            }
            activeTurns.Clear();
        }
    }

    private sealed record RecoveryResult(string? Failure, PositionFix? Fix, bool Rescued, bool Arrived);

    private async Task<RecoveryResult> RecoverAsync(RouteRequest request, RoutePlan plan, int segIdx, int goalIdx,
        GroundMotionResult moveRes, ObstacleView overlaySnap, List<CellId> verifiedRecent, string planSig,
        bool rescued, bool turning, NavGoal? reachedGoal, Func<NavGoal, bool> canStopHere, CancellationToken ct)
    {
        PositionFix? lastFix = null;
        RecoveryResult Fail(string code) => new(code, lastFix, rescued, false);
        using var recovery = _telemetry?.Measure(FishingActivity.Recovery);
        if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false) || turning)
            return Fail("RecoveryNotStationary");

        // Held keys still advance the prediction while low flow is being confirmed.
        // Resolve multi-cell uncertainty before marking a wall or choosing a reverse step.
        var current = CurrentCell(_twin.Current);
        bool fixedBefore = EvidenceEnabled || current is null || CurrentCell(moveRes.LastTrustedFrame) is not { } trusted ||
            !WithinOneStep(current.Value, trusted);
        if (fixedBefore)
        {
            OnMovement?.Invoke();
            var beforeAnchor = _twin.Current;
            var fix = await TryAnchorAsync(0, true, Suppression.None, null, true, goalIdx, segIdx, ct,
                suppressDisplacementThrow: true).ConfigureAwait(false);
            if (fix is null) return Fail("RecoveryFixUnavailable");
            lastFix = fix;
            current = CurrentCell(_twin.Current);
            if (EvidenceEnabled && _afterLanding)
            {
                _afterLanding = false;
                throw new RouteDisplacedException();
            }
            if (EvidenceEnabled && ReplanDriftCells is double limit)
            {
                bool enteredForbiddenDock = current is { } hereCell &&
                    request.Policy.Forbidden.Contains(hereCell) &&
                    _grid.TryGet(hereCell, out var hc) && hc.Tags.HasFlag(Region.Dock);
                var trustedState = moveRes.LastTrustedFrame.State;
                bool genuinelyDisplaced = _twin.Current.State.Layer != beforeAnchor.State.Layer ||
                    NavMath.Distance(trustedState.Col - fix.Point.Col, trustedState.Row - fix.Point.Row) > limit;
                if (enteredForbiddenDock || genuinelyDisplaced)
                    throw new RouteDisplacedException();
            }
        }

        if (plan.Segments[segIdx].CanAnchorAfter && reachedGoal is not null &&
            canStopHere(reachedGoal))
            return new(null, lastFix, rescued, true);

        CellId? suspected = ContactAhead(plan.Segments, segIdx, current, overlaySnap);
        // A fix can put the last segment's origin several cells away. It is no longer a short retreat.
        var nearby = verifiedRecent.Where(id => current is { } here && WithinOneStep(here, id) &&
            id != suspected).ToArray();
        var decision = _recoveryPolicy.Decide(
            _grid, _overlay, _twin.Current, moveRes.Assessment,
            suspected, nearby, planSig, _clockMs(), rescueCooldownReady: !rescued);
        _events?.WriteRecovery(_twin.Current.Seq, _clockMs(), moveRes.Assessment, decision, planSig);

        if (decision.Action == RecoveryActionKind.Unstuck)
        {
            if (_unstuck is null)
                return Fail("RecoveryUnstuckUnavailable");
            bool onDock = current is { } dockCell && _grid.TryGet(dockCell, out var dc) && dc.Tags.HasFlag(Region.Dock);
            var rescueIntent = onDock && _grid.Metadata.Entrance is not null
                ? RescueIntent.ChainToEntrance
                : (EvidenceEnabled ? RescueIntent.NorthOnly : RescueIntent.Any);
            var rescue = await _unstuck.UnstuckAsync(rescueIntent, ct).ConfigureAwait(false);
            if (!rescue.Confirmed || !rescue.HudReady)
                return Fail($"UnstuckFailed:{rescue.Text}");
            OnMovement?.Invoke();
            if (_relockPitchAsync is not null)
            {
                bool pitchOk = await _relockPitchAsync(ct).ConfigureAwait(false);
                Serilog.Log.Information("Post-unstuck PitchLock verified={Verified} rescue={Text}", pitchOk, rescue.Text);
                if (!pitchOk)
                    return Fail("PostUnstuckPitchUnverified");
                OnMovement?.Invoke();
            }
            if (EvidenceEnabled) RecordNorthReset();
            rescued = true;
            verifiedRecent.Clear();
        }

        if (decision.Action == RecoveryActionKind.Fail)
            return Fail(decision.Reason);

        bool needFix = decision.NeedPositionFix && (!fixedBefore || decision.Action == RecoveryActionKind.Unstuck);
        if (decision.Action == RecoveryActionKind.RetreatAndRehearse &&
            decision.RetreatCell is { } retreat && current != retreat)
        {
            var step = PlanRetreat(request, current, retreat, suspected, ct);
            if (step is not null)
            {
                var back = await _groundMotion.ExecuteSegmentAsync(step, ct, allowMoveScan: false).ConfigureAwait(false);
                if (!back.Completed)
                {
                    if (EvidenceEnabled) await RefreshLayerAsync(goalIdx, segIdx, ct).ConfigureAwait(false);
                    return Fail("RetreatBlocked");
                }
                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false))
                    return Fail("RetreatNotStationary");
                needFix |= CurrentCell(back.FinalFrame) != retreat;
                _events?.WriteStateChange(back.FinalFrame.Seq, _clockMs(), "Retreat", "Idle",
                    $"target={retreat},actual={CurrentCell(back.FinalFrame)}");
            }
            else if (!fixedBefore)
                needFix = true;
        }

        if (needFix)
        {
            OnMovement?.Invoke();
            var fix = await TryAnchorAsync(0, safeStop: true, Suppression.None, keyTarget: null, confirmedFault: true, goalIdx, segIdx, ct).ConfigureAwait(false);
            if (fix is null) return Fail("RecoveryFixUnavailable");
            OnMovement?.Invoke();
            lastFix = fix;
        }

        if (CurrentCell(_twin.Current) is not { } footing ||
            !_recoveryPolicy.IsSafeDryStandingCell(_grid, footing, _twin.Current.State.ElevationM))
            return Fail("RecoveryUnsafeFooting");
        return new(null, lastFix, rescued, false);
    }

    private static bool WithinOneStep(CellId a, CellId b) =>
        a.Layer == b.Layer && Math.Abs(a.Col - b.Col) <= 1 && Math.Abs(a.Row - b.Row) <= 1;

    private static CellId? ContactAhead(ImmutableArray<RouteSegment> segments, int segIdx, CellId? current, ObstacleView overlaySnap)
    {
        if (current is not { } cell) return null;
        var seg = segments[segIdx];
        // If an earlier short segment (< StartupGrace) actually stalled near current before reaching seg,
        // blame the actual planned edge leaving current instead of applying seg's heading to an unrelated cell.
        if (segIdx > 0 && !seg.Edges.IsDefaultOrEmpty &&
            NavMath.Distance(cell.Col - seg.Edges[0].From.Col, cell.Row - seg.Edges[0].From.Row) > 1.5)
        {
            for (int i = 0; i <= segIdx; i++)
            {
                var edges = segments[i].Edges;
                if (edges.IsDefaultOrEmpty) continue;
                foreach (var e in edges)
                {
                    if (e.To != cell && !overlaySnap.Blocked.Contains(e.To) &&
                        WithinOneStep(cell, e.From))
                        return e.To;
                }
            }
        }
        if (!seg.Edges.IsDefaultOrEmpty)
        {
            var edge = seg.Edges[0];
            var candidate = new CellId(cell.Col + edge.To.Col - edge.From.Col, cell.Row + edge.To.Row - edge.From.Row, cell.Layer);
            if (!overlaySnap.Blocked.Contains(candidate))
                return candidate;
        }
        // Fallback: first unblocked planned target cell in segments[0..segIdx] so replanning always changes the route.
        for (int i = 0; i <= segIdx; i++)
        {
            var edges = segments[i].Edges;
            if (edges.IsDefaultOrEmpty) continue;
            foreach (var e in edges)
            {
                if (e.To != cell && !overlaySnap.Blocked.Contains(e.To))
                    return e.To;
            }
        }
        if (seg.Edges.IsDefaultOrEmpty) return null;
        var lastEdge = seg.Edges[0];
        return new CellId(cell.Col + lastEdge.To.Col - lastEdge.From.Col, cell.Row + lastEdge.To.Row - lastEdge.From.Row, cell.Layer);
    }

    private RouteSegment? PlanRetreat(RouteRequest request, CellId? current, CellId target, CellId? contact, CancellationToken ct)
    {
        if (current is not { } from || !WithinOneStep(from, target) || target == contact ||
            !_recoveryPolicy.IsSafeDryStandingCell(_grid, target, _twin.Current.State.ElevationM) ||
            !_grid.EdgesFrom(from).Any(e => e.To == target && e.Kind == EdgeKind.Ground) ||
            !_groundMotion.InputsReleased || _twin.Current.Phase != MotionPhase.Idle)
            return null;

        var snap = _overlay.Snapshot(_clockMs());
        var reverse = request with
        {
            Start = PositionFixSupport.SnapStartFrameToSupported(_grid, snap,
                _twin.Current with { OverlayVersion = snap.Version }),
            Goals = [new(target, .75, false, null)],
            Policy = request.Policy with { Mode = TravelMode.Walk }
        };
        try
        {
            var plan = _planner.Rehearse(_grid, snap, reverse, ct);
            if (plan.Segments is [{ Kind: SegmentKind.Axis or SegmentKind.Diagonal45, Edges: [var edge] } step] &&
                edge.From == from && edge.To == target && edge.Kind == EdgeKind.Ground &&
                !edge.Swept.Any(id => id == contact))
                return step;
        }
        catch (NavPlanException ex) when (ex.Code is "NoPath" or "UnsafeEndpoint" or "UnsupportedStart" or "UnsafeSweep")
        {
            _events?.WriteStateChange(_twin.Current.Seq, _clockMs(), "Retreat", "Skipped", ex.Code);
        }
        return null;
    }

    private async Task<PositionFix?> TryAnchorAsync(
        double distanceM,
        bool safeStop,
        Suppression suppressed,
        CellId? keyTarget,
        bool confirmedFault,
        int leg,
        int segment,
        CancellationToken ct,
        bool suppressDisplacementThrow = false)
    {
        var cur = _twin.Current;
        if (_camera.PendingDepth > _viewDepth) suppressed |= Suppression.CameraTransaction;
        var permit = _anchorPolicy.Evaluate(
            distanceM,
            safeStop,
            suppressed,
            keyTarget,
            confirmedFault,
            northAndPitchReady: cur.NorthTrusted && cur.PitchLocked);

        if (permit is null)
            return null;

        bool accepted = false;
        try
        {
            if (_localizer is null) return null;
            if (permit.Reason == FixReason.LongDistance &&
                _nextLongDistanceRetryAtM > 0 &&
                _anchorPolicy.DistanceM < _nextLongDistanceRetryAtM)
            {
                return null;
            }
            using var positioning = _telemetry?.Measure(FishingActivity.MapFix);
            if (permit.UsesMap)
            {
                _anchorPolicy.MapOpened(permit);
                _telemetry?.MapOpened();
            }

            GridPoint? prior = cur.PositionValid && double.IsFinite(cur.State.Col) && double.IsFinite(cur.State.Row)
                ? new GridPoint(cur.State.Col, cur.State.Row)
                : null;

            var predictedBefore = _twin.Current;
            PositionFix fix;
            try
            {
                fix = await _localizer.LocateAsync(_grid, permit.Reason, prior, ct).ConfigureAwait(false);
            }
            catch (LocalizationException ex) when (!_longDistanceFixDeferred &&
                (TwoStageMapLocalizer.CanDefer(permit.Reason, ex) ||
                 (permit.Reason == FixReason.LongDistance && ex.Failure == LocalizationFailure.MapOpenFailed)))
            {
                ct.ThrowIfCancellationRequested();
                // Complete(false) keeps the anchor pending, even across patrol legs.
                _longDistanceFixDeferred = true;
                double retryGap = Math.Min(12.0, _anchorPolicy.ThresholdMeters * 0.25);
                _nextLongDistanceRetryAtM = _anchorPolicy.DistanceM + retryGap;
                Serilog.Log.Warning("LongDistance localization {Failure} at leg {Leg} segment {Segment}, retrying after {Gap:F1}m. {Detail}",
                    ex.Failure, leg, segment, retryGap, ex.Message);
                return null;
            }
            var curBeforeCorrect = _twin.Current;
            if (fix.CapturedMs > curBeforeCorrect.MonoMs)
            {
                _twin.Apply(new MotionEvent(curBeforeCorrect.Seq + 1, fix.CapturedMs, MotionEventKind.Tick, KeyMask.None, 0, 0, 0, InWorld: true)
                {
                    Mode = InputMode.World
                });
            }
            // The map arrow only gives a coarse quadrant. Preserve a known heading mid-route.
            if (permit.Reason == FixReason.LongDistance && cur.BodyKnown)
                fix = fix with { BodyYawDeg = null };
            fix = PositionFixSupport.SnapToSupportedCell(_grid, fix,
                EvidenceEnabled ? fix.Layer : curBeforeCorrect.State.Layer);
            if (permit.Reason == FixReason.LongDistance && fix.ErrorCells > 6.0)
            {
                _nextLongDistanceRetryAtM = _anchorPolicy.DistanceM + 25.0;
                Serilog.Log.Warning("LongDistance fix at ({Col:F2},{Row:F2}) has outlier error={Error:F2} (>6.0); deferring 25m to prevent drift lockout.",
                    fix.Point.Col, fix.Point.Row, fix.ErrorCells);
                return null;
            }
            try
            {
                _twin.Correct(fix);
            }
            catch (InvalidOperationException ex) when (permit.Reason == FixReason.LongDistance)
            {
                _nextLongDistanceRetryAtM = _anchorPolicy.DistanceM + 25.0;
                Serilog.Log.Warning("LongDistance fix at ({Col:F2},{Row:F2}) rejected by twin ({Reason}); deferring 25m to next clean stop.",
                    fix.Point.Col, fix.Point.Row, ex.Message);
                return null;
            }
            _longDistanceFixDeferred = false;
            _nextLongDistanceRetryAtM = 0;
            accepted = true;
            _events?.WriteFixApplied(_grid.Metadata.Key, predictedBefore, fix, permit.Reason,
                _grid.Metadata.Spec.MetersPerCell, MapOpens, ownedKeys: 0, leg, segment);
            _onProgress?.Invoke(_twin.Current, _activePlan, fix, MapOpens, $"MapFix:{permit.Reason}");
            if (!suppressDisplacementThrow && leg >= 0 && ReplanDriftCells is double limit &&
                (_twin.Current.State.Layer != cur.State.Layer ||
                 NavMath.Distance(cur.State.Col - fix.Point.Col, cur.State.Row - fix.Point.Row) > limit))
            {
                _afterLanding = false;
                throw new RouteDisplacedException();
            }
            return fix;
        }
        finally
        {
            _anchorPolicy.Complete(permit, accepted);
        }
    }

    private static Suppression SuppressionFor(SegmentKind kind, bool cameraOpen, bool canAnchorAfter)
    {
        Suppression s = cameraOpen ? Suppression.CameraTransaction : Suppression.None;
        s |= kind switch
        {
            SegmentKind.Face => Suppression.BodyTurn,
            SegmentKind.Turn => Suppression.CameraTransaction,
            SegmentKind.Restore => Suppression.Restore,
            SegmentKind.SingleStep => Suppression.SingleStep,
            SegmentKind.DoubleStep => Suppression.DoubleStep,
            _ => Suppression.None
        };
        if (!canAnchorAfter) s |= Suppression.NarrowLanding;
        return s;
    }

    private static bool IsStoppableStart(INavGridProvider grid, ObstacleView overlay, RoutePolicy policy, TwinFrame frame)
    {
        if (!frame.PositionValid || !double.IsFinite(frame.State.Col) || !double.IsFinite(frame.State.Row))
            return false;
        try
        {
            var id = NavMath.Round(new(frame.State.Col, frame.State.Row), frame.State.Layer, grid.Metadata.Spec);
            return !policy.Forbidden.Contains(id) && !overlay.Blocked.Contains(id) &&
                grid.TryGet(id, out var cell) && GridEdgeBuilder.Walkable(cell) && !cell.StairOnly && !cell.Narrow;
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    private CellId? CurrentCell(TwinFrame frame)
    {
        if (!frame.PositionValid || !double.IsFinite(frame.State.Col) || !double.IsFinite(frame.State.Row))
            return null;
        try
        {
            return NavMath.Round(new(frame.State.Col, frame.State.Row), frame.State.Layer, _grid.Metadata.Spec);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private void TrackVerifiedCell(List<CellId> recent, TwinFrame frame)
    {
        if (CurrentCell(frame) is { } cell && (recent.Count == 0 || recent[^1] != cell))
        {
            recent.Add(cell);
            if (recent.Count > 32) recent.RemoveAt(0);
        }
    }
}
