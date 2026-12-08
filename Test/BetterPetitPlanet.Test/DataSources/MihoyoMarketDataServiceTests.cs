using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using BetterPetitPlanet.ViewModel.Pages;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BetterPetitPlanet.Test.DataSources;

public sealed class MihoyoMarketDataServiceTests
{
    private static MihoyoMarketOptions FastTestOptions(string? cookiePath = null, string? rawCookie = null)
    {
        return new MihoyoMarketOptions
        {
            CookieFilePath = cookiePath ?? Path.Combine(Path.GetTempPath(), $"bpp_missing_{Guid.NewGuid():N}.json"),
            RawCookieHeader = rawCookie,
            MinScanDelayMs = 0,
            MaxScanDelayMs = 0,
            RetryBaseDelayMs = 0,
            MaxRetryAttempts = 2
        };
    }

    [Fact]
    public async Task GetHomeStatusAsync_ParsesPlayerAndCountdowns_AndSendsRequiredHeaders()
    {
        var handler = new TestHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/common/badge/v1/login/info", StringComparison.Ordinal))
            {
                return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoLoginInfoOk);
            }

            if (url.Contains("/event/hyg_wet_market/shop/home", StringComparison.Ordinal))
            {
                return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoShopHomeOk);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=demo_token; account_id_v2=demo_acc");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http);

        var status = await service.GetHomeStatusAsync();

        Assert.Equal(MarketAuthState.Authenticated, status.AuthState);
        Assert.Equal(MarketAuthState.Authenticated, service.AuthState);
        Assert.Null(status.ErrorMessage);
        Assert.NotNull(status.Player);
        Assert.Equal("DEMO_UID_001", status.Player!.Uid);
        Assert.Equal("星友测试号", status.Player.Nickname);
        Assert.Equal("prod_gf_cn", status.Player.RegionName);
        Assert.Equal("DEMO_VISIT_01", status.Player.VisitCode);

        Assert.NotNull(status.CropCountdown);
        Assert.Equal(1796630414L, status.CropCountdown!.ServerTimeUnix);
        Assert.Equal(1796616000L, status.CropCountdown.RefreshStartUnix);
        Assert.Equal(1796644800L, status.CropCountdown.RefreshEndUnix);
        Assert.Equal(14386L, status.CropCountdown.RemainSeconds);
        Assert.True(status.CropCountdown.LoggedInCurrentSlot);

        Assert.NotNull(status.SeedCountdown);
        Assert.Equal(50386L, status.SeedCountdown!.RemainSeconds);

