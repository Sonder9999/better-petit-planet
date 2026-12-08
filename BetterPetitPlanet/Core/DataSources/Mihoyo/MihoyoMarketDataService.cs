using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Core.DataSources.Mihoyo;

public sealed class MihoyoMarketDataService : IMarketDataService, IDisposable
{
    private const int AuthExpiredRetcode = -100;
    private const int MaxFilterPages = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IMihoyoCookieProvider _cookieProvider;
    private readonly MihoyoMarketOptions _options;
    private readonly ILogger<MihoyoMarketDataService>? _logger;
    private int _authState = (int)MarketAuthState.Unknown;
    private string? _lastErrorMessage;

    public MihoyoMarketDataService(
        IMihoyoCookieProvider cookieProvider,
        MihoyoMarketOptions? options = null,
        HttpClient? httpClient = null,
        ILogger<MihoyoMarketDataService>? logger = null)
    {
        _cookieProvider = cookieProvider ?? throw new ArgumentNullException(nameof(cookieProvider));
        _options = options ?? new MihoyoMarketOptions();
        _logger = logger;

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = _options.RequestTimeout
            };
            _ownsHttpClient = true;
        }
    }

    public MarketAuthState AuthState
    {
        get => (MarketAuthState)Volatile.Read(ref _authState);
        private set => Volatile.Write(ref _authState, (int)value);
    }

    public string? LastErrorMessage
    {
        get => Volatile.Read(ref _lastErrorMessage);
        private set => Volatile.Write(ref _lastErrorMessage, value);
    }

    public async Task<MarketHomeStatus> GetHomeStatusAsync(CancellationToken ct = default)
    {
        var cookieResult = await _cookieProvider.GetCookieHeaderAsync(ct).ConfigureAwait(false);
        if (!cookieResult.HasCookie)
        {
            string err = cookieResult.ErrorMessage ?? "未配置有效的米哈游 Cookie。";
            AuthState = MarketAuthState.MissingCookie;
            LastErrorMessage = err;
            return new MarketHomeStatus(
                MarketAuthState.MissingCookie,
                Player: null,
                CropCountdown: null,
                SeedCountdown: null,
                ErrorMessage: err);
        }

        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string loginUrl =
            $"{baseUrl}/common/badge/v1/login/info?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}&ts={ts}";

        var loginOutcome = await SendApiGetAsync<MihoyoLoginInfoData>(loginUrl, cookieResult.CookieHeader, ct)
            .ConfigureAwait(false);

        if (!loginOutcome.IsSuccess)
        {
            return BuildErrorHomeStatus(loginOutcome);
        }

        string homeUrl =
            $"{baseUrl}/event/hyg_wet_market/shop/home?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}";

        var homeOutcome = await SendApiGetAsync<MihoyoShopHomeData>(homeUrl, cookieResult.CookieHeader, ct)
            .ConfigureAwait(false);

        if (!homeOutcome.IsSuccess)
        {
            return BuildErrorHomeStatus(homeOutcome);
        }

        AuthState = MarketAuthState.Authenticated;
        LastErrorMessage = null;

        var loginData = loginOutcome.Data;
        var homeData = homeOutcome.Data;
        var playerDto = homeData?.Player;

        MarketPlayerInfo? player = null;
        if (playerDto is not null || loginData is not null)
        {
            string uid = !string.IsNullOrWhiteSpace(playerDto?.Uid) ? playerDto.Uid : (loginData?.GameUid ?? string.Empty);
            string nickname = !string.IsNullOrWhiteSpace(playerDto?.Nickname) ? playerDto.Nickname : (loginData?.Nickname ?? string.Empty);
            string region = !string.IsNullOrWhiteSpace(playerDto?.RegionName) ? playerDto.RegionName : (loginData?.RegionName ?? string.Empty);
            string avatar = playerDto?.AvatarUrl ?? string.Empty;
            string visitCode = homeData?.ExtractVisitCode() ?? string.Empty;

            player = new MarketPlayerInfo(uid, nickname, region, avatar, visitCode);
        }

        var myCrops = homeData?.Crops?
            .Where(c => c is not null)
            .Select(c => new MarketMyCropItem(c.ItemId, c.Name, c.IconUrl, c.Price))
            .ToList() ?? new List<MarketMyCropItem>();

        _logger?.LogDebug(
            "好星友市集 shop/home 同步完成: crops={CropCount}, hasAvatar={HasAvatar}, hasVisitCode={HasVisitCode}",
            myCrops.Count,
            !string.IsNullOrWhiteSpace(player?.AvatarUrl),
            !string.IsNullOrWhiteSpace(player?.VisitCode));

        return new MarketHomeStatus(
            MarketAuthState.Authenticated,
            player,
            MapCountdown(homeData?.CropCountdown),
            MapCountdown(homeData?.SeedCountdown),
            MyCrops: myCrops);
    }

    public async Task<IReadOnlyList<MarketFilterOption>> GetFilterOptionsAsync(
        MarketBoardType boardType,
        CancellationToken ct = default)
    {
        var cookieResult = await _cookieProvider.GetCookieHeaderAsync(ct).ConfigureAwait(false);
        if (!cookieResult.HasCookie)
        {
            AuthState = MarketAuthState.MissingCookie;
            return Array.Empty<MarketFilterOption>();
        }

        string dictType = boardType == MarketBoardType.Crop ? "crop" : "seed";
        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        int limit = Math.Clamp(_options.FilterPageLimit, 1, 100);
        int offset = 0;

        var results = new List<MarketFilterOption>();
        var seenIds = new HashSet<int>();

        for (int page = 0; page < MaxFilterPages; page++)
        {
            ct.ThrowIfCancellationRequested();

            string url =
                $"{baseUrl}/event/hyg_wet_market/market/filter_options?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}&dict_type={dictType}&offset={offset}&limit={limit}";

            var outcome = await SendApiGetAsync<MihoyoFilterOptionsData>(url, cookieResult.CookieHeader, ct)
                .ConfigureAwait(false);

            if (!outcome.IsSuccess || outcome.Data is null)
            {
                LastErrorMessage = outcome.ErrorMessage;
                if (outcome.IsAuthExpired)
                {
                    AuthState = MarketAuthState.Expired;
                }

                break;
            }

            AuthState = MarketAuthState.Authenticated;
            LastErrorMessage = null;

            foreach (var item in outcome.Data.Items)
            {
                if (seenIds.Add(item.Id))
                {
                    results.Add(new MarketFilterOption(item.Id, item.Value ?? string.Empty));
                }
            }

            if (!outcome.Data.HasMore || outcome.Data.Items.Count == 0)
            {
                break;
            }

            int nextOffset = outcome.Data.Offset > offset
                ? outcome.Data.Offset
                : offset + outcome.Data.Items.Count;

            if (nextOffset <= offset)
            {
                break;
            }

            offset = nextOffset;
        }

        return results;
    }

    public async Task<MarketBatchResult> GetMarketListAsync(
        MarketBoardType boardType,
        int filterItemId = 0,
        CancellationToken ct = default)
    {
        var cookieResult = await _cookieProvider.GetCookieHeaderAsync(ct).ConfigureAwait(false);
        if (!cookieResult.HasCookie)
        {
            string err = cookieResult.ErrorMessage ?? "未配置有效的米哈游 Cookie。";
            AuthState = MarketAuthState.MissingCookie;
            LastErrorMessage = err;
            return EmptyBatchResult(err);
        }

        string typeParam = boardType == MarketBoardType.Crop ? "Crop" : "Seed";
        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        string url =
            $"{baseUrl}/event/hyg_wet_market/market/list?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}&type={typeParam}&filter_item_id={filterItemId}";

        var outcome = await SendApiGetAsync<MihoyoMarketListData>(url, cookieResult.CookieHeader, ct)
            .ConfigureAwait(false);

        if (!outcome.IsSuccess || outcome.Data is null)
        {
            string err = outcome.ErrorMessage ?? "获取市集列表失败。";
            LastErrorMessage = err;
            if (outcome.IsAuthExpired)
            {
                AuthState = MarketAuthState.Expired;
            }

            return EmptyBatchResult(err);
        }

        AuthState = MarketAuthState.Authenticated;
        LastErrorMessage = null;

        var data = outcome.Data;
        var listings = new List<MarketListing>(data.Entries.Count);
        foreach (var entry in data.Entries)
        {
            listings.Add(MapListing(entry, boardType));
        }

        return new MarketBatchResult(
            listings,
            data.CurBatchId,
            data.PrevBatchId,
            data.CurRefreshEndTime,
            data.PageSize);
    }

    public async Task<IReadOnlyList<MarketListing>> ScanTopPricesAsync(
        MarketBoardType boardType,
        int filterItemId = 0,
        int maxBatches = 5,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        int batchLimit = Math.Max(1, maxBatches);
        var byPublishId = new Dictionary<string, MarketListing>(StringComparer.Ordinal);
        LastErrorMessage = null;

        for (int i = 0; i < batchLimit; i++)
        {
            ct.ThrowIfCancellationRequested();

            var batch = await GetMarketListAsync(boardType, filterItemId, ct).ConfigureAwait(false);
            progress?.Report(i + 1);

            if (AuthState is MarketAuthState.MissingCookie or MarketAuthState.Expired)
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(batch.ErrorMessage))
            {
                // 遇到限流/风控或网络错误时提前中止后续批次，避免持续撞击接口
                break;
            }

            foreach (var listing in batch.Entries)
            {
                if (listing.IsStalePeriod)
                {
                    continue;
                }

                string key = !string.IsNullOrWhiteSpace(listing.PublishId)
                    ? listing.PublishId
                    : $"{listing.PublisherUid}:{listing.ItemId}:{listing.Price}:{listing.BatchId}";

                if (!byPublishId.TryGetValue(key, out var existing))
                {
                    byPublishId[key] = listing;
                }
                else if (listing.Price > existing.Price ||
                         (listing.Price == existing.Price &&
                          string.IsNullOrWhiteSpace(existing.VisitCode) &&
                          !string.IsNullOrWhiteSpace(listing.VisitCode)))
                {
                    byPublishId[key] = listing;
                }
            }

            if (i < batchLimit - 1)
            {
                int delayMs = ComputeScanDelayMs();
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }
        }

        return byPublishId.Values
            .OrderByDescending(x => x.Price)
            .ThenByDescending(x => !string.IsNullOrWhiteSpace(x.VisitCode))
            .ThenBy(x => x.PublishId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<MarketPublishOutcome> PublishMyMarketAsync(
        MarketBoardType boardType,
        bool withVisitCode = true,
        CancellationToken ct = default)
    {
        var cookieResult = await _cookieProvider.GetCookieHeaderAsync(ct).ConfigureAwait(false);
        if (!cookieResult.HasCookie)
        {
            AuthState = MarketAuthState.MissingCookie;
            return new MarketPublishOutcome(false, cookieResult.ErrorMessage ?? "未配置有效的米哈游 Cookie。");
        }

        string typeParam = boardType == MarketBoardType.Crop ? "Crop" : "Seed";
        string baseUrl = _options.ApiBaseUrl.TrimEnd('/');
        string url =
            $"{baseUrl}/event/hyg_wet_market/market/publish?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}";
        string payload = JsonSerializer.Serialize(new
        {
            type = typeParam,
            with_visit_code = withVisitCode
        });

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("Referer", _options.Referer);
            request.Headers.TryAddWithoutValidation("Origin", _options.Origin);
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            request.Headers.TryAddWithoutValidation("Cookie", cookieResult.CookieHeader);
            request.Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string httpErr = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})";
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    AuthState = MarketAuthState.Expired;
                }

                LastErrorMessage = httpErr;
                _logger?.LogWarning(
                    "好星友市集分享接口 HTTP 失败: status={StatusCode}, url={Url}, body={Body}",
                    (int)response.StatusCode,
                    url,
                    TruncateForLog(body));
                return new MarketPublishOutcome(false, httpErr);
            }

            var envelope = JsonSerializer.Deserialize<MihoyoApiEnvelope<JsonElement>>(body, JsonOptions);
            if (envelope is null)
            {
                LastErrorMessage = "分享接口返回空响应。";
                _logger?.LogWarning("好星友市集分享接口返回空响应体: url={Url}", url);
                return new MarketPublishOutcome(false, LastErrorMessage);
            }

            if (envelope.Retcode != 0)
            {
                bool isAuthExpired = IsAuthErrorRetcode(envelope.Retcode, envelope.Message);
                if (isAuthExpired)
                {
                    AuthState = MarketAuthState.Expired;
                }

                string msg = string.IsNullOrWhiteSpace(envelope.Message)
                    ? $"分享失败 (retcode={envelope.Retcode})"
                    : $"{envelope.Message} (retcode={envelope.Retcode})";
                LastErrorMessage = msg;
                _logger?.LogWarning(
                    "好星友市集分享接口返回错误: retcode={Retcode}, message={Message}, isAuthExpired={IsAuthExpired}, url={Url}",
                    envelope.Retcode,
                    envelope.Message,
                    isAuthExpired,
                    url);
                return new MarketPublishOutcome(false, msg);
            }

            AuthState = MarketAuthState.Authenticated;
            LastErrorMessage = null;
            return new MarketPublishOutcome(true, "已成功分享今日菜市");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastErrorMessage = $"分享失败: {ex.Message}";
            _logger?.LogWarning(ex, "好星友市集分享接口请求异常: url={Url}", url);
            return new MarketPublishOutcome(false, LastErrorMessage);
        }
    }

    private int ComputeScanDelayMs()
    {
        int minMs = Math.Max(0, _options.MinScanDelayMs);
        int maxMs = Math.Max(minMs, _options.MaxScanDelayMs);
        if (maxMs == 0)
        {
            return 0;
        }

        return minMs == maxMs ? minMs : Random.Shared.Next(minMs, maxMs + 1);
    }

    private async Task<ApiCallOutcome<T>> SendApiGetAsync<T>(
        string url,
        string cookieHeader,
        CancellationToken ct)
    {
        int maxRetries = Math.Max(0, _options.MaxRetryAttempts);
        Exception? lastException = null;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Referer", _options.Referer);
                request.Headers.TryAddWithoutValidation("Origin", _options.Origin);
                request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                if (!string.IsNullOrWhiteSpace(cookieHeader))
                {
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                }

                using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);

                if (ShouldRetryStatusCode(response.StatusCode) && attempt < maxRetries)
                {
                    int retryDelayMs = ComputeRetryDelayMs(attempt, response);
                    _logger?.LogWarning(
                        "Mihoyo API returned HTTP {StatusCode} for {Url}; retrying attempt {Attempt}/{MaxRetries} after {DelayMs}ms.",
                        (int)response.StatusCode,
                        url,
                        attempt + 1,
                        maxRetries,
                        retryDelayMs);

                    if (retryDelayMs > 0)
                    {
                        await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    bool isAuthExpired = response.StatusCode == HttpStatusCode.Unauthorized;
                    _logger?.LogWarning(
                        "好星友市集接口 HTTP 失败: status={StatusCode}, isAuthExpired={IsAuthExpired}, url={Url}, body={Body}",
                        (int)response.StatusCode,
                        isAuthExpired,
                        url,
                        TruncateForLog(body));
                    return ApiCallOutcome<T>.Failure(
                        isAuthExpired: isAuthExpired,
                        retcode: (int)response.StatusCode,
                        errorMessage: $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
                }

                var envelope = JsonSerializer.Deserialize<MihoyoApiEnvelope<T>>(body, JsonOptions);
                if (envelope is null)
                {
                    _logger?.LogWarning("好星友市集接口返回空响应体: url={Url}", url);
                    return ApiCallOutcome<T>.Failure(false, -1, "接口返回空响应体。");
                }

                if (envelope.Retcode != 0)
                {
                    bool isAuthExpired = IsAuthErrorRetcode(envelope.Retcode, envelope.Message);
                    string msg = string.IsNullOrWhiteSpace(envelope.Message)
                        ? $"接口返回错误码 {envelope.Retcode}"
                        : $"{envelope.Message} (retcode={envelope.Retcode})";

                    _logger?.LogWarning(
                        "好星友市集接口返回错误: retcode={Retcode}, message={Message}, isAuthExpired={IsAuthExpired}, url={Url}",
                        envelope.Retcode,
                        envelope.Message,
                        isAuthExpired,
                        url);

                    return ApiCallOutcome<T>.Failure(isAuthExpired, envelope.Retcode, msg);
                }

                return ApiCallOutcome<T>.Success(envelope.Data);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                lastException = ex;
                if (attempt < maxRetries)
                {
                    int retryDelayMs = ComputeRetryDelayMs(attempt, response: null);
                    _logger?.LogWarning(
                        "Mihoyo API request timed out for {Url}; retrying attempt {Attempt}/{MaxRetries}.",
                        url,
                        attempt + 1,
                        maxRetries);

                    if (retryDelayMs > 0)
                    {
                        await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                    }

                    continue;
                }
            }
            catch (HttpRequestException ex)
            {
                lastException = ex;
                if (attempt < maxRetries)
                {
                    int retryDelayMs = ComputeRetryDelayMs(attempt, response: null);
                    _logger?.LogWarning(
                        ex,
                        "Mihoyo API network error for {Url}; retrying attempt {Attempt}/{MaxRetries}.",
                        url,
                        attempt + 1,
                        maxRetries);

                    if (retryDelayMs > 0)
                    {
                        await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                    }

                    continue;
                }
            }
            catch (JsonException ex)
            {
                _logger?.LogWarning(ex, "好星友市集接口 JSON 解析失败: url={Url}", url);
                return ApiCallOutcome<T>.Failure(false, -1, $"响应 JSON 解析失败: {ex.Message}");
            }
        }

        _logger?.LogWarning(lastException, "好星友市集接口请求在重试后仍失败: url={Url}", url);
        return ApiCallOutcome<T>.Failure(
            isAuthExpired: false,
            retcode: -1,
            errorMessage: lastException is not null ? $"网络请求失败: {lastException.Message}" : "网络请求失败。");
    }

    private MarketHomeStatus BuildErrorHomeStatus<T>(ApiCallOutcome<T> outcome)
    {
        MarketAuthState state = outcome.IsAuthExpired ? MarketAuthState.Expired : MarketAuthState.Unknown;
        AuthState = state;
        LastErrorMessage = outcome.ErrorMessage;
        return new MarketHomeStatus(
            state,
            Player: null,
            CropCountdown: null,
            SeedCountdown: null,
            ErrorMessage: outcome.ErrorMessage);
    }

    private int ComputeRetryDelayMs(int attempt, HttpResponseMessage? response)
    {
        if (response?.Headers.RetryAfter?.Delta is { } retryDelta && retryDelta > TimeSpan.Zero)
        {
            return (int)Math.Min(retryDelta.TotalMilliseconds, 10_000);
        }

        int baseDelay = Math.Max(0, _options.RetryBaseDelayMs);
        if (baseDelay == 0)
        {
            return 0;
        }

        int exponential = baseDelay * (1 << Math.Min(attempt, 4));
        return Math.Min(exponential, 10_000);
    }

    private static bool ShouldRetryStatusCode(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.TooManyRequests
            || statusCode == HttpStatusCode.RequestTimeout
            || (int)statusCode >= 500;
    }

    private static bool IsAuthErrorRetcode(int retcode, string? message)
    {
        if (retcode == AuthExpiredRetcode || retcode == -101 || retcode == 10001)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            return message.Contains("登录", StringComparison.OrdinalIgnoreCase)
                || message.Contains("login", StringComparison.OrdinalIgnoreCase)
                || message.Contains("cookie", StringComparison.OrdinalIgnoreCase)
                || message.Contains("token", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static MarketCountdown? MapCountdown(MihoyoCountdownDto? dto)
    {
        if (dto is null)
        {
            return null;
        }

        return new MarketCountdown(
            dto.ServerTime,
            dto.RefreshStartTime,
            dto.RefreshEndTime,
            dto.RemainSeconds,
            dto.LoggedInCurrentSlot);
    }

    private static MarketListing MapListing(MihoyoMarketEntryDto dto, MarketBoardType boardType)
    {
        return new MarketListing(
            PublishId: dto.PublishId ?? string.Empty,
            BatchId: dto.BatchId,
            BoardType: boardType,
            ItemId: dto.Item?.ItemId ?? 0,
            ItemName: dto.Item?.Name ?? string.Empty,
            ItemIconUrl: dto.Item?.IconUrl ?? string.Empty,
            Price: dto.Item?.Price ?? 0,
            PublisherUid: dto.Publisher?.Uid ?? string.Empty,
            PublisherNickname: dto.Publisher?.Nickname ?? string.Empty,
            PublisherAvatarUrl: dto.Publisher?.AvatarUrl ?? string.Empty,
            VisitCode: dto.VisitCode ?? string.Empty,
            IsStalePeriod: dto.StalePeriod);
    }

    private static MarketBatchResult EmptyBatchResult(string? errorMessage = null)
    {
        return new MarketBatchResult(Array.Empty<MarketListing>(), 0, 0, 0, 0, errorMessage);
    }

    private static string TruncateForLog(string? raw, int maxLength = 240)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string singleLine = raw.Replace("\r", " ").Replace("\n", " ").Trim();
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength] + "...";
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private readonly record struct ApiCallOutcome<T>(
        bool IsSuccess,
        T? Data,
        bool IsAuthExpired,
        int Retcode,
        string? ErrorMessage)
    {
        public static ApiCallOutcome<T> Success(T? data) => new(true, data, false, 0, null);
        public static ApiCallOutcome<T> Failure(bool isAuthExpired, int retcode, string? errorMessage) =>
            new(false, default, isAuthExpired, retcode, errorMessage);
    }
}
