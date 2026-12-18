using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Planning;

internal sealed class SegmentCompiler
{
    private readonly INavGridProvider _grid;
    private readonly MotionModel _model;
    private readonly TimeCostSearch _search;
    private readonly KeyMask _gait;
    private readonly MotionProfile _profile;
    private readonly AnchorPolicy _anchors;
    private readonly ImmutableArray<RouteSegment>.Builder _segments = ImmutableArray.CreateBuilder<RouteSegment>();
    private readonly ImmutableArray<TracePoint>.Builder _trace = ImmutableArray.CreateBuilder<TracePoint>();
    private readonly ImmutableArray<PlannedFix>.Builder _fixes = ImmutableArray.CreateBuilder<PlannedFix>();
    private readonly ImmutableArray<int>.Builder _ends = ImmutableArray.CreateBuilder<int>();
    private TwinState _pose;
    private double _elapsed;
    private int _pair;
    private bool _calibrated;

    internal SegmentCompiler(INavGridProvider grid, MotionModel model, TimeCostSearch search, RouteRequest request)
    {
        _grid = grid;
        _model = model;
        _profile = model.Profile;
        _search = search;
        _pose = request.Start.State;
        _gait = request.Policy.Mode switch
        {
            TravelMode.Sprint => KeyMask.Shift, TravelMode.Slow => KeyMask.Ctrl, _ => KeyMask.None
        };
        _calibrated = _profile.Gait(_gait).Error.Calibrated;
        _anchors = new(grid.Metadata.SupportsMapUi, _profile.AnchorMeters);
        _trace.Add(new(-1, 0, _pose, true));
        Schedule(0, true);
    }

    public RoutePlan Compile(RouteRequest request, CancellationToken ct)
    {
        foreach (var goal in request.Goals)
        {
            ct.ThrowIfCancellationRequested();
            var path = _search.Find(_pose, goal, ct, distanceM: _anchors.DistanceM, initialLeg: _ends.Count == 0);
            for (int i = 0; i < path.Length;)
            {
                ct.ThrowIfCancellationRequested();
                var move = path[i];
                var first = move.Edges[0];
                int start = i++;
                if (first.Kind == EdgeKind.Step)
                    Step(move);
                else
                {
                    while (i < path.Length && path[i].Continue) i++;
                    Ground(path[start..i]);
                }
                // Coalesce threshold and key-target requests at the end of the leg.
                if (i < path.Length) Schedule(0, _segments[^1].CanAnchorAfter);
            }

            if (goal.FacingDeg is double yaw && TimeCostSearch.Changed(_pose.BodyYawDeg, yaw))
            {
                var keys = Keys(yaw);
                Face(yaw);
                Add(SegmentKind.Face, [], keys, 0, null, _profile.PulseMs, _profile.PulseMs / 1000, 0, false);
            }
            double error = NavMath.Distance(_pose.Col - goal.Cell.Col, _pose.Row - goal.Cell.Row);
            if (_pose.Layer != goal.Cell.Layer || error > goal.ToleranceCells + 1e-8)
                throw new NavPlanException("ArrivalTolerance", goal.Cell, $"error={error}");
            Schedule(0, true, goal.KeyTarget ? goal.Cell : null);
            _ends.Add(_segments.Count - 1);
        }
        return new(_grid.Metadata.Key, request.Start.OverlayVersion, request.Start.Seq, request.ProfileId,
            _segments.ToImmutable(), _ends.ToImmutable(), _elapsed)
        {
            Anchors = _fixes.ToImmutable(), Trajectory = _trace.ToImmutable(), Calibrated = _calibrated,
            CostSeconds = _segments.Sum(s => s.CostSeconds)
        };
    }

    private void Ground(ImmutableArray<Traversal> moves)
    {
        var edges = moves.Select(m => m.Edges[0]).ToImmutableArray();
        var first = edges[0];
        var keys = Keys(first.BearingDeg) | _gait;
        var kind = first.Kind == EdgeKind.Stair ? SegmentKind.Stair :
            first.From.Col == first.To.Col || first.From.Row == first.To.Row ? SegmentKind.Axis : SegmentKind.Diagonal45;
        double pre = moves[0].PulseMs;
        if (pre > 0) Face(first.BearingDeg);
        double initialBody = _pose.BodyYawDeg;
        double loss = MotionProfile.LossSeconds(keys, initialBody, first.BearingDeg);
        double hold = 0;
        double speed = _profile.Gait(keys).Speed;
        for (int i = 0; i < edges.Length; i++)
        {
            var edge = edges[i];
            double next = hold + edge.LengthM / speed + (i == 0 ? loss : 0);
            _pose = _model.Integrate(_pose, keys, initialBody, hold, next);
            hold = next;
            Check(edge, i == 0 && _segments.Count == 0 && _ends.Count == 0 ? _trace[0].Pose.EstimatedDriftCells : 0);
            Schedule(edge.LengthM, false);
            if (i + 1 < edges.Length)
                _trace.Add(new(_segments.Count, _elapsed + pre / 1000 + hold, _pose, false));
        }
        _pose = _pose with { ActiveKeys = KeyMask.None, SpeedMps = 0 };
        _grid.TryGet(edges[^1].To, out var end);
        bool safe = !end.Narrow && !end.StairOnly;
        Add(kind, edges, keys, 0, null, hold * 1000, hold + pre / 1000,
            moves.Sum(m => m.Cost - m.Seconds), safe, pre);
    }

