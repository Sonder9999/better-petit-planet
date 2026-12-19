using System.Net;
using BetterPetitPlanet.Integrations.Contracts;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed partial class GametaWikiDataService
{
    private async Task<List<WikiItemSummary>?> FetchCategoryItemsFromRemoteAsync(
        WikiCategory category,
        CancellationToken ct)
    {
        string categorySlug = GametaDiskCache.GetCategorySlug(category);
        bool anyNetworkSuccess = false;

        // 1. 优先尝试分类 _payload.json（部分分类或未来版本会在 payload data 中携带列表）
        string payloadURL = BuildCategoryPayloadURL(categorySlug, useLocale: true);
        string? payloadJson = await FetchStringOrNullAsync(payloadURL, ct).ConfigureAwait(false);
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
        string pageURL = BuildCategoryPageURL(categorySlug, useLocale: true);
        string? html = await FetchStringOrNullAsync(pageURL, ct).ConfigureAwait(false);
        if (html is null && !string.IsNullOrWhiteSpace(_options.Locale))
        {
            string fallbackPageURL = BuildCategoryPageURL(categorySlug, useLocale: false);
            html = await FetchStringOrNullAsync(fallbackPageURL, ct).ConfigureAwait(false);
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

    private async Task<string?> FetchStringOrNullAsync(string url, CancellationToken ct)
    {
        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept-Language", _options.Locale);
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/html;q=0.9, */*;q=0.8");

            using var response = await _HTTPClient.SendAsync(request, ct).ConfigureAwait(false);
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

    private string BuildCategoryPageURL(string categorySlug, bool useLocale)
    {
        string prefix = BuildRoutePrefix(useLocale);
        return CombineURL(_options.BaseURL, $"{prefix}/{categorySlug}/");
    }

    private string BuildCategoryPayloadURL(string categorySlug, bool useLocale)
    {
        string prefix = BuildRoutePrefix(useLocale);
        return CombineURL(_options.BaseURL, $"{prefix}/{categorySlug}/_payload.json");
    }

    private string BuildDetailPayloadURL(string categorySlug, string slug, bool useLocale)
    {
        string prefix = BuildRoutePrefix(useLocale);
        return CombineURL(_options.BaseURL, $"{prefix}/{categorySlug}/{slug}/_payload.json");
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

    private string ResolveAssetURL(string rawPath)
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

        string baseURL = _options.BaseURL.TrimEnd('/');
        if (rawPath.StartsWith("/petit-planet/", StringComparison.OrdinalIgnoreCase))
        {
            return $"{baseURL}{rawPath}";
        }

        string basePath = _options.BasePath.Trim('/');
        string trimmedPath = rawPath.TrimStart('/');
        return $"{baseURL}/{basePath}/{trimmedPath}";
    }

    private static string CombineURL(string baseURL, string path)
    {
        return $"{baseURL.TrimEnd('/')}/{path.TrimStart('/')}";
    }
}
