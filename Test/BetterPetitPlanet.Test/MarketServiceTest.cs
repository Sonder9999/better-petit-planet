using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Market;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test;

public sealed class MarketServiceTest
{
    private readonly ITestOutputHelper _output;

    public MarketServiceTest(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class StubConfigService : IConfigService
    {
        public AppConfig Config { get; } = new();
        public Task InitializeAsync() => Task.CompletedTask;
        public void Reload() { }
        public void Save() { }
        public void SaveImmediate() { }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<Uri> RequestedUris { get; } = [];

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != null)
            {
                RequestedUris.Add(request.RequestUri);
            }
            return Task.FromResult(_responder(request));
        }
    }

    [Fact]
    public void CookieParser_ParsesJsonArrayAndFiltersNonMihoyoDomains()
    {
        string json = """
        [
          {"domain": ".mihoyo.com", "name": "e_hyg_token", "value": "tok123"},
          {"domain": ".mihoyo.com", "name": "account_id_v2", "value": "295079136"},
          {"domain": ".google.com", "name": "ignored", "value": "xyz"}
        ]
        """;

        var result = MarketCookieParser.Parse(json);

        Assert.True(result.IsValid);
        Assert.True(result.HasAuthToken);
        Assert.Equal(2, result.CookieCount);
        Assert.Contains("e_hyg_token=tok123", result.CookieHeader);
        Assert.DoesNotContain("ignored=", result.CookieHeader);
    }

    [Fact]
    public void CookieParser_ParsesRawHeaderString()
    {
        var result = MarketCookieParser.Parse("Cookie: cookie_token_v2=abc; account_id_v2=12345; mi18nLang=zh-cn");

        Assert.True(result.IsValid);
        Assert.True(result.HasAuthToken);
        Assert.Equal(3, result.CookieCount);
        Assert.Contains("cookie_token_v2=abc", result.CookieHeader);
    }

    [Theory]
    [InlineData("<#4af>泥棒猫", "泥棒猫", "#44aaff")]
    [InlineData("<#fa93bf>晴", "晴", "#fa93bf")]
    [InlineData("<color=#ff00aa>星友A</color>", "星友A", "#ff00aa")]
    [InlineData("普通昵称", "普通昵称", null)]
    public void NicknameFormatter_StripsRichColorTags(string raw, string expectedClean, string? expectedHex)
    {
        Assert.Equal(expectedClean, MarketNicknameFormatter.StripColorTags(raw));
        Assert.Equal(expectedHex, MarketNicknameFormatter.ExtractAccentHex(raw));
    }

    [Fact]
    public async Task FilterOptions_DynamicallyPaginatesFutureCrops()
    {
        var cfg = new StubConfigService();
        var handler = new StubHttpHandler(req =>
        {
            string query = req.RequestUri!.Query;
            string payload = query.Contains("offset=0")
                ? """{"retcode":0,"message":"OK","data":{"items":[{"id":30215,"value":"小麦"},{"id":120027,"value":"水稻"},{"id":120082,"value":"辣椒"}],"has_more":true,"offset":3}}"""
                : """{"retcode":0,"message":"OK","data":{"items":[{"id":120099,"value":"草莓"},{"id":120100,"value":"南瓜"}],"has_more":false,"offset":5}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var client = new MarketApiClient(cfg, http);

        var options = await client.GetAllFilterOptionsAsync(MarketBoardType.Crop);

        Assert.Equal(5, options.Count);
        Assert.Equal(["小麦", "水稻", "辣椒", "草莓", "南瓜"], options.Select(x => x.Value).ToArray());
        Assert.Equal(2, handler.RequestedUris.Count);
    }

    [Fact]
    public void FilterSortAndBestPriceSummary_WorksAcrossMultipleItems()
    {
        var cfg = new StubConfigService();
        using var client = new MarketApiClient(cfg);

        var entries = new List<MarketEntry>
        {
            new() { PublishId = "1", VisitCode = "", StalePeriod = false, Publisher = new() { Uid = "101", Nickname = "A" }, Item = new() { ItemId = 120082, Name = "辣椒", Price = 24 } },
            new() { PublishId = "2", VisitCode = "CODE22B", StalePeriod = false, Publisher = new() { Uid = "205", Nickname = "B" }, Item = new() { ItemId = 120082, Name = "辣椒", Price = 22 } },
            new() { PublishId = "2a", VisitCode = "CODE22A", StalePeriod = false, Publisher = new() { Uid = "102", Nickname = "B2" }, Item = new() { ItemId = 120082, Name = "辣椒", Price = 22 } },
            new() { PublishId = "3", VisitCode = "OLD99", StalePeriod = true, Publisher = new() { Uid = "103", Nickname = "C" }, Item = new() { ItemId = 120082, Name = "辣椒", Price = 30 } },
            new() { PublishId = "4", VisitCode = "RICE21", StalePeriod = false, Publisher = new() { Uid = "104", Nickname = "D" }, Item = new() { ItemId = 120027, Name = "水稻", Price = 21 } }
        };

        // 验证默认智能排行：有星空码优先 → 价格由高到低 → UID 升序
        var rankedAll = client.FilterAndSortEntries(entries, filterItemId: 0, onlyWithVisitCode: false, hideStalePeriod: true, sortByPriceDescending: true);
        Assert.Equal(["2a", "2", "4", "1"], rankedAll.Select(e => e.PublishId).ToArray());

        var filtered = client.FilterAndSortEntries(entries, filterItemId: 0, onlyWithVisitCode: true, hideStalePeriod: true, sortByPriceDescending: true);
        Assert.Equal(3, filtered.Count);
        Assert.Equal("2a", filtered[0].PublishId);
        Assert.Equal("2", filtered[1].PublishId);
        Assert.Equal("4", filtered[2].PublishId);

        var summary = client.SummarizeBestPrices(entries, hideStalePeriod: true);
        Assert.Equal(2, summary.Count);
        var chili = summary.Single(s => s.ItemId == 120082);
        Assert.Equal(24, chili.HighestPrice);
        Assert.Equal("CODE22B", chili.BestEntryWithVisitCode?.VisitCode);
    }

    [Fact]
    public async Task LiveApiSmokeTest_WithLocalCookieFile()
    {
        string? cookiePath = Environment.GetEnvironmentVariable("BPP_MARKET_COOKIE_FILE");
        if (string.IsNullOrWhiteSpace(cookiePath) || !File.Exists(cookiePath))
        {
            _output.WriteLine("Skipping live smoke test: set BPP_MARKET_COOKIE_FILE to run live API verification.");
            return;
        }

        var cfg = new StubConfigService();
        using var client = new MarketApiClient(cfg);

        var parsed = MarketCookieParser.ParseFromFile(cookiePath);
        Assert.True(parsed.IsValid, parsed.ErrorMessage);
        Assert.True(parsed.HasAuthToken);
        client.ApplyCookie(File.ReadAllText(cookiePath), cookiePath);

        // 1. Login Info
        var login = await client.GetLoginInfoAsync();
        Assert.False(string.IsNullOrWhiteSpace(login.GameUid));
        _output.WriteLine($"Login: {login.CleanNickname} (UID={login.GameUid}, Lv.{login.Level}, Server={login.ServerDisplayName})");

        // 2. Shop Home
        var home = await client.GetShopHomeAsync();
        Assert.NotNull(home.Player);
        Assert.NotEmpty(home.Crops);
        _output.WriteLine($"Home: VisitCode={home.VisitCode?.Code}, Crops={string.Join(", ", home.Crops.Select(c => $"{c.Name}:{c.Price}({c.PriceMultiplier}%)"))}");

        // 3. Dynamic Filter Options
        var cropFilters = await client.GetAllFilterOptionsAsync(MarketBoardType.Crop);
        Assert.NotEmpty(cropFilters);
        _output.WriteLine($"Dynamic Crop Filters ({cropFilters.Count}): {string.Join(", ", cropFilters.Select(f => $"{f.Value}({f.Id})"))}");

        // 4. Market List (All) + Filtered + Batch Refresh ("换一批")
        var listAll = await client.GetMarketListAsync(MarketBoardType.Crop, 0);
        Assert.NotEmpty(listAll.Entries);
        _output.WriteLine($"Market List (All): {listAll.Entries.Count} entries, max price={listAll.Entries.Max(e => e.Item.Price)}");

        long targetItemId = cropFilters[^1].Id;
        var batch1 = await client.GetMarketListAsync(MarketBoardType.Crop, targetItemId);
        var batch2 = await client.GetMarketListAsync(MarketBoardType.Crop, targetItemId);
        Assert.NotEmpty(batch1.Entries);
        Assert.NotEmpty(batch2.Entries);
        Assert.All(batch1.Entries, e => Assert.Equal(targetItemId, e.Item.ItemId));

        // 5. Multi-batch scan & best price summary
        var scanned = await client.ScanMultipleBatchesAsync(MarketBoardType.Crop, 0, batchCount: 2);
        var bestSummaries = client.SummarizeBestPrices(scanned.Entries);
        Assert.NotEmpty(bestSummaries);
        foreach (var s in bestSummaries)
        {
            _output.WriteLine($"Best {s.ItemName}: max={s.HighestPrice} (with code: {s.BestEntryWithVisitCode?.Item.Price} / {s.BestEntryWithVisitCode?.VisitCode}, count={s.EntryCount})");
        }
    }
}
