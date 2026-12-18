using System;
using System.Collections.Generic;
using BetterPetitPlanet.Core.Beta;

namespace BetterPetitPlanet.GameTask.Common.Yolo;

public enum YoloModelKind
{
    Fishing = 0,
    Tree = 1,
    UiState = 2,
    Flower = 3,
    General = 4
}

public sealed record YoloClassMeta(
    int ClassId,
    string Key,
    string DisplayName,
    string ColorHex,
    bool IsDashed = false);

public sealed record YoloDetection(
    YoloModelKind ModelKind,
    int ClassId,
    string Key,
    string DisplayName,
    float Confidence,
    float X1,
    float Y1,
    float X2,
    float Y2,
    double NormX,
    double NormY,
    double NormW,
    double NormH,
    string ColorHex,
    bool IsDashed = false)
{
    public VisionOverlayBox ToOverlayBox(string idPrefix, int index)
    {
        return new VisionOverlayBox(
            $"{idPrefix}-{ClassId}-{index}",
            $"{DisplayName} {Confidence:P0}",
            Math.Clamp(NormX, 0.0, 0.995),
            Math.Clamp(NormY, 0.0, 0.995),
            Math.Clamp(NormW, 0.005, 1.0 - Math.Clamp(NormX, 0.0, 0.995)),
            Math.Clamp(NormH, 0.005, 1.0 - Math.Clamp(NormY, 0.0, 0.995)),
            ColorHex,
            IsDashed);
    }
}

public sealed record YoloModelSpec(
    YoloModelKind Kind,
    string Id,
    string FileName,
    string LabModuleId,
    string Title,
    string Description,
    int InputSize,
    float DefaultConfThreshold,
    float NmsIouThreshold,
    IReadOnlyList<YoloClassMeta> Classes);

public static class YoloModelCatalog
{
    public static readonly YoloModelSpec Fishing = new(
        YoloModelKind.Fishing,
        "fishing_v2",
        "fishing_v2.onnx",
        "yolo_fishing",
        "YOLO · 钓鱼感知 (fishing_v2)",
        "960px · 6类：单鱼影 / 五条鱼群 / 金色鱼影 / 浮漂 / 实虚落点圈（全时段 mAP50 93.5%）",
        960,
        0.40f,
        0.45f,
        [
            new(0, "single_shadow", "单鱼影", "#34D399", IsDashed: true),
            new(1, "five_school", "五条鱼群", "#38BDF8"),
            new(2, "golden_shadow", "金色鱼影", "#FFB900"),
            new(3, "bobber", "浮漂", "#A78BFA"),
            new(4, "aim_ring_solid", "实线落点圈", "#22C55E"),
            new(5, "aim_ring_dashed", "虚线落点圈", "#F97316", IsDashed: true)
        ]);

    public static readonly YoloModelSpec Tree = new(
        YoloModelKind.Tree,
        "tree_v2",
        "tree_v2.onnx",
        "yolo_tree",
        "YOLO · 树木/竹子/仙人掌 (tree_v2)",
        "640px · 4类：成熟大树 / 二级中树 / 竹子 / 仙人掌（mAP50 93.3% · mAP50-95 76.5%）",
        640,
        0.45f,
        0.45f,
        [
            new(0, "tree_mature", "成熟大树", "#22C55E"),
            new(1, "tree_medium", "二级中树", "#F59E0B", IsDashed: true),
            new(2, "bamboo", "竹子", "#10B981"),
            new(3, "cactus", "仙人掌", "#84CC16")
        ]);

    public static readonly YoloModelSpec UiState = new(
        YoloModelKind.UiState,
        "ui_state_v1",
        "ui_state_v1.onnx",
        "yolo_ui_state",
        "YOLO · 界面状态 (ui_state_v1)",
        "640px · 6类：商店 / 大地图 / 工具轮盘 / 食物袋 / 背包 / 弹窗（mAP50 89.7%）",
        640,
        0.45f,
        0.45f,
        [
            new(0, "ui_shop", "商店界面", "#F59E0B"),
            new(1, "ui_map", "大地图", "#38BDF8"),
            new(2, "ui_tool_wheel", "工具轮盘", "#A78BFA"),
            new(3, "ui_food_bag", "食物袋", "#FB923C"),
            new(4, "ui_backpack", "背包界面", "#2DD4BF"),
            new(5, "ui_dialog_popup", "对话/弹窗", "#F43F5E")
        ]);

    public static readonly YoloModelSpec Flower = new(
        YoloModelKind.Flower,
        "flower_v2",
        "flower_v2.onnx",
        "yolo_flower",
        "YOLO · 花卉与农作物 (flower_v2)",
        "960px · 4类：花苗 / 花苞 / 盛开花卉 / 农作物，全时段花田识别（mAP50 80.7%）",
        960,
        0.35f,
        0.45f,
        [
            new(0, "flower_seedling", "花苗", "#94A3B8", IsDashed: true),
            new(1, "flower_bud", "花苞", "#FBBF24", IsDashed: true),
            new(2, "flower_bloom", "盛开花卉", "#EC4899"),
            new(3, "crop", "农作物", "#84CC16")
        ]);

    public static readonly YoloModelSpec General = new(
        YoloModelKind.General,
        "general_v1",
        "general_v1.onnx",
        "yolo_general",
        "YOLO · 通用野外资源 (general_v1)",
        "640px · 3类：赶海生物 / 昆虫 / 矿石（mAP50 59.2% · v1 雏形）",
        640,
        0.35f,
        0.45f,
        [
            new(0, "coastal_creature", "赶海生物", "#06B6D4"),
            new(1, "insect", "昆虫", "#EAB308"),
            new(2, "ore_node", "矿石", "#F97316")
        ]);

    public static readonly IReadOnlyList<YoloModelSpec> All =
    [
        Fishing,
        Tree,
        UiState,
        Flower,
        General
    ];

    public static YoloModelSpec Get(YoloModelKind kind) => kind switch
    {
        YoloModelKind.Fishing => Fishing,
        YoloModelKind.Tree => Tree,
        YoloModelKind.UiState => UiState,
        YoloModelKind.Flower => Flower,
        YoloModelKind.General => General,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };
}
