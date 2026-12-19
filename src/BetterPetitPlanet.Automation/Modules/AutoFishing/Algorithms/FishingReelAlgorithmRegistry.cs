namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Algorithms;

public enum FishingReelAlgorithm
{
    YellowPreempt, StrictMotionGate, OpticalFlowGate, RedGraceFast, AdaptiveRound, LongGraceYellowResume
}

public sealed record FishingReelAlgorithmDescriptor(
    FishingReelAlgorithm Id, string ConfigKey, string LocalizationKey, Func<IFishingTensionAlgorithm> Factory);

public static class FishingReelAlgorithmRegistry
{
    public const FishingReelAlgorithm DefaultAlgorithm = FishingReelAlgorithm.YellowPreempt;

    private static readonly TensionAlgorithmProfile YellowPreemptProfile = new(
        FishingReelAlgorithm.YellowPreempt, 60, 220, 20, 65, UseStallGate: true, YellowPreemptMs: 280, 50, 70);

    private static readonly TensionAlgorithmProfile OpticalFlowGateProfile = new(
        FishingReelAlgorithm.OpticalFlowGate, 80, 300, 80, 300, UseStallGate: true, YellowPreemptMs: null, 48, 72);

    private static readonly TensionAlgorithmProfile RedGraceFastProfile = new(
        FishingReelAlgorithm.RedGraceFast, 150, 150, 150, 150, UseStallGate: false, YellowPreemptMs: null, 60, 90);

    private static readonly TensionAlgorithmProfile AdaptiveRoundProfile = new(
        FishingReelAlgorithm.AdaptiveRound, 60, 240, 25, 80, UseStallGate: true, YellowPreemptMs: null, 50, 75);

    private static readonly TensionAlgorithmProfile LongGraceYellowResumeProfile = new(
        FishingReelAlgorithm.LongGraceYellowResume, 220, 220, 220, 220, UseStallGate: false, YellowPreemptMs: null, 50, 80);

    public static IReadOnlyList<FishingReelAlgorithmDescriptor> All { get; } = Array.AsReadOnly(
        new FishingReelAlgorithmDescriptor[]
        {
            new(FishingReelAlgorithm.YellowPreempt, "YellowPreempt", "Fishing.ReelMode.YellowPreempt", () => new ParameterizedTensionAlgorithm(YellowPreemptProfile)),
            new(FishingReelAlgorithm.StrictMotionGate, "StrictMotionGate", "Fishing.ReelMode.StrictMotionGate", () => new StrictMotionGateAlgorithm()),
            new(FishingReelAlgorithm.OpticalFlowGate, "OpticalFlowGate", "Fishing.ReelMode.OpticalFlowGate", () => new ParameterizedTensionAlgorithm(OpticalFlowGateProfile)),
            new(FishingReelAlgorithm.RedGraceFast, "RedGraceFast", "Fishing.ReelMode.RedGraceFast", () => new ParameterizedTensionAlgorithm(RedGraceFastProfile)),
            new(FishingReelAlgorithm.AdaptiveRound, "AdaptiveRound", "Fishing.ReelMode.AdaptiveRound", () => new ParameterizedTensionAlgorithm(AdaptiveRoundProfile)),
            new(FishingReelAlgorithm.LongGraceYellowResume, "LongGraceYellowResume", "Fishing.ReelMode.LongGraceYellowResume", () => new ParameterizedTensionAlgorithm(LongGraceYellowResumeProfile))
        });

    public static FishingReelAlgorithm ParseConfigKey(string? key) =>
        All.FirstOrDefault(item => string.Equals(item.ConfigKey, key?.Trim(), StringComparison.OrdinalIgnoreCase))?.Id
        ?? DefaultAlgorithm;

    public static IFishingTensionAlgorithm Create(FishingReelAlgorithm id) =>
        (All.FirstOrDefault(item => item.Id == id) ?? All[0]).Factory();
}
