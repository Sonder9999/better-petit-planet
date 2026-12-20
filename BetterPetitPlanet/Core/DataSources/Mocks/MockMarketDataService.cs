using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.DataSources.Mocks;

/// <summary>
/// 好星友市集本地 Mock 数据源：优先加载 mock_data/act_mihoyo_mock_sample.json，缺失时自动回退至同源内置脱敏样本。
/// </summary>
public sealed class MockMarketDataService : IMarketDataService
{
    private readonly object _sync = new();
    private readonly List<MarketFilterOption> _cropFilters = [];
    private readonly List<MarketFilterOption> _seedFilters = [];
    private readonly List<MarketListing> _cropListings = [];
    private readonly List<MarketListing> _seedListings = [];
    private MarketPlayerInfo _player;
    private long _cropRemainSeconds = 14386;
    private long _seedRemainSeconds = 50386;
    private long _batchCounter = 268925776;
    private int _pageCursor;
    private bool _loaded;

    public MarketAuthState AuthState { get; private set; } = MarketAuthState.Authenticated;

    public MockMarketDataService()
    {
        _player = new MarketPlayerInfo(
            Uid: "DEMO_PUB_001",
            Nickname: "星谷旅人",
            RegionName: "露卡之心",
            AvatarUrl: "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/d0301f12394939d17cfbead0027ca1d8.png",
            VisitCode: "TEST0001");
        EnsureLoaded();
    }

    public void SetSimulatedAuthState(MarketAuthState state)
    {
        AuthState = state;
    }

    public Task<MarketHomeStatus> GetHomeStatusAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureLoaded();

        if (AuthState == MarketAuthState.MissingCookie)
        {
            return Task.FromResult(new MarketHomeStatus(
                MarketAuthState.MissingCookie,
                Player: null,
                CropCountdown: null,
                SeedCountdown: null,
                ErrorMessage: "未配置米游社登录态"));
        }

        if (AuthState == MarketAuthState.Expired)
        {
            return Task.FromResult(new MarketHomeStatus(
                MarketAuthState.Expired,
                Player: null,
                CropCountdown: null,
                SeedCountdown: null,
                ErrorMessage: "登录态已过期，请重新导入 Cookie"));
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cropCountdown = new MarketCountdown(
            ServerTimeUnix: now,
            RefreshStartUnix: now - 3600,
            RefreshEndUnix: now + _cropRemainSeconds,
            RemainSeconds: _cropRemainSeconds,
            LoggedInCurrentSlot: true);

        var seedCountdown = new MarketCountdown(
            ServerTimeUnix: now,
            RefreshStartUnix: now - 7200,
            RefreshEndUnix: now + _seedRemainSeconds,
            RemainSeconds: _seedRemainSeconds,
            LoggedInCurrentSlot: true);

        IReadOnlyList<MarketMyCropItem> myCrops =
        [
            new MarketMyCropItem(30215, "小麦", "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/0674d851607ebeed6f574b60e9c8c80f.png", 7),
            new MarketMyCropItem(120027, "水稻", "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/bf4677a06eea957349eb8c3da20a4116.png", 14),
            new MarketMyCropItem(120082, "辣椒", "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/993306e378f21275f56b8502e129ecc6.png", 17)
        ];

        return Task.FromResult(new MarketHomeStatus(
            MarketAuthState.Authenticated,
            _player,
            cropCountdown,
            seedCountdown,
            MyCrops: myCrops));
    }

    public Task<MarketPublishOutcome> PublishMyMarketAsync(
        MarketBoardType boardType,
        bool withVisitCode = true,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (AuthState != MarketAuthState.Authenticated)
        {
            return Task.FromResult(new MarketPublishOutcome(false, "未登录，无法分享"));
        }

        return Task.FromResult(new MarketPublishOutcome(true, "已成功分享今日菜市（模拟）"));
    }

