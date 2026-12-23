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
public sealed partial class RouteExecutor
{
    private readonly FishingRunTelemetry? _telemetry;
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
    internal void RequestPositionCheck() => _positionCheckRequested = true;
    private bool _positionCheckRequested;
    private int _viewDepth;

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
        Func<CancellationToken, Task<bool>>? relockPitchAsync = null,
        FishingRunTelemetry? telemetry = null)
    {
        _grid = grid ?? throw new ArgumentNullException(nameof(grid));
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _twin = twin ?? throw new ArgumentNullException(nameof(twin));
        _groundMotion = groundMotion ?? throw new ArgumentNullException(nameof(groundMotion));
        _telemetry = telemetry;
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
        using var travel = _telemetry?.Measure(FishingActivity.Walk);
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
            _viewDepth = request.Policy.AllowMapFixInView ? outerDepth : 0;
            while (goalIdx < request.Goals.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false))
                    return Fail("RouteNotStationary");
                var remainingGoals = request.Goals.Skip(goalIdx).ToImmutableArray();
                var overlaySnap = _overlay.Snapshot(_clockMs());
                var startFrame = _twin.Current with { OverlayVersion = overlaySnap.Version };
                var first = remainingGoals[0];
                if (_positionCheckRequested && _localizer is not null)
                {
                    var (pending, deferred) = await CheckPendingAsync(goalIdx, ct).ConfigureAwait(false);
                    if (pending is null && !deferred) return Fail("PendingFixFailed");
                    lastFix = pending ?? lastFix;
                    startFrame = _twin.Current with { OverlayVersion = overlaySnap.Version };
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
                    DistanceSinceFixM = _anchorPolicy.DistanceM,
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
                    !startRechecked && _localizer is not null && _camera.PendingDepth == outerDepth)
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
                    if (await CompleteGoalAsync(goal).ConfigureAwait(false))
                    {
                        needReplan = true;
                        break;
                    }
                }
                if (needReplan) continue;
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
                                await _camera.RestoreToDepthAsync(outerDepth, ct).ConfigureAwait(false);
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

                            using var stepTiming = _telemetry?.Measure(FishingActivity.Step);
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
                                using var recovery = _telemetry?.Measure(FishingActivity.Recovery);
                                var code = stepRes.FailureCode ?? "StepUnconfirmed";
                                bool recoverableNoPrompt = code == "PromptNotAppeared" && stepRes.ExecutedSteps == 0;
                                bool recoverableLanding = code == "UnconfirmedLanding" && _localizer is not null;
                                if ((!recoverableNoPrompt && !recoverableLanding) ||
                                    seg.Edges.IsDefaultOrEmpty || stepReplans >= 5)
                                {
                                    if (EvidenceEnabled && stepRes.ExecutedSteps > 0)
                                        await RefreshLayerAsync(goalIdx, segIdx, ct).ConfigureAwait(false);
                                    if (stepRes.ExecutedSteps > 0) _positionCheckRequested = true;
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
                                if (_camera.PendingDepth != outerDepth) return Fail(code);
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
                                bool settled = await _groundMotion.SettleAsync(ct).ConfigureAwait(false);
                                if (EvidenceEnabled)
                                {
                                    if (!settled) return Fail("StepNotStationary");
                                    OnMovement?.Invoke();
                                    QueueLanding();
                                    // Distance was already accumulated under step suppression.
                                    segDistanceM = 0;
                                    suppression = SuppressionFor(SegmentKind.Axis, activeTurns.Count > 0,
                                        seg.CanAnchorAfter && IsStoppableStart(_grid, overlaySnap, request.Policy, _twin.Current));
                                }
                            }
                            break;
                        }

                        case SegmentKind.Axis:
                        case SegmentKind.Diagonal45:
                        case SegmentKind.Stair:
                        {
                            using var stair = seg.Kind == SegmentKind.Stair ? _telemetry?.Measure(FishingActivity.Step) : null;
                            var origin = _twin.Current.State;
                            var moveRes = await _groundMotion.ExecuteSegmentAsync(seg, ct).ConfigureAwait(false);
                            if (moveRes.PausedForFocus)
                            {
                                OnMovement?.Invoke();
                                if (EvidenceEnabled) _positionCheckRequested = true;
                                await _groundMotion.SettleAsync(ct).ConfigureAwait(false);
                                verifiedRecent.Clear();
                                needReplan = true;
                                break;
                            }
                            if (EvidenceEnabled && seg.Kind == SegmentKind.Stair) QueueLanding();
                            if (!moveRes.Completed)
                            {
                                var recovery = await RecoverAsync(request, plan, segIdx, goalIdx, moveRes, overlaySnap,
                                    verifiedRecent, planSig, rescued, activeTurns.Count != 0, reachedGoal,
                                    goal => CanStopHere(goal, _twin.Current, overlaySnap), ct).ConfigureAwait(false);
                                lastFix = recovery.Fix ?? lastFix;
                                rescued = recovery.Rescued;
                                if (recovery.Failure is { } failure) return Fail(failure);
                                needReplan = !recovery.Arrived;
                                break;
                            }

                            if (EvidenceEnabled && _afterLanding && seg.Kind != SegmentKind.Stair)
                                await CheckLandingFlowAsync(moveRes, goalIdx, segIdx, ct).ConfigureAwait(false);
                            if (moveRes.InterruptedForTarget && OnTargetInterrupt is { } onTarget)
                            {
                                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false)) return Fail("TargetNotStationary");
                                var stopped = _twin.Current.State;
                                double walked = NavMath.Distance(stopped.Col - origin.Col, stopped.Row - origin.Row);
                                _anchorPolicy.Evaluate(walked * _grid.Metadata.Spec.MetersPerCell, safeStop: false);
                                await onTarget(_twin.Current, ct).ConfigureAwait(false);
                                needReplan = true;
                                break;
                            }

                            if (seg.Kind == SegmentKind.Stair && _twin.Current.State.Layer != seg.ExpectedEnd.Layer)
                            {
                                if (EvidenceEnabled) await RefreshLayerAsync(goalIdx, segIdx, ct).ConfigureAwait(false);
                                _positionCheckRequested = true;
                                return Fail("UnconfirmedLanding");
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
                    if (EvidenceEnabled && _afterLanding && !IsStoppableStart(_grid, overlaySnap, request.Policy, _twin.Current))
                        canAnchorHere = false;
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

                    // Point and sweep endpoints can share the same segment boundary.
                    while (nextLocalGoal < plan.GoalEndIndices.Length && plan.GoalEndIndices[nextLocalGoal] == segIdx)
                    {
                        var goal = remainingGoals[nextLocalGoal++];
                        if (goal.KeyTarget && (!canAnchorHere || goal != reachedGoal))
                        {
                            var fix = await TryAnchorAsync(0, true, Suppression.None, goal.Cell, false,
                                goalIdx, segIdx, ct).ConfigureAwait(false);
                            if (fix is not null)
                            {
                                lastFix = fix;
                                if (!WithinTolerance(goal, _twin.Current)) { needReplan = true; break; }
                                anchorChangedPose = true;
                            }
                        }
                        if (await CompleteGoalAsync(goal).ConfigureAwait(false)) { needReplan = true; break; }
                    }
                    if (needReplan) break;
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
            await RestoreRouteTurnsAsync(activeTurns, outerDepth, ct).ConfigureAwait(false);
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
            !(goal.TravelPolicy ?? request.Policy).Forbidden.Contains(here) &&
            !(goal.TravelPolicy ?? request.Policy).Forbidden.Contains(goal.Cell) &&
            _recoveryPolicy.IsSafeDryStandingCell(_grid, here, pose.State.ElevationM) &&
            _recoveryPolicy.IsSafeDryStandingCell(_grid, goal.Cell);

        async Task<bool> CompleteGoalAsync(NavGoal goal)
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
                stepReplans = 0;
                // A fishing callback may turn, sidestep or request an anchor. Discard only the stale suffix.
                return pose.State != _twin.Current.State || (_positionCheckRequested && _localizer is not null);
            }
            return false;
        }
    }
}
