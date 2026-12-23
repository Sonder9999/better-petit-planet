using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.RhythmGame;

namespace BetterPetitPlanet.Core.Beta;

// 1. 音游节奏助手 (音频 + 视觉双通道识别，支持进程级 WASAPI 回环)
public interface IRhythmGameService : IBetaModuleService
{
    bool SendInputEnabled { get; set; }
    bool UseProcessLoopback { get; set; }
    bool FirstBeatRecoveryEnabled { get; set; }
    int LatencyOffsetMs { get; set; }
    string LogDirectoryPath { get; }
    RhythmSessionSnapshot CurrentSnapshot { get; }
    Task Completion { get; }
    void RequestStop(long deadlineMs);
}

// 2. 全岛地图扫描 (M-大地图 S 型采集、2D 全局平差拼接、16×16 区块正方形矫正)
public interface IMapScannerService : IBetaModuleService
{
    string ResolutionPreset { get; set; }
    int HorizontalHoldMs { get; set; }
    int VerticalHoldMs { get; set; }
    int PostMoveSettleMs { get; set; }
    int TargetZoomClicks { get; set; }
    bool EnableChunkGridRectification { get; set; }
    bool IncludeFootprintsInCacheExport { get; set; }
    bool UseGameCacheDuringScan { get; set; }
    bool IsDevTerrainExportEnabled { get; }
    string OutputDirectoryPath { get; }
    string CapturesDirectoryPath { get; }
    MapScannerSnapshot CurrentSnapshot { get; }
    Task Completion { get; }
    event EventHandler<MapScanReport>? ScanCompleted;
    (int Width, int Height, string SuggestedPreset) DetectGameWindowResolution();
    Task<string> StitchDirectoryAsync(string capturesDirectory, CancellationToken cancellationToken = default);
    Task<string> ExportFromGameCacheAsync(string? customJsonOutputPath = null, CancellationToken cancellationToken = default);
    void RequestStop(long deadlineMs);
}

// 3. 地形建模与 2.5D/3D 预览 (map_scanner/reconstruct + PetitMaker)
public interface IModelingPreviewService : IBetaModuleService
{
    string ActiveViewMode { get; set; } // "2.5D", "2D", "3D"
    bool ShowElevationLayers { get; set; }
    bool ShowCoastlineBoundary { get; set; }
    bool ShowObstaclesAndPier { get; set; }
    bool ShowIslandPois { get; set; }
    string TargetIslandTemplate { get; set; }
    Task<string> RebuildTerrainModelAsync(CancellationToken cancellationToken = default);
    Task<string> OpenLocalPetitMakerAsync(CancellationToken cancellationToken = default);
    Task<string> ExportPetitMakerJsonAsync(CancellationToken cancellationToken = default);
}

public interface IMinimapNavigationService
{
    MinimapBaseLayer BaseLayer { get; set; }
    MinimapViewMode ViewMode { get; set; }
    bool ShowFloatingHud { get; set; }
    double FollowRadiusCells { get; set; }
    bool HasAlignedScanAtlas { get; }
    event Action? OptionsChanged;
    OpenCvSharp.Mat? RenderLatestBitmap(int? sizePx = null);
    OpenCvSharp.Mat? RenderLatestBitmap(
        int? sizePx,
        MinimapBaseLayer? baseLayer,
        MinimapViewMode? viewMode,
        bool compactHud = false);
}

