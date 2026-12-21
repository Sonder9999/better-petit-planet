namespace BetterPetitPlanet.Core.Beta;

/// <summary>
/// 代码级 Beta 功能展示开关：默认全部关闭（false）。
/// 后续每完成一个功能接入，只需将对应项改为 true，即可在「设置 → 显示 Beta 实验功能」开启时自动展示。
/// </summary>
public static class BetaFeatureFlags
{
    // Beta · 玩法与地图
    public static bool RhythmGame => true;
    public static bool MapScanner => true;
    public static bool BlueprintGuide => true;
    public static bool ModelingPreview => false;
    public static bool MinimapNavigation => true;

    // Beta · 日常自动化
    public static bool BackpackScanner => true;
    public static bool AutoFishing => true;
    public static bool Beachcombing => true;
    public static bool BugCatching => true;
    public static bool AutoTree => true;
    public static bool AutoFlower => false;
    public static bool TreeFlowerFarm => false;
    public static bool DailyRoutine => true;

    // Beta · 百科与实验室
    public static bool Recipes => true;
    public static bool VisionLab => false;

    public static bool AnyPlayAndMapEnabled =>
        RhythmGame || MapScanner || BlueprintGuide || ModelingPreview;

    public static bool AnyDailyAutomationEnabled =>
        BackpackScanner || MinimapNavigation || AutoFishing || Beachcombing || BugCatching || AutoTree || AutoFlower || TreeFlowerFarm || DailyRoutine;

    public static bool AnyEncyclopediaAndLabEnabled =>
        Recipes || VisionLab;
}
