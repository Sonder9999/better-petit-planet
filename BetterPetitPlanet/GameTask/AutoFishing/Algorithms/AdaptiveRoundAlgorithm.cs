using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing.Algorithms;

/// <summary>
/// #5: 轮次自适应控线 (origin: algo-adaptive-round).
/// Round 1: Red window 60..240ms (stall-gated); Round >=2: tightened to 25..80ms;
/// 50/75ms pulse recovery, 2-frame WhiteSafe exit.
/// </summary>
public sealed class AdaptiveRoundAlgorithm : FishingTensionAlgorithmBase
{
    private const int Round1MinRedMs = 60;
    private const int Round1MaxRedMs = 240;
    private const int LateMinRedMs = 25;
    private const int LateMaxRedMs = 80;
    private const int PulseReleaseMs = 50;
    private const int PulseTapMs = 75;
    private const int WhiteConfirmFrames = 2;

    private long? _redSinceMs;
    private bool _inRedRecovery;
    private long? _recoveryStartedMs;
    private int _safeConfirmStreak;
    private int _roundCount = 1;

    public override FishingReelAlgorithm Id => FishingReelAlgorithm.AdaptiveRound;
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
                int minRed = _roundCount == 1 ? Round1MinRedMs : LateMinRedMs;
                int maxRed = _roundCount == 1 ? Round1MaxRedMs : LateMaxRedMs;

                if ((input.IsFishStalled && redElapsed >= minRed) || redElapsed >= maxRed)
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
                        _roundCount++;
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
        _roundCount = 1;
    }
}
