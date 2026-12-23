using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Planning;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Sites;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Telemetry;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Recovery;
using BetterPetitPlanet.Automation.Navigation.Runtime;
using BetterPetitPlanet.Automation.Navigation.Twin;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;

/// <summary>
/// Full SpotTour execution engine: walks continuous clusters including both leg.Transfer AND leg.Sweep
/// with collinear shoreline smoothing, mid-walk MoveScan + opportunistic fishing, dock escape, and
/// ResumeIndex-aware ReplanRemaining recovery.
/// </summary>
internal sealed partial class FishingTourExecutor
{
    internal enum State { Travel, Interrupt, Arrive, View, Scan, Fish, Next, Recover }

    internal State CurrentState { get; private set; } = State.Next;

    private readonly FishingTourPlanner _planner;
    private readonly IFishingPatrolStrategy _strategy;
    private readonly INavigationSession _session;
    private readonly FishingTour _tour;
    private readonly FishingRunTelemetry _telemetry;
    private readonly EmptyCooldownTracker _empty;
    private readonly FishingWatchdog _watch;
    private readonly FishingMoveScanner _scanner;
    private readonly FishingHotspotRecorder? _hotspots;
    private readonly TimeProvider _clock;
    private readonly Func<CancellationToken, Task<StaminaOutcome>> _checkStaminaAsync;
    private readonly Func<INavigationSession, PatrolStop, Arrival, Func<double, double, bool>?, CancellationToken, Task<PatrolStopExecutionResult>> _fishStopAsync;
    private readonly Action<FishingPatrolProgress>? _onProgress;
    private readonly RecoveryPolicy _recovery = new();
    private readonly bool _coast;
    private readonly Dictionary<string, int> _index;

    private Queue<int> _pending = new();
    private int _previous;
    private int _current = -1;
    private int _currentLoop;
    private int _dockEscapeFailures;
    private bool _reorder, _resuming;
    private bool _sweeping, _sampled, _sawTarget;
    private int _visited, _caught, _noFish, _rejected, _skipped, _completedLoops;
    private bool _pausedOutOfFood;
    private string? _terminalCode;

    internal readonly record struct Waypoint(NavGoal Goal, bool Stand, bool End);

    public FishingTourExecutor(
        FishingTourPlanner planner,
        IFishingPatrolStrategy strategy,
        INavigationSession session,
        FishingTour tour,
        FishingRunTelemetry telemetry,
        EmptyCooldownTracker empty,
        FishingWatchdog watch,
        FishingMoveScanner scanner,
        Func<CancellationToken, Task<StaminaOutcome>> checkStaminaAsync,
        Func<INavigationSession, PatrolStop, Arrival, Func<double, double, bool>?, CancellationToken, Task<PatrolStopExecutionResult>> fishStopAsync,
        Action<FishingPatrolProgress>? onProgress,
        FishingHotspotRecorder? hotspots = null,
        TimeProvider? clock = null)
    {
        _planner = planner;
        _strategy = strategy;
        _session = session;
        _tour = tour;
        _telemetry = telemetry;
        _empty = empty;
        _watch = watch;
        _scanner = scanner;
        _checkStaminaAsync = checkStaminaAsync;
        _fishStopAsync = fishStopAsync;
        _onProgress = onProgress;
        _hotspots = hotspots;
        _clock = clock ?? TimeProvider.System;
        _coast = !strategy.IsInland;
        _index = tour.Nodes.Select((spot, i) => (spot.Id, i)).ToDictionary(pair => pair.Id, pair => pair.i);
    }