    private void Step(Traversal move)
    {
        var first = move.Edges[0];
        bool twice = move.Edges.Length == 2;
        int? pair = null;
        if (Math.Abs(move.Turn) > 1e-8)
        {
            pair = ++_pair;
            Camera(move.Turn, pair.Value, false);
        }
        if (move.PulseMs > 0) Face(first.BearingDeg);
        double duration = _profile.JumpDuration(move.Edges.Length, first.DeltaM > 0);
        double trigger = _profile.ApproachSeconds + _profile.PromptSeconds;
        double lastTrigger = duration - _profile.JumpSeconds;
        for (int i = 0; i < move.Edges.Length; i++)
        {
            var e = move.Edges[i];
            double at = _elapsed + move.PulseMs / 1000 + (i == 0 ? trigger : lastTrigger);
            _pose = _pose with { ActiveKeys = KeyMask.W | KeyMask.Space };
            _trace.Add(new(_segments.Count, at, _pose, false));
            double half = _profile.JumpSeconds / 2;
            _pose = _model.Jump(_pose, e.BearingDeg, e.LengthM, 0, half) with { ActiveKeys = KeyMask.W };
            _trace.Add(new(_segments.Count, at + half, _pose, false));
            _pose = _model.Jump(_pose, e.BearingDeg, e.LengthM, half, _profile.JumpSeconds);
            Check(e);
            if (i == 0 && twice) _trace.Add(new(_segments.Count, at + _profile.JumpSeconds, _pose, false));
        }
        _pose = _pose with { ActiveKeys = KeyMask.None };
        Add(twice ? SegmentKind.DoubleStep : SegmentKind.SingleStep, move.Edges, KeyMask.W | KeyMask.Space,
            0, pair, (lastTrigger + .45) * 1000, duration + move.PulseMs / 1000,
            move.Cost - move.Seconds, !pair.HasValue, move.PulseMs);
        Schedule(move.Edges.Sum(e => e.LengthM), false, suppressed:
            twice ? Suppression.DoubleStep : Suppression.SingleStep);
        if (pair.HasValue) Camera(-move.Turn, pair.Value, true);
    }

    private void Camera(double angle, int pair, bool restore)
    {
        Schedule(0, false, suppressed: restore ? Suppression.Restore : Suppression.CameraTransaction);
        _pose = MotionModel.Rotate(_pose, angle);
        Add(restore ? SegmentKind.Restore : SegmentKind.Turn, [], KeyMask.None,
            angle, pair, 0, _profile.CameraSeconds(angle), 0, restore);
    }

    private void Face(double yaw)
    {
        Schedule(0, false, suppressed: Suppression.BodyTurn);
        double change = Math.Abs(NavMath.Wrap180(yaw - _pose.BodyYawDeg));
        if (!MotionModel.IsPulseAngle(change))
            throw new NavPlanException("UnalignedDirection", default, $"turn={change}");
        // Diagonal turns use the same drift allowance, pending independent calibration.
        if (Math.Abs(change - 90) > MotionProfile.TurnToleranceDeg &&
            Math.Abs(change - 180) > MotionProfile.TurnToleranceDeg)
            _calibrated = false;
        _pose = _model.Pulse(_pose, yaw, _profile.PulseMs);
    }

    private void Check(NavEdge edge, double initialDrift = 0)
    {
        if (!_search.Allowed(edge, _pose.EstimatedDriftCells, initialDrift) || !_grid.TryGet(edge.To, out var cell) ||
            (NavMath.Round(new(_pose.Col, _pose.Row), edge.To.Layer, _grid.Metadata.Spec) != edge.To &&
             NavMath.Distance(_pose.Col - edge.To.Col, _pose.Row - edge.To.Row) > 0.85))
            throw new NavPlanException("UnsafeSweep", edge.To, edge.EvidenceId);
        _pose = _pose with { Layer = cell.Id.Layer, ElevationM = cell.ElevationM!.Value };
    }

    private void Schedule(double distance, bool safe, CellId? key = null, Suppression suppressed = Suppression.None)
    {
        if (_anchors.Evaluate(distance, safe, suppressed, key) is not { } permit) return;
        _fixes.Add(new(_segments.Count - 1, permit.Reason, permit.UsesMap));
        _anchors.Complete(permit, true);
        if (permit.Reason != FixReason.Start)
            _pose = _pose with { EstimatedDriftCells = 0 };
    }

    private void Add(SegmentKind kind, ImmutableArray<NavEdge> edges, KeyMask keys, double angle, int? pair,
        double ms, double seconds, double penalty, bool safe, double pre = 0)
    {
        _elapsed += seconds;
        _trace.Add(new(_segments.Count, _elapsed, _pose, safe));
        _segments.Add(new(kind, edges, keys, angle, pair, ms, seconds, _pose.EstimatedDriftCells, safe, _pose)
        {
            PreTurnMs = pre, ElapsedSeconds = _elapsed, CostSeconds = seconds + penalty
        });
    }

    private KeyMask Keys(double bearing)
    {
        double sector = NavMath.Wrap360(bearing - _pose.CameraYawDeg) / 45;
        if (Math.Abs(sector - Math.Round(sector)) * 45.0 > MotionProfile.TurnToleranceDeg)
            throw new NavPlanException("UnalignedDirection", default, $"bearing={bearing}");
        return ((int)Math.Round(sector) % 8) switch
        {
            0 => KeyMask.W, 1 => KeyMask.W | KeyMask.D, 2 => KeyMask.D, 3 => KeyMask.S | KeyMask.D,
            4 => KeyMask.S, 5 => KeyMask.S | KeyMask.A, 6 => KeyMask.A, _ => KeyMask.W | KeyMask.A
        };
    }
}
