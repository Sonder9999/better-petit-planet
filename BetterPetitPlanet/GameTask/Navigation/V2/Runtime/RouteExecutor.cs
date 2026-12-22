using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public sealed record RouteExecutionResult(
    bool Succeeded,
    string? FailureCode,
    int CompletedGoals,
    int MapOpens,
    PositionFix? LastFix,
    double? ArrivalErrorCells,
    ImmutableArray<Arrival> Arrivals);

/// <summary>
/// Executes a rehearsed RoutePlan segment-by-segment (Axis, Diagonal45, Stair, SingleStep, DoubleStep,
/// Turn, Restore, Face). Enforces AnchorPolicy gating for every M-map open (strictly 0 opens during
/// turns, reversible camera transactions, and single/double steps), detects stale overlay versions,
/// and invokes RecoveryPolicy on collisions.
/// </summary>
public sealed class RouteExecutor
{
    private readonly INavGridProvider _grid;
    private readonly IRoutePlanner _planner;
    private readonly IObstacleOverlay _overlay;
    private readonly INavigationDigitalTwin _twin;
    private readonly GroundMotion _groundMotion;
    private readonly StepSequenceExecutor? _stepExecutor;
    private readonly ReversibleCamera _camera;
    private readonly AnchorPolicy _anchorPolicy;
    private readonly IPositionFixProvider? _localizer;
    private readonly RecoveryPolicy _recoveryPolicy;
    private readonly IUnstuckService? _unstuck;
    private readonly NavEventWriter? _events;
    private readonly Func<long> _clockMs;
    private readonly Action<TwinFrame, RoutePlan?, PositionFix?, int, string>? _onProgress;
    private readonly Func<CancellationToken, Task<bool>>? _relockPitchAsync;
    private RoutePlan? _activePlan;
    private bool _longDistanceFixDeferred;
    private double _nextLongDistanceRetryAtM;

    internal void RecordCamera(CameraReceipt receipt, string scope) =>
        _events?.WriteTurn(_twin.Current.Seq, _clockMs(), receipt, _camera.YawIntervalMs, scope);

    public int MapOpens => _anchorPolicy.MapOpens;
    internal Func<TwinFrame, CancellationToken, Task>? OnTargetInterrupt { get; set; }
    internal void RequestPositionCheck() => _recheckAfterView = true;
    private bool _recheckAfterView;
    private bool _allowMapFixInView;

    public RouteExecutor(
        INavGridProvider grid,
        IRoutePlanner planner,
        IObstacleOverlay overlay,
        INavigationDigitalTwin twin,
        GroundMotion groundMotion,
        ReversibleCamera camera,
        AnchorPolicy anchorPolicy,
        StepSequenceExecutor? stepExecutor = null,
        IPositionFixProvider? localizer = null,
        RecoveryPolicy? recoveryPolicy = null,
        IUnstuckService? unstuck = null,
        NavEventWriter? events = null,
        Func<long>? clockMs = null,
        Action<TwinFrame, RoutePlan?, PositionFix?, int, string>? onProgress = null,
        Func<CancellationToken, Task<bool>>? relockPitchAsync = null)
    {
        _grid = grid ?? throw new ArgumentNullException(nameof(grid));
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _twin = twin ?? throw new ArgumentNullException(nameof(twin));
        _groundMotion = groundMotion ?? throw new ArgumentNullException(nameof(groundMotion));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _anchorPolicy = anchorPolicy ?? throw new ArgumentNullException(nameof(anchorPolicy));
        _stepExecutor = stepExecutor;
        _localizer = localizer;
        _recoveryPolicy = recoveryPolicy ?? new RecoveryPolicy();
        _unstuck = unstuck;
        _events = events;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _onProgress = onProgress;
        _relockPitchAsync = relockPitchAsync;
    }

