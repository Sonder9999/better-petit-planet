using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Integrations.Contracts;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Integrations.Mihoyo;

public sealed class MihoyoMarketDataService : IMarketDataService
{
    private const int AuthExpiredRetcode = -100;
    private const int MaxFilterPages = 50;

    private static readonly JsonSerializerOptions JSONOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _HTTPClient;
    private readonly IMihoyoCookieProvider _cookieProvider;
    private readonly MihoyoMarketOptions _options;
    private readonly ILogger<MihoyoMarketDataService>? _logger;
    private int _authState = (int)MarketAuthState.Unknown;
    private string? _lastErrorMessage;

    public MihoyoMarketDataService(IMihoyoCookieProvider cookieProvider, MihoyoMarketOptions options,
        HttpClient client, ILogger<MihoyoMarketDataService>? logger = null)
    {
        _cookieProvider = cookieProvider;
        _options = options;
        _HTTPClient = client;
        _logger = logger;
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
        var cookieResult = await ReadCookiesAsync(ct).ConfigureAwait(false);
        if (!cookieResult.HasCookie)
        {
            string err = cookieResult.ErrorMessage ?? "Market.MissingCookie";
            AuthState = MarketAuthState.MissingCookie;
            LastErrorMessage = err;
            return new MarketHomeStatus(
                MarketAuthState.MissingCookie,
                Player: null,
                CropCountdown: null,
                SeedCountdown: null,
                ErrorMessage: err);
        }

        string baseURL = _options.APIBaseURL.TrimEnd('/');
        long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string loginURL =
            $"{baseURL}/common/badge/v1/login/info?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}&ts={ts}";

        var loginOutcome = await SendAPIGetAsync<MihoyoLoginInfoData>(loginURL, cookieResult.CookieHeader, ct)
            .ConfigureAwait(false);

        if (!loginOutcome.IsSuccess)
        {
            return BuildErrorHomeStatus(loginOutcome);
        }

        string homeURL =
            $"{baseURL}/event/hyg_wet_market/shop/home?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}";

        var homeOutcome = await SendAPIGetAsync<MihoyoShopHomeData>(homeURL, cookieResult.CookieHeader, ct)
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
            string avatar = playerDto?.AvatarURL ?? string.Empty;
            string visitCode = homeData?.ExtractVisitCode() ?? string.Empty;

            player = new MarketPlayerInfo(uid, nickname, region, avatar, visitCode);
        }

        var myCrops = homeData?.Crops?
            .Where(c => c is not null)
            .Select(c => new MarketMyCropItem(c.ItemId, c.Name, c.IconURL, c.Price))
            .ToList() ?? new List<MarketMyCropItem>();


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
        var cookieResult = await ReadCookiesAsync(ct).ConfigureAwait(false);
        if (!cookieResult.HasCookie)
        {
            AuthState = MarketAuthState.MissingCookie;
            return Array.Empty<MarketFilterOption>();
        }

        string dictType = boardType == MarketBoardType.Crop ? "crop" : "seed";
        string baseURL = _options.APIBaseURL.TrimEnd('/');
        int limit = Math.Clamp(_options.FilterPageLimit, 1, 100);
        int offset = 0;

        var results = new List<MarketFilterOption>();
        var seenIds = new HashSet<int>();

