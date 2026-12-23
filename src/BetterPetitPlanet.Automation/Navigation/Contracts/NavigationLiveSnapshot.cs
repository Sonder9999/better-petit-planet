using System.Collections.Immutable;

namespace BetterPetitPlanet.Automation.Navigation.Contracts;

public enum NavigationLiveState
{
    Idle,
    Initializing,
    LockingPitch,
    Localizing,
    Planning,
    Travelling,
    AtGoal,
    Recovering,
    Completed,
    Failed
}

public sealed record ObservedFixMarker(
    long Seq,
    GridPoint? Predicted,
    GridPoint Observed,
    int Layer,
    double ErrorCells,
    FixReason Reason);

/// <summary>
/// Immutable live telemetry snapshot emitted by INavigationService for the path-planning radar overlay.
/// </summary>
public sealed record NavigationLiveSnapshot(
    NavigationLiveState State,
    MapKey Map,
    GridSpec Spec,
    Atlas? Atlas,
    long Seq,
    TwinFrame Pose,
    int DisplayLayer,
    ImmutableArray<GridPoint> PlannedPath,
    ImmutableArray<GridPoint> PredictedTrail,
    ImmutableArray<ObservedFixMarker> ObservedFixes,
    ImmutableHashSet<CellId> HardObstacles,
    ImmutableDictionary<CellId, double> SoftObstacles,
    ImmutableArray<CellId> StepCells,
    int MapOpens,
    string StatusKey,
    string? StatusDetail = null)
{
    // Follow the route's read-only grid across cache reloads.
    [System.Text.Json.Serialization.JsonIgnore]
    public INavGridProvider? RadarGrid { get; init; }
    public bool IsActive => State is not (NavigationLiveState.Idle or NavigationLiveState.Completed or NavigationLiveState.Failed);
}
