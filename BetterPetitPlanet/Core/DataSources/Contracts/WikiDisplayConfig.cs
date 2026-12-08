namespace BetterPetitPlanet.Core.DataSources.Contracts;

/// <summary>
/// 百科详情页扩展板块的显隐开关配置。
/// 所有扩展数据均会完整拉取并缓存；此处控制界面上默认展示或隐藏哪些板块，按需改为 true 即可立即显示。
/// </summary>
public static class WikiDisplayConfig
{
    // 菜谱详情页扩展板块（默认隐藏）
    public static bool ShowRecipeObtainWays { get; set; } = false;
    public static bool ShowRecipeMasteryLevels { get; set; } = false;
    public static bool ShowRecipeBetterUpgrade { get; set; } = false;
    public static bool ShowRecipeLovedByNeighbors { get; set; } = false;

    // 友邻详情页扩展板块（默认隐藏）
    public static bool ShowNeighborKeepsakes { get; set; } = false;
    public static bool ShowNeighborJourney { get; set; } = false;
    public static bool ShowNeighborHouses { get; set; } = false;
    public static bool ShowNeighborDream { get; set; } = false;
}
