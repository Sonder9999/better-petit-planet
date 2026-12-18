using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.Core.Beta;

public abstract class BetaModuleStubBase : IBetaModuleService
{
    public BetaModuleDescriptor Descriptor { get; }
    public bool IsRunning { get; protected set; }
    public string StatusText { get; protected set; } = "Beta 预留接口 · 等待接入后端实现";

    public event EventHandler? StateChanged;

    protected BetaModuleStubBase(BetaModuleDescriptor descriptor)
    {
        Descriptor = descriptor;
    }

    public virtual Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        IsRunning = true;
        StatusText = $"[{Descriptor.DisplayName}] 预览模式运行中（未接入真实后端 {Descriptor.SourceProjectHint}）";
        NotifyStateChanged();
        return Task.FromResult(StatusText);
    }

    public virtual Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        IsRunning = false;
        StatusText = $"[{Descriptor.DisplayName}] 已停止（Beta 预留接口就绪）";
        NotifyStateChanged();
        return Task.FromResult(StatusText);
    }

    protected void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class StubModelingPreviewService : BetaModuleStubBase, IModelingPreviewService
{
    public StubModelingPreviewService() : base(new BetaModuleDescriptor(
        "modeling-preview", "地形建模与 2.5D/3D 预览", "Beta · 玩法与地图", "Beta · PetitMaker v3", "map_scanner/reconstruct", false))
    { }

    public string ActiveViewMode { get; set; } = "2.5D 高程预览";
    public bool ShowElevationLayers { get; set; } = true;
    public bool ShowCoastlineBoundary { get; set; } = true;
    public bool ShowObstaclesAndPier { get; set; } = true;
    public bool ShowIslandPois { get; set; } = true;
    public string TargetIslandTemplate { get; set; } = "PetitMaker v3";

    public Task<string> RebuildTerrainModelAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发 Poisson 悬崖高程重建接口（IModelingPreviewService.RebuildTerrainModelAsync 预留）");

    public Task<string> OpenLocalPetitMakerAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发本地 PetitMaker (http://localhost:5173) 桥接接口（预留）");

    public Task<string> ExportPetitMakerJsonAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发 PetitMaker v3 存档 JSON 导出接口（预留）");
}

public sealed class StubMinimapNavigationService : BetaModuleStubBase, IMinimapNavigationService
{
    public StubMinimapNavigationService() : base(new BetaModuleDescriptor(
        "minimap-nav", "小地图与分层寻路", "Beta · 玩法与地图", "Beta · T06 预留", "T06 Minimap + A*", false))
    { }

    public bool MinimapOverlayEnabled { get; set; }
    public bool LayeredAStarEnabled { get; set; } = true;
    public int MinimapSizePx { get; set; } = 220;
    public int MinimapOpacityPercent { get; set; } = 85;
    public int FishingSpotsCount => 12;
    public int BeachZonesCount => 4;
    public int TreesAndOresCount => 28;
    public int FarmAndFlowerTilesCount => 75;
}

public sealed class StubAutoFishingService : BetaModuleStubBase, IAutoFishingService
{
    public string IslandCacheStatus { get; private set; } = "未读取本地缓存";
    public Task ReadIslandCacheAsync(CancellationToken cancellationToken = default)
    {
        IslandCacheStatus = "预览岛屿";
        return Task.CompletedTask;
    }

    public BetterPetitPlanet.GameTask.AutoFishing.FishingPatrolMode PatrolMode { get; set; }
    public bool RequireBlueLocalNameplate { get; set; }
    public StubAutoFishingService() : base(new BetaModuleDescriptor(
        "auto-fishing", "自动钓鱼", "Beta · 日常自动化", "Beta · M1 14/14", "petit_fishing", false))
    { }

    public string FishingMode { get; set; } = "黄线预泄压·运动门控 (推荐)";
    public string TargetShadowFilter { get; set; } = "金色优先 + 全钓";
    public bool RedLineTapControlEnabled { get; set; } = false;
    public bool AutoEquipRodEnabled { get; set; } = true;
    public bool AutoCastEnabled { get; set; } = true;
    public bool AutoHookOnBiteEnabled { get; set; } = true;
    public bool EnableLineRegionLock { get; set; } = true;
    public bool EnableShadowDetection { get; set; } = true;
    public bool LandMaskStuckGuardEnabled { get; set; } = true;
    public string StateMachineStage => "状态: 张力拉扯（预览）";
    public string TensionStatusText => "安全白线 · 长按左键";
    public string DetectedToolText => "鱼竿 (预览)";
    public string ShadowStatusText => "金色鱼影 (预览)";
    public int CaughtCount => 24;
    public int GoldenShadowCount => 3;
    public double AvgFrameLatencyMs => 14.3;
    public bool ShowRoiOverlay { get; set; } = true;
    public Task Completion => Task.CompletedTask;
    public void RequestStop(long deadlineMs) { }

    public VisionPreviewSnapshot GetPreviewSnapshot() => new(
        "实时视觉识别画框预览 (自动钓鱼)",
        "LIVE · 1920×1080 · 14.3 ms/frame · 60 FPS",
        "双通道咬钩检测：水面黄色鱼钩(主) + 右下角大黄光(副)，联机自动禁用音频提竿",
        [
            new("shadow", "鱼影 #1 · 金色鱼影 96%", 0.14, 0.24, 0.28, 0.22, "#FFB900"),
            new("ring", "落点环 · 冰白实线锁定", 0.48, 0.30, 0.22, 0.20, "#38BDF8"),
            new("bite", "咬钩主通道 · 黄色鱼钩", 0.52, 0.10, 0.34, 0.15, "#F59E0B"),
            new("tension", "张力线 · 白线安全长按", 0.20, 0.68, 0.56, 0.16, "#34D399")
        ]);

    public Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发钓鱼画面快照留档接口（IAutoFishingService.CaptureSnapshotAsync 预留）");
}

public sealed class StubBeachcombingService : BetaModuleStubBase, IBeachcombingService
{
    public StubBeachcombingService() : base(new BetaModuleDescriptor(
        "beachcombing", "自动赶海", "Beta · 日常自动化", "Beta · T09 P1", "T09 Beachcombing", false))
    { }

    public bool ForceWalkApproachEnabled { get; set; } = true;
    public bool AlertExclamationStopEnabled { get; set; } = true;
    public string PatrolRoute { get; set; } = "全海滩循环巡逻";
    public string TargetFilter { get; set; } = "全部赶海生物";
    public int HarvestedCount => 16;
    public int AlertStopCount => 5;
    public int SpookedCount => 0;
    public bool ShowRoiOverlay { get; set; } = true;

    public VisionPreviewSnapshot GetPreviewSnapshot() => new(
        "实时视觉识别画框预览 (自动赶海)",
        "LIVE · 1920×1080 · 11.8 ms/frame · 潜行步行态",
        "严禁全图帧差（防海浪误报）；基于黄色水滴高亮标视觉伺服与警觉状态机",
        [
            new("marker", "高亮标 · 鳌龙虾 94%", 0.22, 0.32, 0.30, 0.24, "#FFB900"),
            new("alert", "警觉感叹号 · 急停等待!", 0.56, 0.16, 0.32, 0.18, "#F43F5E"),
            new("posture", "右下角姿态 · 步行(无光晕)", 0.58, 0.68, 0.34, 0.18, "#34D399")
        ]);

    public Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发赶海画面快照留档接口（IBeachcombingService.CaptureSnapshotAsync 预留）");

    public bool AutoSwitchClampEnabled { get; set; }
    public bool RequireBlueLocalNameplate { get; set; }
    public Task Completion => Task.CompletedTask;
    public void RequestStop(long deadlineMs) { }
}

public sealed class StubBugCatchingService : BetaModuleStubBase, IBugCatchingService
{
    public StubBugCatchingService() : base(new BetaModuleDescriptor(
        "bug-catching", "自动捉虫", "Beta · 日常自动化", "Beta · T10 预留", "T10 BugCatching", false))
    { }

    public bool AutoSwitchNetEnabled { get; set; } = true;
    public bool ForceWalkEnabled { get; set; } = true;
    public string BugTimingProfile { get; set; } = "树干 + 地面 + 飞虫";
    public int CaughtCount => 11;
    public int NewSpeciesCount => 2;
    public bool ShowRoiOverlay { get; set; } = true;
    public Task Completion => Task.CompletedTask;
    public void RequestStop(long deadlineMs) { }

    public VisionPreviewSnapshot GetPreviewSnapshot() => new(
        "实时视觉识别画框预览 (捉虫 · 昆虫高亮标)",
        "LIVE · 1920×1080 · 10.4 ms/frame · 捕虫网已装备",
        "注：当前暂以「捉虫」命名占位，后续按实际玩法描述统一调整文案",
        [
            new("bug", "昆虫高亮标 · 树干 93%", 0.18, 0.22, 0.32, 0.24, "#FFB900"),
            new("ocr", "收集物 OCR 监控区", 0.56, 0.38, 0.34, 0.18, "#38BDF8"),
            new("tool", "当前工具: 捕虫网", 0.60, 0.70, 0.30, 0.16, "#34D399")
        ]);

    public Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发捉虫画面快照留档接口（IBugCatchingService.CaptureSnapshotAsync 预留）");

    public Task<string> TriggerSemiAutoSwingAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发半自动快挥网模式接口（IBugCatchingService.TriggerSemiAutoSwingAsync 预留）");
}

public sealed class StubTreeFlowerFarmService : BetaModuleStubBase, ITreeFlowerFarmService
{
    public StubTreeFlowerFarmService() : base(new BetaModuleDescriptor(
        "tree-flower-farm", "砍树 / 花田 / 农田", "Beta · 日常自动化", "Beta · T11-T13", "petit_tree_flower", false))
    { }

    public string ActiveSubMode { get; set; } = "砍树 / 摇果";
    public string TreeBehavior { get; set; } = "摇果 + 砍树";
    public bool EightNeighborPickupEnabled { get; set; } = true;
    public bool DedupAndEscUnstuckEnabled { get; set; } = true;
    public bool FlowerBatchWateringEnabled { get; set; } = true;
    public bool CropHarvestWhitelistEnabled { get; set; } = true;
    public bool ShowRoiOverlay { get; set; } = true;
    public string ActiveModelBadge => "Stub";
    public string DetectionSummaryText => "待机";
    public Task Completion => Task.CompletedTask;
    public void RequestStop(long deadlineMs) { }

    public VisionPreviewSnapshot GetPreviewSnapshot() => new(
        $"实时视觉识别画框预览 ({ActiveSubMode})",
        "LIVE · 1920×1080 · 12.1 ms/frame · 斧头已装备",
        "与小地图树木/果树/花田数据库实时联动，避免重复寻路",
        [
            new("tree", "果树 #08 · 未摇果 (可采集)", 0.14, 0.18, 0.34, 0.30, "#34D399"),
            new("drop", "掉落物 · F 拾取", 0.54, 0.44, 0.30, 0.18, "#38BDF8"),
            new("done", "树 #07 · 已处理(跳过)", 0.56, 0.14, 0.30, 0.22, "#94A3B8", true)
        ]);

    public Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发树木/花田画面快照留档接口（ITreeFlowerFarmService.CaptureSnapshotAsync 预留）");
}

public sealed class StubDailyRoutineService : BetaModuleStubBase, IDailyRoutineService
{
    private readonly List<DailyRoutineTaskItem> _tasks =
    [
        new("flower", "1. 花田采花与 3×2 批量浇水 (petit_tree_flower)", "预计耗时 4m · 消耗 0 体力 · 优先级 P0", "0 体力", true, true),
        new("crop", "2. 农田 3×3 采摘与全岛杂草拾荒 (AutoPick 采摘)", "预计耗时 3m · 消耗 0 体力 · 过滤 NPC 对话", "0 体力", true, true),
        new("tree", "3. 果树摇果 / 砍树 / 挖矿 (T11)", "预计耗时 8m · 1 体力/挥 · 预算上限 40 体力", "耗体力", false, true),
        new("beach", "4. 海滩自动赶海 (T09)", "预计耗时 6m · 警觉急停保护 · 预算上限 30 体力", "耗体力", false, true),
        new("fish-bug", "5. 沿岸自动钓鱼 & 捉虫 (petit_fishing / T10)", "消耗剩余体力直至 Z 键无粮自动安全停机", "兜底耗体力", false, true)
    ];

    public StubDailyRoutineService() : base(new BetaModuleDescriptor(
        "daily-routine", "全日常智能编排", "Beta · 日常自动化", "Beta · T14 预留", "T14 Daily Orchestrator", false))
    { }

    public IReadOnlyList<DailyRoutineTaskItem> GetTasks() => _tasks;

    public void SetTaskEnabled(string taskId, bool isEnabled)
    {
        var idx = _tasks.FindIndex(t => t.Id == taskId);
        if (idx >= 0)
        {
            _tasks[idx] = _tasks[idx] with { IsEnabled = isEnabled };
            NotifyStateChanged();
        }
    }

    public string EstimatedStaminaText => "120 / 120";

    public Task<string> SavePresetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已保存当前全日常编排勾选方案（IDailyRoutineService.SavePresetAsync 预留）");
}

public sealed class StubRecipeCatalogService : IRecipeCatalogService
{
    private readonly List<RecipeItem> _recipes =
    [
        new("starlight-seafood-stew", "星辉海鲜炖锅", "招牌 Lv.5", true, false, true, true,
            "推荐低价鱼刷熟练度交星跃订单", "Lv.2 → Lv.3 (再制作 4 次解锁高阶星跃订单)",
            [
                new("槽位 1 · 紫色品质食材 (必填)", "需投入紫色品质贝类/鱼类方可触发高星产出", "紫色品质要求", true),
                new("槽位 2 · 任意低价鱼类", "经济策略：稀有/大鱼直接出售，低价鱼留作刷熟练度", "推荐低价鱼", false),
                new("槽位 3 · 农田蔬菜 ×2", "联动 3×3 农田库存 (预留自动 OCR 盘点)", "库存充足", false)
            ]),
        new("cream-mushroom-soup", "奶油蘑菇浓汤", "简易", false, true, false, false,
            "日常补体力高性价比餐食", "Lv.4 → Lv.5 (日常主力回体餐食)",
            [
                new("槽位 1 · 蘑菇 ×2", "林区拾取或农田顺路采集", "常见食材", false),
                new("槽位 2 · 鲜奶 / 奶油", "商店常规补给，成本低廉", "低成本", false)
            ]),
        new("honey-fruit-fish-steak", "蜜渍果香鱼排", "招牌 Lv.5", true, false, true, true,
            "需紫色果蔬 + 常见鱼类", "未解锁 · 首次制作 +10 XP",
            [
                new("槽位 1 · 紫色品质水果 (必填)", "果树摇果高概率产出紫色品质果蔬", "紫色品质要求", true),
                new("槽位 2 · 常见低价鱼类", "配合沿岸钓鱼低价鱼消化", "推荐低价鱼", false)
            ]),
        new("fresh-veggie-salad", "清炒时蔬沙拉", "简易", false, true, false, false,
            "35格农田富余作物消耗首选", "Lv.3 · 稳定回体",
            [
                new("槽位 1 · 任意农田时蔬 ×2", "优先消耗 3×3 农田普通品质富余作物", "库存充足", false)
            ]),
        new("charred-lobster-tail", "炭烤鳌龙虾尾", "招牌 Lv.5", true, false, true, true,
            "赶海高价值产出，建议核对直卖差价", "未解锁 · 首次制作 +10 XP",
            [
                new("槽位 1 · 紫色品质鳌龙虾 (必填)", "T09 自动赶海高价值生物，注意直卖与订单差价", "紫色品质要求", true),
                new("槽位 2 · 香料 / 黄油", "常规配料", "常见食材", false)
            ]),
        new("daisy-flower-tea", "雏菊花茶", "简易", false, false, false, false,
            "花田 0 体力产出，极低成本冲级", "未解锁 · 首次制作 +10 XP",
            [
                new("槽位 1 · 白/黄雏菊 ×2", "来自 2×10 交错花田 0 体力采摘", "0 体力产出", false)
            ])
    ];

    private readonly HashSet<string> _cookingPlan = [];

    public IReadOnlyList<RecipeItem> GetRecipes() => _recipes;

    public void ToggleUnlocked(string recipeId)
    {
        var idx = _recipes.FindIndex(r => r.Id == recipeId);
        if (idx >= 0)
        {
            _recipes[idx] = _recipes[idx] with { IsUnlocked = !_recipes[idx].IsUnlocked };
        }
    }

    public bool ToggleCookingPlan(string recipeId)
    {
        if (!_cookingPlan.Add(recipeId))
        {
            _cookingPlan.Remove(recipeId);
            return false;
        }
        return true;
    }

    public bool IsInCookingPlan(string recipeId) => _cookingPlan.Contains(recipeId);
}

public sealed class StubVisionLabService : BetaModuleStubBase, IVisionLabService
{
    private readonly List<LabModuleToggleItem> _modules =
    [
        new("m01", "L1", "L1 工具轮盘 & 当前工具", "M01/M02 · 9槽动态图标匹配", true, "lab-m01"),
        new("m04", "L1", "L1 饱食度 Z & 联机横幅", "M04/M06 · 红0/无粮/访客角标", true, "lab-m04"),
        new("m07", "L1", "L1 通用高亮标 & 收集物 OCR", "M07/M08 · 昆虫/贝壳/鱼钩分类", true, "lab-m07"),
        new("m11", "L2", "L2 跳跃 Space & 卡死光流", "M11/M12 · 陆地掩码 LK 位移", true, "lab-m11"),
        new("m14", "L1", "L1 钓鱼全套感知 (影/环/咬/张)", "M14~M17 · 全天气/夜雪滤波", true, "lab-m14")
    ];

    public StubVisionLabService() : base(new BetaModuleDescriptor(
        "vision-lab", "Vision Detection Lab", "Beta · 百科与实验室", "Beta · 20/20 PASS", "BetterPetitPlanet.Automation.Core", false))
    { }

    public bool ShowRoiOverlay { get; set; } = true;
    public bool AutoSaveAnomalySnapshots { get; set; } = true;
    public string RegressionSummaryText => "282/282 PASS";
    public string AvgFrameLatencyText => "12.53 ms/帧";
    public bool IsMovementTestRunning => false;
    public string MovementTestStatusText => "就绪 · 慢走 686 / 步行 201 / 疾跑 144 ms/格";
    public bool IsPlayerLocateRunning => false;
    public string PlayerLocateStatusText => "就绪 · 打开 M 大地图后点击「定位角色」自动移图锁定";
    public bool IsNavLabRunning => false;
    public string NavLabStatusText => "就绪 · NavLab Phase 1 (Stub)";
    public string NavLabTelemetryText => "镜头: 未锚定 | 体向: 未锚定 | OWNED_KEYS=0";
    public string NavLabDiagnosticDir => string.Empty;
    public Task Completion => Task.CompletedTask;
    public void RequestStop(long deadlineMs) { }
    public Task<string> RunMovementTestAsync(LabMoveDirection direction, double grids, LabMoveMode mode, int? netOffsetMsOverride = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 移动测试：{direction} {mode} {grids:0.##} 格 (偏移 {netOffsetMsOverride ?? 0}ms)");
    public void CancelMovementTest() { }
    public Task<string> RunPlayerLocateAsync(string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 地图角色定位：{targetName ?? "自动"}");
    public void CancelPlayerLocate() { }
    public Task<string> RunNavLockTopDownPitchAsync(CancellationToken cancellationToken = default)
        => Task.FromResult("Stub 最俯视锁角");
    public Task<string> RunNavCalibrateYawAsync(string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult("Stub 水平转镜标定");
    public Task<string> RunNavAlignCameraYawAsync(double targetWorldYawDeg, string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 转镜对齐 {targetWorldYawDeg:F1}°");
    public Task<string> RunNavWalkWorldYawAsync(double walkWorldYawDeg, double grids, LabMoveMode mode, string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 连续行走 {walkWorldYawDeg:F1}° {grids:0.#} 格 ({mode})");
    public Task<string> RunNavFaceWorldYawAsync(double targetWorldYawDeg, string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 原地转身 {targetWorldYawDeg:F1}°");
    public Task<string> RunNavStepJumpAsync(double edgeNormalYawDeg, string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 单次 0.6m 台阶跳 {edgeNormalYawDeg:F1}°");
    public Task<string> RunNavMultiStepClimbAsync(double climbWorldYawDeg, int stepCount, string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 多级台阶攀爬 {climbWorldYawDeg:F1}° × {stepCount}");
    public Task<string> RunNavDynamicDetourAsync(double targetWorldYawDeg, double grids, LabMoveMode mode, string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 动态撞障绕行 {targetWorldYawDeg:F1}° {grids:0.#} 格");
    public Task<string> RunNavPreviewCoastalPatrolAsync(int totalLoopStops = 28, bool clockwise = false, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 预览环岛海岸路线 ({totalLoopStops} 点)");
    public Task<string> RunNavCoastalPatrolDryRunAsync(int totalLoopStops = 28, int maxStopsToVisit = 6, LabMoveMode mode = LabMoveMode.Walk, bool clockwise = false, string? targetName = null, CancellationToken cancellationToken = default)
        => Task.FromResult($"Stub 海岸线空跑巡视 ({maxStopsToVisit}/{totalLoopStops} 点)");
    public string ClearNavDynamicObstacles() => "Stub 已清空临时障碍";
    public void CancelNavLab() { }

    public IReadOnlyList<LabModuleToggleItem> GetModules() => _modules;

    public void SetModuleEnabled(string moduleId, bool isEnabled)
    {
        var idx = _modules.FindIndex(m => m.Id == moduleId);
        if (idx >= 0)
        {
            _modules[idx] = _modules[idx] with { IsEnabled = isEnabled };
            NotifyStateChanged();
        }
    }

    public VisionPreviewSnapshot GetPreviewSnapshot()
    {
        var enabledIds = _modules.Where(m => m.IsEnabled).Select(m => m.Id).ToHashSet();
        var boxes = new List<VisionOverlayBox>();
        if (enabledIds.Contains("m04"))
        {
            boxes.Add(new("lab-m06", "M06 联机横幅: 单人(无)", 0.06, 0.08, 0.34, 0.14, "#38BDF8"));
            boxes.Add(new("lab-m04", "M04 Z饱食度: 18 (绿环)", 0.06, 0.72, 0.32, 0.16, "#34D399"));
        }
        if (enabledIds.Contains("m07"))
        {
            boxes.Add(new("lab-m07", "M07 收集物 OCR 胶囊", 0.56, 0.14, 0.36, 0.16, "#C084FC"));
            boxes.Add(new("lab-m08", "M08 高亮标 · 昆虫 92%", 0.54, 0.44, 0.34, 0.18, "#FFB900"));
        }
        if (enabledIds.Contains("m14"))
        {
            boxes.Add(new("lab-m14", "M14 鱼影 · 单鱼 97%", 0.14, 0.34, 0.32, 0.24, "#F59E0B"));
        }
        if (enabledIds.Contains("m01"))
        {
            boxes.Add(new("lab-m01", "M01/M03 Tab+疾跑光晕", 0.58, 0.72, 0.34, 0.16, "#34D399"));
        }
        if (enabledIds.Contains("m11"))
        {
            boxes.Add(new("lab-m11", "M11/M12 LK光流 · 位移正常", 0.34, 0.58, 0.24, 0.14, "#38BDF8", true));
        }

        return new(
            "Vision Detection Lab · 多目标全量实时画框调试台",
            "LIVE · 1920×1080 · 12.53 ms/frame · 全模块并行",
            "支持 live 实时画面与 lab/assets/videos (#01~#85) 离线回放双模式调试",
            boxes);
    }

    public Task<string> CaptureSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发抓取当前帧快照接口（IVisionLabService.CaptureSnapshotAsync 预留）");

    public Task<string> LoadTestVideoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult("已触发加载 lab/assets/videos 测试视频接口（IVisionLabService.LoadTestVideoAsync 预留）");
}