    internal async Task<FishingPatrolSummary> RunAsync(bool continuousLoop, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        double coverage = _tour.Coverage.IsEmpty
            ? 0
            : _tour.Coverage.Sum(b => b.Covered) / Math.Max(1.0, _tour.Coverage.Sum(b => b.Total));

        foreach (var failure in _tour.Unreachable)
            if (failure.Code == "NoPath") _watch.NoPath(failure.Target);
        if (!_watch.CheckMap())
            return Finish(coverage, _watch.Failure);

        if (_tour.Nodes.IsEmpty)
        {
            string reason = _tour.Unreachable.FirstOrDefault()?.Code ??
                (_tour.Blacklisted.IsEmpty
                    ? _tour.Coverage.SelectMany(c => c.Reasons).FirstOrDefault() ?? "EmptyFishingTour"
                    : "AllSpotsBlacklisted");
            return Finish(coverage, reason);
        }

        int maxLoops = continuousLoop ? 0 : 1;
        using var watchScope = _session.ConfigureTourWatchdog(_planner.Settings.ReplanDriftCells, _watch.Progress);
        using var scanScope = _scanner.IsEnabled
            ? _session.ConfigureMoveScan(
                frame =>
                {
                    var pose = _session.Twin.Current;
                    var visible = VisibleStop(pose);
                    return visible is not null && _scanner.TryMoveScan(frame, pose, visible, _session.Grid, OnMoveScanSample);
                },
                InterruptAsync)
            : null;

        for (int loop = 1; maxLoops == 0 || _completedLoops < maxLoops; loop++)
        {
            ct.ThrowIfCancellationRequested();
            _currentLoop = loop;
            using var lap = _telemetry.BeginLoop(loop);
            int visitedBefore = _visited;
            _pending = new(Enumerable.Range(0, _tour.Nodes.Length).Where(i => !_watch.IsBlacklisted(_tour.Nodes[i].Id)));
            if (_pending.Count == 0)
                return Finish(coverage, "AllSpotsBlacklisted");

            _resuming = false;
            _previous = _completedLoops == 0 ? -1 : int.MinValue;
            Begin(_pending.Peek());
            bool departing = _completedLoops == 0 && _tour.Departure is not null;

            await _watch.GuardAsync(async token =>
            {
                if (departing && _tour.Departure is { } dock)
                {
                    Report(FishingPatrolPhase.Moving, loop, 0);
                    await _session.NavigateToAsync(dock.Goals[0], dock.Policy, ct: token).ConfigureAwait(false);
                    departing = false;
                    _watch.Progress();
                }
                await _session.WithContinuousViewAsync(TravelAsync, token).ConfigureAwait(false);
            }, token => { if (!departing) Recover(token); }, ct).ConfigureAwait(false);

            if (_pausedOutOfFood)
            {
                Report(FishingPatrolPhase.PausedOutOfFood, loop, _tour.Nodes.Length, _terminalCode);
                return new FishingPatrolSummary(_strategy.Mode, _completedLoops, _visited, _caught, _noFish,
                    _rejected, _skipped, PausedOutOfFood: true, coverage, _terminalCode);
            }
            if (_terminalCode is not null || !_watch.CheckMap())
                return Finish(coverage, _terminalCode ?? _watch.Failure);
            if (_visited == visitedBefore)
                return Finish(coverage, "NoFishingStopsVisited");
            _completedLoops++;
        }

        return Finish(coverage, null);
    }

    private FishingPatrolSummary Finish(double coverage, string? code)
    {
        Report(FishingPatrolPhase.Completed, _completedLoops, _tour.Nodes.Length, code);
        return new FishingPatrolSummary(_strategy.Mode, _completedLoops, _visited, _caught, _noFish,
            _rejected, _skipped, PausedOutOfFood: false, coverage, code);
    }

    private void Report(FishingPatrolPhase phase, int loop, int stopIndex, string? code = null) =>
        _onProgress?.Invoke(new FishingPatrolProgress(phase, loop, stopIndex, _tour.Nodes.Length, _caught, code));

