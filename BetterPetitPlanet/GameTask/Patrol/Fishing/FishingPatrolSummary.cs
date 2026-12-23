using System;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing;

public sealed record FishingPatrolSummary(int CompletedLoops, int VisitedStops, int CaughtCount,
    int NoFishCount, int RejectedCount, int SkippedStops, bool StoppedOutOfFood,
    double ModelCoverageRatio, string? FailureCode);

internal sealed class FishingPatrolCounts(FishingRunTelemetry? telemetry)
{
    public int Loops, Visited, Skipped;
    public double Coverage;
    public StopResult? Terminal { get; private set; }
    private int _caught, _empty, _rejected;

    public void Record(StopResult result, IFishingStopRunner? runner, Arrival? stand = null)
    {
        int caught = runner?.LastCaughtCount ?? 0;
        if (stand is not null) telemetry?.Record(stand, result, caught);
        Count(result, caught);
    }

    internal void RecordOpportunity(StopResult result, int caught) => Count(result, caught);

    private void Count(StopResult result, int caught)
    {
        switch (result)
        {
            case StopResult.Caught: _caught += Math.Max(1, caught); break;
            case StopResult.NoFish: _empty++; break;
            case StopResult.BankTooFar:
            case StopResult.Rejected: _rejected++; break;
            case StopResult.Interrupted:
            case StopResult.OutOfFood: _caught += caught; Terminal = result; break;
        }
    }

    public FishingPatrolSummary Summary(string? failure = null) =>
        new(Loops, Visited, _caught, _empty, _rejected, Skipped, Terminal == StopResult.OutOfFood,
            Coverage, Terminal?.ToString() ?? failure);
}
