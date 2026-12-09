using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing.Algorithms;

/// <summary>
/// #3: 光流运动门控·强拉快收 (origin: algo-motion-gated).
/// Holds through Red up to 300ms while fish is moving closer; switches to 48/72ms pulse
/// once fish stalls (>=80ms) or max red cap is reached; exits after 2 consecutive WhiteSafe frames.
/// </summary>
public sealed class OpticalFlowGateAlgorithm : FishingTensionAlgorithmBase
{
    private const int MinRedStallMs = 80;
    private const int MaxRedHoldMs = 300;
    private const int PulseReleaseMs = 48;
    private const int PulseTapMs = 72;
    private const int WhiteConfirmFrames = 2;

    private long? _redSinceMs;
    private bool _inRedRecovery;
    private long? _recoveryStartedMs;
    private int _safeConfirmStreak;

    public override FishingReelAlgorithm Id => FishingReelAlgorithm.OpticalFlowGate;
    public override string DisplayName => FishingReelAlgorithmRegistry.GetDescriptor(Id).DisplayName;
    public override bool InRedRecovery => _inRedRecovery;

    public override IReadOnlyList<FishingActionCommand> Step(in FishingTensionStepInput input, FishingControlOptions options)
    {
        if (TryHandleStartupHold(input.NowMs, options, out var startupCmds))
            return startupCmds;

        long nowMs = input.NowMs;
        if (input.Level == TensionLevel.RedDanger)
        {
            _safeConfirmStreak = 0;
            if (!_inRedRecovery)
            {
                _redSinceMs ??= nowMs;
                long redElapsed = nowMs - _redSinceMs.Value;
                if ((input.IsFishStalled && redElapsed >= MinRedStallMs) || redElapsed >= MaxRedHoldMs)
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
        else
        {
            _redSinceMs = null;
            if (_inRedRecovery)
            {
                if (input.Level == TensionLevel.WhiteSafe)
                {
                    _safeConfirmStreak++;
                    if (_safeConfirmStreak >= WhiteConfirmFrames)
                    {
                        _inRedRecovery = false;
                        _recoveryStartedMs = null;
                        _safeConfirmStreak = 0;
                    }
                }
                else
                {
                    _safeConfirmStreak = 0;
                }
            }
        }

        if (_inRedRecovery && _recoveryStartedMs is { } recStart)
            return StepPulseWindow(nowMs, recStart, PulseReleaseMs, PulseTapMs);

        CurrentPhase = TensionPhase.Holding;
        return ApplyDesired(true);
    }

    protected override void ResetAlgorithmState()
    {
        _redSinceMs = null;
        _inRedRecovery = false;
        _recoveryStartedMs = null;
        _safeConfirmStreak = 0;
    }
}