        for (int page = 0; page < MaxFilterPages; page++)
        {
            ct.ThrowIfCancellationRequested();

            string url =
                $"{baseURL}/event/hyg_wet_market/market/filter_options?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}&dict_type={dictType}&offset={offset}&limit={limit}";

            var outcome = await SendAPIGetAsync<MihoyoFilterOptionsData>(url, cookieResult.CookieHeader, ct)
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
        var cookieResult = await ReadCookiesAsync(ct).ConfigureAwait(false);
        if (!cookieResult.HasCookie)
        {
            string err = cookieResult.ErrorMessage ?? "Market.MissingCookie";
            AuthState = MarketAuthState.MissingCookie;
            LastErrorMessage = err;
            return EmptyBatchResult(err);
        }

        string typeParam = boardType == MarketBoardType.Crop ? "Crop" : "Seed";
        string baseURL = _options.APIBaseURL.TrimEnd('/');
        string url =
            $"{baseURL}/event/hyg_wet_market/market/list?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}&type={typeParam}&filter_item_id={filterItemId}";

        var outcome = await SendAPIGetAsync<MihoyoMarketListData>(url, cookieResult.CookieHeader, ct)
            .ConfigureAwait(false);

        if (!outcome.IsSuccess || outcome.Data is null)
        {
            string err = outcome.ErrorMessage ?? "Market.RequestFailed";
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
        var cookieResult = await ReadCookiesAsync(ct).ConfigureAwait(false);
        if (!cookieResult.HasCookie)
        {
            AuthState = MarketAuthState.MissingCookie;
            return new MarketPublishOutcome(false, cookieResult.ErrorMessage ?? "Market.MissingCookie");
        }

        string typeParam = boardType == MarketBoardType.Crop ? "Crop" : "Seed";
        string baseURL = _options.APIBaseURL.TrimEnd('/');
        string url =
            $"{baseURL}/event/hyg_wet_market/market/publish?game_biz={Uri.EscapeDataString(_options.GameBiz)}&lang={Uri.EscapeDataString(_options.Lang)}";
        string payload = JsonSerializer.Serialize(new
        {
            type = typeParam,
            with_visit_code = withVisitCode
        });

        var result = await SendAPIAsync<JsonElement>(HttpMethod.Post, url, cookieResult.CookieHeader, payload, ct)
            .ConfigureAwait(false);
        AuthState = result.IsSuccess ? MarketAuthState.Authenticated :
            result.IsAuthExpired ? MarketAuthState.Expired : MarketAuthState.Unknown;
        LastErrorMessage = result.ErrorMessage;
        return new(result.IsSuccess, result.IsSuccess ? "Market.Published" : result.ErrorMessage);
    }

    private Task<MihoyoCookieLoadResult> ReadCookiesAsync(CancellationToken ct) => _options.IsSupported
        ? _cookieProvider.GetCookieHeaderAsync(ct)
        : Task.FromResult(new MihoyoCookieLoadResult(false, "", "Market.UnsupportedRegion"));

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

    private Task<APICallOutcome<T>> SendAPIGetAsync<T>(string URL, string cookie, CancellationToken ct) =>
        SendAPIAsync<T>(HttpMethod.Get, URL, cookie, null, ct);

    private async Task<APICallOutcome<T>> SendAPIAsync<T>(
        HttpMethod method, string URL, string cookie, string? body, CancellationToken ct)
    {
        int retries = method == HttpMethod.Get ? Math.Clamp(_options.MaxRetryAttempts, 0, 5) : 0;
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            int delay;
            try
            {
                using var request = _options.CreateRequest(method, URL, cookie, body);
                using var response = await _HTTPClient.SendAsync(request, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var envelope = JsonSerializer.Deserialize<MihoyoAPIEnvelope<T>>(
                        await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), JSONOptions);
                    if (envelope is null)
                        return APICallOutcome<T>.Failure(false, -1, "Market.InvalidResponse");
                    if (envelope.Retcode == 0)
                        return APICallOutcome<T>.Success(envelope.Data);

                    bool expired = IsAuthErrorRetcode(envelope.Retcode, envelope.Message);
                    _logger?.LogWarning("Market.RequestRejected Code={Code}", envelope.Retcode);
                    return APICallOutcome<T>.Failure(expired, envelope.Retcode,
                        expired ? "Market.AuthExpired" : "Market.RequestRejected");
                }

                _logger?.LogWarning("Market.HTTPFailure StatusCode={StatusCode}", (int)response.StatusCode);
                if (attempt == retries || !ShouldRetryStatusCode(response.StatusCode))
                    return APICallOutcome<T>.Failure(response.StatusCode == HttpStatusCode.Unauthorized,
                        (int)response.StatusCode, response.StatusCode == HttpStatusCode.Unauthorized
                            ? "Market.AuthExpired" : "Market.RequestFailed");

                delay = ComputeRetryDelayMs(attempt, response);
            }
            catch (JsonException)
            {
                return APICallOutcome<T>.Failure(false, -1, "Market.InvalidResponse");
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
            {
                _logger?.LogWarning("Market.RequestFailed ErrorType={ErrorType}", error.GetType().Name);
                if (attempt == retries)
                    return APICallOutcome<T>.Failure(false, -1, "Market.RequestFailed");
                delay = ComputeRetryDelayMs(attempt, null);
            }
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private MarketHomeStatus BuildErrorHomeStatus<T>(APICallOutcome<T> outcome)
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

        int baseDelay = Math.Clamp(_options.RetryBaseDelayMs, 0, 10_000);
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
        if (retcode == AuthExpiredRetcode || retcode is -101 or 10001 or -10001)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            // Match upstream API tokens independently of the application's UI language.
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
            ItemIconURL: dto.Item?.IconURL ?? string.Empty,
            Price: dto.Item?.Price ?? 0,
            PublisherUid: dto.Publisher?.Uid ?? string.Empty,
            PublisherNickname: dto.Publisher?.Nickname ?? string.Empty,
            PublisherAvatarURL: dto.Publisher?.AvatarURL ?? string.Empty,
            VisitCode: dto.VisitCode ?? string.Empty,
            IsStalePeriod: dto.StalePeriod);
    }

    private static MarketBatchResult EmptyBatchResult(string? errorMessage = null)
    {
        return new MarketBatchResult(Array.Empty<MarketListing>(), 0, 0, 0, 0, errorMessage);
    }

    private readonly record struct APICallOutcome<T>(
        bool IsSuccess,
        T? Data,
        bool IsAuthExpired,
        int Retcode,
        string? ErrorMessage)
    {
        public static APICallOutcome<T> Success(T? data) => new(true, data, false, 0, null);
        public static APICallOutcome<T> Failure(bool isAuthExpired, int retcode, string? errorMessage) =>
            new(false, default, isAuthExpired, retcode, errorMessage);
    }
}
