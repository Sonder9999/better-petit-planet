using System;
using System.Collections.Generic;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Pure deterministic edge-triggered tension controller for side-view big-fish reeling.
/// Supports both Normal mode (instant release on red, 2-frame white confirm) and
/// FastBeta mode (150ms red push-through grace, 1-frame white confirm).
/// </summary>
public sealed class FishingTensionController
{
    private FishingControlOptions _options;
    private long? _startedMs;
    private long? _redSinceMs;
    private bool _inRedRecovery;
    private long? _recoveryStartedMs;
    private int _safeConfirmStreak;
    private bool _isHolding;
    private TensionPhase _phase = TensionPhase.Idle;

    public FishingTensionController(FishingControlOptions? options = null)
    {
        _options = options ?? new FishingControlOptions();
    }

    public FishingControlOptions Options
    {
        get => _options;
        set => _options = value ?? new FishingControlOptions();
    }

    public bool IsHolding => _isHolding;
    public bool InRedRecovery => _inRedRecovery;
    public TensionPhase Phase => _phase;

    public bool InStartupHold(long nowMs) =>
        _startedMs is { } started && (nowMs - started) < _options.StartupHoldMs;

    public IReadOnlyList<FishingActionCommand> Step(TensionLevel level, long nowMs)
    {
        _startedMs ??= nowMs;

        // 1. Startup hold protection: unconditionally hold left button during camera switch
        if ((nowMs - _startedMs.Value) < _options.StartupHoldMs)
        {
            _phase = TensionPhase.StartupHold;
            return ApplyDesired(true);
        }

        bool fastBeta = _options.ReelMode == FishingReelMode.FastBeta;

        // 2. Danger entry / exit hysteresis
        // Hold continuously through WhiteSafe and YellowCaution (never release on yellow!).
        // In FastBeta mode: also hold through the first RedHoldGraceMs (default 150ms) of RedDanger
        // to gain extra forward distance before pulsing, and resume full hold on the first WhiteSafe frame.
        if (level == TensionLevel.RedDanger)
        {
            _safeConfirmStreak = 0;
            if (!_inRedRecovery)
            {
                _redSinceMs ??= nowMs;
                int graceMs = fastBeta ? _options.RedHoldGraceMs : 0;
                if ((nowMs - _redSinceMs.Value) >= graceMs)
                {
                    _inRedRecovery = true;
                    _recoveryStartedMs = nowMs;
                }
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
                    int neededConfirm = fastBeta ? 1 : Math.Max(1, _options.ExitRedConfirmFrames);
                    if (_safeConfirmStreak >= neededConfirm)
                    {
                        _inRedRecovery = false;
                        _recoveryStartedMs = null;
                        _safeConfirmStreak = 0;
                    }
                }
                else
                {
                    // YellowCaution or None resets safe streak while staying in recovery
                    _safeConfirmStreak = 0;
                }
            }
        }

        // 3. Compute desired left-button state
        if (_inRedRecovery && _recoveryStartedMs is { } recStart)
        {
            int cycleMs = Math.Max(1, _options.PulseReleaseMs + _options.PulseTapMs);
            long elapsed = Math.Max(0, nowMs - recStart);
            if ((elapsed % cycleMs) < _options.PulseReleaseMs)
            {
                _phase = TensionPhase.PulseRelease;
                return ApplyDesired(false);
            }
            _phase = TensionPhase.PulseTap;
            return ApplyDesired(true);
        }

        _phase = TensionPhase.Holding;
        return ApplyDesired(true);
    }

    public IReadOnlyList<FishingActionCommand> Reset()
    {
        var cmds = new List<FishingActionCommand>(1);
        if (_isHolding)
        {
            _isHolding = false;
            cmds.Add(new FishingMouseButtonCommand(Pressed: false, ReelOnly: true));
        }
        _startedMs = null;
        _redSinceMs = null;
        _inRedRecovery = false;
        _recoveryStartedMs = null;
        _safeConfirmStreak = 0;
        _phase = TensionPhase.Idle;
        return cmds;
    }

    private IReadOnlyList<FishingActionCommand> ApplyDesired(bool desiredPressed)
    {
        if (desiredPressed == _isHolding)
            return Array.Empty<FishingActionCommand>();
        _isHolding = desiredPressed;
        return [new FishingMouseButtonCommand(Pressed: desiredPressed, ReelOnly: true)];
    }
}
