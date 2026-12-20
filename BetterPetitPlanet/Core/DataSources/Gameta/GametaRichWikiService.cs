using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using Microsoft.Extensions.Logging;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

/// <summary>
/// Gameta 星布谷地四大核心百科模块（菜谱、友邻、星海地图、鲜花杂交）富数据拉取与本地缓存服务。
/// 结合 Nuxt 预渲染 HTML（提取 100% 命中的精确 IPX 图片 URL）与 _payload.json 结构化数据，
/// 实现高保真数据结构与稳定远端加载。
/// </summary>
public sealed partial class GametaRichWikiService : IGametaRichWikiService, IDisposable
{
    private const string BaseUrl = "https://gameta.gg";
    private const string LocaleBase = "/petit-planet/zh-hans";
    private const string CollectionCacheScopeKey = "zh-hans";

    private static readonly string[] StarseaZoneSlugs =
    [
        "hexia-zone-h83",
        "taffeh-zone-t31",
        "season-of-snowfall-hexia-zone-h84"
    ];

    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex IpxUrlRegex = new(
        @"(?<url>/petit-planet/_ipx/(?<params>[^""'\s]+?)(?<rel>/(?:pp|ui)/[^""'\s]+?\.(?:webp|png|jpg|jpeg|svg)))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionRegex = new(
        @"<section\b[^>]*>(?<body>.*?)</section>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex H2Regex = new(
        @"<h2\b[^>]*>(?<val>.*?)</h2>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex RecipeGroupLinkRegex = new(
        @"<a\b[^>]*href=""/petit-planet/zh-hans/recipes/(?<slug>[a-z0-9-]+)/""[^>]*class=""frw""[^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex RecipeCardRegex = new(
        @"<a\b[^>]*href=""/petit-planet/zh-hans/recipes/(?<slug>[a-z0-9-]+)/""[^>]*class=""rc""[^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex NeighborCardRegex = new(
        @"<a\b[^>]*href=""/petit-planet/zh-hans/neighbors/(?<slug>[a-z0-9-]+)/""[^>]*class=""cb""[^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex BreedingTreeRegex = new(
        @"<div\b[^>]*class=""bf-tree""[^>]*style=""[^""]*width:\s*(?<w>\d+(?:\.\d+)?)px;\s*height:\s*(?<h>\d+(?:\.\d+)?)px;?[^""]*""[^>]*>(?<inner>.*?)(?=<div\b[^>]*class=""bf-tree""|</div>\s*</div>\s*</section>|<!--\]-->\s*</div>)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SvgLineRegex = new(
        @"<line\b[^>]*x1=""(?<x1>[^""]+)""[^>]*y1=""(?<y1>[^""]+)""[^>]*x2=""(?<x2>[^""]+)""[^>]*y2=""(?<y2>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BreedingNodeRegex = new(
        @"<div\b[^>]*class=""nd""[^>]*style=""[^""]*left:\s*(?<left>-?\d+(?:\.\d+)?)px;\s*top:\s*(?<top>-?\d+(?:\.\d+)?)px;?[^""]*""[^>]*>\s*<span\b[^>]*class=""(?<cls>[^""]*)""(?:[^>]*title=""(?<title>[^""]*)"")?[^>]*>(?<imgpart>.*?)</span>\s*<b>(?<label>.*?)</b>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ImgSrcRegex = new(
        @"<img\b[^>]*\bsrc=""(?<src>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ImgWithClassRegex = new(
        @"<img\b(?<attrs>[^>]+)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly TimeSpan _cacheTtl;
    private readonly int _maxConcurrency;
    private readonly ILogger<GametaRichWikiService>? _logger;
    private readonly ConcurrentDictionary<string, string> _globalIpxMap = new(StringComparer.OrdinalIgnoreCase);

    public GametaRichWikiService(
        GametaWikiOptions? options = null,
        ILogger<GametaRichWikiService>? logger = null)
    {
        var opt = options ?? new GametaWikiOptions();
        _logger = logger;
        _cacheTtl = opt.CacheTtl;
        _maxConcurrency = Math.Max(1, opt.MaxConcurrency);
        _cacheDir = Path.Combine(AppPathResolver.InstallRoot, "data", "cache", "gameta-rich");

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(opt.UserAgent);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
    }

    #region 1. 菜谱 (Recipes)

    private static IEnumerable<string> RecipeSlugs(string categoryHtml) =>
        RecipeCardRegex.Matches(categoryHtml).Select(m => m.Groups["slug"].Value.Trim());

    internal static bool HasRecipeGroups(GametaRecipesCatalog catalog)
    {
        var counts = catalog.Recipes.ToLookup(r => r.GroupSlug, StringComparer.OrdinalIgnoreCase);
        return catalog.Groups.Count > 0 && counts.Count == catalog.Groups.Count &&
            catalog.Groups.All(g => counts.Contains(g.Slug) && (g.Count <= 0 || g.Count == counts[g.Slug].Count()));
    }

    public async Task<GametaRecipesCatalog> GetRecipesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = await TryReadCacheAsync<GametaRecipesCatalog>("recipes_catalog.json", ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && IsFresh(cached.UpdatedAt) && HasRecipeGroups(cached))
        {
            return cached with { FromCache = true };
        }

        try
        {
            string html = await FetchStringWithRetryAsync($"{BaseUrl}{LocaleBase}/recipes/", ct).ConfigureAwait(false);
            CollectIpxMap(html, _globalIpxMap);

            var groups = new List<GametaRecipeGroup>();
            foreach (Match gm in RecipeGroupLinkRegex.Matches(html))
            {
                string slug = gm.Groups["slug"].Value.Trim();
                string inner = gm.Groups["inner"].Value;
                string icon = ExtractFirstImgSrc(inner);
                int count = 0;
                var cntMatch = Regex.Match(inner, @"<span\s+class=""n"">(?<n>\d+)</span>", RegexOptions.IgnoreCase);
                if (cntMatch.Success)
                {
                    int.TryParse(cntMatch.Groups["n"].Value, out count);
                }

                string rawText = CleanText(Regex.Replace(inner, @"<span\s+class=""n"">.*?</span>", "", RegexOptions.Singleline));
                if (!string.IsNullOrWhiteSpace(slug) && !string.IsNullOrWhiteSpace(rawText))
                {
                    groups.Add(new GametaRecipeGroup(slug, rawText, count, ToFullUrl(icon)));
                }
            }

            // The hub sections describe cooking methods/events. Only category pages list membership.
            var memberships = new ConcurrentDictionary<string, GametaRecipeGroup>(StringComparer.OrdinalIgnoreCase);
            await Parallel.ForEachAsync(groups, new ParallelOptions
            {
                MaxDegreeOfParallelism = _maxConcurrency, CancellationToken = ct
            }, async (group, token) =>
            {
                string page = await FetchStringWithRetryAsync($"{BaseUrl}{LocaleBase}/recipes/{group.Slug}/", token).ConfigureAwait(false);
                foreach (string slug in RecipeSlugs(page))
                    if (!memberships.TryAdd(slug, group) && memberships[slug] != group)
                        throw new InvalidDataException($"菜谱分类冲突：{slug}");
            }).ConfigureAwait(false);

            var recipes = new List<GametaRecipeSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match sec in SectionRegex.Matches(html))
            {
                string body = sec.Groups["body"].Value;
                ct.ThrowIfCancellationRequested();
                foreach (Match cm in RecipeCardRegex.Matches(body))
                {
                    string slug = cm.Groups["slug"].Value.Trim();
                    if (!seen.Add(slug)) continue;
                    if (!memberships.TryGetValue(slug, out var group))
                        throw new InvalidDataException($"缺少菜谱分类：{slug}");

                    string inner = cm.Groups["inner"].Value;
                    string cardBg = ExtractImgSrcByClass(inner, "art");
                    string dishImg = ExtractImgSrcByClass(inner, "dish");
                    string typeName = ExtractSpanByClass(inner, "ty");
                    string name = ExtractSpanByClass(inner, "rc-name");

                    var ings = new List<GametaRecipeIngredient>();
                    foreach (Match im in Regex.Matches(inner, @"<span\s+class=""rc-ing"">(?<body>.*?)</span>\s*(?=<span\s+class=""rc-ing""|<!--\]-->)", RegexOptions.Singleline))
                    {
                        string ib = im.Groups["body"].Value;
                        string ingIcon = ExtractFirstImgSrc(ib);
                        int ingCount = 1;
                        var xm = Regex.Match(ib, @"<span\s+class=""x"">x(?<n>\d+)</span>", RegexOptions.IgnoreCase);
                        if (xm.Success && int.TryParse(xm.Groups["n"].Value, out int parsedN))
                        {
                            ingCount = parsedN;
                        }
                        string ingName = ExtractSpanByClass(ib, "ell");
                        if (!string.IsNullOrWhiteSpace(ingName))
                        {
                            ings.Add(new GametaRecipeIngredient(ingName, ingCount, ToFullUrl(ingIcon)));
                        }
                    }

                    string fxName = string.Empty;
                    string fxIcon = string.Empty;
                    var fxMatch = Regex.Match(inner, @"<span\s+class=""rc-fx"">(?<fx>.*?)</span>\s*</span>\s*$", RegexOptions.Singleline);
                    if (fxMatch.Success)
                    {
                        string fxBody = fxMatch.Groups["fx"].Value;
                        fxIcon = ExtractFirstImgSrc(fxBody);
                        var tm = Regex.Match(fxBody, @"<span\s+class=""t"">(?<t>.*?)</span>", RegexOptions.Singleline);
                        fxName = tm.Success ? CleanText(tm.Groups["t"].Value) : CleanText(fxBody);
                    }

                    recipes.Add(new GametaRecipeSummary(
                        Slug: slug,
                        Name: string.IsNullOrWhiteSpace(name) ? slug : name,
                        GroupSlug: group.Slug,
                        GroupName: group.Name,
                        TypeName: typeName,
                        CardBgUrl: ToFullUrl(cardBg),
                        DishImageUrl: ToFullUrl(dishImg),
                        Ingredients: ings,
                        EffectName: fxName,
                        EffectIconUrl: ToFullUrl(fxIcon)));
                }
            }

            if (recipes.Count > 0)
            {
                var catalog = new GametaRecipesCatalog(groups, recipes, DateTimeOffset.UtcNow, FromCache: false);
                if (!HasRecipeGroups(catalog)) throw new InvalidDataException("菜谱分类数量不完整");
                await WriteCacheAsync("recipes_catalog.json", catalog, ct).ConfigureAwait(false);
                return catalog;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "拉取 Gameta 菜谱列表失败，尝试回退缓存");
        }

