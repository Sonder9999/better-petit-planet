using System;
using System.Collections.Generic;
using System.Threading;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoCooking;

/// <summary>
/// Detected outer-ring rarity/quality tier of an ingredient slot.
/// Ordered from lowest to highest; Unknown is fail-closed.
/// </summary>
public enum IngredientQuality
{
    Unknown = 0,
    Normal = 1,
    Blue = 2,
    Purple = 3,
    Gold = 4
}

/// <summary>
/// Maximum ingredient quality permitted during safe auto-cooking.
/// Default is Blue (normal + blue only; fail-closed against purple/gold).
/// </summary>
public enum MaxAllowedQuality
{
    Blue = IngredientQuality.Blue,
    Purple = IngredientQuality.Purple,
    Gold = IngredientQuality.Gold
}

public enum HighQualityPromptDecision
{
    None,
    CancelAndStop,
    ConfirmAndContinue
}

public enum AutoCookingStopReason
{
    None,
    CompletedMaxRounds,
    Cancelled,
    GameNotForeground,
    CaptureUnavailable,
    NoIngredientSlotsDetected,
    UnrecognizedIngredientSlot,
    UnstableSlotFrames,
    IngredientQualityExceeded,
    HighQualityPopupBlocked,
    HighQualityPopupCancelFailed,
    StartButtonClickFailed
}

public sealed record AutoCookingOptions
{
    public MaxAllowedQuality MaxAllowedQuality { get; init; } = MaxAllowedQuality.Blue;

    /// <summary>0 means unlimited rounds until a safety stop condition or cancellation triggers.</summary>
    public int MaxRounds { get; init; }

    public int TwoFrameIntervalMs { get; init; } = 140;
    public int PopupPollTimeoutMs { get; init; } = 900;
    public int PopupPollIntervalMs { get; init; } = 120;
    public int PostRoundSettleMs { get; init; } = 350;
    public int SkipAnimationMaxClicks { get; init; } = 6;
    public int SkipAnimationClickIntervalMs { get; init; } = 220;
}

public sealed record SlotQualityReading(
    int SlotIndex,
    Rect PixelBounds,
    IngredientQuality Quality,
    double DominantRatio,
    double MeanHue,
    double MeanSaturation,
    double MeanValue);

public sealed record CookingSlotsInspectionResult(
    bool IsSafeToCook,
    AutoCookingStopReason StopReason,
    string Reason,
    IReadOnlyList<SlotQualityReading> Slots);

public sealed record HighQualityPromptDetection(
    bool IsDetected,
    Point2d CancelButtonNorm,
    Point2d ConfirmButtonNorm,
    string MatchedText,
    bool DetectedByStructure);

public sealed record AutoCookingStats
{
    public int CompletedRounds { get; init; }
    public int HighQualityPopupsConfirmed { get; init; }
    public int HighQualityPopupsBlocked { get; init; }
    public AutoCookingStopReason StopReason { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
}

/// <summary>
/// Frame capture and UI interaction abstraction for AutoCookingService.
/// Keeps underlying capture/input signatures untouched and enables deterministic unit tests.
/// </summary>
public interface IAutoCookingActuator
{
    bool IsGameForeground();
    bool IsEmergencyStopPressed();
    Mat? CaptureFrame();
    string RecognizeText(Mat roi);
    bool ClickNormalized(double normX, double normY, int holdMs = 35);
    void Sleep(int milliseconds, CancellationToken ct);
}
