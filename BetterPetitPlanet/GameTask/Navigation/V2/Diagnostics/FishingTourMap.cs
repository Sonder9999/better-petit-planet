using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Patrol.Coast;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Planning;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;

public sealed record TourNode(int Id, GridPoint Point, double ViewYawDeg, GridPoint? SweepEnd = null);
public sealed record TourSummary(int Loop, double EstimatedSeconds, double ElapsedSeconds, double RatePerHour)
{
    internal long? SampleTimestamp { get; init; }

    // Long casts may produce no pose updates. Keep the HUD clock moving without polling the session.
    internal (double Elapsed, double Rate) ReadClock()
    {
        if (SampleTimestamp is not long started) return (ElapsedSeconds, RatePerHour);
        double elapsed = ElapsedSeconds + Stopwatch.GetElapsedTime(started).TotalSeconds;
        return (elapsed, elapsed > 0 ? RatePerHour * ElapsedSeconds / elapsed : 0);
    }
}

public sealed partial record MinimapSnapshot
{
    public ImmutableArray<TourNode> TourNodes { get; init; } = [];
    public ImmutableArray<GridPoint> TourPath { get; init; } = [];
    public ImmutableArray<TourNodeState> NodeStates { get; init; } = [];
    public TourSummary? Telemetry { get; init; }

    internal TourNodeState StateAt(int index) => !NodeStates.IsDefaultOrEmpty && index < NodeStates.Length
        ? NodeStates[index] : TourNodeState.Pending;

    internal ImmutableArray<GridPoint> CurrentLeg()
    {
        int index = NodeStates.IsDefaultOrEmpty ? -1 : NodeStates.IndexOf(TourNodeState.Current);
        if (index < 0 || index >= TourNodes.Length) return [];
        var target = TourNodes[index].SweepEnd ?? TourNodes[index].Point;
        var start = new GridPoint(Pose.State.Col, Pose.State.Row);
        if (PlannedPath.IsDefaultOrEmpty || PlannedPath.Length < 2) return [start, target];
        // A travel batch can contain several stations. Highlight only the leg to this endpoint.
        int end = 0, from = 0;
        double closest = double.PositiveInfinity;
        for (int i = 0; i < PlannedPath.Length; i++)
        {
            double distance = NavMath.Distance(PlannedPath[i].Col - target.Col, PlannedPath[i].Row - target.Row);
            if (distance < closest) (end, closest) = (i, distance);
        }
        closest = double.PositiveInfinity;
        for (int i = 0; i <= end; i++)
        {
            double distance = NavMath.Distance(PlannedPath[i].Col - start.Col, PlannedPath[i].Row - start.Row);
            if (distance < closest) (from, closest) = (i, distance);
        }
        return from < end ? PlannedPath[from..(end + 1)] : [start, target];
    }
}

/// <summary>Compile the stop polyline once, without invoking the live planner a second time.</summary>
internal sealed class FishingTourMap(TwinFrame start, double walkMps, FishingRunTelemetry? telemetry = null)
{
    private readonly object _gate = new();
    private ImmutableArray<PatrolStop> _stops = [];
    private ImmutableArray<TourNode> _nodes = [];
    private ImmutableArray<GridPoint> _path = [];
    private ImmutableArray<TourNodeState> _states = [];
    private double _distanceCells;
    private bool _repeat;

    private FishingTour? _tour;

    internal void Compile(FishingTour tour)
    {
        lock (_gate)
        {
            _tour = tour;
            Compile(tour.Stops);
        }
    }

    internal Action? PreviewReady { get; set; }

    internal void Compile(ImmutableArray<PatrolStop> stops)
    {
        _stops = stops;
        _nodes = [.. stops.Select((stop, i) => new TourNode(i + 1,
            new(stop.Goal.Cell.Col, stop.Goal.Cell.Row), stop.ViewYawDeg ?? stop.WaterYawDeg))];
        var origin = _repeat && !_nodes.IsEmpty ? _nodes[^1].Point : new GridPoint(start.State.Col, start.State.Row);
        _path = [origin, .. _nodes.Select(n => n.Point)];
        _states = ImmutableArray.Create(new TourNodeState[stops.Length]);
        _distanceCells = 0;
        for (int i = 1; i < _path.Length; i++)
            _distanceCells += NavMath.Distance(_path[i].Col - _path[i - 1].Col, _path[i].Row - _path[i - 1].Row);
        if (_tour is { } tour && tour.Stops == stops)
        {
            var all = tour.Nodes.Concat(tour.Unreachable.Select(x => x.Spot)).Concat(tour.Blacklisted);
            _states = [.. _states, .. tour.Unreachable.Select(_ => TourNodeState.Unreachable),
                .. tour.Blacklisted.Select(_ => TourNodeState.Blacklisted)];
            _nodes = [.. all.Select((node, i) => new TourNode(i + 1,
                new(node.Stand.Col, node.Stand.Row), node.ViewYawDeg,
                node.Path.IsEmpty ? null : new GridPoint(node.End.Col, node.End.Row)))];
            _path = [.. tour.FullPlan.Trajectory.Select(p => new GridPoint(p.Pose.Col, p.Pose.Row))];
        }
        if (_tour is not null || telemetry is null) PreviewReady?.Invoke();
    }

    internal void MarkUnreachable(CellId cell)
    {
        for (int i = 0; i < _stops.Length; i++)
            if (_stops[i].Goal.Cell == cell) _states = _states.SetItem(i, TourNodeState.Unreachable);
    }

    internal MinimapSnapshot Apply(MinimapSnapshot snapshot, RoutePlan? rehearsal = null)
    {
        lock (_gate)
        {
            var progress = telemetry?.Progress;
            if (_tour is not null && progress?.Stops != _stops) progress = null;
            if (progress is not null && (progress.Stops != _stops || _repeat != (progress.Loop > 1)))
            {
                _repeat = progress.Loop > 1;
                Compile(progress.Stops);
            }
            if (_nodes.IsEmpty) return snapshot;
            var states = progress?.States ?? _states;
            double elapsed = progress?.ElapsedSeconds ?? 0;
            double estimate = _tour?.EstimatedLoopSec ?? rehearsal?.TotalSeconds ?? _distanceCells * snapshot.Spec.MetersPerCell / walkMps;
            int done = states.Count(s => s is not (TourNodeState.Pending or TourNodeState.Current));
            if (done > 0 && elapsed > 0) estimate = Math.Max(estimate, elapsed * states.Length / done);
            return snapshot with
            {
                TourNodes = _nodes,
                TourPath = rehearsal is not null && snapshot.PlannedPath.Length > 1 ? snapshot.PlannedPath : _path,
                NodeStates = states.Length == _states.Length ? states : states.AddRange(_states[states.Length..]),
                Telemetry = new(progress?.Loop ?? 0, estimate, elapsed, progress?.RatePerHour ?? 0)
                {
                    SampleTimestamp = progress is { Running: true } ? Stopwatch.GetTimestamp() : null
                }
            };
        }
    }
}
