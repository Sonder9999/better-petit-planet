using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Patrol.Coast;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing;

public sealed record CastSector(double RMinM, double RMaxM, double FovDeg,
    double AimErrorM, double HeadingErrorDeg, string ProfileId, bool IsCalibrated = false)
{
    // Offline hypothesis only. No measured casting range or field of view yet.
    public static CastSector DefaultPreliminary { get; } = new(1.2, 5.4, 70, .35, 5, "CN-0.2-prelim");

    // Live-calibrated 2.5D inland pond sector: ~3.6m effective rod/vision reach (~5.4 cells) and 85 deg FOV
    // naturally splits long rectangular ponds (e.g. 12x3 waterfall pools), 5x5/6x6 ponds, and winding rivers
    // into ~4-5 cell spaced bank stands so every fish shadow stays inside reliable cast & YOLO lock range.
    public static CastSector InlandLive { get; } = new(0.6, 3.6, 85, .35, 5, "CN-0.2-inland", IsCalibrated: true);
}

/// <summary>Discrete model coverage (live centers or offline whole cells). LowerBound counts stands.</summary>
public sealed record CoveragePlan(ImmutableArray<PatrolStop> Stops,
    ImmutableHashSet<CellId> Uncovered, bool ProvenMinimal, int LowerBound,
    double ModelCoverageRatio, int TotalWaterTargets, ImmutableArray<int> WaterBodyIds)
{
    public int UnknownWaterCells { get; init; }
    public int UnreachableBanks { get; init; }
}

public interface ILakeCoveragePlanner
{
    CoveragePlan Solve(INavGridProvider grid, ObstacleView obstacles, CellId start,
        CastSector sector, CancellationToken ct);
}

public enum StopResult { Caught, NoFish, Rejected, OutOfFood, Interrupted, Unknown, BankTooFar }

public interface IFishingStopRunner
{
    int LastCaughtCount => 0;
    void BeginLoop(int loop) { }
    Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct);
}
