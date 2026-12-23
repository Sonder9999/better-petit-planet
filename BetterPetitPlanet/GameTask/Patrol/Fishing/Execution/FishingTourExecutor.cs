using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Planning;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Sites;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing.Execution;

internal sealed class FishingTourExecutor(FishingTourPlanner planner, NavRunRequest request,
    INavigationSession session, IFishingStopRunner? runner, FishingTour tour, FishingRunTelemetry? telemetry,
    EmptyCooldownTracker? cooldown = null, FishingWatchdog? watchdog = null, IObstacleOverlay? overlay = null)
{
    internal enum State { Travel, Interrupt, Arrive, View, Scan, Fish, Next, Recover }
    internal State CurrentState { get; private set; } = State.Next;
    private readonly FishingPatrolCounts _stats = new(telemetry);
    private readonly EmptyCooldownTracker _empty = cooldown ?? new(planner.Settings.EmptyCooldownSec);
    private readonly FishingWatchdog _watch = watchdog ?? new(planner.Settings, tour.FullPlan.Map,
        planner.Blacklist, planner.CurrentMap ?? (() => session.Grid.Metadata.Key));
    private readonly bool _fish = request.Case != NavCase.LakeCover && runner is not null;
    private readonly bool _coast = request.Case == NavCase.FishCoast;
    private readonly Dictionary<string, int> _index = tour.Nodes.Select((spot, i) => (spot.Id, i))
        .ToDictionary(pair => pair.Id, pair => pair.i);
    private Queue<int> _pending = new();
    private int _previous;
    private int _current = -1;
    private int _dockEscapeFailures;
    private bool _reorder, _resuming;
    private bool _sweeping, _sampled, _sawTarget;
    private readonly record struct Waypoint(NavGoal Goal, bool Stand, bool End);

    internal async Task<FishingPatrolSummary> RunAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(request.MaxLoops);
        if (!tour.Coverage.IsEmpty)
            _stats.Coverage = tour.Coverage.Sum(b => b.Covered) / (double)tour.Coverage.Sum(b => b.Total);
        foreach (var failure in tour.Unreachable)
            if (failure.Code == "NoPath") _watch.NoPath(failure.Target);
        if (!_watch.CheckMap()) return _stats.Summary(_watch.Failure);
        if (tour.Nodes.IsEmpty) return _stats.Summary(tour.Unreachable.FirstOrDefault()?.Code ??
            (tour.Blacklisted.IsEmpty ? tour.Coverage.SelectMany(c => c.Reasons).FirstOrDefault() ?? "EmptyFishingTour"
                : "AllSpotsBlacklisted"));
        telemetry?.Prepare(_coast ? "Coast" : "Inland", tour.Stops);
        for (; request.MaxLoops == 0 || _stats.Loops < request.MaxLoops; _stats.Loops++)
        {
            ct.ThrowIfCancellationRequested();
            using var lap = telemetry?.BeginLoop(_stats.Loops + 1);
            if (_fish) runner!.BeginLoop(_stats.Loops + 1);
            int before = _stats.Visited;
            _pending = new(Enumerable.Range(0, tour.Nodes.Length).Where(i => !_watch.IsBlacklisted(tour.Nodes[i].Id)));
            if (_pending.Count == 0) return _stats.Summary("AllSpotsBlacklisted");
            _resuming = false;
            _previous = _stats.Loops == 0 ? -1 : int.MinValue;
            Begin(_pending.Peek());
            bool departing = _stats.Loops == 0 && tour.Departure is not null;
            await _watch.GuardAsync(async token =>
            {
                if (departing && tour.Departure is { } dock)
                {
                    await session.NavigateAsync(dock.Goals[0], dock.Policy, token).ConfigureAwait(false);
                    departing = false;
                    _watch.Progress();
                }
                await session.WithContinuousViewAsync(TravelAsync, token).ConfigureAwait(false);
            }, token => { if (!departing) Recover(token); }, ct).ConfigureAwait(false);
            if (_stats.Terminal is not null || !_watch.CheckMap()) return _stats.Summary(_watch.Failure);
            if (_stats.Visited == before) return _stats.Summary("NoFishingStopsVisited");
        }
        return _stats.Summary();
    }

    private async Task TravelAsync(Func<double, CancellationToken, Task> face, CancellationToken ct)
    {
        bool isolate = false;
        while (_watch.CheckMap() && _pending.TryPeek(out int first))
        {
            ct.ThrowIfCancellationRequested();
            if (IsOnDock(out _))
            {
                await TryEscapeDockAsync(ct).ConfigureAwait(false);
                if (_stats.Terminal is not null || !_watch.CheckMap()) return;
                continue;
            }
            Begin(first);
            var node = tour.Nodes[first];
            var cluster = _pending.TakeWhile(i => tour.Nodes[i].Stand.Layer == node.Stand.Layer &&
                tour.Nodes[i].ViewYawDeg == node.ViewYawDeg).Take(isolate ? 1 : int.MaxValue).ToArray();
            var path = BuildPath(cluster);
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _reorder = false;
            bool justLocated = false;
            int cursor = 0;
            try
            {
                CurrentState = State.Travel;
                var route = new RouteRequest(session.Current, [.. path.Select(p => p.Goal)],
                    path[0].Goal.TravelPolicy!, request.ProfileId);
                await session.ExecuteAsync(route, async (arrival, token) =>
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
                        await NextAsync(arrival with { Pose = session.Current }, token).ConfigureAwait(false);
                        if (_stats.Terminal is not null || _reorder)
                        {
                            batch.Cancel();
                            batch.Token.ThrowIfCancellationRequested();
                        }
                        if (_pending.TryPeek(out int next)) Begin(next);
                    }
                    CurrentState = cursor < path.Count ? State.Travel : State.Next;
                }, batch.Token).ConfigureAwait(false);
                if (cursor != path.Count) throw new InvalidOperationException("Incomplete fishing route callbacks.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && (_stats.Terminal is not null || _reorder || _watch.Failure is not null))
            {
                // A terminal stop or displaced arrival invalidates the remaining batch.
            }
            catch (RouteDisplacedException)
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
                        Serilog.Log.Warning("SpotTour reached {Count} same-area recoveries at {Cell}; invoking rescue.",
                            _watch.StuckRecoveries, curCell);
                        await _watch.TryRescueStuckAsync(preferEntrance: true, "StuckRecoveryLimit", ct).ConfigureAwait(false);
                    }
                }
            }
            catch (InvalidOperationException ex) when (CoastSweepRunner.CanSkip(ex))
            {
                ct.ThrowIfCancellationRequested();
                CurrentState = State.Recover;
                if (IsOnDock(out var dockCell))
                {
                    _watch.RecordRecovery(dockCell);
                    continue;
                }
                if (TryCurrentCell(out var curCell) &&
                    ex.Message.StartsWith("RouteExecutionFailed:", StringComparison.Ordinal) &&
                    ex.Message is not ("RouteExecutionFailed:NoPath" or "RouteExecutionFailed:UnsafeEndpoint" or
                        "RouteExecutionFailed:UnsafeSweep" or "RouteExecutionFailed:ArrivalTolerance"))
                {
                    if (_watch.RecordRecovery(curCell) && _watch.HasUnstuck)
                    {
                        Serilog.Log.Warning("SpotTour repeated execution failure ({Error}) at {Cell}; invoking rescue.",
                            ex.Message, curCell);
                        await _watch.TryRescueStuckAsync(preferEntrance: true, "RepeatedFailureRescue", ct).ConfigureAwait(false);
                        justLocated = _reorder = true;
                        continue;
                    }
                }
                // A later unreachable goal can prevent rehearsal of the entire batch. Probe its prefix first.
                if (cursor == 0 && cluster.Length > 1 && ex.Message is "RouteExecutionFailed:NoPath" or
                    "RouteExecutionFailed:UnsafeEndpoint" or "RouteExecutionFailed:UnsafeSweep" or "RouteExecutionFailed:ArrivalTolerance")
                {
                    isolate = true;
                    continue;
                }
                string code = ex is NavPlanException plan ? plan.Code : ex.Message.Replace("RouteExecutionFailed:", "");
                Skip(_pending.Dequeue(), ex is NavPlanException || code == "NoPath", code);
                _reorder = true;
            }
            if (_stats.Terminal is not null) return;
            isolate = false;
            if (!_reorder || !_watch.CheckMap()) continue;
            CurrentState = State.Recover;
            double drift = justLocated || _pending.Count == 0 ? 0 : session.Current.State.EstimatedDriftCells;
            do
            {
                if (!await _watch.BeforeReplanAsync(drift, ct).ConfigureAwait(false)) return;
                if (IsOnDock(out _)) break;
                Recover(ct);
                drift = 0;
            } while (_watch.FixRequired && _watch.CheckMap());
        }
    }

    private bool TryCurrentCell(out CellId cell)
    {
        if (!session.Current.PositionValid)
        {
            cell = default;
            return false;
        }
        var state = session.Current.State;
        var spec = session.Grid.Metadata.Spec;
        if (!double.IsFinite(state.Col) || !double.IsFinite(state.Row) ||
            Math.Round(state.Col) < 0 || Math.Round(state.Col) >= spec.Width ||
            Math.Round(state.Row) < 0 || Math.Round(state.Row) >= spec.Height)
        {
            cell = default;
            return false;
        }
        cell = CoastSweepRunner.StartCell(session.Grid, state);
        return true;
    }

    private bool IsOnDock(out CellId cell) =>
        TryCurrentCell(out cell) && session.Grid.TryGet(cell, out var nav) && nav.Tags.HasFlag(Region.Dock);

    private async Task TryEscapeDockAsync(CancellationToken ct)
    {
        if (!IsOnDock(out var curCell)) return;
        CurrentState = State.Recover;
        using var recovery = telemetry?.Measure(FishingActivity.Recovery);
        var obstacles = overlay?.Snapshot(Environment.TickCount64) ??
            new ObstacleView(session.Grid.Metadata.Key, 0, [], ImmutableDictionary<CellId, double>.Empty);
        try
        {
            var dockExit = DockDeparture.Find(session.Grid, obstacles, curCell, ct);
            if (dockExit.Path.IsDefaultOrEmpty || dockExit.Path.Length < 2)
                throw new NavPlanException("DockExitMissing", curCell, "Empty departure path");

            Serilog.Log.Warning("SpotTour mid-run dock escape from={Start} to={Exit} steps={Steps}",
                curCell, dockExit.Exit, dockExit.Path.Length);
            var exitPolicy = tour.SweepPolicy with
            {
                AllowDiagonal = false,
                Mode = TravelMode.Walk,
                AllowMapFixInView = true,
                Forbidden = dockExit.Forbidden.Except(dockExit.Path),
                ExtraSeconds = ImmutableDictionary<CellId, double>.Empty
            };
            var exitGoal = new NavGoal(dockExit.Exit, planner.Settings.PointArriveToleranceCells, false, null);
            await session.NavigateAsync(exitGoal, exitPolicy, ct).ConfigureAwait(false);
            if (!IsOnDock(out _))
            {
                _dockEscapeFailures = 0;
                _watch.Progress();
                _watch.ClearStuck();
                Recover(ct);
                return;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is RouteDisplacedException or NavPlanException or InvalidOperationException)
        {
            Serilog.Log.Warning(ex, "SpotTour mid-run dock escape attempt {Attempt} failed at {Cell}",
                _dockEscapeFailures + 1, curCell);
        }

        _dockEscapeFailures++;
        bool stuckLimit = _watch.RecordRecovery(IsOnDock(out var afterCell) ? afterCell : curCell);
        if ((_dockEscapeFailures >= 2 || stuckLimit) && _watch.HasUnstuck)
        {
            Serilog.Log.Warning("SpotTour dock escape failed {Attempts} times; escalating to ChainToEntrance rescue.",
                _dockEscapeFailures);
            bool rescued = await _watch.TryRescueStuckAsync(preferEntrance: true, "DockEscapeFailed", ct).ConfigureAwait(false);
            if (rescued)
            {
                _dockEscapeFailures = 0;
                if (!IsOnDock(out _)) Recover(ct);
                return;
            }
        }

        if (_dockEscapeFailures >= 3 && !_watch.HasUnstuck)
            throw new InvalidOperationException("RouteExecutionFailed:DockEscapeFailed");
    }

    private List<Waypoint> BuildPath(int[] cluster)
    {
        var path = new List<Waypoint>();
        int previous = _previous;
        // Start recovery, including a pose outside the grid, belongs to RouteExecutor.
        var pose = session.Current.State;
        var current = new CellId((int)Math.Round(pose.Col), (int)Math.Round(pose.Row), pose.Layer);
        foreach (int i in cluster)
        {
            var leg = tour.Legs[i];
            var node = tour.Nodes[i];
            int offset = _coast && _resuming && i == cluster[0] ? planner.ResumeIndex(node, current) : 0;
            var mode = tour.Matrix.Sprint(current, node.Stand) ? TravelMode.Sprint : TravelMode.Walk;
            var policy = leg.Policy with { Mode = mode, AllowMapFixInView = true };
            if (offset == 0 && previous == i - 1)
                foreach (var via in leg.Transfer.SkipLast(1))
                    path.Add(new(via with { TravelPolicy = policy }, false, false));
            var stand = tour.Stops[i].Goal with
            {
                ToleranceCells = planner.Settings.PointArriveToleranceCells, TravelPolicy = policy
            };
            // Coast compilation keeps every sampled vertex. The slice's first goal also owns ViewAsync.
            if (offset == 0) path.Add(new(stand, true, leg.Sweep.IsEmpty));
            for (int j = Math.Max(0, offset - 1); j < leg.Sweep.Length; j++)
            {
                var goal = leg.Sweep[j];
                bool end = j == leg.Sweep.Length - 1;
                // Collinear shoreline samples are scan stations, not mandatory key releases.
                bool resumeStart = j == offset - 1;
                if (!resumeStart && !end && Straight(path[^1].Goal.Cell, goal.Cell, leg.Sweep[j + 1].Cell)) continue;
                var from = resumeStart ? current : path[^1].Goal.Cell;
                var sweep = tour.Matrix.SweepPolicy(tour.SweepPolicy, from, goal.Cell);
                path.Add(new(goal with { TravelPolicy = sweep }, resumeStart, end));
            }
            previous = i;
            current = node.End;
        }
        return path;

        static bool Straight(CellId a, CellId b, CellId c) => a.Layer == b.Layer && b.Layer == c.Layer &&
            NavMath.Bearing(b.Col - a.Col, b.Row - a.Row) == NavMath.Bearing(c.Col - b.Col, c.Row - b.Row);
    }

    private void Begin(int i)
    {
        _current = i;
        _sweeping = false;
        var node = tour.Nodes[i];
        telemetry?.BeginNode(i, tour.Stops[i], kind: node.Kind.ToString(), spotId: node.Id);
    }

    private async Task ViewAsync(Func<double, CancellationToken, Task> face, CancellationToken ct)
    {
        double yaw = tour.Nodes[_current].ViewYawDeg;
        if (!_fish || Math.Abs(NavMath.Wrap180(session.Current.State.CameraYawDeg - yaw)) <= MotionProfile.TurnToleranceDeg) return;
        CurrentState = State.View;
        await face(yaw, ct).ConfigureAwait(false);
    }

    private async Task NextAsync(Arrival arrival, CancellationToken ct)
    {
        var node = tour.Nodes[_current];
        var result = StopResult.Unknown;
        if (_fish && node.Kind == SpotKind.Point)
        {
            CurrentState = State.Scan;
            var stop = tour.Stops[_current];
            // The stop runner owns the bounded cast and same-view rescan loop for each water body.
            foreach (var id in node.WaterBodyIds.Select(id => (int?)id).DefaultIfEmpty())
            {
                ct.ThrowIfCancellationRequested();
                if (runner is not LiveFishingStopRunner) CurrentState = State.Fish;
                result = await runner!.FishAsync(arrival, stop with { WaterBodyId = id }, ct).ConfigureAwait(false);
                _watch.Progress();
                _watch.Observe(node.Id, result, (runner as LiveFishingStopRunner)?.LastRejectReason);
                if (_watch.IsBlacklisted(node.Id) || _watch.FixRequired || _watch.Failure is not null ||
                    result is not (StopResult.NoFish or StopResult.Rejected)) break;
                CurrentState = State.Scan;
            }
        }
        else if (_sweeping && _sampled && !_sawTarget) result = StopResult.NoFish;
        if (result == StopResult.NoFish) _empty.RecordEmpty(node.Id);
        if (result == StopResult.Caught || _sweeping && _sawTarget) _empty.Clear(node.Id);
        CurrentState = State.Next;
        _stats.Record(result, node.Kind == SpotKind.Point ? runner : null, arrival);
        _stats.Visited++;
        _resuming = false;
        _previous = _pending.Dequeue();
        var pose = session.Current;
        if (_stats.Terminal is not null) return;
        _watch.Visited();
        bool blocked = _watch.IsBlacklisted(node.Id);
        if (blocked) telemetry?.Blacklist(_current);
        if (pose.PositionValid && planner.Drifted(pose.State, node.End)) _watch.RequestFix();
        _reorder = blocked || _watch.FixRequired || !_watch.CheckMap();
    }

    internal PatrolStop? VisibleStop(TwinFrame pose)
    {
        if (!_fish || CurrentState != State.Travel || _current < 0 || !pose.PositionValid ||
            !pose.PitchLocked || !pose.NorthTrusted) return null;
        var state = pose.State;
        var node = tour.Nodes[_current];
        if (state.Layer != node.Stand.Layer ||
            !LiveFishingStopRunner.CanViewWater(node.BodyYawDeg, state.CameraYawDeg, planner.Settings.SideCastAllowed))
            return null;
        var grid = session.Grid;
        var stop = tour.Stops[_current];
        var (x, y) = NavMath.Unit(node.BodyYawDeg);
        double range = planner.Settings.CastReachM / grid.Metadata.Spec.MetersPerCell;
        var spec = grid.Metadata.Spec;
        if (!(Math.Round(state.Col) >= 0 && Math.Round(state.Col) < spec.Width &&
              Math.Round(state.Row) >= 0 && Math.Round(state.Row) < spec.Height)) return null;
        var center = CoastSweepRunner.StartCell(grid, state);
        // Check the near bank along the intended casting direction, including lower water layers.
        for (int depth = 1; depth <= range; depth++)
        {
            int col = center.Col + (int)Math.Round(x * depth);
            int row = center.Row + (int)Math.Round(y * depth);
            if ((uint)col >= spec.Width || (uint)row >= spec.Height) break;
            foreach (var cell in grid.At(col, row))
            {
                if ((cell.Tags & (Region.Cliff | Region.Waterfall)) != 0) return null;
                if ((cell.Tags & (Region.Water | Region.Ocean)) == 0) continue;
                if (_coast && ((cell.Tags & Region.Ocean) != 0 ||
                    grid.TryGet(center, out var bank) && (bank.Tags & CoastContour.Band) != 0)) return stop;
                if (!_coast && (cell.Tags & Region.Ocean) == 0 && cell.WaterBodyId is int id &&
                    node.WaterBodyIds.Contains(id)) return stop with { WaterBodyId = id };
                return null;
            }
        }
        return null;
    }

    internal void OnActivity(FishingActivity activity)
    {
        _watch.Progress();
        CurrentState = activity == FishingActivity.Scan ? State.Scan : State.Fish;
    }

    internal void OnMoveScanSample(bool castable)
    {
        if (!_sweeping) return;
        _sampled = true;
        _sawTarget |= castable;
    }

    internal async Task InterruptAsync(TwinFrame pose, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CurrentState = State.Interrupt;
        _watch.Progress();
        _sawTarget = true;
        if (runner is LiveFishingStopRunner live)
        {
            CurrentState = State.Fish;
            await live.FishOpportunisticAsync(pose, ct).ConfigureAwait(false);
        }
        _watch.Progress();
        ct.ThrowIfCancellationRequested();
        if (_stats.Terminal is not null) throw new OperationCanceledException(_stats.Terminal.ToString(), ct);
        if (_watch.IsBlacklisted(tour.Nodes[_current].Id))
        {
            int blocked = _pending.Dequeue();
            telemetry?.Blacklist(blocked);
            _watch.Skipped(tour.Nodes[blocked].Stand, "Blacklisted");
            _stats.Skipped++;
            _reorder = true;
        }
        if (_reorder || _watch.FixRequired)
        {
            _reorder = true;
            throw new OperationCanceledException(ct);
        }
        // RouteExecutor retains its goal cursor and rehearses the suffix from the updated twin.
        CurrentState = State.Travel;
    }

    internal void RecordRetry(string reason) => _watch.Observe(tour.Nodes[_current].Id, StopResult.Rejected, reason);

    internal void RecordOpportunity(StopResult result, int caught)
    {
        _watch.Progress();
        // The live runner already emitted a separate MoveScan telemetry node.
        _stats.RecordOpportunity(result, caught);
        if (_current >= 0) _watch.Observe(tour.Nodes[_current].Id, result, (runner as LiveFishingStopRunner)?.LastRejectReason);
    }

    private void Recover(CancellationToken ct)
    {
        CurrentState = State.Recover;
        using var recovery = telemetry?.Measure(FishingActivity.Recovery);
        _resuming = true;
        _previous = int.MinValue;
        if (_pending.Count == 0 || IsOnDock(out _)) return;
        var pose = session.Current.State;
        string? interruptedSweep = _sweeping && _current == _pending.Peek() ? tour.Nodes[_current].Id : null;
        var omitted = new HashSet<int>();
        foreach (int i in _pending)
        {
            if (!_empty.ShouldSkip(tour.Nodes[i].Id, reordered: true)) continue;
            omitted.Add(i);
            Skip(i, false, "EmptyCooldown");
            if (_watch.FixRequired || _watch.Failure is not null) break;
        }
        if (omitted.Count != 0) _pending = new(_pending.Where(i => !omitted.Contains(i)));
        if (_pending.Count == 0 || _watch.FixRequired || !_watch.CheckMap()) return;
        var order = planner.ReplanRemaining(tour.Matrix, _pending.Select(i => tour.Nodes[i]),
            CoastSweepRunner.StartCell(session.Grid, pose), pose.CameraYawDeg, ct, interruptedSweep);
        if (_coast && order.Nodes.Length + order.Unreachable.Length < _pending.Count)
            Skip(_pending.Dequeue(), false, "PassedPoint");
        foreach (var failure in order.Unreachable)
        {
            int index = _index[failure.Spot.Id];
            omitted.Add(index);
            Skip(index, true, failure.Code);
            if (_watch.FixRequired || _watch.Failure is not null)
            {
                _pending = new(_pending.Where(i => !omitted.Contains(i)));
                return;
            }
        }
        _pending = new(order.Nodes.Select(node => _index[node.Id]));
    }

    private void Skip(int i, bool unreachable, string reason)
    {
        Begin(i);
        _watch.Skipped(tour.Nodes[i].Stand, reason);
        telemetry?.Skip(unreachable);
        _stats.Skipped++;
        Serilog.Log.Warning("SpotTour skipped {Spot} reason={Reason}", tour.Nodes[i].Id, reason);
    }
}
