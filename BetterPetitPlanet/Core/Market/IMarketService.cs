using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.Core.Market;

public interface IMarketService
{
    bool HasConfiguredCookie { get; }
    string EffectiveCookieHeader { get; }

    /// <summary>尝试解析并应用新的 Cookie（支持原始 Header 或 JSON 文件内容），并保存到配置。</summary>
    CookieParseResult ApplyCookie(string rawCookieOrJson, string? sourceFilePath = null);

    /// <summary>清除已保存的 Cookie。</summary>
    void ClearCookie();

    Task<MarketLoginInfo> GetLoginInfoAsync(CancellationToken cancellationToken = default);
    Task<MarketHomeData> GetShopHomeAsync(CancellationToken cancellationToken = default);

    /// <summary>分页拉取全量筛选选项（未来新增任意作物/种子/商品时自动适配）。</summary>
    Task<IReadOnlyList<MarketFilterOption>> GetAllFilterOptionsAsync(
        MarketBoardType boardType,
        CancellationToken cancellationToken = default);

    /// <summary>请求一批市集看板数据（单次最多 100 条；重复调用即“换一批”）。</summary>
    Task<MarketListData> GetMarketListAsync(
        MarketBoardType boardType,
        long filterItemId = 0,
        CancellationToken cancellationToken = default);

    /// <summary>连续拉取多批市集数据并按 publish_id 去重汇总，便于快速发现高价岛屿。</summary>
    Task<MarketListData> ScanMultipleBatchesAsync(
        MarketBoardType boardType,
        long filterItemId = 0,
        int batchCount = 3,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>发布我的当前菜市/园艺行情到好星友市集。</summary>
    Task<MarketPublishResult> PublishMyMarketAsync(
        MarketBoardType boardType,
        bool withVisitCode,
        CancellationToken cancellationToken = default);

    /// <summary>按筛选与排序条件整理条目列表。</summary>
    IReadOnlyList<MarketEntry> FilterAndSortEntries(
        IEnumerable<MarketEntry> entries,
        long filterItemId,
        bool onlyWithVisitCode,
        bool hideStalePeriod,
        bool sortByPriceDescending,
        string? searchKeyword = null);

    /// <summary>汇总当前条目中各物品的最高收购价及最优可直达条目。</summary>
    IReadOnlyList<MarketBestPriceSummary> SummarizeBestPrices(
        IEnumerable<MarketEntry> entries,
        bool hideStalePeriod = true);
}
