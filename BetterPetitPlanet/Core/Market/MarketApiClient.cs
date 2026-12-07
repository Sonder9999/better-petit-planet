using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterPetitPlanet.Core.Market;

public sealed class MarketApiClient : IMarketService, IDisposable
{
    private const string ApiHost = "https://api-takumi.mihoyo.com";
    private const string MarketBasePath = "/event/hyg_wet_market";
    private const string OriginHeader = "https://act.mihoyo.com";
    private const string RefererHeader = "https://act.mihoyo.com/";
    private const string UserAgentString =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private readonly IConfigService _configService;
    private readonly ILogger<MarketApiClient>? _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public MarketApiClient(IConfigService configService, ILogger<MarketApiClient>? logger = null)
        : this(configService, CreateDefaultHttpClient(), ownsHttpClient: true, logger)
    {
    }

    internal MarketApiClient(
        IConfigService configService,
        HttpClient httpClient,
        bool ownsHttpClient = false,
        ILogger<MarketApiClient>? logger = null)
    {
        _configService = configService;
        _httpClient = httpClient;
        _ownsHttpClient = ownsHttpClient;
        _logger = logger;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgentString);
        return client;
    }

    public string EffectiveCookieHeader
    {
        get
        {
            var cfg = _configService.Config.Market;
            if (!string.IsNullOrWhiteSpace(cfg.CookieHeader))
            {
                return cfg.CookieHeader;
            }

            if (!string.IsNullOrWhiteSpace(cfg.CookieFilePath))
            {
                var parsed = MarketCookieParser.ParseFromFile(cfg.CookieFilePath);
                if (parsed.IsValid)
                {
                    return parsed.CookieHeader;
                }
            }

            return string.Empty;
        }
    }

    public bool HasConfiguredCookie => !string.IsNullOrWhiteSpace(EffectiveCookieHeader);

    public CookieParseResult ApplyCookie(string rawCookieOrJson, string? sourceFilePath = null)
    {
        var result = MarketCookieParser.Parse(rawCookieOrJson);
        if (!result.IsValid)
        {
            return result;
        }

        _configService.Config.Market.CookieHeader = result.CookieHeader;
        if (sourceFilePath != null)
        {
            _configService.Config.Market.CookieFilePath = sourceFilePath;
        }

        _configService.Save();
        _logger?.LogInformation("已更新好星友市集 Cookie（共 {Count} 项，含登录态={HasAuth}）", result.CookieCount, result.HasAuthToken);
        return result;
    }

    public void ClearCookie()
    {
        _configService.Config.Market.CookieHeader = string.Empty;
        _configService.Config.Market.CookieFilePath = string.Empty;
        _configService.Save();
        _logger?.LogInformation("已清除好星友市集 Cookie 配置");
    }

    public async Task<MarketLoginInfo> GetLoginInfoAsync(CancellationToken cancellationToken = default)
    {
        var (biz, lang) = GetBizAndLang();
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string url = $"{ApiHost}/common/badge/v1/login/info?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}&ts={ts}";
        var data = await SendGetAsync<MarketLoginInfo>(url, cancellationToken).ConfigureAwait(false);
        return data ?? new MarketLoginInfo();
    }

    public async Task<MarketHomeData> GetShopHomeAsync(CancellationToken cancellationToken = default)
    {
        var (biz, lang) = GetBizAndLang();
        string url = $"{ApiHost}{MarketBasePath}/shop/home?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}";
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
                $"{ApiHost}{MarketBasePath}/market/filter_options?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}&dict_type={Uri.EscapeDataString(dictType)}&offset={offset}&limit={limit}";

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
            $"{ApiHost}{MarketBasePath}/market/list?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}&type={Uri.EscapeDataString(typeParam)}&filter_item_id={filterItemId}";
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
        string url = $"{ApiHost}{MarketBasePath}/market/publish?game_biz={Uri.EscapeDataString(biz)}&lang={Uri.EscapeDataString(lang)}";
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
                    IconUrl = best.Item.IconUrl,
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

    private (string Biz, string Lang) GetBizAndLang()
    {
        var cfg = _configService.Config.Market;
        string biz = string.IsNullOrWhiteSpace(cfg.GameBiz) ? "hyg_cn" : cfg.GameBiz.Trim();
        string lang = string.IsNullOrWhiteSpace(cfg.Language) ? "zh-cn" : cfg.Language.Trim();
        return (biz, lang);
    }

    private async Task<T?> SendGetAsync<T>(string url, CancellationToken cancellationToken)
    {
        using var req = CreateRequest(HttpMethod.Get, url);
        return await SendAndParseAsync<T>(req, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T?> SendPostAsync<T>(string url, object body, CancellationToken cancellationToken)
    {
        using var req = CreateRequest(HttpMethod.Post, url);
        string json = JsonConvert.SerializeObject(body);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await SendAndParseAsync<T>(req, cancellationToken).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Origin", OriginHeader);
        req.Headers.TryAddWithoutValidation("Referer", RefererHeader);

        string cookie = EffectiveCookieHeader;
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        return req;
    }

    private async Task<T?> SendAndParseAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
        }

        var envelope = JsonConvert.DeserializeObject<MihoyoApiEnvelope<T>>(raw);
        if (envelope == null)
        {
            throw new InvalidOperationException("接口返回了无法解析的空响应");
        }

        if (!envelope.IsSuccess)
        {
            _logger?.LogWarning("好星友市集接口返回错误: retcode={Retcode}, message={Message}", envelope.Retcode, envelope.Message);
            throw new MarketApiException(envelope.Retcode, envelope.Message);
        }

        return envelope.Data;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
