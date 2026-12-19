using System.Collections.Concurrent;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Gameta;

/// <summary>
/// Gameta 星布谷地四大核心百科模块（菜谱、友邻、星海地图、鲜花杂交）富数据拉取与本地缓存服务。
/// 结合 Nuxt 预渲染 HTML（提取 100% 命中的精确 IPX 图片 URL）与 _payload.json 结构化数据，
/// 实现高保真数据结构与稳定远端加载。
/// </summary>
public sealed partial class GametaRichWikiService : IGametaRichWikiService
{
    private readonly HttpClient _HTTPClient;
    private readonly AppPathResolver _paths;
    private readonly AppDataCache<GametaWikiRules> _rules = new();
    private readonly AppPathResolver _cache;
    private readonly GametaWikiOptions _options;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _cacheTTL;
    private readonly ILogger<GametaRichWikiService>? _logger;
    private readonly ConcurrentDictionary<string, string> _globalIpxMap = new(StringComparer.OrdinalIgnoreCase);

    public GametaRichWikiService(AppPathResolver paths, GametaWikiOptions options, HttpClient client,
        TimeProvider? clock = null, ILogger<GametaRichWikiService>? logger = null)
    {
        _options = options;
        _paths = paths;
        _HTTPClient = client;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _cacheTTL = options.CacheTTL;
        _cache = new AppPathResolver(paths.CachePath($"gameta-rich/{options.CacheKey}"));
    }

    private string BaseURL => _options.BaseURL;
    private string LocaleBase => _options.LocalePath;
    private GametaWikiRules Rules => _rules.Get(_options.Locale.ToLowerInvariant(), _paths.GetDataSnapshot(), GametaWikiRules.Load);
}
