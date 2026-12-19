using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing.Algorithms;

/// <summary>
/// #6: 长宽限双白复按 (origin: codex-linev2-tuned).
/// 220ms red push grace, 50/80ms (~7.7Hz) tapping pulse,
/// and resume after two WhiteSafe frames.
/// </summary>
public sealed class LongGraceYellowResumeAlgorithm : FishingTensionAlgorithmBase
{
    private const int TunedRedGraceMs = 220;
    private const int PulseReleaseMs = 50;
    private const int PulseTapMs = 80;

    private long? _redSinceMs;
    private bool _inRedRecovery;
    private long? _recoveryStartedMs;

    public override FishingReelAlgorithm Id => FishingReelAlgorithm.LongGraceYellowResume;
    public override string DisplayName => FishingReelAlgorithmRegistry.GetDescriptor(Id).DisplayName;
    public override bool InRedRecovery => _inRedRecovery;

    protected override IReadOnlyList<FishingActionCommand> StepWithEvidence(in FishingTensionStepInput input, FishingControlOptions options)
    {
        if (TryHandleStartupHold(input.NowMs, options, out var startupCmds))
            return startupCmds;

        long nowMs = input.NowMs;
        if (input.Level == TensionLevel.RedDanger)
        {
            if (!_inRedRecovery)
            {
                _redSinceMs ??= nowMs;
                if ((nowMs - _redSinceMs.Value) >= TunedRedGraceMs)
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
            if (_inRedRecovery && ConfirmedWhite)
            {
                _inRedRecovery = false;
                _recoveryStartedMs = null;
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
    }
}
