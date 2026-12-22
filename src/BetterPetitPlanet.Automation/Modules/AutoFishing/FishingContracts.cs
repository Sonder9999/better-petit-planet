using System.Collections.Immutable;
using System.Drawing;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using BetterPetitPlanet.Perception.Fishing;

namespace BetterPetitPlanet.Automation.Modules.AutoFishing;

public enum FishingStage { Idle, CheckingStamina, Aiming, Casting, WaitingBite, Hooking, Reeling, Cancelling, Settling }
public enum FishingCastOrigin { Unconfirmed, Manual, Auto }
public enum FishingStatusCode { Observing, WaitingForStamina, Working, Recovering, Blocked, PausedOutOfFood }
public enum FishingOverlayKind { Shadow, AimRing, WaterHook, Line, LineSearch, Bobber, AimRingSolid, AimRingDashed, AimRingInvalid }
public enum FishingPatrolPhase { Fixed, Initializing, Moving, AligningWaterline, FishingStop, WaitingStamina, PausedOutOfFood, Completed }
public enum FishingStopOutcome { None, Caught, NoFish, CastEntryRejected, AimFailed, OutOfFood, Interrupted }

public sealed record FishingStopModeOptions(
    Func<double, double, bool>? TargetFilter = null,
    int NoFishTimeoutMs = 2500,
    int MaxRoundsPerStop = 3);

public readonly record struct FishingOverlayBox(
    FishingOverlayKind Kind, Rectangle ClientBounds, long SourceFrameSeq, ShadowType Shadow = ShadowType.None,
    float Confidence = 0, AimRingState AimState = AimRingState.None);

public sealed record FishingTelemetry(
    FishingStage Stage, FishingStatusCode Code, GuardStopReason StopReason, FishingCastOrigin CastOrigin,
    long? RoundId, long? FrameSeq, long? CaptureGeneration, TensionLevel Tension, ShadowType Shadow,
    ImmutableArray<FishingOverlayBox> Boxes) : AutomationTelemetry
{
    public FishingPatrolMode PatrolMode { get; init; } = FishingPatrolMode.Fixed;
    public FishingPatrolPhase PatrolPhase { get; init; } = FishingPatrolPhase.Fixed;
    public int PatrolLoop { get; init; }
    public int PatrolStopIndex { get; init; }
    public int PatrolTotalStops { get; init; }
    public int PatrolCaughtCount { get; init; }
    public string? PatrolFailureCode { get; init; }
}

internal readonly record struct FishingRound(
    long Id, long CaptureGeneration, FishingCastOrigin Origin, long StartFrameSeq, long StartTimestamp,
    long? WaitStartedTimestamp = null, long WaitStartedFrameSeq = 0,
    bool BiteConsumed = false, bool RetractAllowed = false, bool RetractAttempted = false);

internal sealed record FishingObservation(
    CaptureFrameInfo Frame, CurrentToolObservation Tool, Signal<FishingButtonObservation> Button = default,
    Signal<AimRingResult> Aim = default, Signal<TensionResult> Tension = default, Rectangle? WaterPin = null,
    bool PinAvailable = false, FishingShadowObservation? Shadows = null)
{
    public bool RodIdle => IsRodIdle(Tool);
    public bool ReelVisible => !Tool.TabVisible && Button.IsValid && Button.Value.HasReelIcon;
    public bool BiteVisible => WaterPin.HasValue || (Button.IsValid && Button.Value.HasBiteGlow);
    public bool NegativeBite => PinAvailable && Button.IsValid && !BiteVisible;
    public bool AimVisible => Aim.IsValid && Aim.Value.State != AimRingState.None;

    public static bool CanEquip(CurrentToolObservation tool) =>
        tool is { TabVisible: true, HasFishingActionUI: false, Tool: not (GameTool.Unknown or GameTool.FishingRod) };

    public static bool IsRodIdle(CurrentToolObservation tool) =>
        tool is { Tool: GameTool.FishingRod, TabVisible: true, HasFishingActionUI: true };
}
