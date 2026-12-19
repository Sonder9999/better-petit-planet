using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameTask.AutoFishing.Algorithms;

public readonly record struct FishingTensionStepInput(
    TensionLevel Level,
    long NowMs,
    bool IsFishStalled,
    double FishVel1080PerSec,
    bool HasLineEvidence);

public interface IFishingTensionAlgorithm
{
    FishingReelAlgorithm Id { get; }
    string DisplayName { get; }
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
    protected bool ConfirmedWhite => _whiteFrames >= 2;
    protected bool HoldingState;
    protected TensionPhase CurrentPhase = TensionPhase.Idle;

    public abstract FishingReelAlgorithm Id { get; }
    public abstract string DisplayName { get; }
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
            bool release = _missed || InRedRecovery || _redLatched ||
                Id == FishingReelAlgorithm.StrictMotionGate || _lastEvidenceMs is null ||
                input.NowMs - _lastEvidenceMs.Value >= 80;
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
        _redLatched = _startupEnded = _missed = false;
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

public sealed record FishingReelAlgorithmDescriptor(
    FishingReelAlgorithm Id,
    string ConfigKey,
    string DisplayName,
    string Summary,
    Func<IFishingTensionAlgorithm> Factory);

/// <summary>
/// Central ordered registry of all 6 integrated reeling algorithms.
/// Ranked by offline video benchmark + real-world testing feedback.
/// </summary>
public static class FishingReelAlgorithmRegistry
{
    public const FishingReelAlgorithm DefaultAlgorithm = FishingReelAlgorithm.YellowPreempt;

    public static IReadOnlyList<FishingReelAlgorithmDescriptor> All { get; } =
    [
        new(
            FishingReelAlgorithm.YellowPreempt,
            "YellowPreempt",
            "黄线预泄压·运动门控 (推荐)",
            "第1轮红线门控(60~220ms)，第2轮起持续黄线停滞(>=280ms)提前预泄压，50/70ms高频点按",
            () => new YellowPreemptAlgorithm()),
        new(
            FishingReelAlgorithm.StrictMotionGate,
            "StrictMotionGate",
            "严控速度门控·高频泄压",
            "红线仅在鱼速>12px540/s时前冲(<=180ms)，丢线或超时立即松手，67/60ms高频点按",
            () => new StrictMotionGateAlgorithm()),
        new(
            FishingReelAlgorithm.OpticalFlowGate,
            "OpticalFlowGate",
            "光流运动门控·强拉快收",
            "鱼拉近时允许红线强拉至300ms，停滞>=80ms切换48/72ms高频点按",
            () => new OpticalFlowGateAlgorithm()),
        new(
            FishingReelAlgorithm.RedGraceFast,
            "RedGraceFast",
            "红线固定宽限·双白复按",
            "固定150ms红线强冲宽限，60/90ms点按，连续双白恢复长按",
            () => new RedGraceFastAlgorithm()),
        new(
            FishingReelAlgorithm.AdaptiveRound,
            "AdaptiveRound",
            "轮次自适应控线",
            "第1轮红线60~240ms，第2轮起收紧至25~80ms，50/75ms点按",
            () => new AdaptiveRoundAlgorithm()),
        new(
            FishingReelAlgorithm.LongGraceYellowResume,
            "LongGraceYellowResume",
            "长宽限双白复按",
            "220ms红线强冲宽限，50/80ms点按，连续双白恢复长按",
            () => new LongGraceYellowResumeAlgorithm())
    ];

    public static IReadOnlyList<string> DisplayNames { get; } = All.Select(a => a.DisplayName).ToArray();

    public static string DefaultDisplayName => GetDescriptor(DefaultAlgorithm).DisplayName;
    public static string DefaultConfigKey => GetDescriptor(DefaultAlgorithm).ConfigKey;

    public static FishingReelAlgorithmDescriptor GetDescriptor(FishingReelAlgorithm id) =>
        All.FirstOrDefault(a => a.Id == id) ?? All[0];

    public static FishingReelAlgorithm ParseConfigKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return DefaultAlgorithm;

        var trimmed = key.Trim();
        // Older profiles may have stored a display name instead of the stable config key.
        if (trimmed == "红线固定宽限·单帧复按") return FishingReelAlgorithm.RedGraceFast;
        if (trimmed == "长宽限黄线复按") return FishingReelAlgorithm.LongGraceYellowResume;
        var match = All.FirstOrDefault(a =>
            string.Equals(a.ConfigKey, trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
        return match?.Id ?? DefaultAlgorithm;
    }

    public static FishingReelAlgorithm ParseDisplayName(string? displayName) =>
        ParseConfigKey(displayName);

    public static IFishingTensionAlgorithm Create(FishingReelAlgorithm id) =>
        GetDescriptor(id).Factory();
}