    public async Task<RouteExecutionResult> ExecuteAsync(
        RouteRequest request,
        Func<Arrival, CancellationToken, Task>? onArrival,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var arrivals = ImmutableArray.CreateBuilder<Arrival>();
        // A caller may own a reversible observation view across short ground legs.
        int outerDepth = _camera.PendingDepth;
        var activeTurns = new Dictionary<int, CameraReceipt>();
        var verifiedRecent = new List<CellId>();
        PositionFix? lastFix = null;
        double? lastArrivalError = null;
        int goalIdx = 0;
        bool rescued = false;
        bool startRechecked = false;
        int stepReplans = 0;
        _recoveryPolicy.BeginNewLeg();
        RouteExecutionResult Fail(string code) =>
            new(false, code, goalIdx, MapOpens, lastFix, lastArrivalError, arrivals.ToImmutable());

        try
        {
            _allowMapFixInView = request.Policy.AllowMapFixInView;
            while (goalIdx < request.Goals.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false))
                    return Fail("RouteNotStationary");
                var remainingGoals = request.Goals.Skip(goalIdx).ToImmutableArray();
                var overlaySnap = _overlay.Snapshot(_clockMs());
                var startFrame = _twin.Current with { OverlayVersion = overlaySnap.Version };
                var first = remainingGoals[0];
                if (outerDepth > 0 && (first.KeyTarget || (!_allowMapFixInView && _anchorPolicy.FixPending && !IsLongDistanceDeferred())))
                    return Fail("RestoreView");
                if ((outerDepth == 0 || _allowMapFixInView) && _recheckAfterView && _localizer is not null)
                {
                    _recheckAfterView = false;
                    try
                    {
                        var pending = await TryAnchorAsync(0, true, Suppression.None, null, true, goalIdx, -1, ct).ConfigureAwait(false);
                        if (pending is null) return Fail("PendingFixFailed");
                        lastFix = pending;
                        startFrame = _twin.Current with { OverlayVersion = overlaySnap.Version };
                    }
                    catch (LocalizationException ex) when (ex.Failure is LocalizationFailure.WeakTexture
                        or LocalizationFailure.NameplateNotFound
                        or LocalizationFailure.ZoomUnconfirmed
                        or LocalizationFailure.CenteringBudgetExceeded)
                    {
                        _nextLongDistanceRetryAtM = _anchorPolicy.DistanceM + 15.0;
                        Serilog.Log.Warning("Post-view recheck {Failure} at leg {Leg}; deferring 15m to move to a textured landmark.", ex.Failure, goalIdx);
                    }
                }
                // A safe stop can already satisfy the goal from an adjacent cell.
                if (activeTurns.Count == 0 && CanStopHere(first, startFrame, overlaySnap))
                {
                    var fix = await TryAnchorAsync(0, true, Suppression.None, first.KeyTarget ? first.Cell : null,
                        false, goalIdx, -1, ct).ConfigureAwait(false);
                    if (fix is not null) lastFix = fix;
                    if (fix is null || CanStopHere(first, _twin.Current, overlaySnap))
                        await CompleteGoalAsync(first).ConfigureAwait(false);
                    continue;
                }

                var subRequest = request with
                {
                    Start = PositionFixSupport.SnapStartFrameToSupported(_grid, overlaySnap, startFrame),
                    Goals = remainingGoals
                };

                RoutePlan plan;
                try
                {
                    plan = _planner.Rehearse(_grid, overlaySnap, subRequest, ct);
                }
                catch (NavPlanException ex) when (
                    (ex.Code is "UnsupportedStart" or "NoPath" ||
                     (ex.Code == "UnsafeEndpoint" && !IsStoppableStart(_grid, overlaySnap, request.Policy, subRequest.Start))) &&
                    !startRechecked && _localizer is not null && (_camera.PendingDepth == 0 || _allowMapFixInView))
                {
                    // A bank pulse, partial step-jump, isolated pocket, or coast drift may leave the predicted start
                    // unsupported, disconnected, or on a non-stoppable cell. Re-measure once without relaxing clearance checks.
                    startRechecked = true;
                    var fix = await TryAnchorAsync(0, true, Suppression.None, null, true, goalIdx, -1, ct).ConfigureAwait(false);
                    if (fix is null) return Fail(ex.Code);
                    lastFix = fix;
                    verifiedRecent.Clear();
                    continue;
                }
                catch (NavPlanException ex)
                {
                    return Fail(ex.Code);
                }

                if (outerDepth > 0 && (plan.Segments.Any(s => s.Kind is not (SegmentKind.Axis or SegmentKind.Diagonal45)) ||
                    (!_allowMapFixInView && _anchorPolicy.DistanceM + plan.Segments.Sum(s => s.Edges.Sum(e => e.LengthM)) >= Math.Max(_anchorPolicy.ThresholdMeters, _nextLongDistanceRetryAtM))))
                    return Fail("RestoreView");

                _activePlan = plan;
                _events?.WritePlan(plan);
                _onProgress?.Invoke(_twin.Current, plan, lastFix, MapOpens, $"Planned:{plan.Segments.Length}segs");
                string planSig = $"{plan.OverlayVersion}:{plan.Segments.Length}:{plan.TotalSeconds:F2}";
                int nextLocalGoal = 0;
                bool needReplan = false;

                // A recovery fix may already put the player on the goal. No segment will signal arrival.
                while (nextLocalGoal < plan.GoalEndIndices.Length && plan.GoalEndIndices[nextLocalGoal] == -1)
                {
                    var goal = remainingGoals[nextLocalGoal++];
                    var fix = await TryAnchorAsync(0, true, Suppression.None, goal.KeyTarget ? goal.Cell : null,
                        false, goalIdx, -1, ct).ConfigureAwait(false);
                    if (fix is not null) lastFix = fix;
                    // A snapped origin is not evidence of arrival outside the actual tolerance.
                    if (subRequest.Start != startFrame && !WithinTolerance(goal, _twin.Current))
                        return Fail("ArrivalTolerance");
                    await CompleteGoalAsync(goal).ConfigureAwait(false);
                }

                for (int segIdx = 0; segIdx < plan.Segments.Length; segIdx++)
                {
                    ct.ThrowIfCancellationRequested();

                    // Detect stale overlay version at segment boundary.
                    if (_overlay.Snapshot(_clockMs()).Version != plan.OverlayVersion)
                    {
                        needReplan = true;
                        break;
                    }

                    var seg = plan.Segments[segIdx];
                    NavGoal? reachedGoal = nextLocalGoal < plan.GoalEndIndices.Length &&
                        plan.GoalEndIndices[nextLocalGoal] == segIdx ? remainingGoals[nextLocalGoal] : null;
                    TrackVerifiedCell(verifiedRecent, _twin.Current);
                    double segDistanceM = seg.Edges.IsDefaultOrEmpty ? 0 : seg.Edges.Sum(e => e.LengthM);
                    Suppression suppression = SuppressionFor(seg.Kind, activeTurns.Count > 0, seg.CanAnchorAfter);

                    switch (seg.Kind)
                    {
                        case SegmentKind.Turn:
                        {
                            var receipt = await _camera.TurnAsync(seg.TurnDeg, ct).ConfigureAwait(false);
                            if (seg.TurnPairId is int pairId) activeTurns[pairId] = receipt;
                            RecordCamera(receipt, "Turn");
                            _anchorPolicy.Evaluate(0, safeStop: false, suppressed: Suppression.CameraTransaction);
                            break;
                        }

                        case SegmentKind.Restore:
                        {
                            if (seg.TurnPairId is int pairId && activeTurns.TryGetValue(pairId, out var openReceipt))
                            {
                                var restoreReceipt = await _camera.RestoreAsync(openReceipt, ct).ConfigureAwait(false);
                                activeTurns.Remove(pairId);
                                RecordCamera(restoreReceipt, "Restore");
                            }
                            else
                            {
                                await _camera.RestoreAllAsync(ct).ConfigureAwait(false);
                                activeTurns.Clear();
                            }
                            _anchorPolicy.Evaluate(0, safeStop: false, suppressed: Suppression.Restore);
                            break;
                        }

                        case SegmentKind.Face:
                        {
                            await _groundMotion.ExecuteSegmentAsync(seg, ct).ConfigureAwait(false);
                            _anchorPolicy.Evaluate(0, safeStop: false, suppressed: Suppression.BodyTurn);
                            break;
                        }

                        case SegmentKind.SingleStep:
                        case SegmentKind.DoubleStep:
                        {
                            if (_stepExecutor is null)
                                return new RouteExecutionResult(false, "StepExecutorUnavailable", goalIdx, MapOpens, lastFix, lastArrivalError, arrivals.ToImmutable());

                            var stepRes = await _stepExecutor.ExecuteSegmentAsync(seg, ct).ConfigureAwait(false);
                            foreach (var trig in stepRes.Triggers)
                            {
                                int targetLayer = seg.Edges.IsDefaultOrEmpty ? _twin.Current.State.Layer : seg.Edges[^1].To.Layer;
                                _events?.WriteJump(_twin.Current.Seq, trig.DownMs, trig.StepIndex, trig.PromptScore,
                                    trig.DownMs, trig.UpMs, trig.DisappearedConfirmed, trig.RelitConfirmed, targetLayer, MapOpens);
                            }

                            // Strict zero map opens during single/double steps.
                            _anchorPolicy.Evaluate(segDistanceM, safeStop: false, suppressed: suppression);
                            if (!stepRes.Succeeded)
                            {
                                var code = stepRes.FailureCode ?? "StepUnconfirmed";
                                bool recoverableNoPrompt = code == "PromptNotAppeared" && stepRes.ExecutedSteps == 0;
                                bool recoverableLanding = code == "UnconfirmedLanding" && _localizer is not null;
                                if ((!recoverableNoPrompt && !recoverableLanding) ||
                                    seg.Edges.IsDefaultOrEmpty || stepReplans >= 5)
                                {
                                    if (stepRes.ExecutedSteps > 0) _recheckAfterView = true;
                                    return Fail(code);
                                }

                                // A missing prompt or unconfirmed landing requires settling and re-anchoring.
                                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false)) return Fail(code);
                                foreach (var pair in activeTurns.OrderByDescending(p => p.Value.Id).ToArray())
                                {
                                    var restored = await _camera.RestoreAsync(pair.Value, ct).ConfigureAwait(false);
                                    activeTurns.Remove(pair.Key);
                                    RecordCamera(restored, "Restore");
                                }
                                if (_camera.PendingDepth != 0) return Fail(code);
                                var edge = seg.Edges[0];
                                if (recoverableNoPrompt)
                                    _overlay.BlockStep(edge);
                                stepReplans++;
                                _events?.WriteStateChange(_twin.Current.Seq, _clockMs(), code, "Replan",
                                    $"{edge.From}->{edge.To},attempt={stepReplans},{stepRes.Evidence}");
                                if (_localizer is not null)
                                {
                                    var fix = await TryAnchorAsync(0, true, Suppression.None, null, true, goalIdx, segIdx, ct).ConfigureAwait(false);
                                    if (fix is null) return Fail(code);
                                    lastFix = fix;
                                }
                                if (CurrentCell(_twin.Current) is not { } here || (_localizer is null && here != edge.From) ||
                                    !_recoveryPolicy.IsSafeDryStandingCell(_grid, here, _twin.Current.State.ElevationM))
                                    return Fail(code);
                                verifiedRecent.Clear();
                                needReplan = true;
                            }
                            else
                            {
                                await _groundMotion.SettleAsync(ct).ConfigureAwait(false);
                            }
                            break;
                        }

                        case SegmentKind.Axis:
                        case SegmentKind.Diagonal45:
                        case SegmentKind.Stair:
                        {
                            var moveRes = await _groundMotion.ExecuteSegmentAsync(seg, ct).ConfigureAwait(false);
                            if (moveRes.PausedForFocus)
                            {
                                await _groundMotion.SettleAsync(ct).ConfigureAwait(false);
                                verifiedRecent.Clear();
                                needReplan = true;
                                break;
                            }
                            if (!moveRes.Completed)
                            {
                                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false) || activeTurns.Count != 0)
                                    return Fail("RecoveryNotStationary");

                                if (outerDepth > 0)
                                {
                                    _recheckAfterView = true;
                                    return Fail("RestoreView");
                                }
                                // Held keys still advance the prediction while low flow is being confirmed.
                                // Resolve multi-cell uncertainty before marking a wall or choosing a reverse step.
                                var current = CurrentCell(_twin.Current);
                                bool fixedBefore = current is null || CurrentCell(moveRes.LastTrustedFrame) is not { } trusted ||
                                    !WithinOneStep(current.Value, trusted);
                                if (fixedBefore)
                                {
                                    var fix = await TryAnchorAsync(0, true, Suppression.None, null, true, goalIdx, segIdx, ct).ConfigureAwait(false);
                                    if (fix is null) return Fail("RecoveryFixUnavailable");
                                    lastFix = fix;
                                    current = CurrentCell(_twin.Current);
                                }

                                if (seg.CanAnchorAfter && reachedGoal is not null &&
                                    CanStopHere(reachedGoal, _twin.Current, overlaySnap))
                                    break;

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
                                    var rescue = await _unstuck.UnstuckAsync(RescueIntent.Any, ct).ConfigureAwait(false);
                                    if (!rescue.Confirmed || !rescue.HudReady)
                                        return Fail($"UnstuckFailed:{rescue.Text}");
                                    if (_relockPitchAsync is not null)
                                    {
                                        bool pitchOk = await _relockPitchAsync(ct).ConfigureAwait(false);
                                        Serilog.Log.Information("Post-unstuck PitchLock verified={Verified} rescue={Text}", pitchOk, rescue.Text);
                                        if (!pitchOk)
                                            return Fail("PostUnstuckPitchUnverified");
                                    }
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
                                        var back = await _groundMotion.ExecuteSegmentAsync(step, ct).ConfigureAwait(false);
                                        if (!back.Completed) return Fail("RetreatBlocked");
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
                                    var fix = await TryAnchorAsync(0, safeStop: true, Suppression.None, keyTarget: null, confirmedFault: true, goalIdx, segIdx, ct).ConfigureAwait(false);
                                    if (fix is null) return Fail("RecoveryFixUnavailable");
                                    lastFix = fix;
                                }

