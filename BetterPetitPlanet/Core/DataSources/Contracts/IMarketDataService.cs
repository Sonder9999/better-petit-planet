using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.Core.DataSources.Contracts;

public interface IMarketDataService
{
    MarketAuthState AuthState { get; }
    string? LastErrorMessage => null;
    Task<MarketHomeStatus> GetHomeStatusAsync(CancellationToken ct = default);
    Task<IReadOnlyList<MarketFilterOption>> GetFilterOptionsAsync(MarketBoardType boardType, CancellationToken ct = default);
    Task<MarketBatchResult> GetMarketListAsync(MarketBoardType boardType, int filterItemId = 0, CancellationToken ct = default);
    Task<IReadOnlyList<MarketListing>> ScanTopPricesAsync(
        MarketBoardType boardType,
        int filterItemId = 0,
        int maxBatches = 5,
        IProgress<int>? progress = null,
        CancellationToken ct = default);
    Task<MarketPublishOutcome> PublishMyMarketAsync(
        MarketBoardType boardType,
        bool withVisitCode = true,
        CancellationToken ct = default);
}
