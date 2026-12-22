using System.Collections.Immutable;
using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Planning;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;

public enum CoastMode { Orthogonal, Fine }

public sealed record PatrolStop(
    NavGoal Goal,
    double WaterYawDeg,
    int? WaterBodyId,
    ImmutableHashSet<CellId> Covered,
    double ArcLengthM = 0,
    double? ViewYawDeg = null);

public sealed record CastSector(
    double RMinM,
    double RMaxM,
    double FOVDeg,
    double AimErrorM,
    double HeadingErrorDeg,
    string ProfileId,
    bool IsCalibrated = false)
{
    public static CastSector DefaultPreliminary { get; } = new(1.2, 5.4, 70, .35, 5, "default-prelim");
    public static CastSector InlandLive { get; } = new(0.6, 3.6, 85, .35, 5, "default-inland", IsCalibrated: true);
}

public sealed record FishingPatrolPlan(
    FishingPatrolMode Mode,
    ImmutableArray<PatrolStop> Stops,
    RoutePolicy Policy,
    ImmutableArray<CellId> Departure,
    double CoverageRatio,
    double TotalArcMeters);

public sealed record FishingPatrolSummary(
    FishingPatrolMode Mode,
    int CompletedLoops,
    int VisitedStops,
    int CaughtCount,
    int NoFishCount,
    int RejectedCount,
    int SkippedStops,
    bool PausedOutOfFood,
    double ModelCoverageRatio,
    string? StatusCode);

public interface IFishingPatrolStrategy
{
    FishingPatrolMode Mode { get; }
    bool IsInland { get; }
    FishingPatrolPlan Plan(INavGridProvider grid, ObstacleView obstacles, CellId start, CancellationToken ct);
    Func<double, double, bool>? CreateTargetFilter(INavGridProvider grid, PatrolStop stop, TwinState pose);
}