                                if (CurrentCell(_twin.Current) is not { } footing ||
                                    !_recoveryPolicy.IsSafeDryStandingCell(_grid, footing, _twin.Current.State.ElevationM))
                                    return Fail("RecoveryUnsafeFooting");
                                needReplan = true;
                                break;
                            }

                            if (moveRes.InterruptedForTarget && OnTargetInterrupt is { } onTarget)
                            {
                                if (await _groundMotion.SettleAsync(ct).ConfigureAwait(false))
                                {
                                    await onTarget(_twin.Current, ct).ConfigureAwait(false);
                                    needReplan = true;
                                    break;
                                }
                            }

                            if (!seg.Edges.IsDefaultOrEmpty)
                                foreach (var e in seg.Edges) verifiedRecent.Add(e.To);
                            break;
                        }
                    }

                    if (needReplan) break;

                    _activePlan = plan;
                    _events?.WriteSegmentDone(_twin.Current.Seq, _clockMs(), segIdx, seg.Kind, segDistanceM, _twin.Current, MapOpens);
                    _onProgress?.Invoke(_twin.Current, plan, lastFix, MapOpens, $"Seg {segIdx + 1}/{plan.Segments.Length} ({seg.Kind})");

                    // Evaluate AnchorPolicy only at safe boundaries when not suppressed.
                    bool canAnchorHere = seg.CanAnchorAfter && activeTurns.Count == 0 && suppression == Suppression.None;
                    bool anchorChangedPose = false;
                    if (canAnchorHere)
                    {
                        CellId? keyTarget = reachedGoal is { KeyTarget: true } g ? g.Cell : null;
                        var prevCell = CurrentCell(_twin.Current);
                        double prevBody = _twin.Current.State.BodyYawDeg;
                        var fix = await TryAnchorAsync(segDistanceM, safeStop: true, Suppression.None, keyTarget, confirmedFault: false, goalIdx, segIdx, ct).ConfigureAwait(false);
                        if (fix is not null)
                        {
                            lastFix = fix;
                            if (reachedGoal is not null && !WithinTolerance(reachedGoal, _twin.Current))
                            {
                                needReplan = true;
                                break;
                            }
                            anchorChangedPose = CurrentCell(_twin.Current) != prevCell ||
                                Math.Abs(NavMath.Wrap180(_twin.Current.State.BodyYawDeg - prevBody)) > MotionProfile.TurnToleranceDeg;
                        }
                    }
                    else if (seg.Kind is SegmentKind.Axis or SegmentKind.Diagonal45 or SegmentKind.Stair)
                    {
                        _anchorPolicy.Evaluate(segDistanceM, safeStop: false, suppressed: suppression);
                    }

                    if (reachedGoal is not null)
                    {
                        await CompleteGoalAsync(reachedGoal).ConfigureAwait(false);
                        nextLocalGoal++;
                    }
                    if (segIdx + 1 < plan.Segments.Length && anchorChangedPose)
                    {
                        needReplan = true;
                        break;
                    }
                }

                if (!needReplan && nextLocalGoal == remainingGoals.Length)
                    break;
            }
        }
        finally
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
                        await _camera.RestoreAllAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        System.Diagnostics.Trace.TraceWarning("Camera cleanup failed on route exit: {0}", ex);
                    }
                }
                activeTurns.Clear();
                _allowMapFixInView = false;
            }
        }

        return new RouteExecutionResult(
            Succeeded: goalIdx >= request.Goals.Length,
            FailureCode: null,
            CompletedGoals: goalIdx,
            MapOpens: MapOpens,
            LastFix: lastFix,
            ArrivalErrorCells: lastArrivalError,
            Arrivals: arrivals.ToImmutable());

        static bool WithinTolerance(NavGoal goal, TwinFrame pose) =>
            pose.PositionValid && pose.State.Layer == goal.Cell.Layer && double.IsFinite(goal.ToleranceCells) &&
            NavMath.Distance(pose.State.Col - goal.Cell.Col, pose.State.Row - goal.Cell.Row) <= goal.ToleranceCells;

        bool CanStopHere(NavGoal goal, TwinFrame pose, ObstacleView view) =>
            goal.FacingDeg is null && pose.BodyKnown && pose.NorthTrusted && pose.PitchLocked && WithinTolerance(goal, pose) &&
            CurrentCell(pose) is { } here && !view.Blocked.Contains(here) && !view.Blocked.Contains(goal.Cell) &&
            !request.Policy.Forbidden.Contains(here) && !request.Policy.Forbidden.Contains(goal.Cell) &&
            _recoveryPolicy.IsSafeDryStandingCell(_grid, here, pose.State.ElevationM) &&
            _recoveryPolicy.IsSafeDryStandingCell(_grid, goal.Cell);

        async Task CompleteGoalAsync(NavGoal goal)
        {
            var pose = _twin.Current;
            double err = NavMath.Distance(pose.State.Col - goal.Cell.Col, pose.State.Row - goal.Cell.Row);
            if (double.IsFinite(err)) lastArrivalError = err;
            var arrival = new Arrival(goal, pose, lastFix, err, _recoveryPolicy.IsSafeDryStandingCell(
                _grid, goal.Cell, allowPerimeterStop: goal.AllowPerimeterStop));
            arrivals.Add(arrival);
            if (onArrival is not null) await onArrival(arrival, ct).ConfigureAwait(false);
            if (++goalIdx < request.Goals.Length)
            {
                _recoveryPolicy.BeginNewLeg();
                rescued = false;
                startRechecked = false;
            }
        }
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

    private bool IsLongDistanceDeferred() =>
        _nextLongDistanceRetryAtM > 0 && _anchorPolicy.DistanceM < _nextLongDistanceRetryAtM;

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
            fix = PositionFixSupport.SnapToSupportedCell(_grid, fix, curBeforeCorrect.State.Layer);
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