    private async Task TravelAsync(Func<double, CancellationToken, Task> face, CancellationToken ct)
    {
        bool isolate = false;
        while (_watch.CheckMap() && _pending.TryPeek(out int first))
        {
            ct.ThrowIfCancellationRequested();
            if (IsOnDock(out _))
            {
                await TryEscapeDockAsync(ct).ConfigureAwait(false);
                if (_terminalCode is not null || _pausedOutOfFood || !_watch.CheckMap()) return;
                continue;
            }

            if (_empty.ShouldSkip(_tour.Nodes[first].Id, reordered: true))
            {
                Skip(_pending.Dequeue(), unreachable: false, "EmptyCooldown");
                continue;
            }

            if (!await EnsureStaminaReadyAsync(first, ct).ConfigureAwait(false))
                return;

            Begin(first);
            var node = _tour.Nodes[first];
            var cluster = _pending.TakeWhile(i => _tour.Nodes[i].Stand.Layer == node.Stand.Layer &&
                _tour.Nodes[i].ViewYawDeg == node.ViewYawDeg).Take(isolate ? 1 : int.MaxValue).ToArray();
            var path = BuildPath(cluster, _session.Twin.Current.State);
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _reorder = false;
            bool justLocated = false;
            int cursor = 0;

            RouteExecutionResult? navResult = null;
            try
            {
                CurrentState = State.Travel;
                Report(FishingPatrolPhase.Moving, _currentLoop, first + 1);
                var goals = path.Select(p => p.Goal).ToImmutableArray();
                using (_telemetry.Measure(FishingActivity.Walk))
                {
                    navResult = await _session.NavigateRouteAsync(goals, path[0].Goal.TravelPolicy!, async (arrival, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!_watch.CheckMap()) throw new OperationCanceledException(token);
                        _watch.Progress();
                        var point = path[cursor++];
                        if (point.Stand)
                        {
                            CurrentState = State.Arrive;
                            await ViewAsync(face, token).ConfigureAwait(false);
                            _sweeping = !point.End;
                            _sampled = _sawTarget = false;
                        }
                        if (point.End)
                        {
                            await CompleteNodeAsync(arrival with { Pose = _session.Twin.Current }, token).ConfigureAwait(false);
                            if (_terminalCode is not null || _pausedOutOfFood || _reorder)
                            {
                                batch.Cancel();
                                batch.Token.ThrowIfCancellationRequested();
                            }
                            if (_pending.TryPeek(out int next))
                            {
                                if (!await EnsureStaminaReadyAsync(next, token).ConfigureAwait(false))
                                {
                                    batch.Cancel();
                                    batch.Token.ThrowIfCancellationRequested();
                                }
                                Begin(next);
                            }
                        }
                        CurrentState = cursor < path.Count ? State.Travel : State.Next;
                    }, batch.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested &&
                (_terminalCode is not null || _pausedOutOfFood || _reorder || _watch.Failure is not null))
            {
                // A terminal stop, out-of-food pause, or displaced/reordered stop ends the active batch cleanly.
            }

            if (_terminalCode is not null || _pausedOutOfFood) return;

            if (navResult is { Succeeded: false })
            {
                string code = navResult.FailureCode ?? "RouteFailed";
                if (code == "RouteDisplaced")
                {
                    justLocated = _reorder = true;
                    if (TryCurrentCell(out var curCell))
                    {
                        if (IsOnDock(out _))
                        {
                            _watch.RecordRecovery(curCell);
                            continue;
                        }
                        if (_watch.RecordRecovery(curCell) && _watch.HasUnstuck)
                        {
                            Trace.TraceWarning("SpotTourStuckRescue Count={0} Cell={1}", _watch.StuckRecoveries, curCell);
                            await _watch.TryRescueStuckAsync(preferEntrance: true, "StuckRecoveryLimit", ct).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    CurrentState = State.Recover;
                    if (IsOnDock(out var dockCell))
                    {
                        _watch.RecordRecovery(dockCell);
                        continue;
                    }
                    bool planError = code is "NoPath" or "UnsafeEndpoint" or "UnsafeSweep" or "ArrivalTolerance";
                    if (!planError && TryCurrentCell(out var curCell) &&
                        _watch.RecordRecovery(curCell) && _watch.HasUnstuck)
                    {
                        Trace.TraceWarning("SpotTourRepeatedFailureRescue Code={0} Cell={1}", code, curCell);
                        await _watch.TryRescueStuckAsync(preferEntrance: true, "RepeatedFailureRescue", ct).ConfigureAwait(false);
                        justLocated = _reorder = true;
                        continue;
                    }
                    // A later unreachable goal can prevent rehearsal of the entire batch. Probe its prefix first.
                    if (cursor == 0 && cluster.Length > 1 && planError)
                    {
                        isolate = true;
                        continue;
                    }
                    Skip(_pending.Dequeue(), planError, code);
                    _reorder = true;
                }
            }

            if (_terminalCode is not null || _pausedOutOfFood) return;
            isolate = false;
            if (!_reorder || !_watch.CheckMap()) continue;

            CurrentState = State.Recover;
            double drift = justLocated || _pending.Count == 0 ? 0 : _session.Twin.Current.State.EstimatedDriftCells;
            do
            {
                if (!await _watch.BeforeReplanAsync(drift, ct).ConfigureAwait(false)) return;
                if (IsOnDock(out _)) break;
                Recover(ct);
                drift = 0;
            } while (_watch.FixRequired && _watch.CheckMap());
        }
    }

    internal List<Waypoint> BuildPath(int[] cluster, TwinState pose)
    {
        var path = new List<Waypoint>();
        int previous = _previous;
        var current = new CellId((int)Math.Round(pose.Col), (int)Math.Round(pose.Row), pose.Layer);
        foreach (int i in cluster)
        {
            var leg = _tour.Legs[i];
            var node = _tour.Nodes[i];
            int offset = _coast && _resuming && i == cluster[0] ? _planner.ResumeIndex(node, current) : 0;
            var mode = _tour.Matrix.Sprint(current, node.Stand) ? TravelMode.Sprint : TravelMode.Walk;
            var policy = leg.Policy with { Mode = mode, AllowMapFixInView = true };
            if (offset == 0 && previous == i - 1)
            {
                foreach (var via in leg.Transfer.SkipLast(1))
                    path.Add(new(via with { TravelPolicy = policy }, Stand: false, End: false));
            }

            var stand = _tour.Stops[i].Goal with
            {
                ToleranceCells = _planner.Settings.PointArriveToleranceCells,
                TravelPolicy = policy
            };
            // Coast compilation keeps every sampled vertex. The slice's first goal also owns ViewAsync.
            if (offset == 0)
                path.Add(new(stand, Stand: true, End: leg.Sweep.IsEmpty));

            for (int j = Math.Max(0, offset - 1); j < leg.Sweep.Length; j++)
            {
                var goal = leg.Sweep[j];
                bool end = j == leg.Sweep.Length - 1;
                bool resumeStart = j == offset - 1;
                // Collinear shoreline samples are scan stations, not mandatory key releases.
                if (!resumeStart && !end && Straight(path[^1].Goal.Cell, goal.Cell, leg.Sweep[j + 1].Cell))
                    continue;
                var from = resumeStart ? current : path[^1].Goal.Cell;
                var sweep = _tour.Matrix.SweepPolicy(_tour.SweepPolicy, from, goal.Cell);
                path.Add(new(goal with { TravelPolicy = sweep }, Stand: resumeStart, End: end));
            }

            previous = i;
            current = node.End;
        }
        return path;

        static bool Straight(CellId a, CellId b, CellId c) => a.Layer == b.Layer && b.Layer == c.Layer &&
            NavMath.Bearing(b.Col - a.Col, b.Row - a.Row) == NavMath.Bearing(c.Col - b.Col, c.Row - b.Row);
    }

    private async Task<bool> EnsureStaminaReadyAsync(int stopIndex, CancellationToken ct)
    {
        Report(FishingPatrolPhase.WaitingStamina, _currentLoop, stopIndex + 1);
        var staminaOutcome = await _checkStaminaAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (staminaOutcome is StaminaOutcome.Ready or StaminaOutcome.Replenished or StaminaOutcome.Disabled)
            return true;
        _pausedOutOfFood = true;
        _terminalCode = staminaOutcome.ToString();
        return false;
    }

    private void Begin(int i)
    {
        _current = i;
        _sweeping = false;
        var node = _tour.Nodes[i];
        _telemetry.BeginNode(i, _tour.Stops[i], kind: node.Kind == SpotKind.Sweep ? "Sweep" : "Point", spotId: node.Id);
    }

    private async Task ViewAsync(Func<double, CancellationToken, Task> face, CancellationToken ct)
    {
        double yaw = _tour.Nodes[_current].ViewYawDeg;
        if (Math.Abs(NavMath.Wrap180(_session.Twin.Current.State.CameraYawDeg - yaw)) <= MotionProfile.TurnToleranceDeg)
            return;
        CurrentState = State.View;
        await face(yaw, ct).ConfigureAwait(false);
    }

    private async Task CompleteNodeAsync(Arrival arrival, CancellationToken ct)
    {
        var node = _tour.Nodes[_current];
        var stop = _tour.Stops[_current];
        var outcome = FishingStopOutcome.NoFish;
        int caughtHere = 0;

        _telemetry.RecordArrival(arrival);

        if (node.Kind == SpotKind.Point)
        {
            CurrentState = State.Fish;
            await _session.AlignHeadingAsync(node.BodyYawDeg, ct).ConfigureAwait(false);
            if (_coast)
            {
                Report(FishingPatrolPhase.AligningWaterline, _currentLoop, _current + 1);
                await CoastFishingStrategy.TryAlignCoastWaterlineAsync(
                    _session,
                    stop,
                    token => new ValueTask<OpenCvSharp.Mat?>(_session.CaptureWorldFrameAsync(token)),
                    (ms, token) => _session.BumpForwardWithoutTwinAsync(ms, token),
                    ct).ConfigureAwait(false);
            }

            Report(FishingPatrolPhase.FishingStop, _currentLoop, _current + 1);
            var waterIds = node.WaterBodyIds.Select(id => (int?)id).DefaultIfEmpty();
            foreach (var waterId in waterIds)
            {
                ct.ThrowIfCancellationRequested();
                var targetStop = stop with { WaterBodyId = waterId };
                var filter = _strategy.CreateTargetFilter(_session.Grid, targetStop, _session.Twin.Current.State);
                long started = _clock.GetTimestamp();
                PatrolStopExecutionResult stopResult;
                using (_telemetry.Measure(FishingActivity.Fish))
                    stopResult = await _fishStopAsync(_session, targetStop, arrival, filter, ct).ConfigureAwait(false);

                _watch.Progress();
                caughtHere += stopResult.CaughtCount;
                outcome = stopResult.Outcome;
                if (stopResult.CaughtCount > 0)
                    RecordCatch(targetStop, node.BodyYawDeg, stopResult.CaughtCount, started, _strategy.Mode.ToString());

                if (stopResult.Outcome == FishingStopOutcome.OutOfFood)
                {
                    _pausedOutOfFood = true;
                    _terminalCode = "OutOfFood";
                    break;
                }
                if (stopResult.Outcome == FishingStopOutcome.Interrupted)
                {
                    _terminalCode = "Interrupted";
                    break;
                }

                if (_watch.Observe(node.Id, stopResult.Outcome))
                    _telemetry.Blacklist(_current);
                if (_watch.IsBlacklisted(node.Id) || _watch.FixRequired || _watch.Failure is not null ||
                    stopResult.Outcome is not (FishingStopOutcome.NoFish or FishingStopOutcome.CastEntryRejected or FishingStopOutcome.AimFailed))
                    break;
            }
        }
        else if (_sweeping && _sampled && !_sawTarget)
        {
            outcome = FishingStopOutcome.NoFish;
        }
        else if (_sweeping && _sawTarget)
        {
            outcome = FishingStopOutcome.Caught;
        }

        _caught += caughtHere;
        if (outcome == FishingStopOutcome.NoFish && node.Kind == SpotKind.Point) _noFish++;
        if (outcome is FishingStopOutcome.CastEntryRejected or FishingStopOutcome.AimFailed) _rejected++;
        if (outcome == FishingStopOutcome.NoFish) _empty.RecordEmpty(node.Id);
        if (outcome == FishingStopOutcome.Caught || (_sweeping && _sawTarget)) _empty.Clear(node.Id);
        _telemetry.CompleteNode(outcome, caughtHere);

        CurrentState = State.Next;
        _visited++;
        _resuming = false;
        _previous = _pending.Dequeue();
        if (_terminalCode is not null || _pausedOutOfFood) return;

        _watch.Visited();
        bool blocked = _watch.IsBlacklisted(node.Id);
        if (blocked) _telemetry.Blacklist(_current);
        var pose = _session.Twin.Current;
        if (pose.PositionValid && _planner.Drifted(pose.State, node.End)) _watch.RequestFix();
        if (_watch.FixRequired) _session.RequestPositionCheck();
        _reorder = blocked || _watch.FixRequired || !_watch.CheckMap();
    }
}
