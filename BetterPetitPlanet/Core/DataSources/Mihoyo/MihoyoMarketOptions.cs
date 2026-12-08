using System;
using System.IO;

namespace BetterPetitPlanet.Core.DataSources.Mihoyo;

public sealed class MihoyoMarketOptions
{
    public string ApiBaseUrl { get; set; } = "https://api-takumi.mihoyo.com";
    public string GameBiz { get; set; } = "hyg_cn";
    public string Lang { get; set; } = "zh-cn";
    public string Referer { get; set; } = "https://act.mihoyo.com/";
    public string Origin { get; set; } = "https://act.mihoyo.com";
    public string UserAgent { get; set; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>
    /// 本地 Cookie 配置文件路径（支持浏览器导出的 Cookie JSON 数组、JSON 对象或原始 Cookie 字符串）。
    /// </summary>
    public string CookieFilePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "config", "mihoyo_cookies.json");

    /// <summary>
    /// 可选的原始 Cookie 字符串覆盖；非空时优先于 CookieFilePath。
    /// </summary>
    public string? RawCookieHeader { get; set; }

    public int FilterPageLimit { get; set; } = 20;
    public int MinScanDelayMs { get; set; } = 600;
    public int MaxScanDelayMs { get; set; } = 1000;
    public int MaxRetryAttempts { get; set; } = 2;
    public int RetryBaseDelayMs { get; set; } = 500;
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);
}
