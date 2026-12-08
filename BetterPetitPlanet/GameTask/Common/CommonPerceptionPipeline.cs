using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.AutoFishing;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

[Flags]
public enum CommonPerceptionMask
{
    None = 0,
    CurrentTool = 1 << 0,
    ToolWheel = 1 << 1,
    HighlightPin = 1 << 2,
    Stamina = 1 << 3,
    Sprint = 1 << 4,
    Jump = 1 << 5,
    Scene = 1 << 6,
    Multiplayer = 1 << 7,
    CollectiblePopup = 1 << 8,
    FishingAimRing = 1 << 9,
    All = CurrentTool | ToolWheel | HighlightPin | Stamina | Sprint | Jump | Scene | Multiplayer | CollectiblePopup | FishingAimRing
}

public sealed record CommonPerceptionFrame(
    int Width,
    int Height,
    CurrentToolResult Tool,
    ToolWheelResult ToolWheel,
    HighlightPinResult HighlightPin,
    StaminaWarningResult Stamina,
    SprintResult Sprint,
    JumpPromptResult Jump,
    SceneStateResult Scene,
    MultiplayerResult Multiplayer,
    CollectiblePopupResult CollectiblePopup = default,
    AimRingResult AimRing = default);

/// <summary>
/// Unified perception pipeline combining all base L1 detectors (Tool, ToolWheel, HighlightPin,
/// Stamina/Food, Sprint, Jump, Scene/Dialog, Multiplayer) with zero per-frame disk I/O.
/// </summary>
public sealed class CommonPerceptionPipeline : IDisposable
{
    private readonly FishingTemplateBank _templates;
    public CurrentToolDetector ToolDetector { get; }
    public ToolWheelDetector WheelDetector { get; }
    public HighlightPinDetector PinDetector { get; }

    public CommonPerceptionPipeline(string? templatesDir = null)
    {
        _templates = FishingTemplateBank.LoadFromDirectory(templatesDir);
        ToolDetector = new CurrentToolDetector(_templates);
        WheelDetector = new ToolWheelDetector(_templates);
        PinDetector = new HighlightPinDetector(_templates);
    }

    public CommonPerceptionFrame Detect(Mat bgr, CommonPerceptionMask mask = CommonPerceptionMask.All)
    {
        if (bgr is null || bgr.Empty())
            return new CommonPerceptionFrame(0, 0, new CurrentToolResult(), new ToolWheelResult(), new HighlightPinResult(), default, default, default, default, default);

        var tool = mask.HasFlag(CommonPerceptionMask.CurrentTool)
            ? ToolDetector.Detect(bgr)
            : new CurrentToolResult();

        // Scene detection needs wheel open state; matchSlots only when ToolWheel is explicitly enabled.
        bool needWheel = mask.HasFlag(CommonPerceptionMask.ToolWheel) || mask.HasFlag(CommonPerceptionMask.Scene);
        var wheel = needWheel
            ? WheelDetector.Detect(bgr, matchSlots: mask.HasFlag(CommonPerceptionMask.ToolWheel))
            : new ToolWheelResult();

        var scene = mask.HasFlag(CommonPerceptionMask.Scene)
            ? SceneStateDetector.Detect(bgr, wheel)
            : default;

        var pin = mask.HasFlag(CommonPerceptionMask.HighlightPin)
            ? PinDetector.Detect(bgr)
            : new HighlightPinResult();

        var stamina = mask.HasFlag(CommonPerceptionMask.Stamina)
            ? StaminaWarningDetector.Detect(bgr)
            : default;

        var sprint = mask.HasFlag(CommonPerceptionMask.Sprint)
            ? SprintDetector.Detect(bgr)
            : default;

        var jump = mask.HasFlag(CommonPerceptionMask.Jump)
            ? JumpPromptDetector.Detect(bgr)
            : default;

        var mp = mask.HasFlag(CommonPerceptionMask.Multiplayer)
            ? MultiplayerDetector.Detect(bgr)
            : default;

        var collectible = mask.HasFlag(CommonPerceptionMask.CollectiblePopup)
            ? CollectiblePopupDetector.Detect(bgr)
            : default;

        var aimRing = mask.HasFlag(CommonPerceptionMask.FishingAimRing)
            ? FishingAimRingDetector.Detect(bgr)
            : default;

        return new CommonPerceptionFrame(bgr.Width, bgr.Height, tool, wheel, pin, stamina, sprint, jump, scene, mp, collectible, aimRing);
    }