        Assert.Equal(2, handler.Requests.Count);
        foreach (var req in handler.Requests)
        {
            Assert.True(req.Headers.TryGetValue("Referer", out string? referer));
            Assert.Equal("https://act.mihoyo.com/", referer);
            Assert.True(req.Headers.TryGetValue("Origin", out string? origin));
            Assert.Equal("https://act.mihoyo.com", origin);
            Assert.True(req.Headers.TryGetValue("Cookie", out string? cookie));
            Assert.Contains("cookie_token_v2=demo_token", cookie);
            Assert.True(req.Headers.ContainsKey("User-Agent"));
        }
    }

    [Fact]
    public async Task GetHomeStatusAsync_ReturnsMissingCookie_WhenCookieFileDoesNotExist()
    {
        var handler = new TestHttpMessageHandler(_ =>
            throw new InvalidOperationException("Missing cookie should not trigger HTTP requests."));

        using var http = new HttpClient(handler);
        var options = FastTestOptions();
        var cookieProvider = new FileMihoyoCookieProvider(options);
        using var service = new MihoyoMarketDataService(cookieProvider, options, http);

        var status = await service.GetHomeStatusAsync();

        Assert.Equal(MarketAuthState.MissingCookie, status.AuthState);
        Assert.Equal(MarketAuthState.MissingCookie, service.AuthState);
        Assert.Null(status.Player);
        Assert.False(string.IsNullOrWhiteSpace(status.ErrorMessage));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetHomeStatusAsync_ReturnsExpired_WhenRetcodeIsMinus100()
    {
        var handler = new TestHttpMessageHandler(_ =>
            TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoAuthExpired));

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=expired_demo");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http);

        var status = await service.GetHomeStatusAsync();

        Assert.Equal(MarketAuthState.Expired, status.AuthState);
        Assert.Equal(MarketAuthState.Expired, service.AuthState);
        Assert.Null(status.Player);
        Assert.Contains("-100", status.ErrorMessage);
    }

    [Fact]
    public async Task GetFilterOptionsAsync_PaginatesHasMore_AndDeduplicatesItems()
    {
        var handler = new TestHttpMessageHandler(req =>
        {
            string query = req.RequestUri!.Query;
            Assert.Contains("dict_type=crop", query);
            string payload = query.Contains("offset=0", StringComparison.Ordinal)
                ? SanitizedHarFixtures.MihoyoFilterOptionsCropPage1
                : SanitizedHarFixtures.MihoyoFilterOptionsCropPage2;
            return TestHttpMessageHandler.JsonResponse(payload);
        });

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=demo_token");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http);

        var options = await service.GetFilterOptionsAsync(MarketBoardType.Crop);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(4, options.Count);
        Assert.Equal(new[] { 30215, 120027, 120082, 120099 }, options.Select(x => x.ItemId).ToArray());
        Assert.Equal(new[] { "小麦", "水稻", "辣椒", "草莓" }, options.Select(x => x.Name).ToArray());
    }

    [Fact]
    public async Task GetMarketListAsync_ParsesEntriesAndSeedEmptyBoard()
    {
        var handler = new TestHttpMessageHandler(req =>
        {
            string query = req.RequestUri!.Query;
            return query.Contains("type=Seed", StringComparison.Ordinal)
                ? TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoMarketListSeedEmpty)
                : TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoMarketListCropBatch1);
        });

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=demo_token");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http);

        var cropBatch = await service.GetMarketListAsync(MarketBoardType.Crop, 120082);
        Assert.Equal(2, cropBatch.Entries.Count);
        Assert.Equal(268925776L, cropBatch.CurrentBatchId);
        Assert.Equal(268925000L, cropBatch.PreviousBatchId);
        Assert.Equal(1796644800L, cropBatch.RefreshEndUnix);
        Assert.Equal(10, cropBatch.PageSize);
        Assert.Equal("PUB_001", cropBatch.Entries[0].PublishId);
        Assert.Equal(18, cropBatch.Entries[0].Price);
        Assert.True(cropBatch.Entries[1].IsStalePeriod);

        var seedBatch = await service.GetMarketListAsync(MarketBoardType.Seed, 0);
        Assert.Empty(seedBatch.Entries);
        Assert.Equal(537360872L, seedBatch.CurrentBatchId);
    }

    [Fact]
    public async Task ScanTopPricesAsync_FiltersStaleDeduplicatesAndSortsDescending()
    {
        int callCount = 0;
        var handler = new TestHttpMessageHandler(_ =>
        {
            callCount++;
            return callCount == 1
                ? TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoMarketListCropBatch1)
                : TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoMarketListCropBatch2);
        });

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=demo_token");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http);

        var reportedProgress = new List<int>();
        var progress = new SyncProgress(reportedProgress.Add);

        var ranked = await service.ScanTopPricesAsync(MarketBoardType.Crop, 120082, maxBatches: 2, progress: progress);

        Assert.Equal(2, callCount);
        Assert.Equal(new[] { 1, 2 }, reportedProgress);
        Assert.Equal(2, ranked.Count);
        Assert.DoesNotContain(ranked, x => x.IsStalePeriod);
        Assert.Equal("PUB_002", ranked[0].PublishId);
        Assert.Equal(25, ranked[0].Price);
        Assert.Equal("PUB_001", ranked[1].PublishId);
        Assert.Equal(18, ranked[1].Price);
        Assert.Equal("CODE_DUP_18", ranked[1].VisitCode);
    }

    [Fact]
    public async Task SendApiGetAsync_RetriesOnHttp429_AndSucceeds()
    {
        int attempts = 0;
        var handler = new TestHttpMessageHandler(_ =>
        {
            attempts++;
            if (attempts <= 2)
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            }

            return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoMarketListSeedEmpty);
        });

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=demo_token");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http);

        var result = await service.GetMarketListAsync(MarketBoardType.Seed);

        Assert.Equal(3, attempts);
        Assert.Equal(537360872L, result.CurrentBatchId);
    }

    [Fact]
    public async Task FileCookieProvider_ParsesJsonArrayAndFiltersThirdPartyDomains()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"bpp_cookie_test_{Guid.NewGuid():N}.json");
        try
        {
            string json = """
            [
              { "domain": ".mihoyo.com", "name": "cookie_token_v2", "value": "demo_val_1" },
              { "domain": "act.mihoyo.com", "name": "account_id_v2", "value": "demo_val_2" },
              { "domain": ".example.com", "name": "ignored_key", "value": "ignored_val" }
            ]
            """;
            await File.WriteAllTextAsync(tempFile, json);

            var provider = new FileMihoyoCookieProvider(FastTestOptions(cookiePath: tempFile));
            var result = await provider.GetCookieHeaderAsync();

            Assert.True(result.HasCookie);
            Assert.Contains("cookie_token_v2=demo_val_1", result.CookieHeader);
            Assert.Contains("account_id_v2=demo_val_2", result.CookieHeader);
            Assert.DoesNotContain("ignored_key", result.CookieHeader);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task GetMarketListAsync_LogsWarningAndExposesError_WhenRetcodeIsAuthExpiredOrRateLimited()
    {
        var logger = new ListLogger<MihoyoMarketDataService>();
        int callCount = 0;
        var handler = new TestHttpMessageHandler(_ =>
        {
            callCount++;
            return callCount == 1
                ? TestHttpMessageHandler.JsonResponse("""{"retcode":-500001,"message":"请求过于频繁，请稍后再试","data":null}""")
                : TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoAuthExpired);
        });

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=demo_token");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http, logger);

        var rateLimited = await service.GetMarketListAsync(MarketBoardType.Crop);
        Assert.Empty(rateLimited.Entries);
        Assert.Contains("-500001", rateLimited.ErrorMessage);
        Assert.Equal(rateLimited.ErrorMessage, service.LastErrorMessage);
        Assert.NotEqual(MarketAuthState.Expired, service.AuthState);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("-500001"));

        var expired = await service.GetMarketListAsync(MarketBoardType.Crop);
        Assert.Empty(expired.Entries);
        Assert.Contains("-100", expired.ErrorMessage);
        Assert.Equal(MarketAuthState.Expired, service.AuthState);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("-100"));
    }

    [Fact]
    public async Task ScanTopPricesAsync_StopsEarlyOnNonAuthError_AndPreservesPreviousBatches()
    {
        int callCount = 0;
        var handler = new TestHttpMessageHandler(_ =>
        {
            callCount++;
            return callCount == 1
                ? TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoMarketListCropBatch1)
                : TestHttpMessageHandler.JsonResponse("""{"retcode":-500001,"message":"触发限流","data":null}""");
        });

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=demo_token");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http);

        var ranked = await service.ScanTopPricesAsync(MarketBoardType.Crop, 120082, maxBatches: 5);

        Assert.Equal(2, callCount);
        Assert.Single(ranked);
        Assert.Contains("-500001", service.LastErrorMessage);
    }

    [Fact]
    public async Task ViewModel_SyncsExpiredAuthStateAndClearsPlayerInfo_WhenScanHitsAuthExpired()
    {
        int listCalls = 0;
        var handler = new TestHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/common/badge/v1/login/info", StringComparison.Ordinal))
            {
                return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoLoginInfoOk);
            }
            if (url.Contains("/event/hyg_wet_market/shop/home", StringComparison.Ordinal))
            {
                return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoShopHomeOk);
            }
            if (url.Contains("/event/hyg_wet_market/market/filter_options", StringComparison.Ordinal))
            {
                return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoFilterOptionsCropPage2);
            }

            listCalls++;
            return listCalls == 1
                ? TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoMarketListCropBatch1)
                : TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.MihoyoAuthExpired);
        });

        using var http = new HttpClient(handler);
        var cookieProvider = new StaticMihoyoCookieProvider("cookie_token_v2=demo_token");
        using var service = new MihoyoMarketDataService(cookieProvider, FastTestOptions(), http);
        var vm = new StarfriendMarketPageViewModel(service);

        await vm.EnsureInitializedAsync();
        Assert.Equal(MarketAuthState.Authenticated, vm.AuthState);
        Assert.Contains("星友测试号", vm.PlayerSummary);
        Assert.NotEmpty(vm.Listings);

        await vm.ScanTopPricesCommand.ExecuteAsync(null);

        Assert.Equal(MarketAuthState.Expired, vm.AuthState);
        Assert.False(vm.IsAuthenticated);
        Assert.True(vm.IsAuthRequired);
        Assert.Equal("未连接账号", vm.PlayerSummary);
        Assert.Empty(vm.Listings);
        Assert.Contains("-100", vm.StatusMessage);
        Assert.True(vm.IsStatusBannerVisible);
    }

    private sealed class SyncProgress : IProgress<int>
    {
        private readonly Action<int> _callback;
        public SyncProgress(Action<int> callback) => _callback = callback;
        public void Report(int value) => _callback(value);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
