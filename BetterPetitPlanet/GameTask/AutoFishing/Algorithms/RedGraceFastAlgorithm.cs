using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing.Algorithms;

/// <summary>
/// #4: 红线固定宽限·单帧复按 (origin: codex-linev2-fastbeta).
/// Fixed 150ms RedDanger push-through grace, 60/90ms pulse recovery,
/// and immediate full-hold resume on the first WhiteSafe frame.
/// </summary>
public sealed class RedGraceFastAlgorithm : FishingTensionAlgorithmBase
{
    private const int RedGraceMs = 150;
    private const int PulseReleaseMs = 60;
    private const int PulseTapMs = 90;

    private long? _redSinceMs;
    private bool _inRedRecovery;
    private long? _recoveryStartedMs;
    private int _safeConfirmStreak;

    public override FishingReelAlgorithm Id => FishingReelAlgorithm.RedGraceFast;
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
                if ((nowMs - _redSinceMs.Value) >= RedGraceMs)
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
                    if (_safeConfirmStreak >= 1)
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
