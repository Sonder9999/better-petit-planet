using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Telemetry;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol.Execution;

internal sealed partial class FishingTourExecutor
{
    internal PatrolStop? VisibleStop(TwinFrame pose)
    {
        if (CurrentState != State.Travel || _current < 0 || !pose.PositionValid ||
            !pose.PitchLocked || !pose.NorthTrusted)
            return null;

        var state = pose.State;
        var node = _tour.Nodes[_current];
        if (state.Layer != node.Stand.Layer ||
            !FishingMoveScanner.CanViewWater(node.BodyYawDeg, state.CameraYawDeg, _planner.Settings.SideCastAllowed))
            return null;

        var grid = _session.Grid;
        var stop = _tour.Stops[_current];
        var (x, y) = NavMath.Unit(node.BodyYawDeg);
        double range = _planner.Settings.CastReachM / grid.Metadata.Spec.MetersPerCell;
        var spec = grid.Metadata.Spec;
        if (Math.Round(state.Col) < 0 || Math.Round(state.Col) >= spec.Width ||
            Math.Round(state.Row) < 0 || Math.Round(state.Row) >= spec.Height)
            return null;

        var center = CoastPatrolSurvey.StartCell(grid, state);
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
                    (grid.TryGet(center, out var bank) && (bank.Tags & CoastContour.Band) != 0)))
                    return stop;
                if (!_coast && (cell.Tags & Region.Ocean) == 0 && cell.WaterBodyId is int id &&
                    node.WaterBodyIds.Contains(id))
                    return stop with { WaterBodyId = id };
                return null;
            }
        }
        return null;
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

        var hint = _scanner.ConsumeApproachHint();
        var visibleStop = VisibleStop(pose) ?? (_current >= 0 ? _tour.Stops[_current] : null);
        if (visibleStop is null)
        {
            CurrentState = State.Travel;
            return;
        }

        _scanner.BeginOpportunistic();
        var outcome = FishingStopOutcome.NoFish;
        try
        {
            if (!await EnsureStaminaReadyAsync(Math.Max(0, _current), ct).ConfigureAwait(false))
                throw new OperationCanceledException(_terminalCode, ct);

            CurrentState = State.Fish;
            Report(FishingPatrolPhase.FishingStop, _currentLoop, Math.Max(1, _current + 1));
            if (hint is { } approachTarget)
            {
                await _scanner.ApproachFishAsync(_session, visibleStop, approachTarget, requireApproach: true, ct)
                    .ConfigureAwait(false);
                pose = _session.Twin.Current;
            }

            await _session.AlignHeadingAsync(visibleStop.WaterYawDeg, ct).ConfigureAwait(false);
            var curPose = _session.Twin.Current;
            var cell = CoastPatrolSurvey.StartCell(_session.Grid, curPose.State);
            var goal = new NavGoal(cell, 2.0, false, null) { AllowPerimeterStop = true };
            bool safe = _recovery.IsSafeDryStandingCell(_session.Grid, cell, curPose.State.ElevationM, allowPerimeterStop: true) ||
                (_coast && FishingMoveScanner.IsNearCoastWater(_session.Grid, curPose.State));
            var arrival = new Arrival(goal, curPose, null, 0, safe);
            var opStop = visibleStop with { Goal = goal };
            var filter = _strategy.CreateTargetFilter(_session.Grid, opStop, curPose.State);

            long started = _clock.GetTimestamp();
            PatrolStopExecutionResult stopResult;
            using (_telemetry.Measure(FishingActivity.Fish))
                stopResult = await _fishStopAsync(_session, opStop, arrival, filter, ct).ConfigureAwait(false);

            outcome = stopResult.Outcome;
            _caught += stopResult.CaughtCount;
            if (stopResult.CaughtCount > 0)
                RecordCatch(opStop, visibleStop.WaterYawDeg, stopResult.CaughtCount, started, "move_scan");

            if (outcome == FishingStopOutcome.OutOfFood)
            {
                _pausedOutOfFood = true;
                _terminalCode = "OutOfFood";
                throw new OperationCanceledException("OutOfFood", ct);
            }
            if (outcome == FishingStopOutcome.Interrupted)
            {
                _terminalCode = "Interrupted";
                throw new OperationCanceledException("Interrupted", ct);
            }

            if (_current >= 0)
            {
                if (_watch.Observe(_tour.Nodes[_current].Id, outcome))
                {
                    int blocked = _pending.Dequeue();
                    _telemetry.Blacklist(blocked);
                    _watch.Skipped(_tour.Nodes[blocked].Stand, "Blacklisted");
                    _skipped++;
                    _reorder = true;
                }
            }
        }
        finally
        {
            _scanner.EndOpportunistic(outcome);
        }

        _watch.Progress();
        ct.ThrowIfCancellationRequested();
        if (_reorder || _watch.FixRequired)
        {
            _reorder = true;
            if (_watch.FixRequired) _session.RequestPositionCheck();
            throw new OperationCanceledException(ct);
        }

        // RouteExecutor retains its goal cursor and rehearses the remaining sweep from the updated twin.
        CurrentState = State.Travel;
    }

    private void RecordCatch(PatrolStop stop, double bodyYawDeg, int count, long startedTimestamp, string source)
    {
        if (_coast) _session.RecordWaterline(bodyYawDeg);
        var endState = _session.Twin.Current.State;
        _hotspots?.RecordCatch(
            _session.Grid.Metadata.Key.ToString(),
            endState.Col, endState.Row, endState.Layer,
            stop.WaterYawDeg, endState.CameraYawDeg,
            count,
            _clock.GetElapsedTime(startedTimestamp).TotalMilliseconds,
            source);
    }

    private bool TryCurrentCell(out CellId cell)
    {
        if (!_session.Twin.Current.PositionValid)
        {
            cell = default;
            return false;
        }
        var state = _session.Twin.Current.State;
        var spec = _session.Grid.Metadata.Spec;
        if (!double.IsFinite(state.Col) || !double.IsFinite(state.Row) ||
            Math.Round(state.Col) < 0 || Math.Round(state.Col) >= spec.Width ||
            Math.Round(state.Row) < 0 || Math.Round(state.Row) >= spec.Height)
        {
            cell = default;
            return false;
        }
        cell = CoastPatrolSurvey.StartCell(_session.Grid, state);
        return true;
    }

    private bool IsOnDock(out CellId cell) =>
        TryCurrentCell(out cell) && _session.Grid.TryGet(cell, out var nav) && nav.Tags.HasFlag(Region.Dock);

    private async Task TryEscapeDockAsync(CancellationToken ct)
    {
        if (!IsOnDock(out var curCell)) return;
        CurrentState = State.Recover;
        using var recovery = _telemetry.Measure(FishingActivity.Recovery);
        var obstacles = _session.Overlay.Snapshot(Environment.TickCount64);
        try
        {
            var dockExit = DockDeparture.Find(_session.Grid, obstacles, curCell, ct);
            if (dockExit.Path.IsDefaultOrEmpty || dockExit.Path.Length < 2)
                throw new NavPlanException("DockExitMissing", curCell, "Empty departure path");

            Trace.TraceWarning("SpotTourDockEscape From={0} To={1} Steps={2}", curCell, dockExit.Exit, dockExit.Path.Length);
            var exitPolicy = _tour.SweepPolicy with
            {
                AllowDiagonal = false,
                Mode = TravelMode.Walk,
                AllowMapFixInView = true,
                Forbidden = dockExit.Forbidden.Except(dockExit.Path),
                ExtraSeconds = ImmutableDictionary<CellId, double>.Empty
            };
            var exitGoal = new NavGoal(dockExit.Exit, _planner.Settings.PointArriveToleranceCells, false, null);
            await _session.NavigateToAsync(exitGoal, exitPolicy, ct: ct).ConfigureAwait(false);
            if (!IsOnDock(out _))
            {
                _dockEscapeFailures = 0;
                _watch.Progress();
                _watch.ClearStuck();
                Recover(ct);
                return;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is NavPlanException or InvalidOperationException)
        {
            Trace.TraceWarning("SpotTourDockEscapeFailed Attempt={0} Cell={1} Error={2}",
                _dockEscapeFailures + 1, curCell, ex.Message);
        }

        _dockEscapeFailures++;
        bool stuckLimit = _watch.RecordRecovery(IsOnDock(out var afterCell) ? afterCell : curCell);
        if ((_dockEscapeFailures >= 2 || stuckLimit) && _watch.HasUnstuck)
        {
            Trace.TraceWarning("SpotTourDockEscapeEscalating Attempts={0}", _dockEscapeFailures);
            bool rescued = await _watch.TryRescueStuckAsync(preferEntrance: true, "DockEscapeFailed", ct).ConfigureAwait(false);
            if (rescued)
            {
                _dockEscapeFailures = 0;
                if (!IsOnDock(out _)) Recover(ct);
                return;
            }
        }

        if (_dockEscapeFailures >= 3 && !_watch.HasUnstuck)
            _terminalCode = "DockEscapeFailed";
    }

    private void Recover(CancellationToken ct)
    {
        CurrentState = State.Recover;
        using var recovery = _telemetry.Measure(FishingActivity.Recovery);
        _resuming = true;
        _previous = int.MinValue;
        if (_pending.Count == 0 || IsOnDock(out _)) return;

        var pose = _session.Twin.Current.State;
        string? interruptedSweep = _sweeping && _current == _pending.Peek() ? _tour.Nodes[_current].Id : null;
        var omitted = new HashSet<int>();
        foreach (int i in _pending)
        {
            if (!_empty.ShouldSkip(_tour.Nodes[i].Id, reordered: true)) continue;
            omitted.Add(i);
            Skip(i, unreachable: false, "EmptyCooldown");
            if (_watch.FixRequired || _watch.Failure is not null) break;
        }
        if (omitted.Count != 0) _pending = new(_pending.Where(i => !omitted.Contains(i)));
        if (_pending.Count == 0 || _watch.FixRequired || !_watch.CheckMap()) return;

        var order = _planner.ReplanRemaining(_tour.Matrix, _pending.Select(i => _tour.Nodes[i]),
            CoastPatrolSurvey.StartCell(_session.Grid, pose), pose.CameraYawDeg, ct, interruptedSweep);
        if (_coast && order.Nodes.Length + order.Unreachable.Length < _pending.Count)
            Skip(_pending.Dequeue(), unreachable: false, "PassedPoint");
        foreach (var failure in order.Unreachable)
        {
            int idx = _index[failure.Spot.Id];
            omitted.Add(idx);
            Skip(idx, unreachable: true, failure.Code);
            if (_watch.FixRequired || _watch.Failure is not null)
            {
                _pending = new(_pending.Where(i => !omitted.Contains(i)));
                return;
            }
        }
        _pending = new(order.Nodes.Select(n => _index[n.Id]));
    }

    private void Skip(int i, bool unreachable, string reason)
    {
        Begin(i);
        _watch.Skipped(_tour.Nodes[i].Stand, reason);
        _telemetry.Skip(unreachable);
        _skipped++;
        Trace.TraceWarning("SpotTourSkipped Spot={0} Reason={1}", _tour.Nodes[i].Id, reason);
    }
}
