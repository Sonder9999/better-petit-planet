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

    // Live-calibrated 2.5D inland pond sector: 16:9 camera covers ~105 deg wide and rod casts ~7.2 m,
    // allowing each square pond to be covered from 1 south-bank North-facing stand with minimal camera turns.
    public static CastSector InlandLive { get; } = new(1.0, 7.2, 105, .35, 5, "CN-0.2-inland", IsCalibrated: true);
}

/// <summary>Discrete whole-cell coverage, independent of live calibration. LowerBound counts stands.</summary>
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

public enum StopResult { Caught, NoFish, Rejected, OutOfFood, Interrupted, Unknown }

public interface IFishingStopRunner
{
    int LastCaughtCount => 0;
    Task<StopResult> FishAsync(Arrival stand, PatrolStop stop, CancellationToken ct);
}
