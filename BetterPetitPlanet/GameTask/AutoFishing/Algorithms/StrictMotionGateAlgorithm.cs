using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing.Algorithms;

/// <summary>
/// #2: 严控速度门控·高频泄压 (origin: codex-linev2-motion).
/// Pushes through Red up to 180ms only while already holding and fish advances > 12 px540/s;
/// releases immediately on missing line evidence or >120ms frame gap;
/// enters 67ms release / 60ms tap pulse on 50ms stall, and resumes after 2 frames + 16ms WhiteSafe.
/// </summary>
public sealed class StrictMotionGateAlgorithm : FishingTensionAlgorithmBase
{
    private const int MaxRedHoldMs = 180;
    private const int StallConfirmMs = 50;
    private const double MinProgressPx540 = 12.0;
    private const int PulseReleaseMs = 67;
    private const int PulseTapMs = 60;
    private const int WhiteConfirmFrames = 2;
    private const int SafeConfirmMs = 16;
    private const int MaxFrameGapMs = 120;

    private long? _lastMs;
    private long? _redSinceMs;
    private long? _stallSinceMs;
    private long? _recoveryStartedMs;
    private long? _safeSinceMs;
    private int _safeConfirmStreak;

    public override FishingReelAlgorithm Id => FishingReelAlgorithm.StrictMotionGate;
    public override string DisplayName => FishingReelAlgorithmRegistry.GetDescriptor(Id).DisplayName;
    public override bool InRedRecovery => _recoveryStartedMs is not null;

    public override IReadOnlyList<FishingActionCommand> Step(in FishingTensionStepInput input, FishingControlOptions options)
    {
        long nowMs = input.NowMs;
        if (TryHandleStartupHold(nowMs, options, out var startupCmds))
        {
            _lastMs = nowMs;
            return startupCmds;
        }

        if (_lastMs is { } last && (nowMs <= last || (nowMs - last) > MaxFrameGapMs))
        {
            _redSinceMs = null;
            _stallSinceMs = null;
            _recoveryStartedMs = null;
            _safeSinceMs = null;
            _safeConfirmStreak = 0;
            _lastMs = nowMs;
            CurrentPhase = TensionPhase.PulseRelease;
            return ApplyDesired(false);
        }
        _lastMs = nowMs;

        if (!input.HasLineEvidence || input.Level == TensionLevel.None)
        {
            _safeSinceMs = null;
            _safeConfirmStreak = 0;
            if (_redSinceMs is not null && _recoveryStartedMs is null)
                _recoveryStartedMs = nowMs;
            CurrentPhase = TensionPhase.PulseRelease;
            return ApplyDesired(false);
        }

        // Convert 1080p velocity (negative = approaching rod) to 540p progress speed (positive = approaching rod)
        double progressPx540 = -input.FishVel1080PerSec * 0.5;

        if (input.Level == TensionLevel.RedDanger)
        {
            _safeSinceMs = null;
            _safeConfirmStreak = 0;
            _redSinceMs ??= nowMs;

            if (_recoveryStartedMs is not null)
                return StepPulseWindow(nowMs, _recoveryStartedMs.Value, PulseReleaseMs, PulseTapMs);

            if (!HoldingState || (nowMs - _redSinceMs.Value) >= MaxRedHoldMs)
            {
                _recoveryStartedMs = nowMs;
                return StepPulseWindow(nowMs, _recoveryStartedMs.Value, PulseReleaseMs, PulseTapMs);
            }

            if (progressPx540 <= MinProgressPx540)
            {
                _stallSinceMs ??= nowMs;
                if ((nowMs - _stallSinceMs.Value) >= StallConfirmMs)
                {
                    _recoveryStartedMs = nowMs;
                    return StepPulseWindow(nowMs, _recoveryStartedMs.Value, PulseReleaseMs, PulseTapMs);
                }
            }
            else
            {
                _stallSinceMs = null;
            }

            CurrentPhase = TensionPhase.RedPush;
            return ApplyDesired(true);
        }

        _stallSinceMs = null;
        bool safeForResume = input.Level == TensionLevel.WhiteSafe || _recoveryStartedMs is null;
        if (safeForResume)
        {
            _safeSinceMs ??= nowMs;
            _safeConfirmStreak++;
        }
        else
        {
            _safeSinceMs = null;
            _safeConfirmStreak = 0;
        }

        if (_safeConfirmStreak >= WhiteConfirmFrames &&
            _safeSinceMs is { } safeStart &&
            (nowMs - safeStart) >= SafeConfirmMs)
        {
            _redSinceMs = null;
            _recoveryStartedMs = null;
            CurrentPhase = TensionPhase.Holding;
            return ApplyDesired(true);
        }

        if (_recoveryStartedMs is { } recStart)
            return StepPulseWindow(nowMs, recStart, PulseReleaseMs, PulseTapMs);

        CurrentPhase = HoldingState ? TensionPhase.Holding : TensionPhase.PulseRelease;
        return ApplyDesired(HoldingState);
    }

    protected override void ResetAlgorithmState()
    {
        _lastMs = null;
        _redSinceMs = null;
        _stallSinceMs = null;
        _recoveryStartedMs = null;
        _safeSinceMs = null;
        _safeConfirmStreak = 0;
    }
}
