using System;

namespace BetterPetitPlanet.GameTask.AutoFishing;

internal enum FishingPatrolStopDecision { Continue, NextStop, Abort }

/// <summary>Leaves a stop only after the fishing engine has finished settling and is idle.</summary>
internal static class FishingPatrolStopPolicy
{
    internal static FishingPatrolStopDecision Evaluate(FishingAssistStage stage, int completedRounds,
        double elapsedSeconds, int noFishTimeoutSeconds, int stopTimeoutSeconds, bool tabVisible = true,
        bool confirmingTarget = false, bool bankCastRejected = false, bool confirmedEmpty = false)
    {
        if (elapsedSeconds >= Math.Clamp(stopTimeoutSeconds, 15, 900)) return FishingPatrolStopDecision.Abort;
        if (stage != FishingAssistStage.Idle || !tabVisible) return FishingPatrolStopDecision.Continue;
        // Slow shadow inference can consume the last idle frames while centering a reachable target.
        int scanLimit = Math.Clamp(noFishTimeoutSeconds, 1, 120) + (confirmingTarget ? 6 : 0);
        return confirmedEmpty || bankCastRejected || completedRounds > 0 || elapsedSeconds >= scanLimit
            ? FishingPatrolStopDecision.NextStop : FishingPatrolStopDecision.Continue;
    }
}
