using System.Collections.Immutable;
using System.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;

namespace BetterPetitPlanet.GameTask.Patrol.Coast;

public enum CoastMode { Orthogonal, Fine }

public sealed record PatrolStop(NavGoal Goal, double WaterYawDeg, int? WaterBodyId,
    ImmutableHashSet<CellId> Covered, double ArcLengthM = 0, double? ViewYawDeg = null);

public sealed record CoastTour(ImmutableArray<PatrolStop> Stops, RoutePolicy Policy,
    ImmutableArray<CellId> Departure, ImmutableArray<CellId> Uncovered,
    double TotalArcMeters, CoastMode Mode);

public interface ICoastPatrolPlanner
{
    CoastTour Plan(INavGridProvider grid, ObstacleView obstacles, CellId start,
        CoastMode mode, bool clockwise, CancellationToken ct);
}