    public Task<IReadOnlyList<MarketFilterOption>> GetFilterOptionsAsync(
        MarketBoardType boardType,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureLoaded();

        if (AuthState != MarketAuthState.Authenticated)
        {
            return Task.FromResult<IReadOnlyList<MarketFilterOption>>(Array.Empty<MarketFilterOption>());
        }

        var source = boardType == MarketBoardType.Crop ? _cropFilters : _seedFilters;
        return Task.FromResult<IReadOnlyList<MarketFilterOption>>(source.ToList());
    }

    public Task<MarketBatchResult> GetMarketListAsync(
        MarketBoardType boardType,
        int filterItemId = 0,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureLoaded();

        if (AuthState != MarketAuthState.Authenticated)
        {
            return Task.FromResult(new MarketBatchResult(Array.Empty<MarketListing>(), 0, 0, 0, 0));
        }

        List<MarketListing> pool;
        long prevBatch;
        long curBatch;
        lock (_sync)
        {
            prevBatch = _batchCounter;
            curBatch = ++_batchCounter;
            var all = boardType == MarketBoardType.Crop ? _cropListings : _seedListings;
            var filtered = filterItemId > 0
                ? all.Where(x => x.ItemId == filterItemId).ToList()
                : all.ToList();

            const int pageSize = 12;
            if (filtered.Count <= pageSize)
            {
                pool = filtered;
            }
            else
            {
                int start = (_pageCursor * pageSize) % filtered.Count;
                _pageCursor++;
                pool = new List<MarketListing>(pageSize);
                for (int i = 0; i < pageSize; i++)
                {
                    pool.Add(filtered[(start + i) % filtered.Count]);
                }
            }
        }

        long refreshEnd = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            + (boardType == MarketBoardType.Crop ? _cropRemainSeconds : _seedRemainSeconds);

        return Task.FromResult(new MarketBatchResult(
            Entries: pool,
            CurrentBatchId: curBatch,
            PreviousBatchId: prevBatch,
            RefreshEndUnix: refreshEnd,
            PageSize: 12));
    }

