using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing.Algorithms;

/// <summary>
/// #1 (Default): 黄线预泄压·运动门控 (origin: algo-yellow-preempt).
/// Round 1: Red push 60..220ms (stall-gated).
/// Round >=2: Preemptive pulse on sustained Yellow >= 280ms + fish stalled, or Red 20..65ms.
/// Pulse: 50ms release / 70ms tap, 2-frame WhiteSafe exit.
/// </summary>
public sealed class YellowPreemptAlgorithm : FishingTensionAlgorithmBase
{
    private const int Round1MinRedMs = 60;
    private const int Round1MaxRedMs = 220;
    private const int LateMinRedMs = 20;
    private const int LateMaxRedMs = 65;
    private const int YellowPreemptMs = 280;
    private const int PulseReleaseMs = 50;
    private const int PulseTapMs = 70;
    private const int WhiteConfirmFrames = 2;

    private long? _redSinceMs;
    private long? _yellowSinceMs;
    private bool _inRedRecovery;
    private long? _recoveryStartedMs;
    private int _safeConfirmStreak;
    private int _roundCount = 1;

    public override FishingReelAlgorithm Id => FishingReelAlgorithm.YellowPreempt;
    public override string DisplayName => FishingReelAlgorithmRegistry.GetDescriptor(Id).DisplayName;
    public override bool InRedRecovery => _inRedRecovery;

    public override IReadOnlyList<FishingActionCommand> Step(in FishingTensionStepInput input, FishingControlOptions options)
    {
        if (TryHandleStartupHold(input.NowMs, options, out var startupCmds))
            return startupCmds;

        long nowMs = input.NowMs;
        TensionLevel level = input.Level;
        bool isFishStalled = input.IsFishStalled;

        if (level == TensionLevel.YellowCaution)
            _yellowSinceMs ??= nowMs;
        else
            _yellowSinceMs = null;

        if (level == TensionLevel.RedDanger)
        {
            _safeConfirmStreak = 0;
            if (!_inRedRecovery)
            {
                _redSinceMs ??= nowMs;
                long redElapsed = nowMs - _redSinceMs.Value;
                int minRed = _roundCount == 1 ? Round1MinRedMs : LateMinRedMs;
                int maxRed = _roundCount == 1 ? Round1MaxRedMs : LateMaxRedMs;

                if ((isFishStalled && redElapsed >= minRed) || redElapsed >= maxRed)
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
        else if (level == TensionLevel.YellowCaution && !_inRedRecovery && _roundCount >= 2)
        {
            if (_yellowSinceMs is { } yStart && isFishStalled && (nowMs - yStart) >= YellowPreemptMs)
            {
                _inRedRecovery = true;
                _recoveryStartedMs = nowMs;
                CurrentPhase = TensionPhase.YellowPreempt;
                return ApplyDesired(false);
            }
        }
        else
        {
            _redSinceMs = null;
            if (_inRedRecovery)
            {
                if (level == TensionLevel.WhiteSafe)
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
        _yellowSinceMs = null;
        _inRedRecovery = false;
        _recoveryStartedMs = null;
        _safeConfirmStreak = 0;
        _roundCount = 1;
    }
}
