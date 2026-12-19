using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing.Algorithms;

public readonly record struct FishingTensionStepInput(
    TensionLevel Level,
    long NowMs,
    bool IsFishStalled,
    double FishVel1080PerSec,
    bool HasLineEvidence);

public interface IFishingTensionAlgorithm
{
    FishingReelAlgorithm Id { get; }
    bool IsHolding { get; }
    bool InRedRecovery { get; }
    TensionPhase Phase { get; }

    bool InStartupHold(long nowMs, FishingControlOptions options);
    IReadOnlyList<FishingActionCommand> Step(in FishingTensionStepInput input, FishingControlOptions options);
    IReadOnlyList<FishingActionCommand> Reset();
}

/// <summary>
/// Shared base class for deterministic edge-triggered reeling tension algorithms.
/// Handles startup hold protection, pulse timing, and safe mouse button transitions.
/// </summary>
public abstract class FishingTensionAlgorithmBase : IFishingTensionAlgorithm
{
    private long? _startedMs;
    private long? _lastEvidenceMs;
    private bool _missed;
    private bool _startupEnded;
    private bool _redLatched;
    private int _whiteFrames;
    protected bool ConfirmedWhite { get; private set; }
    protected bool HoldingState;
    protected TensionPhase CurrentPhase = TensionPhase.Idle;

    public abstract FishingReelAlgorithm Id { get; }
    public bool IsHolding => HoldingState;
    public abstract bool InRedRecovery { get; }
    public TensionPhase Phase => CurrentPhase;

    public bool InStartupHold(long nowMs, FishingControlOptions options) =>
        !_startupEnded && _startedMs is { } started && (nowMs - started) < options.StartupHoldMs;

    public IReadOnlyList<FishingActionCommand> Step(in FishingTensionStepInput input, FishingControlOptions options)
    {
        if (!input.HasLineEvidence || input.Level == TensionLevel.None)
        {
            _whiteFrames = 0;
            ConfirmedWhite = false;
            bool release = _missed || InRedRecovery || _redLatched ||
                Id == FishingReelAlgorithm.StrictMotionGate || _lastEvidenceMs is null ||
                input.NowMs - _lastEvidenceMs.Value >= options.MissingLineReleaseMs;
            _missed = true;
            OnMissingLine();
            if (!release)
                return Array.Empty<FishingActionCommand>();

            _startupEnded = true;
            CurrentPhase = TensionPhase.PulseRelease;
            return ApplyDesired(false);
        }

        _missed = false;
        _lastEvidenceMs = input.NowMs;
        _whiteFrames = input.Level == TensionLevel.WhiteSafe ? _whiteFrames + 1 : 0;
        ConfirmedWhite = _whiteFrames >= Math.Max(2, options.ExitRedConfirmFrames);
        if (input.Level == TensionLevel.RedDanger)
            _startupEnded = _redLatched = true;
        else if (ConfirmedWhite)
            _redLatched = false;
        // A one-frame colour dropout must not restart red grace or restore a full hold.
        if (_redLatched && !InRedRecovery && input.Level != TensionLevel.RedDanger)
        {
            CurrentPhase = TensionPhase.PulseRelease;
            return ApplyDesired(false);
        }
        return StepWithEvidence(in input, options);
    }

    protected virtual void OnMissingLine() { }
    protected abstract IReadOnlyList<FishingActionCommand> StepWithEvidence(
        in FishingTensionStepInput input, FishingControlOptions options);

    public IReadOnlyList<FishingActionCommand> Reset()
    {
        var cmds = new List<FishingActionCommand>(1);
        if (HoldingState)
        {
            HoldingState = false;
            cmds.Add(new FishingMouseButtonCommand(Pressed: false, ReelOnly: true));
        }

        _startedMs = null;
        _lastEvidenceMs = null;
        _whiteFrames = 0;
        ConfirmedWhite = _redLatched = _startupEnded = _missed = false;
        CurrentPhase = TensionPhase.Idle;
        ResetAlgorithmState();
        return cmds;
    }

    protected abstract void ResetAlgorithmState();

    protected bool TryHandleStartupHold(long nowMs, FishingControlOptions options, out IReadOnlyList<FishingActionCommand> cmds)
    {
        _startedMs ??= nowMs;
        if (InStartupHold(nowMs, options))
        {
            CurrentPhase = TensionPhase.StartupHold;
            cmds = ApplyDesired(true);
            return true;
        }

        cmds = Array.Empty<FishingActionCommand>();
        return false;
    }

    protected IReadOnlyList<FishingActionCommand> StepPulseWindow(long nowMs, long recoveryStartedMs, int releaseMs, int tapMs)
    {
        int cycleMs = Math.Max(1, releaseMs + tapMs);
        long elapsed = Math.Max(0, nowMs - recoveryStartedMs);
        bool pressed = (elapsed % cycleMs) >= releaseMs;
        CurrentPhase = pressed ? TensionPhase.PulseTap : TensionPhase.PulseRelease;
        return ApplyDesired(pressed);
    }

    protected IReadOnlyList<FishingActionCommand> ApplyDesired(bool desiredPressed)
    {
        if (desiredPressed == HoldingState)
            return Array.Empty<FishingActionCommand>();
        HoldingState = desiredPressed;
        return [new FishingMouseButtonCommand(Pressed: desiredPressed, ReelOnly: true)];
    }
}
