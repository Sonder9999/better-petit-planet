using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BetterPetitPlanet.Test.DataSources;

public sealed class DataSourceServiceCollectionExtensionsTests
{
    [Fact]
    public void AddBppDataSources_ReplacesExistingMockRegistrationsWithRealAdapters()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMarketDataService, DummyMarketService>();
        services.AddSingleton<IWikiDataService, DummyWikiService>();

        services.AddBppDataSources(
            mihoyo => mihoyo.MaxRetryAttempts = 1,
            gameta => gameta.MaxConcurrency = 2);

        using var provider = services.BuildServiceProvider();

        var market = provider.GetRequiredService<IMarketDataService>();
        var wiki = provider.GetRequiredService<IWikiDataService>();

        Assert.IsType<MihoyoMarketDataService>(market);
        Assert.IsType<GametaWikiDataService>(wiki);
        Assert.Equal(1, provider.GetRequiredService<MihoyoMarketOptions>().MaxRetryAttempts);
        Assert.Equal(2, provider.GetRequiredService<GametaWikiOptions>().MaxConcurrency);
    }

    private sealed class DummyMarketService : IMarketDataService
    {
        public MarketAuthState AuthState => MarketAuthState.Unknown;
        public Task<MarketHomeStatus> GetHomeStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new MarketHomeStatus(MarketAuthState.Unknown, null, null, null));
        public Task<IReadOnlyList<MarketFilterOption>> GetFilterOptionsAsync(MarketBoardType boardType, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MarketFilterOption>>(Array.Empty<MarketFilterOption>());
        public Task<MarketBatchResult> GetMarketListAsync(MarketBoardType boardType, int filterItemId = 0, CancellationToken ct = default) =>
            Task.FromResult(new MarketBatchResult(Array.Empty<MarketListing>(), 0, 0, 0, 0));
        public Task<IReadOnlyList<MarketListing>> ScanTopPricesAsync(MarketBoardType boardType, int filterItemId = 0, int maxBatches = 5, IProgress<int>? progress = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MarketListing>>(Array.Empty<MarketListing>());
        public Task<MarketPublishOutcome> PublishMyMarketAsync(MarketBoardType boardType, bool withVisitCode = true, CancellationToken ct = default) =>
            Task.FromResult(new MarketPublishOutcome(true));
    }

    private sealed class DummyWikiService : IWikiDataService
    {
        public Task<IReadOnlyList<WikiItemSummary>> GetItemsAsync(WikiCategory category, string? search = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<WikiItemSummary>>(Array.Empty<WikiItemSummary>());
        public Task<WikiItemDetail?> GetItemDetailAsync(WikiCategory category, string slug, CancellationToken ct = default) =>
            Task.FromResult<WikiItemDetail?>(null);
        public Task<WikiSyncResult> SyncCategoryAsync(WikiCategory category, bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(new WikiSyncResult(category, 0, DateTimeOffset.UtcNow, true));
    }
}
