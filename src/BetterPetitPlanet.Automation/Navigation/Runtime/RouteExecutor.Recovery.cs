using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Localization;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Recovery;
using BetterPetitPlanet.Automation.Primitives;

namespace BetterPetitPlanet.Automation.Navigation.Runtime;

public sealed partial class RouteExecutor
{
    private readonly record struct CollisionOutcome(string? FailureCode, bool NeedReplan, bool Rescued, PositionFix? Fix);

    private async Task<CollisionOutcome> HandleGroundCollisionAsync(
        RouteRequest request,
        RoutePlan plan,
        ObstacleView overlaySnap,
        int segIdx,
        NavGoal? reachedGoal,
        GroundMotionResult moveRes,
        Dictionary<int, CameraReceipt> activeTurns,
        List<CellId> verifiedRecent,
        int outerDepth,
        int goalIdx,
        string planSig,
        bool rescued,
        CancellationToken ct)
    {
        if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false) || activeTurns.Count != 0)
            return new("RecoveryNotStationary", false, rescued, null);

        if (outerDepth > 0)
        {
            _recheckAfterView = true;
            return new("RestoreView", false, rescued, null);
        }

        PositionFix? lastFix = null;
        var current = CurrentCell(_twin.Current);
        bool fixedBefore = current is null || CurrentCell(moveRes.LastTrustedFrame) is not { } trusted ||
            !WithinOneStep(current.Value, trusted);
        if (fixedBefore)
        {
            OnMovement?.Invoke();
            var beforeAnchor = _twin.Current.State;
            var fix = await TryAnchorAsync(0, true, Suppression.None, null, true, goalIdx, segIdx, ct).ConfigureAwait(false);
            if (fix is null) return new("RecoveryFixUnavailable", false, rescued, null);
            lastFix = fix;
            current = CurrentCell(_twin.Current);
            if (IsDisplaced(moveRes.LastTrustedFrame.State, _twin.Current, request.Policy) ||
                IsDisplaced(beforeAnchor, _twin.Current, request.Policy))
            {
                return new("RouteDisplaced", false, rescued, lastFix);
            }
        }

        var seg = plan.Segments[segIdx];
        if (seg.CanAnchorAfter && reachedGoal is not null &&
            reachedGoal.FacingDeg is null &&
            _twin.Current.PositionValid &&
            _twin.Current.State.Layer == reachedGoal.Cell.Layer &&
            NavMath.Distance(_twin.Current.State.Col - reachedGoal.Cell.Col, _twin.Current.State.Row - reachedGoal.Cell.Row) <= reachedGoal.ToleranceCells)
        {
            return new(null, false, rescued, lastFix);
        }

        CellId? suspected = ContactAhead(plan.Segments, segIdx, current, overlaySnap);
        var nearby = verifiedRecent.Where(id => current is { } here && WithinOneStep(here, id) && id != suspected).ToArray();
        var decision = _recoveryPolicy.Decide(
            _grid, _overlay, _twin.Current, moveRes.Assessment,
            suspected, nearby, planSig, _clockMs(), rescueCooldownReady: !rescued);

        if (decision.Action == RecoveryActionKind.Unstuck)
        {
            if (_unstuck is null)
                return new("RecoveryUnstuckUnavailable", false, rescued, lastFix);
            var rescue = await _unstuck.UnstuckAsync(RescueIntent.NorthOnly, ct).ConfigureAwait(false);
            if (!rescue.Confirmed || !rescue.HUDRestored)
                return new($"UnstuckFailed:{rescue.Text}", false, rescued, lastFix);
            if (_relockPitchAsync is not null)
            {
                bool pitchOk = await _relockPitchAsync(ct).ConfigureAwait(false);
                Trace.TraceInformation("PostUnstuckPitchLock Verified={0} Rescue={1}", pitchOk, rescue.Text);
                if (!pitchOk)
                    return new("PostUnstuckPitchUnverified", false, rescued, lastFix);
            }
            rescued = true;
            verifiedRecent.Clear();
        }

        if (decision.Action == RecoveryActionKind.Fail)
            return new(decision.Reason, false, rescued, lastFix);

        bool needFix = decision.NeedPositionFix && (!fixedBefore || decision.Action == RecoveryActionKind.Unstuck);
        if (decision.Action == RecoveryActionKind.RetreatAndRehearse &&
            decision.RetreatCell is { } retreat && current != retreat)
        {
            var step = PlanRetreat(request, current, retreat, suspected, ct);
            if (step is not null)
            {
                var back = await _groundMotion.ExecuteSegmentAsync(step, ct, allowMoveScan: false).ConfigureAwait(false);
                if (!back.Completed) return new("RetreatBlocked", false, rescued, lastFix);
                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false))
                    return new("RetreatNotStationary", false, rescued, lastFix);
                needFix |= CurrentCell(back.FinalFrame) != retreat;
            }
            else if (!fixedBefore)
            {
                needFix = true;
            }
        }

        if (needFix)
        {
            var fix = await TryAnchorAsync(0, safeStop: true, Suppression.None, keyTarget: null, confirmedFault: true, goalIdx, segIdx, ct).ConfigureAwait(false);
            if (fix is null) return new("RecoveryFixUnavailable", false, rescued, lastFix);
            lastFix = fix;
        }

        if (CurrentCell(_twin.Current) is not { } footing ||
            !_recoveryPolicy.IsSafeDryStandingCell(_grid, footing, _twin.Current.State.ElevationM))
            return new("RecoveryUnsafeFooting", false, rescued, lastFix);

        return new(null, true, rescued, lastFix);
    }

    private async Task RestorePendingCameraOnExitAsync(Dictionary<int, CameraReceipt> activeTurns, int outerDepth, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || (activeTurns.Count == 0 && _camera.PendingDepth <= outerDepth))
            return;

        foreach (var receipt in activeTurns.Values.OrderByDescending(r => r.Id))
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                await _camera.RestoreAsync(receipt, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.TraceWarning("CameraRestoreFailed Receipt={0} Error={1}", receipt.Id, ex.Message);
                break;
            }
        }

        if (!ct.IsCancellationRequested && _camera.PendingDepth > outerDepth)
        {
            try
            {
                await _camera.RestoreAllAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.TraceWarning("CameraCleanupFailed Error={0}", ex.Message);
            }
        }
        activeTurns.Clear();
    }

    private async Task<PositionFix?> TryAnchorAsync(
        double distanceM,
        bool safeStop,
        Suppression suppressed,
        CellId? keyTarget,
        bool confirmedFault,
        int leg,
        int segment,
        CancellationToken ct)
    {
        var cur = _twin.Current;
        if (_camera.PendingDepth > 0 && !_allowMapFixInView) suppressed |= Suppression.CameraTransaction;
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
            if (permit.UsesMap)
                _anchorPolicy.MapOpened(permit);

            GridPoint? prior = cur.PositionValid && double.IsFinite(cur.State.Col) && double.IsFinite(cur.State.Row)
                ? new GridPoint(cur.State.Col, cur.State.Row)
                : null;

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
                _longDistanceFixDeferred = true;
                double retryGap = Math.Min(12.0, _anchorPolicy.ThresholdMeters * 0.25);
                _nextLongDistanceRetryAtM = _anchorPolicy.DistanceM + retryGap;
                Trace.TraceWarning("LongDistanceFixDeferred Failure={0} Leg={1} Seg={2} GapM={3:F1}",
                    ex.Failure, leg, segment, retryGap);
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
            if (permit.Reason == FixReason.LongDistance && cur.BodyKnown)
                fix = fix with { BodyYawDeg = null };
            fix = PositionFixSupport.SnapToSupportedCell(_grid, fix, curBeforeCorrect.State.Layer);
            if (permit.Reason == FixReason.LongDistance && fix.ErrorCells > 6.0)
            {
                _nextLongDistanceRetryAtM = _anchorPolicy.DistanceM + 25.0;
                Trace.TraceWarning("LongDistanceFixOutlier Error={0:F2}; deferring 25m.", fix.ErrorCells);
                return null;
            }
            try
            {
                _twin.Correct(fix);
            }
            catch (InvalidOperationException ex) when (permit.Reason == FixReason.LongDistance)
            {
                _nextLongDistanceRetryAtM = _anchorPolicy.DistanceM + 25.0;
                Trace.TraceWarning("LongDistanceFixTwinRejected Reason={0}; deferring 25m.", ex.Message);
                return null;
            }

            _longDistanceFixDeferred = false;
            _nextLongDistanceRetryAtM = 0;
            accepted = true;
            return fix;
        }
        finally
        {
            _anchorPolicy.Complete(permit, accepted);
        }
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
            Start = PositionFixSupport.SnapStartFrameToSupported(_grid, snap, _twin.Current with { OverlayVersion = snap.Version }),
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
            Trace.TraceInformation("RetreatSkipped Code={0}", ex.Code);
        }
        return null;
    }

    private bool IsDisplaced(TwinState before, TwinFrame after, RoutePolicy policy)
    {
        if (ReplanDriftCells is not double limit || !after.PositionValid)
            return false;
        if (CurrentCell(after) is { } hereCell &&
            policy.Forbidden.Contains(hereCell) &&
            _grid.TryGet(hereCell, out var hc) && hc.Tags.HasFlag(Region.Dock))
            return true;
        return after.State.Layer != before.Layer ||
            NavMath.Distance(before.Col - after.State.Col, before.Row - after.State.Row) > limit;
    }

    private static bool WithinOneStep(CellId a, CellId b) =>
        a.Layer == b.Layer && Math.Abs(a.Col - b.Col) <= 1 && Math.Abs(a.Row - b.Row) <= 1;

    private static CellId? ContactAhead(ImmutableArray<RouteSegment> segments, int segIdx, CellId? current, ObstacleView overlaySnap)
    {
        if (current is not { } cell) return null;
        var seg = segments[segIdx];
        if (segIdx > 0 && !seg.Edges.IsDefaultOrEmpty &&
            NavMath.Distance(cell.Col - seg.Edges[0].From.Col, cell.Row - seg.Edges[0].From.Row) > 1.5)
        {
            for (int i = 0; i <= segIdx; i++)
            {
                var edges = segments[i].Edges;
                if (edges.IsDefaultOrEmpty) continue;
                foreach (var e in edges)
                {
                    if (e.To != cell && !overlaySnap.Blocked.Contains(e.To) && WithinOneStep(cell, e.From))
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

    private bool IsLongDistanceDeferred() =>
        _nextLongDistanceRetryAtM > 0 && _anchorPolicy.DistanceM < _nextLongDistanceRetryAtM;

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
