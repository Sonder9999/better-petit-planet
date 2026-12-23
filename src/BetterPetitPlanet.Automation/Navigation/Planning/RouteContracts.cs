using System.Collections.Immutable;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.Automation.Navigation.Planning;

public enum TravelMode { Walk, Slow, Sprint }
public enum SegmentKind { Axis, Diagonal45, Stair, SingleStep, DoubleStep, Turn, Restore, Face }

public sealed record NavGoal(CellId Cell, double ToleranceCells, bool KeyTarget, double? FacingDeg)
{
    // Each goal can select its own gait while retaining the shoreline costs.
    internal RoutePolicy? TravelPolicy { get; init; }
    public bool AllowPerimeterStop { get; init; }
}

public sealed record RoutePolicy(bool AllowDiagonal, TravelMode Mode,
    ImmutableHashSet<CellId> Forbidden, ImmutableDictionary<CellId, double> ExtraSeconds)
{
    public static RoutePolicy Default { get; } = new(
        AllowDiagonal: true,
        Mode: TravelMode.Walk,
        Forbidden: [],
        ExtraSeconds: ImmutableDictionary<CellId, double>.Empty);

    internal double? AnchorDistanceM { get; init; }
    public bool PreserveDriftUntilFix { get; init; }
    public bool AllowMapFixInView { get; init; } = true;
    internal bool KeepViewOnStep { get; init; }
    public double TurnPenaltySeconds { get; init; }
    internal ImmutableHashSet<CellId> OpenShore { get; init; } = [];
}

public sealed record RouteRequest(TwinFrame Start, ImmutableArray<NavGoal> Goals,
    RoutePolicy Policy, string ProfileId)
{
    internal double DistanceSinceFixM { get; init; }
}

public sealed record RouteSegment(SegmentKind Kind, ImmutableArray<NavEdge> Edges,
    KeyMask Keys, double TurnDeg, int? TurnPairId, double HoldMs, double ExpectedSeconds,
    double DriftAfterCells, bool CanAnchorAfter, TwinState ExpectedEnd)
{
    public double PreTurnMs { get; init; }
    public double ElapsedSeconds { get; init; }
    public double CostSeconds { get; init; }
}

public sealed record RoutePlan(MapKey Map, long OverlayVersion, long StartSeq,
    string ProfileId, ImmutableArray<RouteSegment> Segments,
    ImmutableArray<int> GoalEndIndices, double TotalSeconds)
{
    internal double DistanceSinceFixM { get; init; }
    public ImmutableArray<TracePoint> Trajectory { get; init; } = [];
    public ImmutableArray<PlannedFix> Anchors { get; init; } = [];
    public bool Calibrated { get; init; }
    public double CostSeconds { get; init; }
}

public sealed record TracePoint(int Segment, double Seconds, TwinState Pose, bool CanAnchorAfter);
public sealed record PlannedFix(int Segment, FixReason Reason, bool UsesMap);

public sealed class NavPlanException(string code, CellId target, string evidence)
    : InvalidOperationException($"{code} at {target}: {evidence}")
{
    public string Code => code;
    public CellId Target => target;
    public string Evidence => evidence;
}

public interface IRoutePlanner
{
    RoutePlan Rehearse(INavGridProvider grid, ObstacleView overlay,
        RouteRequest request, CancellationToken ct);
}
