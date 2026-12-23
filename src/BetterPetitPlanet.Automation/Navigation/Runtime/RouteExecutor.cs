using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Localization;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Recovery;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Automation.Primitives;

namespace BetterPetitPlanet.Automation.Navigation.Runtime;

public sealed record RouteExecutionResult(
    bool Succeeded,
    string? FailureCode,
    int CompletedGoals,
    int MapOpens,
    PositionFix? LastFix,
    double? ArrivalErrorCells,
    ImmutableArray<Arrival> Arrivals);

/// <summary>
/// Executes rehearsed RoutePlans segment-by-segment, enforcing AnchorPolicy gating,
/// stale-overlay replanning, reversible camera hygiene, and bounded collision recovery.
/// </summary>
public sealed partial class RouteExecutor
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
    private readonly Func<long> _clockMs;
    private readonly Action<TwinFrame, RoutePlan?, PositionFix?, int, string>? _onProgress;
    private readonly Func<CancellationToken, Task<bool>>? _relockPitchAsync;
    private bool _longDistanceFixDeferred;
    private double _nextLongDistanceRetryAtM;
    private bool _recheckAfterView;
    private bool _allowMapFixInView;

    public int MapOpens => _anchorPolicy.MapOpens;
    internal Func<TwinFrame, CancellationToken, Task>? OnTargetInterrupt { get; set; }
    internal double? ReplanDriftCells { get; set; }
    internal Action? OnMovement { get; set; }
    internal void RequestPositionCheck() => _recheckAfterView = true;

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
                        Trace.TraceWarning("PostViewRecheckDeferred Failure={0} Leg={1}", ex.Failure, goalIdx);
                    }
                }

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

                string planSig = $"{plan.OverlayVersion}:{plan.Segments.Length}:{plan.TotalSeconds:F2}";
                _onProgress?.Invoke(_twin.Current, plan, lastFix, MapOpens, "Planned");
                int nextLocalGoal = 0;
                bool needReplan = false;

                while (nextLocalGoal < plan.GoalEndIndices.Length && plan.GoalEndIndices[nextLocalGoal] == -1)
                {
                    var goal = remainingGoals[nextLocalGoal++];
                    var fix = await TryAnchorAsync(0, true, Suppression.None, goal.KeyTarget ? goal.Cell : null,
                        false, goalIdx, -1, ct).ConfigureAwait(false);
                    if (fix is not null) lastFix = fix;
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
                            _anchorPolicy.Evaluate(0, safeStop: false, suppressed: Suppression.CameraTransaction);
                            break;
                        }

                        case SegmentKind.Restore:
                        {
                            if (seg.TurnPairId is int pairId && activeTurns.TryGetValue(pairId, out var openReceipt))
                            {
                                await _camera.RestoreAsync(openReceipt, ct).ConfigureAwait(false);
                                activeTurns.Remove(pairId);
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
                                return Fail("StepExecutorUnavailable");

                            var stepRes = await _stepExecutor.ExecuteSegmentAsync(seg, ct).ConfigureAwait(false);
                            _anchorPolicy.Evaluate(segDistanceM, safeStop: false, suppressed: suppression);
                            if (!stepRes.Succeeded)
                            {
                                var code = stepRes.FailureCode ?? "StepUnconfirmed";
                                bool recoverableNoPrompt = code == "PromptNotAppeared" && stepRes.ExecutedSteps == 0;
                                bool recoverableLanding = code == "UnconfirmedLanding" && _localizer is not null;
                                if ((!recoverableNoPrompt && !recoverableLanding) || seg.Edges.IsDefaultOrEmpty || stepReplans >= 5)
                                {
                                    if (stepRes.ExecutedSteps > 0) _recheckAfterView = true;
                                    return Fail(code);
                                }

                                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false)) return Fail(code);
                                foreach (var pair in activeTurns.OrderByDescending(p => p.Value.Id).ToArray())
                                {
                                    await _camera.RestoreAsync(pair.Value, ct).ConfigureAwait(false);
                                    activeTurns.Remove(pair.Key);
                                }
                                if (_camera.PendingDepth != 0) return Fail(code);
                                var edge = seg.Edges[0];
                                if (recoverableNoPrompt) _overlay.BlockStep(edge);
                                stepReplans++;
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
                            var origin = _twin.Current.State;
                            var moveRes = await _groundMotion.ExecuteSegmentAsync(seg, ct).ConfigureAwait(false);
                            if (moveRes.PausedForFocus)
                            {
                                OnMovement?.Invoke();
                                await _groundMotion.SettleAsync(ct).ConfigureAwait(false);
                                verifiedRecent.Clear();
                                needReplan = true;
                                break;
                            }
                            if (!moveRes.Completed)
                            {
                                var outcome = await HandleGroundCollisionAsync(
                                    request, plan, overlaySnap, segIdx, reachedGoal, moveRes,
                                    activeTurns, verifiedRecent, outerDepth, goalIdx, planSig,
                                    rescued, ct).ConfigureAwait(false);
                                rescued = outcome.Rescued;
                                if (outcome.Fix is not null) lastFix = outcome.Fix;
                                if (outcome.FailureCode is not null) return Fail(outcome.FailureCode);
                                if (outcome.NeedReplan) { needReplan = true; break; }
                                break;
                            }

                            if (moveRes.InterruptedForTarget && OnTargetInterrupt is { } onTarget)
                            {
                                if (!await _groundMotion.SettleAsync(ct).ConfigureAwait(false))
                                    return Fail("TargetNotStationary");
                                var stopped = _twin.Current.State;
                                double walked = NavMath.Distance(stopped.Col - origin.Col, stopped.Row - origin.Row);
                                _anchorPolicy.Evaluate(walked * _grid.Metadata.Spec.MetersPerCell, safeStop: false);
                                ct.ThrowIfCancellationRequested();
                                await onTarget(_twin.Current, ct).ConfigureAwait(false);
                                needReplan = true;
                                break;
                            }

                            if (!seg.Edges.IsDefaultOrEmpty)
                                foreach (var e in seg.Edges) verifiedRecent.Add(e.To);
                            break;
                        }
                    }

                    if (needReplan) break;

                    _onProgress?.Invoke(_twin.Current, plan, lastFix, MapOpens, $"Seg {segIdx + 1}/{plan.Segments.Length} ({seg.Kind})");

                    bool canAnchorHere = seg.CanAnchorAfter && activeTurns.Count == 0 && suppression == Suppression.None;
                    bool anchorChangedPose = false;
                    if (canAnchorHere)
                    {
                        CellId? keyTarget = reachedGoal is { KeyTarget: true } g ? g.Cell : null;
                        var prevCell = CurrentCell(_twin.Current);
                        double prevBody = _twin.Current.State.BodyYawDeg;
                        var beforeAnchor = _twin.Current.State;
                        var fix = await TryAnchorAsync(segDistanceM, safeStop: true, Suppression.None, keyTarget, confirmedFault: false, goalIdx, segIdx, ct).ConfigureAwait(false);
                        if (fix is not null)
                        {
                            lastFix = fix;
                            if (IsDisplaced(beforeAnchor, _twin.Current, request.Policy))
                                return Fail("RouteDisplaced");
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
                            var beforeAnchor = _twin.Current.State;
                            var fix = await TryAnchorAsync(0, true, Suppression.None, goal.Cell, false,
                                goalIdx, segIdx, ct).ConfigureAwait(false);
                            if (fix is not null)
                            {
                                lastFix = fix;
                                if (IsDisplaced(beforeAnchor, _twin.Current, goal.TravelPolicy ?? request.Policy))
                                    return Fail("RouteDisplaced");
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
            try { await RestorePendingCameraOnExitAsync(activeTurns, outerDepth, ct).ConfigureAwait(false); }
            finally { _allowMapFixInView = false; }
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
            ct.ThrowIfCancellationRequested();
            if (!_groundMotion.InputsReleased)
                throw new InvalidOperationException("Navigation inputs still held at arrival.");
            var pose = _twin.Current;
            double err = NavMath.Distance(pose.State.Col - goal.Cell.Col, pose.State.Row - goal.Cell.Row);
            if (double.IsFinite(err)) lastArrivalError = err;
            var arrival = new Arrival(goal, pose, lastFix, err, _recoveryPolicy.IsSafeDryStandingCell(
                _grid, goal.Cell, allowPerimeterStop: goal.AllowPerimeterStop));
            arrivals.Add(arrival);
            _onProgress?.Invoke(pose, null, lastFix, MapOpens, "AtGoal");
            if (onArrival is not null) await onArrival(arrival, ct).ConfigureAwait(false);
            if (++goalIdx < request.Goals.Length)
            {
                _recoveryPolicy.BeginNewLeg();
                rescued = false;
                startRechecked = false;
                stepReplans = 0;
                // A callback (e.g. ViewAsync, fishing, or sidestep) may rotate camera/body or request an anchor.
                return pose.State != _twin.Current.State || (_recheckAfterView && _localizer is not null);
            }
            return false;
        }
    }
}