        return cached is not null
            ? cached with { FromCache = true }
            : throw new InvalidDataException("未能获取完整菜谱，请稍后重新同步");
    }

    public async Task<GametaRecipeDetail?> GetRecipeDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        string safeSlug = SanitizeSlug(slug);
        string cacheFile = $"recipe_{safeSlug}.json";

        var cached = await TryReadCacheAsync<GametaRecipeDetail>(cacheFile, ct).ConfigureAwait(false);
        // 若旧缓存缺少全量扩展字段（ObtainWays / MasteryLevels），自动触发重新拉取并升级缓存
        if (!forceRefresh && cached is not null && cached.MasteryLevels is not null && cached.ObtainWays is not null)
        {
            return cached;
        }

        try
        {
            var payloadTask = FetchStringWithRetryAsync($"{BaseUrl}{LocaleBase}/recipes/{safeSlug}/_payload.json", ct);
            var htmlTask = FetchStringOrNullAsync($"{BaseUrl}{LocaleBase}/recipes/{safeSlug}/", ct);
            await Task.WhenAll((Task)payloadTask, htmlTask).ConfigureAwait(false);

            var pageIpx = new Dictionary<string, string>(_globalIpxMap, StringComparer.OrdinalIgnoreCase);
            var pageHtml = await htmlTask.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(pageHtml))
            {
                CollectIpxMap(pageHtml, pageIpx);
                CollectIpxMap(pageHtml, _globalIpxMap);
            }

            var root = NuxtPayloadDecoder.Decode(await payloadTask.ConfigureAwait(false));
            var obj = FindPrimaryDataObject(root);
            if (obj is null) return cached;

            string name = Str(obj, "name") ?? safeSlug;
            string groupName = Str(obj, "groupName") ?? Str(obj, "kind") ?? string.Empty;
            string typeName = Str(obj, "type") ?? string.Empty;
            string dishImg = ResolveIpx(Str(obj, "pic"), pageIpx);
            string cardBg = ResolveIpx(Str(obj, "card"), pageIpx);
            string lead = Str(obj, "lead") ?? string.Empty;
            string line = Str(obj, "line") ?? string.Empty;
            string cookware = Str(obj, "cookware") ?? string.Empty;

            var factsObj = obj["facts"] as JsonObject;
            string cookIcon = ResolveIpx(Str(factsObj, "cookIcon"), pageIpx);
            var facts = new List<GametaRecipeFact>();
            if (!string.IsNullOrWhiteSpace(groupName)) facts.Add(new("种类", groupName));
            if (!string.IsNullOrWhiteSpace(typeName)) facts.Add(new("类型", typeName));
            if (factsObj is not null)
            {
                if (Int(factsObj, "chef") is int chef && chef > 0) facts.Add(new("烹饪等级", chef.ToString(CultureInfo.InvariantCulture)));
                if (!string.IsNullOrWhiteSpace(cookware)) facts.Add(new("厨具", cookware, cookIcon));
                if (Int(factsObj, "seconds") is int sec && sec > 0) facts.Add(new("烹饪时间", $"{sec}秒"));
                if (!string.IsNullOrWhiteSpace(Str(factsObj, "taste"))) facts.Add(new("口味", Str(factsObj, "taste")!));
                if (Int(factsObj, "energy") is int en && en != 0) facts.Add(new("浓度", en > 0 ? $"+{en}" : en.ToString(CultureInfo.InvariantCulture)));
                if (Int(factsObj, "sell") is int sell && sell > 0) facts.Add(new("售价", $"{sell}碎钱"));
                if (Int(factsObj, "keeps") is int keeps && keeps > 0) facts.Add(new("保质期", $"{keeps}天"));
            }

            var ings = new List<GametaRecipeIngredient>();
            if (obj["ings"] is JsonArray ingsArr)
            {
                foreach (var n in ingsArr.OfType<JsonObject>())
                {
                    string iname = Str(n, "name") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(iname)) continue;
                    int cnt = Int(n, "n") ?? 1;
                    string pic = ResolveIpx(Str(n, "pic"), pageIpx);
                    ings.Add(new GametaRecipeIngredient(iname, cnt, pic));
                }
            }

            var effects = new List<GametaRecipeEffectDetail>();
            if (obj["effects"] is JsonArray fxArr)
            {
                foreach (var n in fxArr.OfType<JsonObject>())
                {
                    string ename = Str(n, "name") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(ename)) continue;
                    string etext = Str(n, "text") ?? string.Empty;
                    int? chance = Int(n, "chance");
                    string eicon = ResolveIpx(Str(n, "icon"), pageIpx);
                    effects.Add(new GametaRecipeEffectDetail(ename, etext, chance, eicon));
                }
            }

            var lovedBy = new List<string>();
            if (obj["lovedBy"] is JsonArray lbArr)
            {
                foreach (var n in lbArr)
                {
                    if (n is JsonObject lo && Str(lo, "name") is string ln && !string.IsNullOrWhiteSpace(ln))
                        lovedBy.Add(ln);
                    else if (n is JsonValue lv && lv.TryGetValue<string>(out var ls) && !string.IsNullOrWhiteSpace(ls))
                        lovedBy.Add(ls);
                }
            }

            // 扩展全量数据：获取途径/解锁条件 (ways)
            var obtainWays = new List<GametaRecipeObtainWay>();
            if (obj["ways"] is JsonArray waysArr)
            {
                foreach (var wo in waysArr.OfType<JsonObject>())
                {
                    string title = Str(wo, "head") ?? Str(wo, "title") ?? string.Empty;
                    string desc = Str(wo, "text") ?? Str(wo, "desc") ?? string.Empty;
                    string icon = ResolveIpx(Str(wo, "icon"), pageIpx);
                    var faces = new List<GametaNeighborFriend>();
                    if (wo["faces"] is JsonArray faceArr)
                    {
                        foreach (var fo in faceArr.OfType<JsonObject>())
                        {
                            string fn = Str(fo, "name") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(fn))
                                faces.Add(new GametaNeighborFriend(Str(fo, "slug") ?? string.Empty, fn, ResolveIpx(Str(fo, "head"), pageIpx)));
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(desc))
                        obtainWays.Add(new GametaRecipeObtainWay(title, desc, icon, faces));
                }
            }

            // 扩展全量数据：熟练度等级表 (levels)
            var masteryLevels = new List<GametaRecipeMasteryLevel>();
            if (obj["levels"] is JsonArray lvArr)
            {
                foreach (var lo in lvArr.OfType<JsonObject>())
                {
                    masteryLevels.Add(new GametaRecipeMasteryLevel(
                        Level: Int(lo, "level") ?? 0,
                        Name: Str(lo, "name") ?? string.Empty,
                        FromExp: Int(lo, "from") ?? 0,
                        Star1Rate: Int(lo, "star1") ?? 0,
                        Star2Rate: Int(lo, "star2") ?? 0,
                        ExtraPrice: Int(lo, "extra_price") ?? 0,
                        Unlocks: (Str(lo, "unlocks") ?? string.Empty).Replace("\n", " · ")));
                }
            }

            // 扩展全量数据：更高阶菜谱推荐 (better)
            GametaRecipeUpgradeHint? betterRecipe = null;
            if (obj["better"] is JsonObject bo && !string.IsNullOrWhiteSpace(Str(bo, "name")))
            {
                betterRecipe = new GametaRecipeUpgradeHint(
                    Slug: Str(bo, "slug") ?? string.Empty,
                    Name: Str(bo, "name")!,
                    DishImageUrl: ResolveIpx(Str(bo, "pic"), pageIpx),
                    TypeName: Str(bo, "type") ?? string.Empty);
            }

            var detail = new GametaRecipeDetail(
                Slug: safeSlug,
                Name: name,
                GroupName: groupName,
                TypeName: typeName,
                DishImageUrl: dishImg,
                CardBgUrl: cardBg,
                Lead: lead,
                QuoteLine: line,
                CookwareName: cookware,
                CookwareIconUrl: cookIcon,
                Facts: facts,
                Ingredients: ings,
                Effects: effects,
                LovedByNeighbors: lovedBy,
                ObtainWays: obtainWays,
                MasteryLevels: masteryLevels,
                BetterRecipe: betterRecipe);

            await WriteCacheAsync(cacheFile, detail, ct).ConfigureAwait(false);
            return detail;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "拉取 Gameta 菜谱详情失败: {Slug}", safeSlug);
            return cached;
        }
    }

    #endregion

    #region 2. 友邻 (Neighbors)

    public async Task<GametaNeighborsCatalog> GetNeighborsAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = await TryReadCacheAsync<GametaNeighborsCatalog>("neighbors_catalog.json", ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && IsFresh(cached.UpdatedAt))
        {
            return cached with { FromCache = true };
        }

        try
        {
            string html = await FetchStringWithRetryAsync($"{BaseUrl}{LocaleBase}/neighbors/", ct).ConfigureAwait(false);
            CollectIpxMap(html, _globalIpxMap);

            var neighbors = new List<GametaNeighborSummary>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in NeighborCardRegex.Matches(html))
            {
                string slug = m.Groups["slug"].Value.Trim();
                if (!seen.Add(slug)) continue;

                string inner = m.Groups["inner"].Value;
                string art = ExtractImgSrcByClass(inner, "art");
                string bday = ExtractSpanByClass(inner, "chip-b");
                string name = ExtractSpanByClass(inner, "cb-name");
                string nick = ExtractSpanByClass(inner, "cb-nick");
                string planet = ExtractSpanByClass(inner, "cb-home");

                neighbors.Add(new GametaNeighborSummary(
                    Slug: slug,
                    Name: string.IsNullOrWhiteSpace(name) ? slug : name,
                    Nickname: nick,
                    Birthday: bday,
                    Planet: planet,
                    ArtUrl: ToFullUrl(art)));
            }

            if (neighbors.Count > 0)
            {
                var catalog = new GametaNeighborsCatalog(neighbors, DateTimeOffset.UtcNow, FromCache: false);
                await WriteCacheAsync("neighbors_catalog.json", catalog, ct).ConfigureAwait(false);
                return catalog;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "拉取 Gameta 友邻列表失败，尝试回退缓存");
        }

        return cached is not null
            ? cached with { FromCache = true }
            : new GametaNeighborsCatalog([], DateTimeOffset.UtcNow, FromCache: false);
    }

    public async Task<GametaNeighborDetail?> GetNeighborDetailAsync(string slug, bool forceRefresh = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        string safeSlug = SanitizeSlug(slug);
        string cacheFile = $"neighbor_{safeSlug}.json";

        var cached = await TryReadCacheAsync<GametaNeighborDetail>(cacheFile, ct).ConfigureAwait(false);
        // 若旧缓存缺少全量扩展字段（Keepsakes / JourneyGroups / Houses），自动重新拉取升级缓存
        if (!forceRefresh && cached is not null && cached.Keepsakes is not null && cached.JourneyGroups is not null && cached.Houses is not null)
        {
            return cached;
        }

        try
        {
            var payloadTask = FetchStringWithRetryAsync($"{BaseUrl}{LocaleBase}/neighbors/{safeSlug}/_payload.json", ct);
            var htmlTask = FetchStringOrNullAsync($"{BaseUrl}{LocaleBase}/neighbors/{safeSlug}/", ct);
            await Task.WhenAll((Task)payloadTask, htmlTask).ConfigureAwait(false);

            var pageIpx = new Dictionary<string, string>(_globalIpxMap, StringComparer.OrdinalIgnoreCase);
            var pageHtml = await htmlTask.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(pageHtml))
            {
                CollectIpxMap(pageHtml, pageIpx);
                CollectIpxMap(pageHtml, _globalIpxMap);
            }

            var root = NuxtPayloadDecoder.Decode(await payloadTask.ConfigureAwait(false));
            var obj = FindPrimaryDataObject(root);
            if (obj is null) return cached;

            string bday = (obj["bday"] as JsonObject) is JsonObject bo
                ? (Str(bo, "short") ?? Str(bo, "long") ?? string.Empty)
                : (Str(obj, "bday") ?? string.Empty);

            var traits = new List<GametaNeighborTrait>();
            if (obj["traits"] is JsonArray tArr)
            {
                foreach (var t in tArr.OfType<JsonObject>())
                {
                    string tn = Str(t, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(tn))
                        traits.Add(new GametaNeighborTrait(tn, ResolveIpx(Str(t, "icon"), pageIpx)));
                }
            }

            var friends = new List<GametaNeighborFriend>();
            if (obj["friends"] is JsonArray fArr)
            {
                foreach (var f in fArr.OfType<JsonObject>())
                {
                    string fn = Str(f, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(fn))
                        friends.Add(new GametaNeighborFriend(
                            Str(f, "slug") ?? string.Empty,
                            fn,
                            ResolveIpx(Str(f, "head"), pageIpx)));
                }
            }

            var bonds = new List<GametaNeighborBondLevel>();
            if (obj["bond"] is JsonArray bArr)
            {
                foreach (var b in bArr.OfType<JsonObject>())
                {
                    int lv = Int(b, "level") ?? 0;
                    string task = Str(b, "task") ?? string.Empty;
                    string rTitle = string.Empty, rDesc = string.Empty, rIcon = string.Empty;
                    if (b["reward"] is JsonObject ro)
                    {
                        rTitle = Str(ro, "name") ?? Str(ro, "title") ?? string.Empty;
                        rDesc = Str(ro, "text") ?? Str(ro, "desc") ?? string.Empty;
                        rIcon = ResolveIpx(Str(ro, "icon") ?? Str(ro, "pic"), pageIpx);
                    }
                    else if (b["reward"] is JsonValue rv && rv.TryGetValue<string>(out var rs))
                    {
                        rDesc = rs;
                    }

                    bonds.Add(new GametaNeighborBondLevel(lv, task, rTitle, rDesc, rIcon));
                }
            }

            var loves = ParseNeighborItems(obj["loves"], pageIpx);
            var gifts = ParseNeighborItems(obj["gifts"], pageIpx);

            var likes = new List<GametaNeighborTag>();
            if (obj["likes"] is JsonArray lkArr)
            {
                foreach (var lk in lkArr.OfType<JsonObject>())
                {
                    string ln = Str(lk, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(ln))
                        likes.Add(new GametaNeighborTag(ln, ResolveIpx(Str(lk, "icon"), pageIpx), IsDislike: false));
                }
            }

            var dislikes = new List<GametaNeighborTag>();
            if (obj["dislikes"] is JsonArray dlArr)
            {
                foreach (var dl in dlArr.OfType<JsonObject>())
                {
                    string dn = Str(dl, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(dn))
                        dislikes.Add(new GametaNeighborTag(dn, ResolveIpx(Str(dl, "icon"), pageIpx), IsDislike: true));
                }
            }

            // 扩展全量数据：友邻纪念礼 (keeps)
            var keepsakes = new List<GametaNeighborKeepsake>();
            if (obj["keeps"] is JsonArray kArr)
            {
                foreach (var ko in kArr.OfType<JsonObject>())
                {
                    string kn = Str(ko, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(kn))
                        keepsakes.Add(new GametaNeighborKeepsake(Int(ko, "level") ?? 0, kn, ResolveIpx(Str(ko, "pic") ?? Str(ko, "icon"), pageIpx)));
                }
            }

            // 扩展全量数据：友邻旅程任务 (journey)
            var journeyGroups = new List<GametaNeighborJourneyGroup>();
            if (obj["journey"] is JsonArray jArr)
            {
                foreach (var jo in jArr.OfType<JsonObject>())
                {
                    string jn = Str(jo, "name") ?? string.Empty;
                    string jIcon = ResolveIpx(Str(jo, "icon"), pageIpx);
                    var tasks = new List<GametaNeighborJourneyTask>();
                    if (jo["rows"] is JsonArray rArr)
                    {
                        foreach (var ro in rArr.OfType<JsonObject>())
                        {
                            string tTitle = Str(ro, "title") ?? string.Empty;
                            string tDesc = Str(ro, "task") ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(tTitle) || !string.IsNullOrWhiteSpace(tDesc))
                                tasks.Add(new GametaNeighborJourneyTask(
                                    tTitle,
                                    tDesc,
                                    Int(ro, "count") ?? 0,
                                    Str(ro, "reward") ?? string.Empty,
                                    ResolveIpx(Str(ro, "icon"), pageIpx)));
                        }
                    }
                    if (tasks.Count > 0)
                        journeyGroups.Add(new GametaNeighborJourneyGroup(jn, jIcon, tasks));
                }
            }

            // 扩展全量数据：友邻房屋阶段 (houses)
            var houses = new List<GametaNeighborHouse>();
            if (obj["houses"] is JsonArray hArr)
            {
                foreach (var ho in hArr.OfType<JsonObject>())
                {
                    string hn = Str(ho, "name") ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(hn))
                        houses.Add(new GametaNeighborHouse(
                            Stage: Int(ho, "stage") ?? 0,
                            Name: hn,
                            YardSize: Str(ho, "yard") ?? string.Empty,
                            IndoorsSize: Str(ho, "indoors") ?? string.Empty,
                            UnlockHow: Str(ho, "how") ?? string.Empty,
                            ImageUrl: ResolveIpx(Str(ho, "pic"), pageIpx)));
                }
            }

            string dream = Str(obj, "dream") ?? string.Empty;

            var detail = new GametaNeighborDetail(
                Slug: safeSlug,
                Name: Str(obj, "name") ?? safeSlug,
                Nickname: Str(obj, "nick") ?? string.Empty,
                Planet: Str(obj, "planet") ?? string.Empty,
                Galaxy: Str(obj, "galaxy") ?? string.Empty,
                Birthday: bday,
                Schedule: Str(obj, "schedule") ?? string.Empty,
                Lead: Str(obj, "lead") ?? string.Empty,
                ArtUrl: ResolveIpx(Str(obj, "art"), pageIpx),
                HeadUrl: ResolveIpx(Str(obj, "head"), pageIpx),
                Traits: traits,
                Friends: friends,
                BondLevels: bonds,
                Loves: loves,
                Likes: likes,
                Dislikes: dislikes,
                Gifts: gifts,
                Keepsakes: keepsakes,
                JourneyGroups: journeyGroups,
                Houses: houses,
                Dream: dream);

            await WriteCacheAsync(cacheFile, detail, ct).ConfigureAwait(false);
            return detail;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "拉取 Gameta 友邻详情失败: {Slug}", safeSlug);
            return cached;
        }
    }

    private static List<GametaNeighborItemCard> ParseNeighborItems(JsonNode? node, Dictionary<string, string> ipxMap)
    {
        var list = new List<GametaNeighborItemCard>();
        if (node is not JsonArray arr) return list;
        foreach (var o in arr.OfType<JsonObject>())
        {
            string name = Str(o, "name") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;
            string kind = Str(o, "kind") ?? string.Empty;
            string pic = ResolveIpx(Str(o, "pic") ?? Str(o, "icon"), ipxMap);
            list.Add(new GametaNeighborItemCard(name, kind, pic));
        }
        return list;
    }

    #endregion

    #region 3. 星海地图 (Starsea Map)

    public async Task<GametaStarseaCatalog> GetStarseaZonesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = await TryReadCacheAsync<GametaStarseaCatalog>("starsea_catalog.json", ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && IsFresh(cached.UpdatedAt))
        {
            return cached with { FromCache = true };
        }

        try
        {
            var ipxMap = new Dictionary<string, string>(_globalIpxMap, StringComparer.OrdinalIgnoreCase);

            // 先拉星海地图主页面 HTML 以收集全星域站台图/地图底图的精确 IPX 映射
            string? hubHtml = await FetchStringOrNullAsync($"{BaseUrl}{LocaleBase}/starsea-map/", ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(hubHtml))
            {
                CollectIpxMap(hubHtml!, ipxMap);
                CollectIpxMap(hubHtml!, _globalIpxMap);
            }

            var zones = new List<GametaStarseaZone>();
            foreach (string zSlug in StarseaZoneSlugs)
            {
                var payloadTask = FetchStringWithRetryAsync($"{BaseUrl}{LocaleBase}/starsea-map/{zSlug}/_payload.json", ct);
                var zHtmlTask = FetchStringOrNullAsync($"{BaseUrl}{LocaleBase}/starsea-map/{zSlug}/", ct);
                await Task.WhenAll((Task)payloadTask, zHtmlTask).ConfigureAwait(false);

                var pageHtml = await zHtmlTask.ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(pageHtml))
                {
                    CollectIpxMap(pageHtml, ipxMap);
                    CollectIpxMap(pageHtml, _globalIpxMap);
                }

                var root = NuxtPayloadDecoder.Decode(await payloadTask.ConfigureAwait(false));
                var zObj = FindPrimaryDataObject(root);
                if (zObj is null) continue;

                double mw = 472, mh = 453;
                if (zObj["ratio"] is JsonArray ratioArr && ratioArr.Count >= 2)
                {
                    mw = DoubleVal(ratioArr[0]) ?? 472;
                    mh = DoubleVal(ratioArr[1]) ?? 453;
                }

                var encs = new List<GametaStarseaEncounter>();
                if (zObj["enc"] is JsonArray encArr)
                {
                    foreach (var eo in encArr.OfType<JsonObject>())
                    {
                        string ename = Str(eo, "name") ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(ename)) continue;
                        string excl = string.Empty;
                        if (eo["not"] is JsonArray notArr && notArr.Count > 0)
                        {
                            var parts = notArr.Select(x => x?.GetValue<string>() ?? "").Where(x => !string.IsNullOrWhiteSpace(x));
                            string joined = string.Join("、", parts);
                            if (!string.IsNullOrWhiteSpace(joined))
                                excl = $"（家园在{joined}时除外）";
                        }

                        encs.Add(new GametaStarseaEncounter(
                            Name: ename,
                            Slug: Str(eo, "slug") ?? string.Empty,
                            HeadUrl: ResolveIpx(Str(eo, "head"), ipxMap),
                            IsletText: Str(eo, "islet") ?? string.Empty,
                            ExclusionNote: excl));
                    }
                }

                var islets = new List<GametaStarseaIslet>();
                if (zObj["islets"] is JsonArray isArr)
                {
                    foreach (var io in isArr.OfType<JsonObject>())
                    {
                        var specs = new List<GametaStarseaAssetBadge>();
                        if (io["spec"] is JsonArray spArr)
                        {
                            foreach (var s in spArr.OfType<JsonObject>())
                            {
                                string sn = Str(s, "name") ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(sn))
                                    specs.Add(new GametaStarseaAssetBadge(sn, ResolveIpx(Str(s, "icon"), ipxMap), Int(s, "r") ?? 0));
                            }
                        }

                        var creGroups = new List<GametaStarseaCreatureGroup>();
                        if (io["cre"] is JsonArray crArr)
                        {
                            foreach (var cg in crArr.OfType<JsonObject>())
                            {
                                string catName = Str(cg, "name") ?? Str(cg, "kind") ?? Str(cg, "label") ?? "生物";
                                var items = new List<GametaStarseaAssetBadge>();
                                var listNode = cg["items"] ?? cg["list"] ?? cg["rows"];
                                if (listNode is JsonArray ciArr)
                                {
                                    foreach (var ci in ciArr.OfType<JsonObject>())
                                    {
                                        string cn = Str(ci, "name") ?? string.Empty;
                                        if (!string.IsNullOrWhiteSpace(cn))
                                            items.Add(new GametaStarseaAssetBadge(cn, ResolveIpx(Str(ci, "icon"), ipxMap), Int(ci, "r") ?? 0));
                                    }
                                }
                                if (items.Count > 0)
                                    creGroups.Add(new GametaStarseaCreatureGroup(catName, items));
                            }
                        }

                        var skillGroups = new List<GametaStarseaSkillGroup>();
                        if (io["skills"] is JsonArray skArr)
                        {
                            foreach (var sg in skArr.OfType<JsonObject>())
                            {
                                string skName = Str(sg, "name") ?? Str(sg, "label") ?? Str(sg, "skill") ?? string.Empty;
                                var nList = new List<GametaStarseaSkillNeighbor>();
                                var nNode = sg["neighbors"] ?? sg["items"] ?? sg["who"] ?? sg["list"];
                                if (nNode is JsonArray snArr)
                                {
                                    foreach (var sn in snArr.OfType<JsonObject>())
                                    {
                                        string nn = Str(sn, "name") ?? string.Empty;
                                        if (!string.IsNullOrWhiteSpace(nn))
                                            nList.Add(new GametaStarseaSkillNeighbor(
                                                nn,
                                                ResolveIpx(Str(sn, "head") ?? Str(sn, "icon"), ipxMap),
                                                Str(sn, "trait") ?? Str(sn, "tag") ?? Str(sn, "level") ?? string.Empty));
                                    }
                                }
                                if (nList.Count > 0)
                                    skillGroups.Add(new GametaStarseaSkillGroup(skName, nList));
                            }
                        }

                        bool later = BoolVal(io["later"]) ?? false;
                        islets.Add(new GametaStarseaIslet(
                            Id: Int(io, "id") ?? 0,
                            Slug: Str(io, "slug") ?? string.Empty,
                            Name: Str(io, "name") ?? string.Empty,
                            Style: Str(io, "style") ?? string.Empty,
                            PinIconUrl: ResolveIpx(Str(io, "pin"), ipxMap),
                            PhotoUrl: ResolveIpx(Str(io, "photo"), ipxMap),
                            XPercent: DoubleVal(io["x"]) ?? 50.0,
                            YPercent: DoubleVal(io["y"]) ?? 50.0,
                            OpenTiming: later ? "后续星海旅行解锁" : "第一次旅行起",
                            Specialties: specs,
                            CreatureGroups: creGroups,
                            SkillGroups: skillGroups));
                    }
                }

                zones.Add(new GametaStarseaZone(
                    Code: Str(zObj, "code") ?? zSlug,
                    Slug: zSlug,
                    Name: Str(zObj, "name") ?? zSlug,
                    ShortName: Str(zObj, "short") ?? zSlug,
                    StationImageUrl: ResolveIpx(Str(zObj, "station"), ipxMap),
                    MapImageUrl: ResolveIpx(Str(zObj, "map"), ipxMap),
                    MapWidth: mw,
                    MapHeight: mh,
                    Encounters: encs,
                    Islets: islets));
            }

            if (zones.Count > 0)
            {
                var catalog = new GametaStarseaCatalog(zones, DateTimeOffset.UtcNow, FromCache: false);
                await WriteCacheAsync("starsea_catalog.json", catalog, ct).ConfigureAwait(false);
                return catalog;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "拉取 Gameta 星海地图失败，尝试回退缓存");
        }

        return cached is not null
            ? cached with { FromCache = true }
            : new GametaStarseaCatalog([], DateTimeOffset.UtcNow, FromCache: false);
    }

    #endregion

    #region 4. 鲜花杂交 (Flower Breeding)

    public async Task<GametaFlowerBreedingCatalog> GetFlowerBreedingAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var cached = await TryReadCacheAsync<GametaFlowerBreedingCatalog>("flower_breeding.json", ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && IsFresh(cached.UpdatedAt))
        {
            return cached with { FromCache = true };
        }

        try
        {
            string html = await FetchStringWithRetryAsync($"{BaseUrl}{LocaleBase}/flowers/breeding/", ct).ConfigureAwait(false);
            CollectIpxMap(html, _globalIpxMap);

            string subtitle = string.Empty;
            var groups = new List<GametaFlowerBreedingGroup>();

            foreach (Match sec in SectionRegex.Matches(html))
            {
                string body = sec.Groups["body"].Value;
                if (string.IsNullOrWhiteSpace(subtitle) && body.Contains("星布谷地中所有可以杂交", StringComparison.Ordinal))
                {
                    var pm = Regex.Match(body, @"<p\b[^>]*>(?<p>.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                    if (pm.Success) subtitle = CleanText(pm.Groups["p"].Value);
                }

                if (!body.Contains("bf-trees", StringComparison.Ordinal))
                {
                    continue;
                }

                var h2m = H2Regex.Match(body);
                if (!h2m.Success) continue;

                string h2Html = h2m.Groups["val"].Value;
                string groupName = CleanText(h2Html);
                string shortName = groupName.Replace("杂交", "", StringComparison.Ordinal).Trim();
                string slug = string.Empty;
                var slugM = Regex.Match(h2Html, @"/flowers/(?<slug>[a-z0-9-]+)/", RegexOptions.IgnoreCase);
                if (slugM.Success) slug = slugM.Groups["slug"].Value;

                string faceIcon = string.Empty;
                var faceM = Regex.Match(body, @"<span\s+class=""face"">(?<f>.*?)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (faceM.Success) faceIcon = ExtractFirstImgSrc(faceM.Groups["f"].Value);

                var trees = new List<GametaBreedingTree>();
                foreach (Match tm in BreedingTreeRegex.Matches(body))
                {
                    double w = double.TryParse(tm.Groups["w"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pw) ? pw : 216;
                    double h = double.TryParse(tm.Groups["h"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ph) ? ph : 240;
                    string treeHtml = tm.Groups["inner"].Value;

                    var lines = new List<GametaBreedingLine>();
                    foreach (Match lm in SvgLineRegex.Matches(treeHtml))
                    {
                        if (TryD(lm.Groups["x1"].Value, out var x1)
                            && TryD(lm.Groups["y1"].Value, out var y1)
                            && TryD(lm.Groups["x2"].Value, out var x2)
                            && TryD(lm.Groups["y2"].Value, out var y2))
                        {
                            lines.Add(new GametaBreedingLine(x1, y1, x2, y2));
                        }
                    }

                    var nodes = new List<GametaBreedingNode>();
                    foreach (Match nm in BreedingNodeRegex.Matches(treeHtml))
                    {
                        double left = TryD(nm.Groups["left"].Value, out var pl) ? pl : 0;
                        double top = TryD(nm.Groups["top"].Value, out var pt) ? pt : 0;
                        string cls = nm.Groups["cls"].Value;
                        string quality = "q-grey";
                        if (cls.Contains("q-gold", StringComparison.OrdinalIgnoreCase)) quality = "q-gold";
                        else if (cls.Contains("q-purple", StringComparison.OrdinalIgnoreCase)) quality = "q-purple";
                        else if (cls.Contains("q-blue", StringComparison.OrdinalIgnoreCase)) quality = "q-blue";

                        string title = WebUtility.HtmlDecode(nm.Groups["title"].Value).Trim();
                        string label = CleanText(nm.Groups["label"].Value);
                        string imgUrl = ToFullUrl(ExtractFirstImgSrc(nm.Groups["imgpart"].Value));

                        nodes.Add(new GametaBreedingNode(left, top, label, title, quality, imgUrl));
                    }

                    if (nodes.Count > 0)
                    {
                        trees.Add(new GametaBreedingTree(w, h, lines, nodes));
                    }
                }

                if (trees.Count > 0)
                {
                    groups.Add(new GametaFlowerBreedingGroup(
                        Slug: string.IsNullOrWhiteSpace(slug) ? shortName : slug,
                        Name: groupName,
                        ShortName: shortName,
                        IconUrl: ToFullUrl(faceIcon),
                        Trees: trees));
                }
            }

            if (groups.Count > 0)
            {
                var catalog = new GametaFlowerBreedingCatalog(subtitle, groups, DateTimeOffset.UtcNow, FromCache: false);
                await WriteCacheAsync("flower_breeding.json", catalog, ct).ConfigureAwait(false);
                return catalog;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "拉取 Gameta 鲜花杂交失败，尝试回退缓存");
        }

        return cached is not null
            ? cached with { FromCache = true }
            : new GametaFlowerBreedingCatalog(string.Empty, [], DateTimeOffset.UtcNow, FromCache: false);
    }

    #endregion

    #region HTTP / Cache / Parse Helpers

    private async Task<string> FetchStringWithRetryAsync(string url, CancellationToken ct)
    {
        Exception? lastEx = null;
        for (int i = 0; i < 3; i++)
        {
            try
            {
                using var resp = await _httpClient.GetAsync(url, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastEx = ex;
                if (i < 2) await Task.Delay(300 * (i + 1), ct).ConfigureAwait(false);
            }
        }

        throw lastEx ?? new HttpRequestException($"Failed to fetch {url}");
    }

    private async Task<string?> FetchStringOrNullAsync(string url, CancellationToken ct)
    {
        try
        {
            return await FetchStringWithRetryAsync(url, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private bool IsFresh(DateTimeOffset updatedAt) => DateTimeOffset.UtcNow - updatedAt <= _cacheTtl;

    private async Task<T?> TryReadCacheAsync<T>(string fileName, CancellationToken ct) where T : class
    {
        try
        {
            string path = Path.Combine(_cacheDir, fileName);
            if (!File.Exists(path)) return null;
            string json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(json, CacheJsonOptions);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private async Task WriteCacheAsync<T>(string fileName, T data, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_cacheDir);
            string path = Path.Combine(_cacheDir, fileName);
            string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string json = JsonSerializer.Serialize(data, CacheJsonOptions);
            try
            {
                await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "写入 Gameta 缓存失败: {File}", fileName);
        }
    }

    private static void CollectIpxMap(string html, IDictionary<string, string> target)
    {
        foreach (Match m in IpxUrlRegex.Matches(html))
        {
            string url = WebUtility.HtmlDecode(m.Groups["url"].Value);
            string rel = m.Groups["rel"].Value;
            string full = ToFullUrl(url);

            if (!target.TryGetValue(rel, out var existing) || ScoreIpxUrl(full) > ScoreIpxUrl(existing))
            {
                target[rel] = full;
            }
        }
    }

    private static int ScoreIpxUrl(string url)
    {
        // 优先选择清晰度适中的变体（例如 w_260 / s_800x450 / w_120 > w_20）
        var wm = Regex.Match(url, @"(?:w_|s_)(\d+)");
        if (wm.Success && int.TryParse(wm.Groups[1].Value, out int w))
        {
            return w;
        }
        return 100;
    }

    private static string ResolveIpx(string? relPath, IDictionary<string, string> ipxMap)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return string.Empty;
        string trimmed = relPath.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (ipxMap.TryGetValue(trimmed, out var exact))
        {
            return exact;
        }

        if (trimmed.StartsWith("/petit-planet/", StringComparison.OrdinalIgnoreCase))
        {
            return ToFullUrl(trimmed);
        }

        // 回退构造通用 IPX URL
        return $"{BaseUrl}/petit-planet/_ipx/q_80{(trimmed.StartsWith('/') ? trimmed : "/" + trimmed)}";
    }

    private static JsonObject? FindPrimaryDataObject(JsonNode? root)
    {
        if (root is not JsonObject ro) return null;
        if (ro["data"] is not JsonObject dataObj) return null;
        foreach (var kv in dataObj)
        {
            if (kv.Value is JsonObject itemObj)
            {
                return itemObj;
            }
        }
        return null;
    }

    private static string ExtractFirstImgSrc(string html)
    {
        var m = ImgSrcRegex.Match(html);
        return m.Success ? WebUtility.HtmlDecode(m.Groups["src"].Value) : string.Empty;
    }

    private static string ExtractImgSrcByClass(string html, string cssClass)
    {
        foreach (Match m in ImgWithClassRegex.Matches(html))
        {
            string attrs = m.Groups["attrs"].Value;
            if (Regex.IsMatch(attrs, $@"\bclass=""[^""]*\b{Regex.Escape(cssClass)}\b[^""]*""", RegexOptions.IgnoreCase))
            {
                var sm = Regex.Match(attrs, @"\bsrc=""(?<src>[^""]+)""", RegexOptions.IgnoreCase);
                if (sm.Success) return WebUtility.HtmlDecode(sm.Groups["src"].Value);
            }
        }
        return ExtractFirstImgSrc(html);
    }

    private static string ExtractSpanByClass(string html, string cssClass)
    {
        var m = Regex.Match(
            html,
            $@"<span\b[^>]*class=""[^""]*\b{Regex.Escape(cssClass)}\b[^""]*""[^>]*>(?<val>.*?)</span>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return m.Success ? CleanText(m.Groups["val"].Value) : string.Empty;
    }

    private static string CleanText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        string noTags = HtmlTagRegex.Replace(html, " ");
        string decoded = WebUtility.HtmlDecode(noTags);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }

    private static string ToFullUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        string clean = WebUtility.HtmlDecode(url).Trim();
        if (clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return clean;
        }
        return BaseUrl + (clean.StartsWith('/') ? clean : "/" + clean);
    }

    private static string SanitizeSlug(string slug) =>
        Regex.Replace(slug.Trim().Trim('/'), @"[^a-zA-Z0-9\-_]", "");

    private static string? Str(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return node.ToString();
    }

    private static int? Int(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
            if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var si)) return si;
        }
        return null;
    }

    private static double? DoubleVal(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var sd)) return sd;
        }
        return null;
    }

    private static bool? BoolVal(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        return null;
    }

    private static bool TryD(string s, out double val) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    #endregion
}
