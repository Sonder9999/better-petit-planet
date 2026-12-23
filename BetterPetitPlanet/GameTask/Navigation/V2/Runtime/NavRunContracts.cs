using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Fishing;
using BetterPetitPlanet.GameTask.Patrol.Trees;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

public enum NavCase { Locate, NorthReset, EntranceReset, ReversibleTurn,
    PointToPoint, JumpChain, Recovery, CoastV1, CoastV2, LakeCover,
    FishInland, FishCoast, DiscoverTrees, HarvestTrees }
public enum RunMode { Rehearse, Replay, Live }
public enum NavCoordinatorState
{
    Idle, Preflight, Acquired, NorthReady, PitchLocked, Anchored,
    Rehearsed, Travelling, AtGoal, Draining, Completed, Cancelled, Failed, ReleaseFault
}

public sealed record NavRunRequest(Guid RunId, NavCase Case, RunMode Mode,
    string MapId, string ProfileId, ImmutableArray<NavGoal> Goals,
    int MaxLoops, TimeSpan Timeout, double? TurnDeg, int? StepCount)
{
    // Only live fishing accepts the explicit unbounded pair. Diagnostics can still request finite laps.
    internal bool IsContinuousFishing => Mode == RunMode.Live && Case is NavCase.FishCoast or NavCase.FishInland &&
        MaxLoops == 0 && Timeout == System.Threading.Timeout.InfiniteTimeSpan;

    // A UI-confirmed snapshot belongs to this run only. Never replace the global map registration.
    internal INavMapSource? PreparedSource { get; init; }
    internal Func<CancellationToken, Task>? CoastStop { get; init; }
}
public sealed record NavRunResult(Guid RunId, string Outcome, string? FailureCode,
    string EvidenceDir, int MapOpens, int OwnedKeys, int OwnedButtons,
    int InFlight, double? ArrivalErrorCells, int CompletedGoals);
public sealed record NavRunSnapshot(
    Guid RunId, NavCase Case, RunMode Mode, NavCoordinatorState State,
    string ProgressText, string? FailureCode, int OwnedKeys, int OwnedButtons,
    int InFlight, int MapOpens, string EvidenceDir, long LastFrameAgeMs, NavRunResult? LastResult);

public sealed record NavLiveRuntimeContext(
    INavInput Input,
    ICaptureFrameSource Frames,
    IPositionFixProvider? Localizer,
    IUnstuckService? Unstuck,
    SpacePromptDetector? SpaceDetector,
    Func<(int OwnedKeys, int OwnedButtons, int InFlight, bool ReleaseFault)> ReadOwnership,
    IAsyncDisposable? SessionLifetime = null,
    IFishingStopRunner? FishingRunner = null,
    ITreeAxeActions? TreeAxe = null,
    ITreePickupActions? TreePickup = null,
    ITreeDiscovery? TreeDiscovery = null);

public interface INavLiveRuntimeFactory
{
    ValueTask<NavLiveRuntimeContext> CreateAsync(NavRunRequest request, INavGridProvider grid, CancellationToken ct);
}

public sealed record NavRunCoordinatorOptions
{
    public string? DiagnosticsRoot { get; init; }
    public string CrossProcessMutexName { get; init; } = @"Local\BetterPetitPlanet.NavV2.RunLock";
    public bool UseCrossProcessMutex { get; init; } = true;
    public Func<Core.Config.NavigationConfig?>? Nav { get; init; }
    public Func<Core.Config.FishingConfig?>? Fishing { get; init; }
    public MotionProfile? MotionProfile { get; init; }
    internal Sources.Island.IIslandCacheSessionService? Cache { get; init; }
    internal Action<NavRunRequest, TwinFrame>? ObservePose { get; init; }
}

public interface INavRunCoordinator
{
    Task<NavRunResult> RunAsync(NavRunRequest request, CancellationToken ct);
    void RequestStop(Guid runId);
    Task Completion { get; }
}