    public static List<VisionOverlayBox> BuildOverlayBoxes(
        CommonPerceptionFrame f,
        CommonPerceptionMask mask,
        bool showIdleRois = true,
        string? lastCollectibleName = null)
    {
        var boxes = new List<VisionOverlayBox>();
        if (f.Width <= 0 || f.Height <= 0)
            return boxes;

        if (mask.HasFlag(CommonPerceptionMask.CurrentTool))
        {
            var r = CurrentToolDetector.IconSearchRoi;
            bool known = f.Tool.TabVisible && f.Tool.Tool != FishingToolType.Unknown;
            boxes.Add(ToBox("tool",
                known ? $"Tool: {FormatToolShort(f.Tool.Tool)} ({f.Tool.Confidence:P0})" : (f.Tool.TabVisible ? "Tool: Unknown" : "Tool: Tab Hidden"),
                r,
                known ? "#22C55E" : "#94A3B8",
                isDashed: !known));
        }

        if (mask.HasFlag(CommonPerceptionMask.ToolWheel) && f.ToolWheel.IsOpen && f.ToolWheel.SafeSlots.Count > 0)
        {
            foreach (var slot in f.ToolWheel.SafeSlots)
            {
                if (slot.Tool == FishingToolType.Unknown) continue;
                bool sel = slot.SlotIndex == f.ToolWheel.SelectedSlotIndex;
                double nx = slot.NormCenter?.X ?? (slot.Center.X / (double)f.Width);
                double ny = slot.NormCenter?.Y ?? (slot.Center.Y / (double)f.Height);
                boxes.Add(new VisionOverlayBox(
                    $"wheel_{slot.SlotIndex}",
                    $"#{slot.SlotIndex} {FormatToolShort(slot.Tool)} {slot.Confidence:P0}",
                    Math.Clamp(nx - 0.025, 0, 0.95),
                    Math.Clamp(ny - 0.04, 0, 0.92),
                    0.05,
                    0.08,
                    sel ? "#FACC15" : "#38BDF8",
                    !sel));
            }
        }

        if (mask.HasFlag(CommonPerceptionMask.HighlightPin))
        {
            if (f.HighlightPin.PinType != HighlightPinType.None && f.HighlightPin.Bbox.Width > 0)
            {
                var bb = f.HighlightPin.Bbox;
                string color = f.HighlightPin.PinType switch
                {
                    HighlightPinType.Bug => "#FACC15",
                    HighlightPinType.BeachCreature => "#F59E0B",
                    HighlightPinType.FishHook => "#22D3EE",
                    _ => "#E2E8F0"
                };
                boxes.Add(new VisionOverlayBox(
                    "highlight_pin",
                    $"Pin: {FormatPinShort(f.HighlightPin.PinType)} ({f.HighlightPin.Confidence:P0})",
                    bb.X / (double)f.Width,
                    bb.Y / (double)f.Height,
                    bb.Width / (double)f.Width,
                    bb.Height / (double)f.Height,
                    color,
                    IsDashed: false));
            }
            else if (showIdleRois)
            {
                boxes.Add(ToBox("highlight_pin_roi", "HighlightPin Search ROI", HighlightPinDetector.WorldPinRoi, "#64748B", isDashed: true));
            }
        }

        if (mask.HasFlag(CommonPerceptionMask.Stamina))
        {
            bool zero = f.Stamina.IsPouchEmptyIcon;
            if (zero || showIdleRois)
            {
                boxes.Add(ToBox("stamina_zero",
                    zero ? $"Stamina: 0! ({f.Stamina.RedZeroPixels1080p}px)" : $"Stamina OK ({f.Stamina.RedZeroPixels1080p}px)",
                    StaminaWarningDetector.StaminaZeroTextRoi,
                    zero ? "#EF4444" : "#64748B",
                    isDashed: !zero));
            }

            if (f.Stamina.HasTopDarkToast || f.Stamina.IsNoFoodToast)
            {
                boxes.Add(ToBox("stamina_toast",
                    f.Stamina.IsNoFoodToast ? $"NO FOOD ({f.Stamina.NoFoodMatchScore:P0})" : $"Toast ({f.Stamina.ToastDarkRatio:P0})",
                    StaminaWarningDetector.TopToastRoi,
                    f.Stamina.IsNoFoodToast ? "#EF4444" : "#F59E0B",
                    isDashed: false));
            }
        }

        if (mask.HasFlag(CommonPerceptionMask.Sprint))
        {
            bool sprinting = f.Sprint.IsSprintHighlighted;
            if (sprinting || showIdleRois)
            {
                boxes.Add(ToBox("sprint",
                    sprinting ? $"Sprint: ON ({f.Sprint.YellowHaloPixels1080p}px)" : $"Walk ({f.Sprint.YellowHaloPixels1080p}px)",
                    SprintDetector.SprintRoi,
                    sprinting ? "#FB923C" : "#64748B",
                    isDashed: !sprinting));
            }
        }

        if (mask.HasFlag(CommonPerceptionMask.Jump))
        {
            bool canJump = f.Jump.CanJump;
            if (canJump || showIdleRois)
            {
                boxes.Add(ToBox("jump",
                    canJump ? $"Jump: SPACE ({f.Jump.YellowPixels1080p}px)" : "Jump: --",
                    JumpPromptDetector.JumpRoi,
                    canJump ? "#A855F7" : "#64748B",
                    isDashed: !canJump));
            }
        }

        if (mask.HasFlag(CommonPerceptionMask.Scene))
        {
            if (f.Scene.State == GameSceneState.DialogueOrNewSpecies)
            {
                boxes.Add(ToBox("scene_dialog", $"Dialog/Popup ({f.Scene.DialogueBoxRatio:P0})", SceneStateDetector.DialogueRoi, "#14B8A6", isDashed: false));
            }
            else if (showIdleRois)
            {
                boxes.Add(ToBox("scene_hud", $"Scene: {FormatSceneShort(f.Scene.State)}", SceneStateDetector.TopLeftHudRoi,
                    f.Scene.State == GameSceneState.WorldPlayable ? "#14B8A6" : "#F59E0B", isDashed: true));
            }
        }

        if (mask.HasFlag(CommonPerceptionMask.Multiplayer) && f.Multiplayer.IsMultiplayerActive)
        {
            boxes.Add(ToBox("multiplayer", $"Multiplayer ({f.Multiplayer.DarkBannerRatio:P0})", MultiplayerDetector.MultiplayerBannerRoi, "#EC4899", isDashed: false));
        }

        if (mask.HasFlag(CommonPerceptionMask.CollectiblePopup))
        {
            var activeSlots = f.CollectiblePopup.Slots?
                .Where(s => s.HasPopup && s.TextRect.Width > 0)
                .ToList();

            if (activeSlots is { Count: > 0 })
            {
                foreach (var slot in activeSlots)
                {
                    var tr = slot.TextRect;
                    string slotTag = activeSlots.Count > 1 ? $" #{slot.SlotIndex + 1}" : string.Empty;
                    string label = string.IsNullOrWhiteSpace(lastCollectibleName)
                        ? $"Collectible{slotTag} ({slot.BrightTextPixels1080p}px)"
                        : $"Collectible{slotTag}: {lastCollectibleName}";
                    boxes.Add(new VisionOverlayBox(
                        $"collectible_text_{slot.SlotIndex}",
                        label,
                        tr.X / (double)f.Width,
                        tr.Y / (double)f.Height,
                        tr.Width / (double)f.Width,
                        tr.Height / (double)f.Height,
                        "#C084FC",
                        IsDashed: false));
                }
            }
            else if (f.CollectiblePopup.HasPopup && f.CollectiblePopup.TextRect.Width > 0)
            {
                var tr = f.CollectiblePopup.TextRect;
                string label = string.IsNullOrWhiteSpace(lastCollectibleName)
                    ? $"Collectible Popup ({f.CollectiblePopup.BrightTextPixels1080p}px)"
                    : $"Collectible: {lastCollectibleName}";
                boxes.Add(new VisionOverlayBox(
                    "collectible_text",
                    label,
                    tr.X / (double)f.Width,
                    tr.Y / (double)f.Height,
                    tr.Width / (double)f.Width,
                    tr.Height / (double)f.Height,
                    "#C084FC",
                    IsDashed: false));
            }
            else if (showIdleRois)
            {
                string idleLabel = string.IsNullOrWhiteSpace(lastCollectibleName)
                    ? "Collectible OCR ROI (2行)"
                    : $"Last OCR: {lastCollectibleName}";
                boxes.Add(ToBox("collectible_roi", idleLabel, CollectiblePopupDetector.PopupRoi, "#64748B", isDashed: true));
            }
        }

        if (mask.HasFlag(CommonPerceptionMask.FishingAimRing))
        {
            if (f.AimRing.State != AimRingState.None && f.AimRing.RingBox.Width > 0)
            {
                var rb = f.AimRing.RingBox;
                bool solid = f.AimRing.State == AimRingState.SolidLocked;
                string label = solid
                    ? $"AimRing: 实线锁定 ({f.AimRing.NormalizedCenter.X:F2},{f.AimRing.NormalizedCenter.Y:F2})"
                    : $"AimRing: 虚线超距 ({f.AimRing.NormalizedCenter.X:F2},{f.AimRing.NormalizedCenter.Y:F2})";
                boxes.Add(new VisionOverlayBox(
                    "fishing_aim_ring",
                    label,
                    rb.X / (double)f.Width,
                    rb.Y / (double)f.Height,
                    rb.Width / (double)f.Width,
                    rb.Height / (double)f.Height,
                    solid ? "#10B981" : "#F59E0B",
                    IsDashed: !solid));
            }
            else if (showIdleRois)
            {
                boxes.Add(ToBox("fishing_aim_roi", "Fishing AimRing ROI", FishingAimRingDetector.WaterAimRoi, "#64748B", isDashed: true));
            }
        }

        return boxes;
    }