// 5. 自动钓鱼 (petit_fishing)
public interface IAutoFishingService : IBetaModuleService, IVisionPreviewProvider
{
    BetterPetitPlanet.GameTask.AutoFishing.FishingPatrolMode PatrolMode { get; set; }
    string FishingMode { get; set; }
    string TargetShadowFilter { get; set; }
    IReadOnlyList<string> AvailableModels { get; }
    string SelectedModel { get; set; }
    string ModelsDirectoryPath { get; }
    void RefreshAvailableModels();
    bool RedLineTapControlEnabled { get; set; }
    bool AutoEquipRodEnabled { get; set; }
    bool AutoCastEnabled { get; set; }
    bool AutoHookOnBiteEnabled { get; set; }
    bool EnableLineRegionLock { get; set; }
    bool EnableShadowDetection { get; set; }
    bool LandMaskStuckGuardEnabled { get; set; }
    string StateMachineStage { get; }
    string TensionStatusText { get; }
    string DetectedToolText { get; }
    string ShadowStatusText { get; }
    int CaughtCount { get; }
    int GoldenShadowCount { get; }
    double AvgFrameLatencyMs { get; }
    Task Completion { get; }
    void RequestStop(long deadlineMs);
}

// 6. 自动赶海 (T09)
public interface IBeachcombingService : IBetaModuleService, IVisionPreviewProvider
{
    bool AutoSwitchClampEnabled { get; set; }
    bool ForceWalkApproachEnabled { get; set; }
    bool AlertExclamationStopEnabled { get; set; }
    string PatrolRoute { get; set; }
    string TargetFilter { get; set; }
    int HarvestedCount { get; }
    int AlertStopCount { get; }
    int SpookedCount { get; }
    Task Completion { get; }
    void RequestStop(long deadlineMs);
}

// 7. 自动捉虫 (T10)
public interface IBugCatchingService : IBetaModuleService, IVisionPreviewProvider
{
    bool AutoSwitchNetEnabled { get; set; }
    bool ForceWalkEnabled { get; set; }
    string BugTimingProfile { get; set; }
    int CaughtCount { get; }
    int NewSpeciesCount { get; }
    Task Completion { get; }
    void RequestStop(long deadlineMs);
    Task<string> TriggerSemiAutoSwingAsync(CancellationToken cancellationToken = default);
}

// 8. 自动砍树 (tree_v1 YOLO 树木感知)
public interface IAutoTreeService : IBetaModuleService, IVisionPreviewProvider
{
    bool AutoHarvest { get; set; }
    string ModelBadge { get; }
    int DetectedTreeCount { get; }
    double AvgFrameLatencyMs { get; }
    Task Completion { get; }
    void RequestStop(long deadlineMs);
}

// 8b. 自动花田 (flower_v1 YOLO 三阶段花卉感知)
public interface IAutoFlowerService : IBetaModuleService, IVisionPreviewProvider
{
    string ModelBadge { get; }
    int BloomCount { get; }
    int BudCount { get; }
    int SeedlingCount { get; }
    double AvgFrameLatencyMs { get; }
    Task Completion { get; }
    void RequestStop(long deadlineMs);
}

// 8c. 树木、花田与农田 (旧合并页接口保留)
public interface ITreeFlowerFarmService : IBetaModuleService, IVisionPreviewProvider
{
    string ActiveSubMode { get; set; } // 砍树/摇果, 挖矿, 收花与浇水, 农田收菜
    string TreeBehavior { get; set; }
    bool EightNeighborPickupEnabled { get; set; }
    bool DedupAndEscUnstuckEnabled { get; set; }
    bool FlowerBatchWateringEnabled { get; set; }
    bool CropHarvestWhitelistEnabled { get; set; }
    string ActiveModelBadge { get; }
    string DetectionSummaryText { get; }
    Task Completion { get; }
    void RequestStop(long deadlineMs);
}

// 9. 全日常智能编排 (T14)
public sealed record DailyRoutineTaskItem(
    string Id,
    string Title,
    string Description,
    string StaminaTag,
    bool IsZeroStamina,
    bool IsEnabled);

public interface IDailyRoutineService : IBetaModuleService
{
    IReadOnlyList<DailyRoutineTaskItem> GetTasks();
    void SetTaskEnabled(string taskId, bool isEnabled);
    string EstimatedStaminaText { get; }
    Task<string> SavePresetAsync(CancellationToken cancellationToken = default);
}

