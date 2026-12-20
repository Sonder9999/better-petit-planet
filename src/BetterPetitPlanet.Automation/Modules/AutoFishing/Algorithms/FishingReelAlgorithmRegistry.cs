using BetterPetitPlanet.Core.Config;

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

    public static FishingReelParametersConfig GetDefaultParameters(FishingReelAlgorithm id) => id switch
    {
        FishingReelAlgorithm.StrictMotionGate => new FishingReelParametersConfig
        {
            StartupHoldMs = 350,
            Round1MinRedMs = 50,
            Round1MaxRedMs = 180,
            LateMinRedMs = 50,
            LateMaxRedMs = 180,
            UseStallGate = true,
            YellowPreemptMs = 0,
            PulseReleaseMs = 67,
            PulseTapMs = 60
        },
        FishingReelAlgorithm.OpticalFlowGate => ToParameters(OpticalFlowGateProfile),
        FishingReelAlgorithm.RedGraceFast => ToParameters(RedGraceFastProfile),
        FishingReelAlgorithm.AdaptiveRound => ToParameters(AdaptiveRoundProfile),
        FishingReelAlgorithm.LongGraceYellowResume => ToParameters(LongGraceYellowResumeProfile),
        _ => ToParameters(YellowPreemptProfile)
    };

    public static IFishingTensionAlgorithm Create(FishingReelAlgorithm id, FishingReelParametersConfig? customParameters = null)
    {
        if (customParameters is not null)
        {
            var sanitized = customParameters.Sanitize();
            var profile = new TensionAlgorithmProfile(
                id,
                sanitized.Round1MinRedMs,
                sanitized.Round1MaxRedMs,
                sanitized.LateMinRedMs,
                sanitized.LateMaxRedMs,
                sanitized.UseStallGate,
                sanitized.YellowPreemptMs > 0 ? sanitized.YellowPreemptMs : null,
                sanitized.PulseReleaseMs,
                sanitized.PulseTapMs);
            return new ParameterizedTensionAlgorithm(profile);
        }

        return (All.FirstOrDefault(item => item.Id == id) ?? All[0]).Factory();
    }

    private static FishingReelParametersConfig ToParameters(TensionAlgorithmProfile profile) => new()
    {
        StartupHoldMs = 350,
        Round1MinRedMs = profile.Round1MinRedMs,
        Round1MaxRedMs = profile.Round1MaxRedMs,
        LateMinRedMs = profile.LateMinRedMs,
        LateMaxRedMs = profile.LateMaxRedMs,
        UseStallGate = profile.UseStallGate,
        YellowPreemptMs = profile.YellowPreemptMs ?? 0,
        PulseReleaseMs = profile.PulseReleaseMs,
        PulseTapMs = profile.PulseTapMs
    };
}
