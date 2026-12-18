using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

namespace BetterPetitPlanet.GameTask.Patrol.Trees;

public sealed record TreeCandidate(string Id, GridPoint Trunk, int Layer,
    ImmutableArray<CellId> Footprint, double Confidence, string EvidenceId);

public interface IObjectAnchorSource
{
    ImmutableArray<TreeCandidate> FindCandidates(MapKey map, CancellationToken ct);
}

public interface ITreeDiscovery
{
    ImmutableArray<TreeCandidate> FilterCanopies(INavGridProvider grid,
        ImmutableArray<TreeCandidate> candidates, CancellationToken ct);
    Task<bool> VerifyMatureAsync(TreeCandidate tree, Arrival stand, CancellationToken ct);
}

public enum TreeOutcome { Cleared, Reflected, Rejected, Partial, OutOfFood, Uncertain }

public enum SwingResult { Hit, Reflected, StaminaEmpty, OutOfFood, Miss, Interrupted, Unknown }
public enum PickupResult { Clean, Partial, Interrupted, NoPrompt }

public interface ITreeAxeActions
{
    /// <summary>Check tool, facing and target before each swing. Only StaminaEmpty guarantees no swing.</summary>
    Task<SwingResult> SwingAsync(Arrival stand, TreeStand treeStand, int swingNumber, CancellationToken ct);
    Task<bool> RecoverStaminaAsync(CancellationToken ct);
}

public interface ITreePickupActions
{
    Task<PickupResult> CollectAtAsync(Arrival stand, TreeStand treeStand, CancellationToken ct);
}

public sealed record TreeHarvestSummary(int DiscoveredCount, int VerifiedCount, int ClearedCount,
    int ReflectedCount, int RejectedCount, int PartialCount, int UncertainCount, int SkippedCount,
    bool StoppedOutOfFood, string? FailureCode);

public interface ITreeJob
{
    Task<TreeOutcome> HarvestAsync(TreeCandidate tree, INavigationSession nav, CancellationToken ct);
}

public sealed record ChopRing(double DMinM, double DMaxM, double FacingToleranceDeg,
    string ProfileId, bool IsCalibrated = false)
{
    /// <summary>Offline sampling window only. Requires calibration before live harvesting.</summary>
    public static ChopRing DefaultPreliminary { get; } = new(.9, 2, 25, "CN-0.2-prelim");

    /// <summary>Ground distance to the measured trunk center, in meters.</summary>
    public static ChopRing CalibratedMelee { get; } = new(.55, 1.25, 25, "CN-0.2-melee", IsCalibrated: true);
}

public sealed record TreeStand(TreeCandidate Tree, NavGoal Goal, double TrunkYawDeg,
    double DistanceM, ImmutableArray<NavGoal> PickupRing);
