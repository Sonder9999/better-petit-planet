using System;
using System.IO;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

public sealed class GametaWikiOptions
{
    public string BaseUrl { get; set; } = "https://gameta.gg";
    public string BasePath { get; set; } = "/petit-planet";
    public string Locale { get; set; } = "zh-hans";

    /// <summary>
    /// 简体中文语言包路径；为空或拉取失败时优雅回退至内置分类名称。
    /// </summary>
    public string MessagesPath { get; set; } = "/petit-planet/_i18n/f8a491de/zh-hans/messages.json";

    /// <summary>
    /// 本地磁盘缓存目录（默认 data/cache/gameta）。
    /// </summary>
    public string CacheDirectory { get; set; } = Path.Combine(AppPathResolver.InstallRoot, "data", "cache", "gameta");

    /// <summary>
    /// 缓存有效期（默认 24 小时）。
    /// </summary>
    public TimeSpan CacheTtl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// 出站并发抓取上限（默认 3）。
    /// </summary>
    public int MaxConcurrency { get; set; } = 3;

    public string UserAgent { get; set; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(20);
}
