using System.Collections.Immutable;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Automation.Navigation.Runtime;
using BetterPetitPlanet.Automation.Primitives;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Contracts;

public sealed record NavigationSessionOptions
{
    public string OwnerId { get; init; } = "navigation";
    public string? AtlasDirectory { get; init; }
    public string? ObstaclePersistencePath { get; init; }
    public double? AnchorIntervalMeters { get; init; }
    public bool ResetNorthOnStart { get; init; } = true;
    public bool LockPitchOnStart { get; init; } = true;
    public bool LocalizeOnStart { get; init; } = true;
}

/// <summary>
/// Active stateful navigation session carrying a synchronized digital twin, obstacle overlay,
/// reversible camera stack, and anchor policy across multi-leg tasks.
/// </summary>
public interface INavigationSession : IAsyncDisposable
{
    INavGridProvider Grid { get; }
    Twin.MotionProfile Profile { get; }
    INavigationDigitalTwin Twin { get; }
    IObstacleOverlay Overlay { get; }
    int MapOpens { get; }
    bool PitchLocked { get; }
    bool IsPausedForFocus { get; }

    Task<PitchLockResult> LockPitchAsync(CancellationToken ct);
    Task<PositionFix> LocalizeAsync(FixReason reason, GridPoint? prior, CancellationToken ct);
    Task<RouteExecutionResult> NavigateToAsync(NavGoal goal, RoutePolicy? policy = null,
        Func<Arrival, CancellationToken, Task>? onArrival = null, CancellationToken ct = default);
    Task<RouteExecutionResult> NavigateRouteAsync(ImmutableArray<NavGoal> goals, RoutePolicy? policy = null,
        Func<Arrival, CancellationToken, Task>? onArrival = null, CancellationToken ct = default);
    Task<bool> AlignHeadingAsync(double targetYawDeg, CancellationToken ct);
    Task<CameraReceipt> TurnCameraAsync(double deltaDeg, CancellationToken ct);
    Task<CameraReceipt> RestoreCameraAsync(CameraReceipt receipt, CancellationToken ct);
    Task RestoreAllCameraAsync(CancellationToken ct);
    Task WithContinuousViewAsync(Func<Func<double, CancellationToken, Task>, CancellationToken, Task> body, CancellationToken ct);
    void RecordWaterline(double shoreNormalDeg);
    void SetTourOverlay(ImmutableArray<RadarTourNode> nodes, ImmutableArray<GridPoint> path, RadarTourSummary? summary);
    IDisposable ConfigureMoveScan(Func<Mat, bool>? predicate, Func<TwinFrame, CancellationToken, Task>? onTargetInterrupt);
    IDisposable ConfigureTourWatchdog(double? replanDriftCells, Action? onMovement);
    Task NudgeAsync(KeyMask keys, int milliseconds, CancellationToken ct);
    Task BumpForwardWithoutTwinAsync(int milliseconds, CancellationToken ct);
    Task<Mat?> CaptureWorldFrameAsync(CancellationToken ct);
    Task<RescueResult> RecoverAsync(RescueIntent intent, CancellationToken ct);
    void RequestPositionCheck();
}

/// <summary>
/// General-purpose, domain-agnostic navigation service built on IIslandCacheSession,
/// IInputArbiter, ICaptureHub, IPerceptionBus, and IUnstuckService.
/// </summary>
public interface INavigationService
{
    event Action<NavigationLiveSnapshot>? SnapshotUpdated;
    NavigationLiveSnapshot? LatestSnapshot { get; }

    Task<INavigationSession> CreateSessionAsync(NavigationSessionOptions? options = null, CancellationToken ct = default);
    Task<PositionFix> LocalizeAsync(FixReason reason = FixReason.Start, GridPoint? prior = null, CancellationToken ct = default);
    Task<RouteExecutionResult> NavigateToAsync(NavGoal goal, RoutePolicy? policy = null,
        Func<Arrival, CancellationToken, Task>? onArrival = null, CancellationToken ct = default);
    Task<bool> AlignHeadingAsync(double targetYawDeg, CancellationToken ct = default);
    Task<RescueResult> RecoverAsync(RescueIntent intent = RescueIntent.NorthOnly, CancellationToken ct = default);
}