    public async Task<IReadOnlyList<MarketListing>> ScanTopPricesAsync(
        MarketBoardType boardType,
        int filterItemId = 0,
        int maxBatches = 5,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        EnsureLoaded();
        if (AuthState != MarketAuthState.Authenticated)
        {
            return Array.Empty<MarketListing>();
        }

        int batches = Math.Max(1, maxBatches);
        var dedup = new Dictionary<string, MarketListing>(StringComparer.Ordinal);

        for (int i = 0; i < batches; i++)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await GetMarketListAsync(boardType, filterItemId, ct).ConfigureAwait(false);
            foreach (var entry in batch.Entries)
            {
                if (entry.IsStalePeriod)
                {
                    continue;
                }

                string key = string.IsNullOrWhiteSpace(entry.PublishId)
                    ? $"{entry.PublisherUid}:{entry.ItemId}:{entry.Price}"
                    : entry.PublishId;

                if (!dedup.TryGetValue(key, out var existing) || entry.Price > existing.Price)
                {
                    dedup[key] = entry;
                }
            }

            progress?.Report(i + 1);
            if (i < batches - 1)
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
            }
        }

        return dedup.Values
            .OrderByDescending(x => x.Price)
            .ThenByDescending(x => !string.IsNullOrWhiteSpace(x.VisitCode))
            .ThenBy(x => x.PublishId, StringComparer.Ordinal)
            .ToList();
    }

    private void EnsureLoaded()
    {
        lock (_sync)
        {
            if (_loaded) return;
            _loaded = true;

            if (!TryLoadFromSampleJson())
            {
                LoadBuiltInFallback();
            }
        }
    }

    private bool TryLoadFromSampleJson()
    {
        string[] candidatePaths =
        [
            Path.Combine(AppPathResolver.InstallRoot, "mock_data", "act_mihoyo_mock_sample.json"),
            Path.Combine(AppPathResolver.InstallRoot, "data", "mock", "act_mihoyo_mock_sample.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "mock_data", "act_mihoyo_mock_sample.json")
        ];

        string? found = candidatePaths.FirstOrDefault(File.Exists);
        if (found is null)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(found));
            var root = doc.RootElement;

            if (root.TryGetProperty("shop_home", out var shopHome)
                && shopHome.TryGetProperty("data", out var homeData))
            {
                if (homeData.TryGetProperty("crop_countdown", out var cc))
                {
                    _cropRemainSeconds = ReadFlexibleLong(cc, "remain_seconds", _cropRemainSeconds);
                }
                if (homeData.TryGetProperty("seed_countdown", out var sc))
                {
                    _seedRemainSeconds = ReadFlexibleLong(sc, "remain_seconds", _seedRemainSeconds);
                }
            }

            ParseFilterOptions(root, "filter_options_crop", _cropFilters);
            ParseFilterOptions(root, "filter_options_seed", _seedFilters);

            if (root.TryGetProperty("market_list_samples", out var samples) && samples.ValueKind == JsonValueKind.Array)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var sample in samples.EnumerateArray())
                {
                    string query = sample.TryGetProperty("query", out var q) ? q.GetString() ?? string.Empty : string.Empty;
                    bool isSeed = query.Contains("type=Seed", StringComparison.OrdinalIgnoreCase);
                    var boardType = isSeed ? MarketBoardType.Seed : MarketBoardType.Crop;
                    var targetList = isSeed ? _seedListings : _cropListings;

                    if (!sample.TryGetProperty("response", out var resp)
                        || !resp.TryGetProperty("data", out var data)
                        || !data.TryGetProperty("entries", out var entries)
                        || entries.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var entry in entries.EnumerateArray())
                    {
                        string publishId = ReadString(entry, "publish_id");
                        if (!string.IsNullOrWhiteSpace(publishId) && !seen.Add($"{boardType}:{publishId}"))
                        {
                            continue;
                        }

                        var pub = entry.TryGetProperty("publisher", out var pObj) ? pObj : default;
                        var item = entry.TryGetProperty("item", out var iObj) ? iObj : default;

                        targetList.Add(new MarketListing(
                            PublishId: publishId,
                            BatchId: ReadFlexibleLong(entry, "batch_id", _batchCounter),
                            BoardType: boardType,
                            ItemId: (int)ReadFlexibleLong(item, "item_id", 0),
                            ItemName: ReadString(item, "name"),
                            ItemIconUrl: ReadString(item, "icon_url"),
                            Price: (int)ReadFlexibleLong(item, "price", 0),
                            PublisherUid: ReadString(pub, "uid"),
                            PublisherNickname: ReadString(pub, "nickname"),
                            PublisherAvatarUrl: ReadString(pub, "avatar_url"),
                            VisitCode: ReadString(entry, "visit_code"),
                            IsStalePeriod: entry.TryGetProperty("stale_period", out var sp) && sp.ValueKind == JsonValueKind.True));
                    }
                }
            }

            if (_cropFilters.Count == 0 || _cropListings.Count == 0)
            {
                LoadBuiltInFallback();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ParseFilterOptions(JsonElement root, string key, List<MarketFilterOption> target)
    {
        if (!root.TryGetProperty(key, out var section)
            || !section.TryGetProperty("data", out var data)
            || !data.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in items.EnumerateArray())
        {
            int id = (int)ReadFlexibleLong(item, "id", 0);
            string name = ReadString(item, "value");
            if (id > 0 && !string.IsNullOrWhiteSpace(name))
            {
                target.Add(new MarketFilterOption(id, name));
            }
        }
    }

    private void LoadBuiltInFallback()
    {
        _cropFilters.Clear();
        _cropFilters.AddRange(
        [
            new MarketFilterOption(120082, "辣椒"),
            new MarketFilterOption(120027, "水稻"),
            new MarketFilterOption(30215, "小麦")
        ]);

        _seedFilters.Clear();
        _seedFilters.AddRange(
        [
            new MarketFilterOption(120080, "辣椒种子"),
            new MarketFilterOption(120025, "水稻种子"),
            new MarketFilterOption(30212, "小麦种子")
        ]);

        const string chiliIcon = "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/993306e378f21275f56b8502e129ecc6.png";
        const string riceIcon = "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/bf4677a06eea957349eb8c3da20a4116.png";
        const string wheatIcon = "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/0674d851607ebeed6f574b60e9c8c80f.png";
        const string avatarA = "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/ca3fb49b0e68804e9cc14962faaba755.png";
        const string avatarB = "https://act-webstatic.mihoyo.com/darkmatter/hyg/prod_gf_cn/item_icon_7e4daf/97b14627c9f33e4eab665c90c054c4f3.png";

        _cropListings.Clear();
        _cropListings.AddRange(
        [
            new MarketListing("DEMO_LIST_001", 268925776, MarketBoardType.Crop, 120027, "水稻", riceIcon, 21, "DEMO_PUB_002", "测试摊主02", avatarA, "TEST0002", false),
            new MarketListing("DEMO_LIST_002", 268925776, MarketBoardType.Crop, 120082, "辣椒", chiliIcon, 21, "DEMO_PUB_003", "测试摊主03", avatarB, "TEST0003", false),
            new MarketListing("DEMO_LIST_003", 268925776, MarketBoardType.Crop, 120082, "辣椒", chiliIcon, 18, "DEMO_PUB_004", "测试摊主04", avatarA, "TEST0004", false),
            new MarketListing("DEMO_LIST_004", 268925776, MarketBoardType.Crop, 120082, "辣椒", chiliIcon, 17, "DEMO_PUB_005", "测试摊主05", avatarB, "TEST0005", false),
            new MarketListing("DEMO_LIST_005", 268925776, MarketBoardType.Crop, 120027, "水稻", riceIcon, 16, "DEMO_PUB_006", "测试摊主06", avatarA, "TEST0006", false),
            new MarketListing("DEMO_LIST_006", 268925776, MarketBoardType.Crop, 120027, "水稻", riceIcon, 16, "DEMO_PUB_007", "测试摊主07", avatarB, "TEST0007", false),
            new MarketListing("DEMO_LIST_007", 268925776, MarketBoardType.Crop, 120027, "水稻", riceIcon, 15, "DEMO_PUB_008", "测试摊主08", avatarA, "TEST0008", false),
            new MarketListing("DEMO_LIST_008", 268925776, MarketBoardType.Crop, 120082, "辣椒", chiliIcon, 15, "DEMO_PUB_009", "测试摊主09", avatarB, "TEST0009", false),
            new MarketListing("DEMO_LIST_009", 268925776, MarketBoardType.Crop, 30215, "小麦", wheatIcon, 14, "DEMO_PUB_010", "测试摊主10", avatarA, "TEST0010", false),
            new MarketListing("DEMO_LIST_010", 268925776, MarketBoardType.Crop, 30215, "小麦", wheatIcon, 11, "DEMO_PUB_011", "测试摊主11", avatarB, "TEST0011", false),
            new MarketListing("DEMO_LIST_011", 268925776, MarketBoardType.Crop, 30215, "小麦", wheatIcon, 8, "DEMO_PUB_012", "测试摊主12", avatarA, "", false),
            new MarketListing("DEMO_LIST_012", 268925776, MarketBoardType.Crop, 120027, "水稻", riceIcon, 15, "DEMO_PUB_013", "测试摊主13", avatarB, "TEST0013", false)
        ]);

        _seedListings.Clear();
    }

    private static string ReadString(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propName, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static long ReadFlexibleLong(JsonElement obj, string propName, long fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propName, out var prop))
        {
            return fallback;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String
            && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            return parsed;
        }

        return fallback;
    }
}
