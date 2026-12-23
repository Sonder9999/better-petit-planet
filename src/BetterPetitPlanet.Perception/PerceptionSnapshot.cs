using System.Collections.Immutable;
using System.Drawing;
using BetterPetitPlanet.Capture;

namespace BetterPetitPlanet.Perception;

[Flags]
public enum PerceptionMask
{
    None = 0, Scene = 1, Tool = 2, ToolWheel = 4, Stamina = 8,
    Sprint = 16, Jump = 32, HighlightPin = 64, CollectiblePopup = 128, Dialog = 256,
    // Same CurrentTool slot, but no tool identity inferred from a hidden badge.
    ToolPrompt = 512
}

public enum SignalStatus { NotRequested, Valid, Unavailable }
public enum PerceptionFrameStatus { Valid, Retired, CaptureInvalid }

public readonly record struct Signal<T>(SignalStatus Status, T Value) where T : struct
{
    public bool IsValid => Status == SignalStatus.Valid;
    internal static Signal<T> Available(T value) => new(SignalStatus.Valid, value);
    internal static Signal<T> Unavailable => new(SignalStatus.Unavailable, default);
}

public enum SceneState { Unknown, WorldPlayable, ToolWheelOpen, DialogueOrNewSpecies, MenuOrConfig, WorldMap, Inventory, BlockingNotice }
public enum GameTool { Unknown, FishingRod, BugNet, BeachClamp, Axe, Pickaxe, Shovel, WateringCan, Hands, Empty }
public enum ToolWheelState { Unknown, Closed, Open }
public enum HighlightPinKind { Unknown, FishHook, Bug, BeachCreature }
public enum DialogKind { Unknown, PostCatchAnnouncement, ContinuationCandidate, DailyRefresh, Reconnect }

/// <summary>A physical client point normalized to the full captured client rectangle.</summary>
public readonly record struct ClientPoint(double X, double Y)
{
    public bool IsValid => X is >= 0 and <= 1 && Y is >= 0 and <= 1;
}

public readonly record struct SceneObservation(SceneState State, bool HasTopHUD, double DialogueBoxRatio)
{
    public Rectangle NoticeBounds { get; init; }
    public bool HasMapGrid { get; init; }
    public bool HasInventoryEntry { get; init; } = HasTopHUD;
    public int TopRightHudCount { get; init; } = HasTopHUD ? 4 : 0;
    public bool IsMapOpen => State == SceneState.WorldMap;
    public bool IsInventoryOpen => State == SceneState.Inventory;
    public bool IsWorldInteractionReady => State == SceneState.WorldPlayable && HasTopHUD && HasInventoryEntry;
}
public readonly record struct CurrentToolObservation(GameTool Tool, double Confidence, bool TabVisible, bool HasFishingActionUI);
public readonly record struct WheelSlotMatch(int SlotIndex, GameTool Tool, double Confidence, ClientPoint Center);
public readonly record struct ToolWheelObservation(
    ToolWheelState State, int? SelectedSlotIndex, ClientPoint Center, ImmutableArray<WheelSlotMatch> Slots);
public readonly record struct StaminaWarningObservation(
    bool IsDepleted, bool IsNoFoodToast, bool HasTopDarkToast, int RedZeroPixels1080p, double NoFoodMatchScore,
    bool IsNoFoodEvidenceAvailable = true);
public readonly record struct SprintObservation(bool IsSprintHighlighted, int YellowHaloPixels1080p);
public readonly record struct JumpPromptObservation(bool CanJump, int YellowPixels1080p);
public readonly record struct HighlightPinMatch(HighlightPinKind Kind, double Confidence, Rectangle ClientBounds, int Area1080p);
public readonly record struct HighlightPinObservation(ImmutableArray<HighlightPinMatch> Matches);
public readonly record struct CollectiblePopupSlot(int SlotIndex, Rectangle TextBounds, double DarkRatio, int BrightTextPixels1080p)
{
    public bool HasPopup => !TextBounds.IsEmpty;
}
public readonly record struct CollectiblePopupObservation(ImmutableArray<CollectiblePopupSlot> Slots);
public readonly record struct DialogObservation(DialogKind Kind, ulong PageId, ClientPoint AdvancePoint);

public sealed record PerceptionSnapshot(
    CaptureFrameInfo Frame, PerceptionFrameStatus Status,
    Signal<SceneObservation> Scene = default, Signal<CurrentToolObservation> CurrentTool = default,
    Signal<ToolWheelObservation> ToolWheel = default, Signal<StaminaWarningObservation> StaminaWarning = default,
    Signal<SprintObservation> Sprint = default, Signal<JumpPromptObservation> JumpPrompt = default,
    Signal<HighlightPinObservation> HighlightPin = default, Signal<CollectiblePopupObservation> CollectiblePopup = default,
    Signal<DialogObservation> Dialog = default)
{
    public long FrameSeq => Frame.FrameSeq;
}
