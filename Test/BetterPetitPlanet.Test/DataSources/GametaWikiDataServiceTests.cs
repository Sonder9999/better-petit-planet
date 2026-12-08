using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using Xunit;

namespace BetterPetitPlanet.Test.DataSources;

public sealed class GametaWikiDataServiceTests
{
    private static string CreateTempCacheDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"bpp_gameta_cache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void I18nCatalog_MapsMessagesJsonKeys()
    {
        var catalog = GametaI18nCatalog.Parse(SanitizedHarFixtures.GametaMessagesZhHans, "zh-hans");

        Assert.True(catalog.Count > 0);
        Assert.Equal("友邻", catalog.GetCategoryDisplayName(WikiCategory.Neighbors));
        Assert.Equal("菜谱", catalog.GetCategoryDisplayName(WikiCategory.Recipes));
        Assert.Equal("海滨生物列表", catalog.GetCategoryDisplayName(WikiCategory.ShoreCreatures));
        Assert.True(catalog.TryGet("foot.materials", out string materialsLabel));
        Assert.Equal("材料列表", materialsLabel);
    }

    [Fact]
    public async Task SyncAndGetItemsAsync_ParsesHtmlCategoryAndSupportsSearch()
    {
        string cacheDir = CreateTempCacheDir();
        try
        {
            var handler = new TestHttpMessageHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.EndsWith("messages.json", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaMessagesZhHans);
                }

                if (url.Contains("/zh-hans/neighbors/_payload.json", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaEmptyCategoryPayload);
                }

                if (url.EndsWith("/zh-hans/neighbors/", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.HtmlResponse(SanitizedHarFixtures.GametaNeighborsListHtml);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var options = new GametaWikiOptions { CacheDirectory = cacheDir };
            using var service = new GametaWikiDataService(options, http);

            var sync = await service.SyncCategoryAsync(WikiCategory.Neighbors);

            Assert.False(sync.FromCache);
            Assert.Equal(2, sync.ItemCount);
            Assert.True(File.Exists(Path.Combine(cacheDir, "neighbors.json")));

            var all = await service.GetItemsAsync(WikiCategory.Neighbors);
            Assert.Equal(2, all.Count);
            Assert.Equal("yunguo", all[0].Slug);
            Assert.Equal("云果", all[0].Name);
            Assert.Equal("禾夏的友邻", all[0].SubCategory);
            Assert.Equal("9月19日", all[0].RarityOrTag);
            Assert.Equal("闷果儿", all[0].ShortNote);
            Assert.StartsWith("https://gameta.gg/petit-planet/", all[0].IconUrl);

            var filtered = await service.GetItemsAsync(WikiCategory.Neighbors, search: "闷果");
            Assert.Single(filtered);
            Assert.Equal("yunguo", filtered[0].Slug);
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetItemDetailAsync_DecodesLocalizedNeighborAndFallbackEnglishRecipe()
    {
        string cacheDir = CreateTempCacheDir();
        try
        {
            var handler = new TestHttpMessageHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.EndsWith("messages.json", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaMessagesZhHans);
                }

                if (url.Contains("/zh-hans/neighbors/yunguo/_payload.json", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaNeighborYunguoPayload);
                }

                if (url.Contains("/zh-hans/recipes/blissful-floral-and-fruit-tea/_payload.json", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (url.Contains("/petit-planet/recipes/blissful-floral-and-fruit-tea/_payload.json", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaRecipeTeaPayload);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var options = new GametaWikiOptions { CacheDirectory = cacheDir };
            using var service = new GametaWikiDataService(options, http);

            var neighbor = await service.GetItemDetailAsync(WikiCategory.Neighbors, "yunguo");
            Assert.NotNull(neighbor);
            Assert.Equal("1010", neighbor!.Summary.Id);
            Assert.Equal("云果", neighbor.Summary.Name);
            Assert.Equal("禾夏", neighbor.Attributes["星系"]);
            Assert.Equal("一叶小星球", neighbor.Attributes["星球"]);
            Assert.Contains("外婆菜饭", neighbor.IngredientsOrSources);
            Assert.Contains("一叶小星球", neighbor.Description);

            var recipe = await service.GetItemDetailAsync(WikiCategory.Recipes, "blissful-floral-and-fruit-tea");
            Assert.NotNull(recipe);
            Assert.Equal("Blissful Floral & Fruit Tea", recipe!.Summary.Name);
            Assert.Equal(10, recipe.Summary.SellPrice);
            Assert.Equal("Cooking Pot", recipe.Attributes["厨具"]);
            Assert.Equal("Sweet", recipe.Attributes["口味"]);
            Assert.Contains("Fruit or Flower x1", recipe.IngredientsOrSources);
            Assert.Contains("Catch a Shooting Star", recipe.IngredientsOrSources);
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DiskCache_ServesFreshCacheWithoutNetwork_AndDegradesToStaleCacheWhenOffline()
    {
        string cacheDir = CreateTempCacheDir();
        try
        {
            DateTimeOffset now = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
            bool networkOnline = true;

            var handler = new TestHttpMessageHandler(req =>
            {
                if (!networkOnline)
                {
                    throw new HttpRequestException("Simulated offline network.");
                }

                string url = req.RequestUri!.ToString();
                if (url.EndsWith("messages.json", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaMessagesZhHans);
                }

                if (url.Contains("/zh-hans/neighbors/_payload.json", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaEmptyCategoryPayload);
                }

                if (url.EndsWith("/zh-hans/neighbors/", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.HtmlResponse(SanitizedHarFixtures.GametaNeighborsListHtml);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            var options = new GametaWikiOptions
            {
                CacheDirectory = cacheDir,
                CacheTtl = TimeSpan.FromHours(24)
            };
            using var service = new GametaWikiDataService(options, http, clock: () => now);

            var firstSync = await service.SyncCategoryAsync(WikiCategory.Neighbors);
            Assert.False(firstSync.FromCache);
            Assert.Equal(2, firstSync.ItemCount);
            int requestsAfterFirstSync = handler.Requests.Count;

            // 1 小时后命中有效缓存，不发起新网络请求
            now = now.AddHours(1);
            var cachedSync = await service.SyncCategoryAsync(WikiCategory.Neighbors);
            Assert.True(cachedSync.FromCache);
            Assert.Equal(2, cachedSync.ItemCount);
            Assert.Equal(requestsAfterFirstSync, handler.Requests.Count);

            // 超过 24 小时 TTL 且网络离线，优雅降级返回本地旧缓存
            now = now.AddHours(25);
            networkOnline = false;
            var fallbackSync = await service.SyncCategoryAsync(WikiCategory.Neighbors);
            Assert.True(fallbackSync.FromCache);
            Assert.Equal(2, fallbackSync.ItemCount);

            var items = await service.GetItemsAsync(WikiCategory.Neighbors);
            Assert.Equal(2, items.Count);
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConcurrencyLimiter_CapsParallelHttpRequestsAtConfiguredLimit()
    {
        string cacheDir = CreateTempCacheDir();
        try
        {
            var handler = new TestHttpMessageHandler(async (req, ct) =>
            {
                string url = req.RequestUri!.ToString();
                if (url.EndsWith("messages.json", StringComparison.Ordinal))
                {
                    return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaMessagesZhHans);
                }

                await Task.Delay(40, ct);
                return TestHttpMessageHandler.JsonResponse(SanitizedHarFixtures.GametaNeighborYunguoPayload);
            });

            using var http = new HttpClient(handler);
            var options = new GametaWikiOptions
            {
                CacheDirectory = cacheDir,
                MaxConcurrency = 3
            };
            using var service = new GametaWikiDataService(options, http);

            // 预热语言包，避免并发计数受单次 i18n 锁影响
            await service.GetI18nCatalogAsync();

            var tasks = Enumerable.Range(1, 9)
                .Select(i => service.GetItemDetailAsync(WikiCategory.Neighbors, $"neighbor-{i}"))
                .ToArray();

            var results = await Task.WhenAll(tasks);

            Assert.All(results, Assert.NotNull);
            Assert.InRange(handler.MaxConcurrentRequests, 1, 3);
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
            }
        }
    }
}
