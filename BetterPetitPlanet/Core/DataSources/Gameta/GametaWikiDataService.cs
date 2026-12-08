using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace BetterPetitPlanet.Core.DataSources.Gameta;

public sealed class GametaWikiDataService : IWikiDataService, IDisposable
{
    private static readonly Regex SectionRegex = new(
        @"<section\b[^>]*>(?<body>.*?)</section>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SectionHeadingRegex = new(
        @"<h2\b[^>]*>(?<title>.*?)</h2>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AnchorCardRegex = new(
        @"<a\b[^>]*\bhref\s*=\s*[""'](?<href>/petit-planet/(?:zh-hans/)?(?<cat>[a-z0-9-]+)/(?<slug>[a-z0-9-]+)/?)[""'][^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ImageSrcRegex = new(
        @"<img\b[^>]*\bsrc\s*=\s*[""'](?<src>[^""']+)[""'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex CardNameRegex = new(
        @"<span\b[^>]*class\s*=\s*[""'][^""']*\bcb-name\b[^""']*[""'][^>]*>(?<val>.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex CardNickRegex = new(
        @"<span\b[^>]*class\s*=\s*[""'][^""']*\bcb-nick\b[^""']*[""'][^>]*>(?<val>.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex CardChipRegex = new(
        @"<span\b[^>]*class\s*=\s*[""'][^""']*\bchip-b\b[^""']*[""'][^>]*>(?<val>.*?)</span>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly GametaWikiOptions _options;
    private readonly GametaDiskCache _diskCache;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly SemaphoreSlim _messagesLock = new(1, 1);
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<GametaWikiDataService>? _logger;

    private GametaI18nCatalog? _messages;

    public GametaWikiDataService(
        GametaWikiOptions? options = null,
        HttpClient? httpClient = null,
        ILogger<GametaWikiDataService>? logger = null,
        Func<DateTimeOffset>? clock = null)
    {
        _options = options ?? new GametaWikiOptions();
        _logger = logger;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _diskCache = new GametaDiskCache(_options.CacheDirectory, _options.CacheTtl, _clock);

        int maxConcurrency = Math.Max(1, _options.MaxConcurrency);
        _concurrencyGate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = _options.RequestTimeout
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<GametaI18nCatalog> GetI18nCatalogAsync(CancellationToken ct = default)
    {
        if (_messages is not null)
        {
            return _messages;
        }

        await _messagesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_messages is not null)
            {
                return _messages;
            }

            if (string.IsNullOrWhiteSpace(_options.MessagesPath))
            {
                _messages = GametaI18nCatalog.Empty;
                return _messages;
            }

            string url = CombineUrl(_options.BaseUrl, _options.MessagesPath);
            string? json = await FetchStringOrNullAsync(url, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    _messages = GametaI18nCatalog.Parse(json, _options.Locale);
                    return _messages;
                }
                catch (JsonException ex)
                {
                    _logger?.LogWarning(ex, "Failed to parse Gameta i18n messages.json.");
                }
            }

            _messages = GametaI18nCatalog.Empty;
            return _messages;
        }
        finally
        {
            _messagesLock.Release();
        }
    }

    public async Task<WikiSyncResult> SyncCategoryAsync(
        WikiCategory category,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var (cached, isFresh) = await _diskCache.TryReadAsync(category, ct).ConfigureAwait(false);
        if (!forceRefresh && cached is not null && isFresh)
        {
            return new WikiSyncResult(category, cached.Items.Count, cached.UpdatedAt, FromCache: true);
        }

        await GetI18nCatalogAsync(ct).ConfigureAwait(false);

        try
        {
            var fetchedItems = await FetchCategoryItemsFromRemoteAsync(category, ct).ConfigureAwait(false);
            if (fetchedItems is not null)
            {
                var updatedAt = _clock();
                var envelope = new GametaCachedCategory
                {
                    Category = category,
                    UpdatedAt = updatedAt,
                    Items = fetchedItems,
                    Details = cached?.Details ?? new Dictionary<string, WikiItemDetail>(StringComparer.OrdinalIgnoreCase)
                };
                await _diskCache.WriteAsync(envelope, ct).ConfigureAwait(false);
                return new WikiSyncResult(category, fetchedItems.Count, updatedAt, FromCache: false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to sync Gameta category {Category}; attempting cache fallback.", category);
        }

        if (cached is not null)
        {
            return new WikiSyncResult(category, cached.Items.Count, cached.UpdatedAt, FromCache: true);
        }

        return new WikiSyncResult(category, 0, _clock(), FromCache: false);
    }

    public async Task<IReadOnlyList<WikiItemSummary>> GetItemsAsync(
        WikiCategory category,
        string? search = null,
        CancellationToken ct = default)
    {
        var (cached, isFresh) = await _diskCache.TryReadAsync(category, ct).ConfigureAwait(false);
        if (cached is null || !isFresh)
        {
            await SyncCategoryAsync(category, forceRefresh: false, ct).ConfigureAwait(false);
            (cached, _) = await _diskCache.TryReadAsync(category, ct).ConfigureAwait(false);
        }

        IReadOnlyList<WikiItemSummary> items = cached?.Items ?? (IReadOnlyList<WikiItemSummary>)Array.Empty<WikiItemSummary>();
        if (string.IsNullOrWhiteSpace(search))
        {
            return items;
        }

        string keyword = search.Trim();
        return items
            .Where(item =>
                item.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.Slug.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.SubCategory.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.RarityOrTag.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || item.ShortNote.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<WikiItemDetail?> GetItemDetailAsync(
        WikiCategory category,
        string slug,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        string normalizedSlug = slug.Trim().Trim('/');
        var (cached, isFresh) = await _diskCache.TryReadAsync(category, ct).ConfigureAwait(false);
        if (isFresh && cached is not null && cached.Details.TryGetValue(normalizedSlug, out var freshDetail))
        {
            return freshDetail;
        }

        await GetI18nCatalogAsync(ct).ConfigureAwait(false);

        try
        {
            string categorySlug = GametaDiskCache.GetCategorySlug(category);
            string localizedUrl = BuildDetailPayloadUrl(categorySlug, normalizedSlug, useLocale: true);
            string? payloadJson = await FetchStringOrNullAsync(localizedUrl, ct).ConfigureAwait(false);

            JsonObject? detailObj = ExtractPrimaryDetailObject(payloadJson);
            if (detailObj is null && !string.IsNullOrWhiteSpace(_options.Locale))
            {
                string fallbackUrl = BuildDetailPayloadUrl(categorySlug, normalizedSlug, useLocale: false);
                payloadJson = await FetchStringOrNullAsync(fallbackUrl, ct).ConfigureAwait(false);
                detailObj = ExtractPrimaryDetailObject(payloadJson);
            }

            if (detailObj is not null)
            {
                var detail = MapItemDetail(category, normalizedSlug, detailObj);
                var envelope = cached ?? new GametaCachedCategory
                {
                    Category = category,
                    UpdatedAt = _clock(),
                    Items = new List<WikiItemSummary>(),
                    Details = new Dictionary<string, WikiItemDetail>(StringComparer.OrdinalIgnoreCase)
                };
                envelope.Details[normalizedSlug] = detail;
                try
                {
                    await _diskCache.WriteAsync(envelope, ct).ConfigureAwait(false);
                }
                catch (Exception cacheEx) when (cacheEx is not OperationCanceledException)
                {
                    _logger?.LogWarning(cacheEx, "Failed to persist Gameta detail cache for {Category}/{Slug}.", category, normalizedSlug);
                }
                return detail;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Failed to fetch Gameta item detail {Category}/{Slug}; attempting cache fallback.",
                category,
                normalizedSlug);
        }

        if (cached is not null && cached.Details.TryGetValue(normalizedSlug, out var staleDetail))
        {
            return staleDetail;
        }

        return null;
    }

    private async Task<List<WikiItemSummary>?> FetchCategoryItemsFromRemoteAsync(
        WikiCategory category,
        CancellationToken ct)
    {
        string categorySlug = GametaDiskCache.GetCategorySlug(category);
        bool anyNetworkSuccess = false;

        // 1. 优先尝试分类 _payload.json（部分分类或未来版本会在 payload data 中携带列表）
        string payloadUrl = BuildCategoryPayloadUrl(categorySlug, useLocale: true);
        string? payloadJson = await FetchStringOrNullAsync(payloadUrl, ct).ConfigureAwait(false);
        if (payloadJson is not null)
        {
            anyNetworkSuccess = true;
            var payloadItems = ParseCategoryItemsFromPayload(category, payloadJson);
            if (payloadItems.Count > 0)
            {
                return payloadItems;
            }
        }

        // 2. 拉取分类 HTML 页面，提取 __NUXT_DATA__ 或静态预渲染卡片
        string pageUrl = BuildCategoryPageUrl(categorySlug, useLocale: true);
        string? html = await FetchStringOrNullAsync(pageUrl, ct).ConfigureAwait(false);
        if (html is null && !string.IsNullOrWhiteSpace(_options.Locale))
        {
            string fallbackPageUrl = BuildCategoryPageUrl(categorySlug, useLocale: false);
            html = await FetchStringOrNullAsync(fallbackPageUrl, ct).ConfigureAwait(false);
        }

        if (html is not null)
        {
            anyNetworkSuccess = true;
            var nuxtData = NuxtPayloadDecoder.ExtractNuxtDataFromHtml(html);
            var fromNuxtData = ParseCategoryItemsFromNode(category, nuxtData);
            if (fromNuxtData.Count > 0)
            {
                return fromNuxtData;
            }

            var fromHtmlCards = ParseCategoryItemsFromHtml(category, categorySlug, html);
            if (fromHtmlCards.Count > 0)
            {
                return fromHtmlCards;
            }
        }

        return anyNetworkSuccess ? new List<WikiItemSummary>() : null;
    }

    private List<WikiItemSummary> ParseCategoryItemsFromPayload(WikiCategory category, string payloadJson)
    {
        try
        {
            var decoded = NuxtPayloadDecoder.Decode(payloadJson);
            return ParseCategoryItemsFromNode(category, decoded);
        }
        catch (JsonException)
        {
            return new List<WikiItemSummary>();
        }
    }

    private List<WikiItemSummary> ParseCategoryItemsFromNode(WikiCategory category, JsonNode? rootNode)
    {
        var results = new List<WikiItemSummary>();
        if (rootNode is not JsonObject rootObj)
        {
            return results;
        }

        JsonObject? dataObj = rootObj["data"] as JsonObject;
        if (dataObj is null)
        {
            return results;
        }

        var seenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in dataObj)
        {
            CollectSummariesFromNode(category, kv.Value, results, seenSlugs);
        }

        return results;
    }

    private void CollectSummariesFromNode(
        WikiCategory category,
        JsonNode? node,
        List<WikiItemSummary> results,
        HashSet<string> seenSlugs)
    {
        if (node is JsonArray array)
        {
            foreach (var elem in array)
            {
                if (elem is JsonObject obj && LooksLikeItemObject(obj))
                {
                    var summary = MapItemSummary(category, obj);
                    if (seenSlugs.Add(summary.Slug))
                    {
                        results.Add(summary);
                    }
                }
            }
        }
        else if (node is JsonObject obj)
        {
            if (LooksLikeItemObject(obj))
            {
                var summary = MapItemSummary(category, obj);
                if (seenSlugs.Add(summary.Slug))
                {
                    results.Add(summary);
                }
                return;
            }

            foreach (var prop in obj)
            {
                if (prop.Value is JsonArray or JsonObject)
                {
                    CollectSummariesFromNode(category, prop.Value, results, seenSlugs);
                }
            }
        }
    }

    private static bool LooksLikeItemObject(JsonObject obj)
    {
        bool hasSlug = !string.IsNullOrWhiteSpace(GetString(obj, "slug"));
        bool hasName = !string.IsNullOrWhiteSpace(GetString(obj, "name"));
        return hasSlug && hasName;
    }

    private List<WikiItemSummary> ParseCategoryItemsFromHtml(WikiCategory category, string categorySlug, string html)
    {
        var results = new List<WikiItemSummary>();
        var seenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string fallbackSubCategory = _messages?.GetCategoryDisplayName(category) ?? categorySlug;

        MatchCollection sections = SectionRegex.Matches(html);
        if (sections.Count > 0)
        {
            foreach (Match section in sections)
            {
                string body = section.Groups["body"].Value;
                string sectionTitle = CleanHtmlText(SectionHeadingRegex.Match(body).Groups["title"].Value);
                string subCategory = string.IsNullOrWhiteSpace(sectionTitle) ? fallbackSubCategory : sectionTitle;
                ExtractCardsFromHtmlFragment(category, categorySlug, body, subCategory, results, seenSlugs);
            }
        }

        if (results.Count == 0)
        {
            ExtractCardsFromHtmlFragment(category, categorySlug, html, fallbackSubCategory, results, seenSlugs);
        }

        return results;
    }

    private void ExtractCardsFromHtmlFragment(
        WikiCategory category,
        string categorySlug,
        string fragment,
        string subCategory,
        List<WikiItemSummary> results,
        HashSet<string> seenSlugs)
    {
        foreach (Match match in AnchorCardRegex.Matches(fragment))
        {
            string matchedCat = match.Groups["cat"].Value;
            if (!string.Equals(matchedCat, categorySlug, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string slug = match.Groups["slug"].Value.Trim();
            if (string.IsNullOrWhiteSpace(slug)
                || slug.Equals("_payload.json", StringComparison.OrdinalIgnoreCase)
                || !seenSlugs.Add(slug))
            {
                continue;
            }

            string inner = match.Groups["inner"].Value;
            string name = CleanHtmlText(CardNameRegex.Match(inner).Groups["val"].Value);
            if (string.IsNullOrWhiteSpace(name))
            {
                name = CleanHtmlText(inner);
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                name = slug;
            }

            string nick = CleanHtmlText(CardNickRegex.Match(inner).Groups["val"].Value)
                .Trim('\u201C', '\u201D', '"', '\'');
            string chip = CleanHtmlText(CardChipRegex.Match(inner).Groups["val"].Value);
            string rawImg = WebUtility.HtmlDecode(ImageSrcRegex.Match(inner).Groups["src"].Value);
            string iconUrl = ResolveAssetUrl(rawImg);

            results.Add(new WikiItemSummary(
                Id: slug,
                Slug: slug,
                Category: category,
                Name: name,
                SubCategory: subCategory,
                RarityOrTag: chip,
                IconUrl: iconUrl,
                SellPrice: null,
                ShortNote: nick));
        }
    }

    private JsonObject? ExtractPrimaryDetailObject(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        JsonNode? decoded;
        try
        {
            decoded = NuxtPayloadDecoder.Decode(payloadJson);
        }
        catch (JsonException)
        {
            return null;
        }

        if (decoded is not JsonObject rootObj || rootObj["data"] is not JsonObject dataObj)
        {
            return null;
        }

        foreach (var kv in dataObj)
        {
            if (kv.Value is JsonObject entryObj && entryObj.Count > 0)
            {
                return entryObj;
            }
        }

        return null;
    }

    private WikiItemSummary MapItemSummary(WikiCategory category, JsonObject obj, string? fallbackSlug = null)
    {
        string slug = FirstNonEmpty(GetString(obj, "slug"), fallbackSlug) ?? string.Empty;
        string id = FirstNonEmpty(GetScalarString(obj, "id"), slug) ?? string.Empty;
        string name = FirstNonEmpty(GetString(obj, "name"), slug) ?? string.Empty;

        string subCategory = FirstNonEmpty(
            GetString(obj, "groupName"),
            GetString(obj, "galaxy"),
            GetString(obj, "type"),
            GetString(obj, "category"),
            _messages?.GetCategoryDisplayName(category)) ?? string.Empty;

        string rarityOrTag = FirstNonEmpty(
            GetString(obj, "rarity"),
            GetString(obj, "kind"),
            GetNestedString(obj, "bday", "short"),
            GetString(obj, "cookware")) ?? string.Empty;

        string iconPath = FirstNonEmpty(
            GetString(obj, "pic"),
            GetString(obj, "head"),
            GetString(obj, "art"),
            GetString(obj, "icon")) ?? string.Empty;
        string iconUrl = ResolveAssetUrl(iconPath);

        int? sellPrice = GetNullableInt(obj, "sell")
            ?? GetNullableInt(obj, "price")
            ?? GetNestedNullableInt(obj, "facts", "sell");

        string shortNote = FirstNonEmpty(
            GetString(obj, "nick"),
            GetString(obj, "line"),
            GetString(obj, "planet"),
            GetString(obj, "desc")) ?? string.Empty;

        return new WikiItemSummary(
            Id: id,
            Slug: slug,
            Category: category,
            Name: name,
            SubCategory: subCategory,
            RarityOrTag: rarityOrTag,
            IconUrl: iconUrl,
            SellPrice: sellPrice,
            ShortNote: shortNote);
    }

    private WikiItemDetail MapItemDetail(WikiCategory category, string slug, JsonObject obj)
    {
        var summary = MapItemSummary(category, obj, slug);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var ingredientsOrSources = new List<string>();

        // 友邻特有字段
        AddIfPresent(attributes, "昵称", GetString(obj, "nick"));
        AddIfPresent(attributes, "星系", GetString(obj, "galaxy"));
        AddIfPresent(attributes, "星球", GetString(obj, "planet"));
        AddIfPresent(attributes, "生日", GetNestedString(obj, "bday", "long") ?? GetNestedString(obj, "bday", "short"));
        AddIfPresent(attributes, "作息", GetString(obj, "schedule"));
        AddJoinedNamesIfPresent(attributes, "特质", obj["traits"]);
        AddJoinedNamesIfPresent(attributes, "喜欢", obj["likes"]);
        AddJoinedNamesIfPresent(attributes, "讨厌", obj["dislikes"]);

        // 菜谱与其他条目特有字段
        AddIfPresent(attributes, "分组", GetString(obj, "groupName"));
        AddIfPresent(attributes, "类别", GetString(obj, "type"));
        AddIfPresent(attributes, "厨具", GetString(obj, "cookware"));
        if (obj["facts"] is JsonObject facts)
        {
            AddIfPresent(attributes, "口味", GetString(facts, "taste"));
            AddIfPresent(attributes, "烹饪耗时(秒)", GetScalarString(facts, "seconds"));
            AddIfPresent(attributes, "体力恢复", GetScalarString(facts, "energy"));
            AddIfPresent(attributes, "售价", GetScalarString(facts, "sell"));
            AddIfPresent(attributes, "厨师等级", GetScalarString(facts, "chef"));
        }

        // 通用字段补充
        AddIfPresent(attributes, "稀有度", GetString(obj, "rarity"));
        AddIfPresent(attributes, "地点", GetString(obj, "location"));
        AddIfPresent(attributes, "时段", GetString(obj, "time"));
        AddIfPresent(attributes, "天气", GetString(obj, "weather"));

        // 原料 / 最爱礼物 / 获取方式
        if (obj["ings"] is JsonArray ings)
        {
            foreach (var node in ings)
            {
                if (node is JsonObject ingObj)
                {
                    string? ingName = GetString(ingObj, "name");
                    int? qty = GetNullableInt(ingObj, "n");
                    if (!string.IsNullOrWhiteSpace(ingName))
                    {
                        ingredientsOrSources.Add(qty.HasValue && qty.Value > 0 ? $"{ingName} x{qty.Value}" : ingName);
                    }
                }
            }
        }

        if (obj["loves"] is JsonArray loves)
        {
            foreach (var node in loves)
            {
                if (node is JsonObject loveObj)
                {
                    string? loveName = GetString(loveObj, "name");
                    if (!string.IsNullOrWhiteSpace(loveName))
                    {
                        ingredientsOrSources.Add(loveName);
                    }
                }
            }
        }

        if (obj["ways"] is JsonArray ways)
        {
            foreach (var node in ways)
            {
                if (node is JsonObject wayObj)
                {
                    string? head = GetString(wayObj, "head");
                    if (!string.IsNullOrWhiteSpace(head))
                    {
                        ingredientsOrSources.Add(head);
                    }
                }
            }
        }

        string description = FirstNonEmpty(
            GetString(obj, "lead"),
            GetString(obj, "desc"),
            GetString(obj, "line")) ?? string.Empty;

        return new WikiItemDetail(
            Summary: summary,
            Attributes: attributes,
            IngredientsOrSources: ingredientsOrSources,
            Description: description);
    }

    private async Task<string?> FetchStringOrNullAsync(string url, CancellationToken ct)
    {
        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/html;q=0.9, */*;q=0.8");

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private string BuildCategoryPageUrl(string categorySlug, bool useLocale)
    {
        string prefix = BuildRoutePrefix(useLocale);
        return CombineUrl(_options.BaseUrl, $"{prefix}/{categorySlug}/");
    }

    private string BuildCategoryPayloadUrl(string categorySlug, bool useLocale)
    {
        string prefix = BuildRoutePrefix(useLocale);
        return CombineUrl(_options.BaseUrl, $"{prefix}/{categorySlug}/_payload.json");
    }

    private string BuildDetailPayloadUrl(string categorySlug, string slug, bool useLocale)
    {
        string prefix = BuildRoutePrefix(useLocale);
        return CombineUrl(_options.BaseUrl, $"{prefix}/{categorySlug}/{slug}/_payload.json");
    }

    private string BuildRoutePrefix(bool useLocale)
    {
        string basePath = _options.BasePath.Trim('/');
        if (useLocale && !string.IsNullOrWhiteSpace(_options.Locale))
        {
            return $"/{basePath}/{_options.Locale.Trim('/')}";
        }

        return $"/{basePath}";
    }

    private string ResolveAssetUrl(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        if (rawPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || rawPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return rawPath;
        }

        string baseUrl = _options.BaseUrl.TrimEnd('/');
        if (rawPath.StartsWith("/petit-planet/", StringComparison.OrdinalIgnoreCase))
        {
            return $"{baseUrl}{rawPath}";
        }

        string basePath = _options.BasePath.Trim('/');
        string trimmedPath = rawPath.TrimStart('/');
        return $"{baseUrl}/{basePath}/{trimmedPath}";
    }

    private static string CombineUrl(string baseUrl, string path)
    {
        return $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
    }

    private static string CleanHtmlText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string stripped = HtmlTagRegex.Replace(raw, string.Empty);
        string decoded = WebUtility.HtmlDecode(stripped);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }

    private static string? GetString(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue val && val.TryGetValue<string>(out string? str))
        {
            return str;
        }

        return null;
    }

    private static string? GetScalarString(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue val)
        {
            return null;
        }

        if (val.TryGetValue<string>(out string? str))
        {
            return str;
        }

        if (val.TryGetValue<long>(out long longVal))
        {
            return longVal.ToString(CultureInfo.InvariantCulture);
        }

        if (val.TryGetValue<double>(out double dblVal))
        {
            return dblVal.ToString(CultureInfo.InvariantCulture);
        }

        if (val.TryGetValue<bool>(out bool boolVal))
        {
            return boolVal ? "true" : "false";
        }

        return null;
    }

    private static string? GetNestedString(JsonObject obj, string parentKey, string childKey)
    {
        return obj[parentKey] is JsonObject child ? GetString(child, childKey) : null;
    }

    private static int? GetNullableInt(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue val)
        {
            return null;
        }

        if (val.TryGetValue<int>(out int intVal))
        {
            return intVal;
        }

        if (val.TryGetValue<long>(out long longVal) && longVal is >= int.MinValue and <= int.MaxValue)
        {
            return (int)longVal;
        }

        if (val.TryGetValue<string>(out string? str) && int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static int? GetNestedNullableInt(JsonObject obj, string parentKey, string childKey)
    {
        return obj[parentKey] is JsonObject child ? GetNullableInt(child, childKey) : null;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static void AddIfPresent(Dictionary<string, string> dict, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            dict[label] = value.Trim();
        }
    }

    private static void AddJoinedNamesIfPresent(Dictionary<string, string> dict, string label, JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count == 0)
        {
            return;
        }

        var names = new List<string>();
        foreach (var item in arr)
        {
            if (item is JsonObject obj)
            {
                string? name = GetString(obj, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name.Trim());
                }
            }
            else if (item is JsonValue val && val.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text))
            {
                names.Add(text.Trim());
            }
        }

        if (names.Count > 0)
        {
            dict[label] = string.Join("、", names);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _concurrencyGate.Dispose();
        _messagesLock.Dispose();
    }
}
