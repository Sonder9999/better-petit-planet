using System.Collections.Generic;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Algorithms;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

/// <summary>
/// Strategy-based tension controller facade that delegates reeling decisions
/// to the currently selected IFishingTensionAlgorithm implementation.
/// </summary>
public sealed class FishingTensionController
{
    private FishingControlOptions _options;
    private IFishingTensionAlgorithm _algorithm;

    public FishingTensionController(FishingControlOptions? options = null)
    {
        _options = options ?? new FishingControlOptions();
        _algorithm = FishingReelAlgorithmRegistry.Create(_options.Algorithm, _options.CustomParameters);
    }

    public FishingControlOptions Options
    {
        get => _options;
        set
        {
            var next = value ?? new FishingControlOptions();
            bool algoChanged = next.Algorithm != _algorithm.Id || !Equals(next.CustomParameters, _options.CustomParameters);
            _options = next;
            if (algoChanged)
            {
                _algorithm = FishingReelAlgorithmRegistry.Create(next.Algorithm, next.CustomParameters);
            }
        }
    }

    public FishingReelAlgorithm ActiveAlgorithmId => _algorithm.Id;
    public bool IsHolding => _algorithm.IsHolding;
    public bool InRedRecovery => _algorithm.InRedRecovery;
    public TensionPhase Phase => _algorithm.Phase;

    public bool InStartupHold(long nowMs) => _algorithm.InStartupHold(nowMs, _options);

    public IReadOnlyList<FishingActionCommand> Step(
        TensionLevel level,
        long nowMs,
        bool isFishStalled = true,
        double fishVel1080PerSec = 0.0,
        bool hasLineEvidence = true)
    {
        var input = new FishingTensionStepInput(
            hasLineEvidence ? level : TensionLevel.None,
            nowMs,
            isFishStalled,
            fishVel1080PerSec,
            hasLineEvidence && level != TensionLevel.None);
        return _algorithm.Step(in input, _options);
    }

    public IReadOnlyList<FishingActionCommand> Reset() => _algorithm.Reset();
}