// 10. 食谱图鉴与烹饪规划 (Recipes)
public sealed record RecipeIngredientSlot(string SlotTitle, string Description, string BadgeText, bool IsPurpleQuality);

public sealed record RecipeItem(
    string Id,
    string Name,
    string Category, // "简易" | "招牌 Lv.5"
    bool IsSignature,
    bool IsUnlocked,
    bool HasPurpleSlot,
    bool IsStarDashRecommended,
    string SummaryNote,
    string ProficiencyText,
    IReadOnlyList<RecipeIngredientSlot> Slots);

public interface IRecipeCatalogService
{
    IReadOnlyList<RecipeItem> GetRecipes();
    void ToggleUnlocked(string recipeId);
    bool ToggleCookingPlan(string recipeId);
    bool IsInCookingPlan(string recipeId);
}

// 11. 视觉检测实验室 (Vision Detection Lab)
public sealed record LabModuleToggleItem(
    string Id,
    string GroupTag,
    string Title,
    string Description,
    bool IsEnabled,
    string OverlayBoxId);

public enum LabMoveDirection
{
    Forward,
    Backward,
    Left,
    Right
}

public enum LabMoveMode
{
    SlowWalk,
    Walk,
    Sprint
}

public interface IVisionLabService : IBetaModuleService, IVisionPreviewProvider
{
    IReadOnlyList<LabModuleToggleItem> GetModules();
    void SetModuleEnabled(string moduleId, bool isEnabled);
    string AvgFrameLatencyText { get; }
    bool IsMovementTestRunning { get; }
    string MovementTestStatusText { get; }
    bool IsPlayerLocateRunning { get; }
    string PlayerLocateStatusText { get; }
    bool IsNavLabRunning { get; }
    string NavLabStatusText { get; }
    string NavLabTelemetryText { get; }
    string NavLabDiagnosticDir { get; }
    Task Completion { get; }
    void RequestStop(long deadlineMs);
    Task<string> RunMovementTestAsync(LabMoveDirection direction, double grids, LabMoveMode mode, int? netOffsetMsOverride = null, CancellationToken cancellationToken = default);
    void CancelMovementTest();
    Task<string> RunPlayerLocateAsync(string? targetName = null, CancellationToken cancellationToken = default);
    void CancelPlayerLocate();
    Task<string> RunNavLockTopDownPitchAsync(CancellationToken cancellationToken = default);
    Task<string> RunNavCalibrateYawAsync(string? targetName = null, CancellationToken cancellationToken = default);
    Task<string> RunNavAlignCameraYawAsync(double targetWorldYawDeg, string? targetName = null, CancellationToken cancellationToken = default);
    Task<string> RunNavWalkWorldYawAsync(double walkWorldYawDeg, double grids, LabMoveMode mode, string? targetName = null, CancellationToken cancellationToken = default);
    Task<string> RunNavFaceWorldYawAsync(double targetWorldYawDeg, string? targetName = null, CancellationToken cancellationToken = default);
    Task<string> RunNavStepJumpAsync(double edgeNormalYawDeg, string? targetName = null, CancellationToken cancellationToken = default);
    Task<string> RunNavMultiStepClimbAsync(double climbWorldYawDeg, int stepCount, string? targetName = null, CancellationToken cancellationToken = default);
    Task<string> RunNavDynamicDetourAsync(double targetWorldYawDeg, double grids, LabMoveMode mode, string? targetName = null, CancellationToken cancellationToken = default);
    Task<string> RunNavPreviewCoastalPatrolAsync(int totalLoopStops = 28, bool clockwise = false, CancellationToken cancellationToken = default);
    Task<string> RunNavCoastalPatrolDryRunAsync(int totalLoopStops = 28, int maxStopsToVisit = 6, LabMoveMode mode = LabMoveMode.Walk, bool clockwise = false, string? targetName = null, CancellationToken cancellationToken = default);
    string ClearNavDynamicObstacles();
    void CancelNavLab();
}
