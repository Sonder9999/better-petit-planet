using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.Common;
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
    RedPush,
    YellowPreempt,
    PulseRelease,
    PulseTap
}

public enum FishingReelAlgorithm
{
    /// <summary>1. 黄线预泄压·运动门控（默认推荐）：第1轮红线门控，第2轮起持续黄线停滞提前预泄压。</summary>
    YellowPreempt = 0,
    /// <summary>2. 严控速度门控·高频泄压：仅在鱼持续靠近时红线前冲(<=180ms)，丢线或帧间隔过大立即松手。</summary>
    StrictMotionGate = 1,
    /// <summary>3. 光流运动门控·强拉快收：鱼拉近时允许红线强拉至300ms，停滞>=80ms切高频点按。</summary>
    OpticalFlowGate = 2,
    /// <summary>4. 红线固定宽限·单帧复按：固定150ms红线强冲宽限，首帧回白立即恢复长按。</summary>
    RedGraceFast = 3,
    /// <summary>5. 轮次自适应控线：第1轮红线窗口60~240ms，第2轮起自动收紧至25~80ms。</summary>
    AdaptiveRound = 4,
    /// <summary>6. 长宽限黄线复按：220ms红线强冲宽限，回白1帧或连续2帧黄线即提前恢复长按。</summary>
    LongGraceYellowResume = 5
}

public enum FishingAssistStage
{
    Idle = 0,
    EquippingRod,
    Aiming,
    Cancelling,
    Casting,
    WaitingBite,
    Hooking,
    Reeling,
    Settling,
    Retracting
}

public enum FishingPatrolMode
{
    FixedSpot = 0,
    CoastlinePatrol = 1,
    WhiteLinePatrol = 2
}

public enum FishingPatrolDirection
{
    Auto = 0,
    Left = 1,
    Right = 2
}

public enum PatrolMoveAction
{
    Stop = 0,
    MoveForward,
    TurnLeft,
    TurnRight,
    SidestepInland,
    TurnAround180,
    SearchSpin,
    SafeStopTimeout
}

public enum FishingCatchRarity
{
    Normal = 0,
    Purple,
    Gold,
    Radiant
}

public sealed record FishingCatchStats(
    int Total = 0,
    int Normal = 0,
    int Purple = 0,
    int Gold = 0,
    int Radiant = 0,
    int SkippedBubbles = 0);

public interface IAutoFishingPatrolService
{
    FishingPatrolMode PatrolMode { get; set; }
    FishingPatrolDirection PatrolDirection { get; set; }
    string PatrolStatusText { get; }
    string CatchStatsSummaryText { get; }
    FishingCatchStats CatchStats { get; }
}

public sealed record CurrentToolResult(
    FishingToolType Tool = FishingToolType.Unknown,
    double Confidence = 0.0,
    bool TabVisible = false,
    string MatchedTemplate = "",
    bool HasFishingActionUi = false);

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
    LineSegmentGeometry? PrimaryLine = null,
    double FishVel1080PerSec = 0.0,
    bool IsFishStalled = false,
    bool HasLineEvidence = false);

public sealed record FishingControlOptions
{
    public FishingReelAlgorithm Algorithm { get; init; } = FishingReelAlgorithm.YellowPreempt;
    public int StartupHoldMs { get; init; } = 350;
    public int PulseReleaseMs { get; init; } = 50;
    public int PulseTapMs { get; init; } = 72;
    public int ExitRedConfirmFrames { get; init; } = 2;
    public int RedHoldGraceMs { get; init; } = 150;
    public int ReelingTimeoutMs { get; init; } = 45000;
    public int SettlingTimeoutMs { get; init; } = 2500;
    public bool AutoEquipRodEnabled { get; init; } = false;
    public bool AutoCastEnabled { get; init; } = false;
    public bool RequireShadowBeforeCast { get; init; } = true;
    public int ShadowConfirmFrames { get; init; } = 2;
    public double MinCastNormY { get; init; } = 0.24;
    public double MaxCastNormY { get; init; } = 0.72;
    public double MaxCastDistFromPlayer { get; init; } = 0.56;
    public bool AutoAimYawEnabled { get; init; } = true;
    public int SolidLockConfirmMs { get; init; } = 45;
    public int SolidOcclusionGraceMs { get; init; } = 80;
    public int OutOfRangeTimeoutMs { get; init; } = 2200;
    public int AimingTimeoutMs { get; init; } = 4500;
    public int AimEntryRejectMs { get; init; } = 750;
    public int CancelDragTimeoutMs { get; init; } = 900;
    public int ManualMoveSettleMs { get; init; } = 450;
    public int ManualMouseSettleMs { get; init; } = 300;
    public int CastFlightGraceMs { get; init; } = 350;
    public int WaitBiteTimeoutMs { get; init; } = 18000;
    public int CastCooldownMs { get; init; } = 700;
    public int UnreachableCooldownMs { get; init; } = 30000;
    public double UnreachableRadiusNorm { get; init; } = 0.09;
    public bool AutoHookOnBiteEnabled { get; init; } = true;
    public bool EnableLineRegionLock { get; init; } = true;

    // Time-based target sighting window (low-FPS robust)
    public bool UseTimeBasedSighting { get; init; } = false;
    public int SightingWindowMs { get; init; } = 1000;
    public int SightingMinSpanMs { get; init; } = 400;
    public int SightingMinHitSamples { get; init; } = 2;
    public double SightingMinHitRate { get; init; } = 0.50;
    public double SightingMaxSpread1080p { get; init; } = 150.0;
    public int PatrolPauseWindowMs { get; init; } = 500;

    // Drag-float brief shadow loss grace & 1.5x arrival fallback
    public int DragShadowLossGraceMs { get; init; } = 1500;
    public double ArrivalDistanceThresholdNorm { get; init; } = 0.045;

    // Patrol mode configuration (foreground-only)
    public FishingPatrolMode PatrolMode { get; init; } = FishingPatrolMode.FixedSpot;
    public FishingPatrolDirection PatrolDirection { get; init; } = FishingPatrolDirection.Auto;
}

public abstract record FishingActionCommand;
public sealed record FishingMouseButtonCommand(bool Pressed, bool ReelOnly = false) : FishingActionCommand;
public sealed record FishingMouseClickCommand(int HoldMs = 45) : FishingActionCommand;
public sealed record FishingMouseMoveNormalizedCommand(double NormX, double NormY) : FishingActionCommand;
public sealed record FishingMouseMoveRelativeCommand(int Dx, int Dy) : FishingActionCommand;
public sealed record FishingKeyTapCommand(string KeyName, int HoldMs = 45) : FishingActionCommand;
public sealed record FishingKeyHoldCommand(string KeyName, bool Pressed) : FishingActionCommand;
public sealed record FishingSetIntervalCommand(int IntervalMs) : FishingActionCommand;

public sealed record FishingFrameObservation(
    long TimestampMs,
    int FrameWidth,
    int FrameHeight,
    CurrentToolResult CurrentTool,
    ToolWheelResult ToolWheel,
    BiteResult Bite,
    TensionResult Tension,
    ShadowResult? Shadow = null,
    AimRingResult AimRing = default,
    bool IsManualInputBusy = false,
    bool IsManualMoveHeld = false)
{
    public ShadowResult SafeShadow => Shadow ?? new ShadowResult();
}
