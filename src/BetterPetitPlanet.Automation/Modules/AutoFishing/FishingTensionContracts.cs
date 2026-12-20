using BetterPetitPlanet.Automation.Modules.AutoFishing.Algorithms;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

public enum TensionPhase { Idle, StartupHold, Holding, RedPush, YellowPreempt, PulseRelease, PulseTap }

public sealed record FishingControlOptions
{
    public FishingReelAlgorithm Algorithm { get; init; } = FishingReelAlgorithmRegistry.DefaultAlgorithm;
    public FishingReelParametersConfig? CustomParameters { get; init; }
    public int StartupHoldMs { get; init; } = 350;
    public int PulseReleaseMs { get; init; } = 50;
    public int PulseTapMs { get; init; } = 72;
    public int ExitRedConfirmFrames { get; init; } = 2;
    public int MissingLineReleaseMs { get; init; } = 80;
    public int RedHoldGraceMs { get; init; } = 150;

    internal static FishingControlOptions FromThresholds(VisionThresholds thresholds) => new()
    {
        ExitRedConfirmFrames = (int)thresholds.Number("fishing.reel.whiteConfirmFrames", 2, 2, 8),
        MissingLineReleaseMs = (int)thresholds.Number("fishing.reel.missingLineReleaseMs", 80, 0, 120)
    };
}

public abstract record FishingActionCommand;
public sealed record FishingMouseButtonCommand(bool Pressed, bool ReelOnly = true) : FishingActionCommand;
