namespace BetterPetitPlanet.Core.Config;

public sealed class MarketConfig
{
    /// <summary>原始 Cookie 请求头（可直接粘贴浏览器 Cookie 或由 JSON 文件解析生成）。</summary>
    public string CookieHeader { get; set; } = string.Empty;

    /// <summary>可选：导出的浏览器 Cookie JSON 文件路径（如 act.mihoyo.com_cookies.json）。</summary>
    public string CookieFilePath { get; set; } = string.Empty;

    /// <summary>游戏区服标识，默认国服 hyg_cn。</summary>
    public string GameBiz { get; set; } = "hyg_cn";

    /// <summary>接口语言，默认 zh-cn。</summary>
    public string Language { get; set; } = "zh-cn";

    /// <summary>仅显示包含「星空码」的市集条目。</summary>
    public bool OnlyWithVisitCode { get; set; } = false;

    /// <summary>隐藏上一时段已过期的条目。</summary>
    public bool HideStalePeriod { get; set; } = true;

    /// <summary>按收购价格从高到低排序。</summary>
    public bool SortByPriceDescending { get; set; } = true;

    /// <summary>多批扫描最高价时连续请求的批次数（1~5）。</summary>
    public int ScanBatchCount { get; set; } = 3;
}
