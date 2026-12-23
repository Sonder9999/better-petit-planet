using System;
using System.Linq;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Planning;

public sealed class RoutePreRehearsalPlanner(MotionProfile? profile = null) : IRoutePlanner
{
    private readonly MotionProfile _profile = profile ?? new();

    public RoutePlan Rehearse(INavGridProvider grid, ObstacleView overlay, RouteRequest request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Goals.IsDefaultOrEmpty) throw new ArgumentException("No goals.");
        var target = request.Goals[0].Cell;
        var frame = request.Start;
        var s = frame.State;
        var spec = grid.Metadata.Spec;
        if (grid.Metadata.Key != overlay.Map || frame.OverlayVersion != overlay.Version || overlay.Version < 0 ||
            request.ProfileId != _profile.Id)
            throw new NavPlanException("StaleRequest", target, request.ProfileId);
        if (!frame.PositionValid || !frame.BodyKnown || !frame.NorthTrusted || !frame.PitchLocked ||
            frame.Phase != MotionPhase.Idle || s.ActiveKeys != KeyMask.None || s.SpeedMps != 0 ||
            !double.IsFinite(s.ElevationM) || !double.IsFinite(s.BodyYawDeg) ||
            !double.IsFinite(s.CameraYawDeg) || !double.IsFinite(s.CameraOffsetFromNorthDeg) ||
            TimeCostSearch.Changed(s.CameraYawDeg, s.CameraOffsetFromNorthDeg) ||
            !GridEdgeBuilder.NonNegative(s.EstimatedDriftCells))
            throw new NavPlanException("InvalidStart", target, $"seq={frame.Seq}");
        foreach (var goal in request.Goals)
            if (!GridEdgeBuilder.NonNegative(goal.ToleranceCells) || goal.FacingDeg is double yaw && !double.IsFinite(yaw))
                throw new NavPlanException("InvalidGoal", goal.Cell, "Invalid tolerance or heading.");
        var policies = request.Goals.Select(g => g.TravelPolicy ?? request.Policy).Append(request.Policy).Distinct();
        if (overlay.RiskSeconds.Values.Concat(policies.SelectMany(p => p.ExtraSeconds.Values)).Any(v => !GridEdgeBuilder.NonNegative(v)))
            throw new NavPlanException("InvalidCost", target, "Invalid risk.");
        CellId id;
        try
        {
            id = NavMath.Round(new(s.Col, s.Row), s.Layer, spec);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new NavPlanException("UnsupportedStart", target, $"({s.Col:F2},{s.Row:F2},{s.Layer})");
        }
        if (!grid.TryGet(id, out var cell) || cell.ElevationM is not double h || Math.Abs(h - s.ElevationM) > .20 ||
            cell.ClearanceM < _profile.RadiusM + _profile.StopMarginM)
            throw new NavPlanException("UnsupportedStart", target, id.ToString());
        var motion = request.Policy.AnchorDistanceM is double distance ? _profile with { AnchorMeters = distance } : _profile;
        var model = new MotionModel(motion, spec.MetersPerCell);
        var search = new TimeCostSearch(grid, overlay, request.Policy, model);
        return new SegmentCompiler(grid, model, search, request).Compile(request, ct);
    }
}
