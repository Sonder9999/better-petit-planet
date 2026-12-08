using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.Common.Yolo;

namespace BetterPetitPlanet.GameTask.AutoFishing;

public enum FishingToolType
{
    Unknown = 0,
    FishingRod,
    BugNet,
    BeachClamp,
    Axe,
    Pickaxe,
    Shovel,
    WateringCan,
    Hands,
    Empty
}

public enum HighlightPinType
{
    None = 0,
    Bug,
    BeachCreature,
    FishHook,
    Unknown
}

public enum TensionLevel
{
    None = 0,
    WhiteSafe,
    YellowCaution,
    RedDanger
}

public enum ShadowType
{
    None = 0,
    SingleShadow,
    FiveFishSchool,
    GoldenShadow
}

public sealed record ShadowCandidate(
    ShadowType ShadowType,
    FishingPoint2f Center,
    double Score,
    int Area540p,
    FishingPixelRect? Bbox = null,
    float Confidence = 0f);

public sealed record ShadowResult(
    ShadowType ShadowType = ShadowType.None,
    FishingPoint2f? Center = null,
    int GoldSparklePx1080p = 0,
    IReadOnlyList<ShadowCandidate>? Candidates = null,
    IReadOnlyList<YoloDetection>? YoloDetections = null,
    string DetectorBackend = "OpenCV")
{
    public IReadOnlyList<ShadowCandidate> SafeCandidates => Candidates ?? Array.Empty<ShadowCandidate>();
    public IReadOnlyList<YoloDetection> SafeYoloDetections => YoloDetections ?? Array.Empty<YoloDetection>();
}

public enum TensionPhase
{
    Idle = 0,
    StartupHold,
    Holding,
    PulseRelease,
    PulseTap
}

public enum FishingReelMode
{
    /// <summary>常规收杆：1200ms 起手保护，白/黄线长按，红线立即点放，连续 2 帧回白恢复长按。</summary>
    Normal = 0,
    /// <summary>快速收杆 (Beta)：红线前 150ms 强冲增益，随后高频点放，首帧回白即刻恢复长按。</summary>
    FastBeta = 1
}

public enum FishingAssistStage
{
    Idle = 0,
    EquippingRod,
    WaitingBite,
    Hooking,
    Reeling,
    Settling
}

public sealed record CurrentToolResult(
    FishingToolType Tool = FishingToolType.Unknown,
    double Confidence = 0.0,
    bool TabVisible = false,
    string MatchedTemplate = "");

public sealed record WheelSlotMatch(
    int SlotIndex,
    FishingPoint2f Center,
    FishingToolType Tool,
    double Confidence,
    FishingPoint2f? NormCenter = null);

public sealed record ToolWheelResult(
    bool IsOpen = false,
    int CreamSlotCount = 0,
    int SelectedSlotIndex = -1,
    IReadOnlyList<WheelSlotMatch>? Slots = null)
{
    public IReadOnlyList<WheelSlotMatch> SafeSlots => Slots ?? Array.Empty<WheelSlotMatch>();
}

public sealed record HighlightPinResult(
    HighlightPinType PinType = HighlightPinType.None,
    double Confidence = 0.0,
    FishingPixelRect Bbox = default,
    int Area1080p = 0);

public sealed record BiteResult(
    bool IsBiting = false,
    bool HasWaterHookPin = false,
    bool HasButtonYellowGlow = false,
    int HookPinArea1080p = 0,
    int ButtonGlowPx1080p = 0,
    FishingPixelRect? HookBbox = null);

public sealed record LineSegmentGeometry(
    int X1,
    int Y1,
    int X2,
    int Y2,
    double AngleDeg,
    double Length1080p,
    double CoreWidth1080p,
    double NormalThickness1080p,
    double ContinuityRatio);

public sealed record TensionResult(
    TensionLevel Level = TensionLevel.None,
    int RedLinePx1080p = 0,
    int YellowLinePx1080p = 0,
    int WhiteLinePx1080p = 0,
    bool IsReelIconPresent = false,
    FishingPixelRect? LockedRoi = null,
    LineSegmentGeometry? PrimaryLine = null);

public sealed record FishingControlOptions
{
    public FishingReelMode ReelMode { get; init; } = FishingReelMode.Normal;
    public int StartupHoldMs { get; init; } = 1200;
    public int PulseReleaseMs { get; init; } = 80;
    public int PulseTapMs { get; init; } = 50;
    public int ExitRedConfirmFrames { get; init; } = 2;
    public int RedHoldGraceMs { get; init; } = 150;
    public int ReelingTimeoutMs { get; init; } = 45000;
    public int SettlingTimeoutMs { get; init; } = 2500;
    public bool AutoEquipRodEnabled { get; init; } = false;
    public bool AutoHookOnBiteEnabled { get; init; } = true;
    public bool EnableLineRegionLock { get; init; } = true;
}

public abstract record FishingActionCommand;
public sealed record FishingMouseButtonCommand(bool Pressed, bool ReelOnly = false) : FishingActionCommand;
public sealed record FishingMouseClickCommand(int HoldMs = 45) : FishingActionCommand;
public sealed record FishingMouseMoveNormalizedCommand(double NormX, double NormY) : FishingActionCommand;
public sealed record FishingKeyTapCommand(string KeyName, int HoldMs = 45) : FishingActionCommand;
public sealed record FishingSetIntervalCommand(int IntervalMs) : FishingActionCommand;

public sealed record FishingFrameObservation(
    long TimestampMs,
    int FrameWidth,
    int FrameHeight,
    CurrentToolResult CurrentTool,
    ToolWheelResult ToolWheel,
    BiteResult Bite,
    TensionResult Tension,
    ShadowResult? Shadow = null)
{
    public ShadowResult SafeShadow => Shadow ?? new ShadowResult();
}
