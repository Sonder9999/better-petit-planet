using System.Collections.Generic;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Algorithms;

public sealed record TensionAlgorithmProfile(
    FishingReelAlgorithm Id,
    int Round1MinRedMs,
    int Round1MaxRedMs,
    int LateMinRedMs,
    int LateMaxRedMs,
    bool UseStallGate,
    int? YellowPreemptMs,
    int PulseReleaseMs,
    int PulseTapMs);

/// <summary>
/// Unified tension controller for parameter-driven reeling presets
/// (RedGraceFast, LongGraceYellowResume, OpticalFlowGate, AdaptiveRound, YellowPreempt).
/// </summary>
public sealed class ParameterizedTensionAlgorithm(TensionAlgorithmProfile profile) : FishingTensionAlgorithmBase
{
    private long? _redSinceMs;
    private long? _yellowSinceMs;
    private bool _inRedRecovery;
    private long? _recoveryStartedMs;
    private int _roundCount = 1;

    public override FishingReelAlgorithm Id => profile.Id;
    public override bool InRedRecovery => _inRedRecovery;

    protected override IReadOnlyList<FishingActionCommand> StepWithEvidence(
        in FishingTensionStepInput input, FishingControlOptions options)
    {
        if (TryHandleStartupHold(input.NowMs, options, out var startupCmds))
            return startupCmds;

        long nowMs = input.NowMs;
        TensionLevel level = input.Level;

        if (profile.YellowPreemptMs is not null && level == TensionLevel.YellowCaution)
            _yellowSinceMs ??= nowMs;
        else
            _yellowSinceMs = null;

        if (level == TensionLevel.RedDanger)
        {
            if (!_inRedRecovery)
            {
                _redSinceMs ??= nowMs;
                long redElapsed = nowMs - _redSinceMs.Value;
                int minRed = _roundCount == 1 ? profile.Round1MinRedMs : profile.LateMinRedMs;
                int maxRed = _roundCount == 1 ? profile.Round1MaxRedMs : profile.LateMaxRedMs;
                bool stallTriggered = profile.UseStallGate && input.IsFishStalled && redElapsed >= minRed;

                if (stallTriggered || redElapsed >= maxRed)
                {
                    _inRedRecovery = true;
                    _recoveryStartedMs = nowMs;
                }
                else
                {
                    CurrentPhase = TensionPhase.RedPush;
                    return ApplyDesired(true);
                }
            }
        }
        else if (profile.YellowPreemptMs is { } yellowLimit &&
                 level == TensionLevel.YellowCaution &&
                 !_inRedRecovery &&
                 _roundCount >= 2 &&
                 _yellowSinceMs is { } yStart &&
                 input.IsFishStalled &&
                 (nowMs - yStart) >= yellowLimit)
        {
            _inRedRecovery = true;
            _recoveryStartedMs = nowMs;
            CurrentPhase = TensionPhase.YellowPreempt;
            return ApplyDesired(false);
        }
        else
        {
            _redSinceMs = null;
            if (_inRedRecovery && ConfirmedWhite)
            {
                _inRedRecovery = false;
                _recoveryStartedMs = null;
                _roundCount++;
            }
        }

        if (_inRedRecovery && _recoveryStartedMs is { } recStart)
            return StepPulseWindow(nowMs, recStart, profile.PulseReleaseMs, profile.PulseTapMs);

        CurrentPhase = TensionPhase.Holding;
        return ApplyDesired(true);
    }

    protected override void OnMissingLine() => _yellowSinceMs = null;

    protected override void ResetAlgorithmState()
    {
        _redSinceMs = null;
        _yellowSinceMs = null;
        _inRedRecovery = false;
        _recoveryStartedMs = null;
        _roundCount = 1;
    }
}
