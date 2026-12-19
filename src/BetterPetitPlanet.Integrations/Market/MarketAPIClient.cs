using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Integrations.Mihoyo;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Integrations.Market;

public sealed class MarketAPIClient(ConfigAwareMihoyoCookieProvider cookies, MihoyoMarketOptions options,
    HttpClient client, ILogger<MarketAPIClient>? logger = null) : IMarketService
{
    private const string MarketBasePath = "/event/hyg_wet_market";
    private static readonly JsonSerializerOptions JSONOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    public bool HasConfiguredCookie => cookies.GetCookieHeader().HasCookie;
    [JsonIgnore]
    public string EffectiveCookieHeader => cookies.GetCookieHeader().CookieHeader;

    public CookieParseResult ApplyCookie(string rawCookieOrJSON)
    {
        var parsed = MarketCookieParser.Parse(rawCookieOrJSON, onlyMihoyo: true);
        if (!parsed.HasAuthToken)
            return parsed;
        try { cookies.SaveCookies(parsed.Cookies); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            logger?.LogWarning("Market.CookieWriteFailed ErrorType={ErrorType}", error.GetType().Name);
            return MarketCookieParser.Failed("Market.CookieWriteFailed");
        }
        return parsed;
    }

    public void ClearCookie() => cookies.ClearCookie();

    public async Task<MarketLoginInfo> GetLoginInfoAsync(CancellationToken cancellationToken = default)
    {
        var (biz, lang) = GetBizAndLang();
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string url = $"{options.APIBaseURL.TrimEnd('/')}/common/badge/v1/login/info?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}&ts={ts}";
        var data = await SendGetAsync<MarketLoginInfo>(url, cancellationToken).ConfigureAwait(false);
        return data ?? new MarketLoginInfo();
    }

    public async Task<MarketHomeData> GetShopHomeAsync(CancellationToken cancellationToken = default)
    {
        var (biz, lang) = GetBizAndLang();
        string url = $"{options.APIBaseURL.TrimEnd('/')}{MarketBasePath}/shop/home?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}";
        var data = await SendGetAsync<MarketHomeData>(url, cancellationToken).ConfigureAwait(false);
        return data ?? new MarketHomeData();
    }

    public async Task<IReadOnlyList<MarketFilterOption>> GetAllFilterOptionsAsync(
        MarketBoardType boardType,
        CancellationToken cancellationToken = default)
    {
        var (biz, lang) = GetBizAndLang();
        string dictType = boardType.ToFilterDictType();
        var merged = new List<MarketFilterOption>();
        var seenIds = new HashSet<long>();

        int offset = 0;
        const int limit = 20;
        const int maxPages = 25; // 安全上限：最多拉取 500 个动态作物品类

        for (int page = 0; page < maxPages; page++)
        {
            string url =
                $"{options.APIBaseURL.TrimEnd('/')}{MarketBasePath}/market/filter_options?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}&dict_type={Uri.EscapeDataString(dictType)}&offset={offset}&limit={limit}";

            var result = await SendGetAsync<MarketFilterOptionsPage>(url, cancellationToken).ConfigureAwait(false);
            if (result?.Items == null || result.Items.Count == 0)
            {
                break;
            }

            foreach (var item in result.Items)
            {
                if (item.Id > 0 && seenIds.Add(item.Id))
                {
                    merged.Add(item);
                }
            }

            if (!result.HasMore)
            {
                break;
            }

            int nextOffset = result.Offset > offset ? result.Offset : offset + result.Items.Count;
            if (nextOffset <= offset)
            {
                break;
            }

            offset = nextOffset;
        }

        return merged;
    }

    public async Task<MarketListData> GetMarketListAsync(
        MarketBoardType boardType,
        long filterItemId = 0,
        CancellationToken cancellationToken = default)
    {
        var (biz, lang) = GetBizAndLang();
        string typeParam = boardType.ToListQueryValue();
        string url =
            $"{options.APIBaseURL.TrimEnd('/')}{MarketBasePath}/market/list?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}&type={Uri.EscapeDataString(typeParam)}&filter_item_id={filterItemId}";
        var data = await SendGetAsync<MarketListData>(url, cancellationToken).ConfigureAwait(false);
        return data ?? new MarketListData();
    }

    public async Task<MarketListData> ScanMultipleBatchesAsync(
        MarketBoardType boardType,
        long filterItemId = 0,
        int batchCount = 3,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        int clampedBatches = Math.Clamp(batchCount, 1, 8);
        var dedup = new Dictionary<string, MarketEntry>(StringComparer.Ordinal);
        var aggregate = new MarketListData();

        for (int i = 0; i < clampedBatches; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var batch = await GetMarketListAsync(boardType, filterItemId, cancellationToken).ConfigureAwait(false);
            if (i == 0)
            {
                aggregate.PageSize = batch.PageSize;
                aggregate.CurBatchId = batch.CurBatchId;
                aggregate.PrevBatchId = batch.PrevBatchId;
                aggregate.CurRefreshEndTime = batch.CurRefreshEndTime;
            }

            if (batch.Entries != null)
            {
                foreach (var entry in batch.Entries)
                {
                    string key = !string.IsNullOrWhiteSpace(entry.PublishId)
                        ? entry.PublishId
                        : $"{entry.Publisher.Uid}:{entry.Item.ItemId}:{entry.BatchId}";

                    if (!dedup.TryGetValue(key, out var existing) ||
                        (!existing.HasVisitCode && entry.HasVisitCode) ||
                        entry.Item.Price > existing.Item.Price)
                    {
                        dedup[key] = entry;
                    }
                }
            }

            progress?.Report(i + 1);

            if (i + 1 < clampedBatches)
            {
                await Task.Delay(260, cancellationToken).ConfigureAwait(false);
            }
        }

        aggregate.Entries = dedup.Values.ToList();
        return aggregate;
    }

    public async Task<MarketPublishResult> PublishMyMarketAsync(
        MarketBoardType boardType,
        bool withVisitCode,
        CancellationToken cancellationToken = default)
    {
        var (biz, lang) = GetBizAndLang();
        string url = $"{options.APIBaseURL.TrimEnd('/')}{MarketBasePath}/market/publish?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}";
        var payload = new
        {
            type = boardType.ToListQueryValue(),
            with_visit_code = withVisitCode
        };

        var data = await SendPostAsync<MarketPublishResult>(url, payload, cancellationToken).ConfigureAwait(false);
        return data ?? new MarketPublishResult();
    }

    public IReadOnlyList<MarketEntry> FilterAndSortEntries(
        IEnumerable<MarketEntry> entries,
        long filterItemId,
        bool onlyWithVisitCode,
        bool hideStalePeriod,
        bool sortByPriceDescending,
        string? searchKeyword = null)
    {
        var query = entries.Where(e => e != null);

        if (filterItemId > 0)
        {
            query = query.Where(e => e.Item.ItemId == filterItemId);
        }

        if (onlyWithVisitCode)
        {
            query = query.Where(e => e.HasVisitCode);
        }

        if (hideStalePeriod)
        {
            query = query.Where(e => !e.StalePeriod);
        }

        if (!string.IsNullOrWhiteSpace(searchKeyword))
        {
            string kw = searchKeyword.Trim();
            query = query.Where(e =>
                e.Item.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                e.Publisher.CleanNickname.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                e.Publisher.Uid.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                e.VisitCode.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        if (sortByPriceDescending)
        {
            // 默认智能排行：有星空码优先 → 价格由高到低 → 当前时段优先 → UID 升序
            query = query
                .OrderByDescending(e => e.HasVisitCode)
                .ThenByDescending(e => e.Item.Price)
                .ThenBy(e => e.StalePeriod)
                .ThenBy(e => ParseUidForSort(e.Publisher.Uid))
                .ThenBy(e => e.Publisher.Uid, StringComparer.Ordinal);
        }

        return query.ToList();
    }

    private static long ParseUidForSort(string? uid) =>
        long.TryParse(uid, out long parsed) ? parsed : long.MaxValue;

    public IReadOnlyList<MarketBestPriceSummary> SummarizeBestPrices(
        IEnumerable<MarketEntry> entries,
        bool hideStalePeriod = true)
    {
        var source = hideStalePeriod ? entries.Where(e => !e.StalePeriod) : entries;
        return source
            .Where(e => e.Item.ItemId > 0)
            .GroupBy(e => e.Item.ItemId)
            .Select(group =>
            {
                var ordered = group
                    .OrderByDescending(e => e.Item.Price)
                    .ThenByDescending(e => e.HasVisitCode)
                    .ToList();
                var best = ordered[0];
                var bestWithCode = ordered.FirstOrDefault(e => e.HasVisitCode);
                return new MarketBestPriceSummary
                {
                    ItemId = group.Key,
                    ItemName = best.Item.Name,
                    IconURL = best.Item.IconURL,
                    HighestPrice = best.Item.Price,
                    EntryCount = ordered.Count,
                    BestEntry = best,
                    BestEntryWithVisitCode = bestWithCode
                };
            })
            .OrderByDescending(s => s.HighestPrice)
            .ThenBy(s => s.ItemId)
            .ToList();
    }

    private (string Biz, string Lang) GetBizAndLang() => (options.GameBiz, options.Lang);

    private Task<T?> SendGetAsync<T>(string URL, CancellationToken ct) =>
        SendAsync<T>(HttpMethod.Get, URL, null, ct);

    private Task<T?> SendPostAsync<T>(string URL, object body, CancellationToken ct) =>
        SendAsync<T>(HttpMethod.Post, URL, JsonSerializer.Serialize(body), ct);

    private async Task<T?> SendAsync<T>(HttpMethod method, string URL, string? body, CancellationToken ct)
    {
        var cookie = await cookies.GetCookieHeaderAsync(ct).ConfigureAwait(false);
        if (!options.IsSupported || !cookie.HasCookie)
            throw new InvalidOperationException(cookie.ErrorMessage ?? "Market.UnsupportedRegion");

        try
        {
            using var request = options.CreateRequest(method, URL, cookie.CookieHeader, body);
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new MarketAPIException((int)response.StatusCode);
            var envelope = JsonSerializer.Deserialize<MihoyoAPIEnvelope<T>>(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), JSONOptions)
                ?? throw new InvalidDataException("Market.InvalidResponse");
            if (!envelope.IsSuccess)
                throw new MarketAPIException(envelope.Retcode);
            return envelope.Data;
        }
        catch (JsonException error)
        {
            logger?.LogWarning("Market.InvalidResponse ErrorType={ErrorType}", error.GetType().Name);
            throw new InvalidDataException("Market.InvalidResponse");
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is HttpRequestException or IOException or OperationCanceledException)
        {
            logger?.LogWarning("Market.RequestFailed ErrorType={ErrorType}", error.GetType().Name);
            throw new HttpRequestException("Market.RequestFailed");
        }
    }
}
