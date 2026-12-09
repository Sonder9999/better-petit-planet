using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing.Algorithms;

/// <summary>
/// #6: 长宽限黄线复按 (origin: codex-linev2-tuned).
/// 220ms red push grace, 50/80ms (~7.7Hz) tapping pulse,
/// and early resume on 1st WhiteSafe frame or 2 consecutive YellowCaution frames.
/// </summary>
public sealed class LongGraceYellowResumeAlgorithm : FishingTensionAlgorithmBase
{
    private const int TunedRedGraceMs = 220;
    private const int PulseReleaseMs = 50;
    private const int PulseTapMs = 80;
    private const int YellowResumeFrames = 2;

    private long? _redSinceMs;
    private bool _inRedRecovery;
    private long? _recoveryStartedMs;
    private int _safeConfirmStreak;
    private int _yellowResumeStreak;

    public override FishingReelAlgorithm Id => FishingReelAlgorithm.LongGraceYellowResume;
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
            _yellowResumeStreak = 0;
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
            if (_inRedRecovery)
            {
                if (input.Level == TensionLevel.WhiteSafe)
                {
                    _safeConfirmStreak++;
                    _yellowResumeStreak = 0;
                    if (_safeConfirmStreak >= 1)
                    {
                        _inRedRecovery = false;
                        _recoveryStartedMs = null;
                        _safeConfirmStreak = 0;
                    }
                }
                else if (input.Level == TensionLevel.YellowCaution)
                {
                    _safeConfirmStreak = 0;
                    _yellowResumeStreak++;
                    if (_yellowResumeStreak >= YellowResumeFrames)
                    {
                        _inRedRecovery = false;
                        _recoveryStartedMs = null;
                        _yellowResumeStreak = 0;
                    }
                }
                else
                {
                    _safeConfirmStreak = 0;
                    _yellowResumeStreak = 0;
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
        _yellowResumeStreak = 0;
    }
}