    private static VisionOverlayBox ToBox(string id, string label, FishingNormalizedRect r, string color, bool isDashed) =>
        new(id, label, r.X1, r.Y1, r.X2 - r.X1, r.Y2 - r.Y1, color, isDashed);

    public static string FormatToolShort(FishingToolType tool) => tool switch
    {
        FishingToolType.FishingRod => "鱼竿",
        FishingToolType.BugNet => "捕虫网",
        FishingToolType.BeachClamp => "赶海夹",
        FishingToolType.Axe => "斧头",
        FishingToolType.Pickaxe => "镐子",
        FishingToolType.Shovel => "铲子",
        FishingToolType.WateringCan => "水壶",
        FishingToolType.Hands => "空手",
        FishingToolType.Empty => "空槽",
        _ => "未知"
    };

    public static string FormatPinShort(HighlightPinType pin) => pin switch
    {
        HighlightPinType.Bug => "昆虫",
        HighlightPinType.BeachCreature => "赶海生物",
        HighlightPinType.FishHook => "鱼钩",
        HighlightPinType.Unknown => "未知高亮标",
        _ => "无"
    };

    public static string FormatSceneShort(GameSceneState state) => state switch
    {
        GameSceneState.WorldPlayable => "世界态",
        GameSceneState.ToolWheelOpen => "工具轮盘",
        GameSceneState.DialogueOrNewSpecies => "对话/新品种弹窗",
        GameSceneState.MenuOrConfig => "菜单界面",
        _ => "未知"
    };

    public void Dispose()
    {
        WheelDetector.Dispose();
        _templates.Dispose();
    }
}
