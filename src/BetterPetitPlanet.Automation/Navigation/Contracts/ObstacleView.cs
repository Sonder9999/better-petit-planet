using System.Collections.Immutable;

namespace BetterPetitPlanet.Automation.Navigation.Contracts;

public enum BlockScope { Sweep, Session }

public sealed record Contact(CellId Hit, int Radius, BlockScope Scope,
    long ExpiresAtMs, string EvidenceId, double? SoftSeconds = null);

public sealed record ObstacleView(MapKey Map, long Version,
    ImmutableHashSet<CellId> Blocked, ImmutableDictionary<CellId, double> RiskSeconds)
{
    public ImmutableHashSet<(CellId From, CellId To)> BlockedSteps { get; init; } = [];
}

public interface IObstacleOverlay
{
    ObstacleView Snapshot(long nowMs);
    ObstacleView Record(Contact hit, ImmutableHashSet<CellId> confirmedFree, long nowMs);
    void BlockStep(NavEdge edge);
    void EndSweep();
}
