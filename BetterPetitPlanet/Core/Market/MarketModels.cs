using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace BetterPetitPlanet.Core.Market;

public enum MarketBoardType
{
    Crop = 0,
    Seed = 1,
    Goods = 2
}

public static class MarketBoardTypeExtensions
{
    public static string ToListQueryValue(this MarketBoardType type) => type switch
    {
        MarketBoardType.Crop => "Crop",
        MarketBoardType.Seed => "Seed",
        MarketBoardType.Goods => "Goods",
        _ => "Crop"
    };

    public static string ToFilterDictType(this MarketBoardType type) => type switch
    {
        MarketBoardType.Crop => "crop",
        MarketBoardType.Seed => "seed",
        MarketBoardType.Goods => "goods",
        _ => "crop"
    };

    public static string ToDisplayName(this MarketBoardType type) => type switch
    {
        MarketBoardType.Crop => "菜市看板 · 作物",
        MarketBoardType.Seed => "园艺看板 · 种子",
        MarketBoardType.Goods => "商店看板 · 商品",
        _ => "菜市看板"
    };
}

public sealed class MihoyoApiEnvelope<T>
{
    [JsonProperty("retcode")]
    public int Retcode { get; set; }

    [JsonProperty("message")]
    public string Message { get; set; } = string.Empty;

    [JsonProperty("data")]
    public T? Data { get; set; }

    [JsonIgnore]
    public bool IsSuccess => Retcode == 0;
}

public sealed class MarketLoginInfo
{
    [JsonProperty("game")]
    public string Game { get; set; } = string.Empty;

    [JsonProperty("region")]
    public string Region { get; set; } = string.Empty;

    [JsonProperty("game_uid")]
    public string GameUid { get; set; } = string.Empty;

    [JsonProperty("level")]
    public int Level { get; set; }

    [JsonProperty("nickname")]
    public string Nickname { get; set; } = string.Empty;

    [JsonProperty("region_name")]
    public string RegionName { get; set; } = string.Empty;

    [JsonProperty("account_id")]
    public string AccountId { get; set; } = string.Empty;

    [JsonIgnore]
    public string CleanNickname => MarketNicknameFormatter.StripColorTags(Nickname);

    [JsonIgnore]
    public string ServerDisplayName => ResolveServerName(RegionName);

    public static string ResolveServerName(string? region) => region switch
    {
        "prod_gf_cn" or "rel_sdk_cn" or "beta_release01_cn" => "露卡之心",
        _ => string.IsNullOrWhiteSpace(region) ? "未知区服" : region
    };
}

public sealed class MarketPlayerInfo
{
    [JsonProperty("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonProperty("nickname")]
    public string Nickname { get; set; } = string.Empty;

    [JsonProperty("avatar_id")]
    public int AvatarId { get; set; }

    [JsonProperty("avatar_url")]
    public string AvatarUrl { get; set; } = string.Empty;

    [JsonProperty("region_name")]
    public string RegionName { get; set; } = string.Empty;

    [JsonIgnore]
    public string CleanNickname => MarketNicknameFormatter.StripColorTags(Nickname);

    [JsonIgnore]
    public string ServerDisplayName => MarketLoginInfo.ResolveServerName(RegionName);
}

public sealed class MarketCountdown
{
    [JsonProperty("server_time")]
    public long ServerTime { get; set; }

    [JsonProperty("refresh_end_time")]
    public long RefreshEndTime { get; set; }

    [JsonProperty("remain_seconds")]
    public long RemainSeconds { get; set; }

    [JsonProperty("refresh_start_time")]
    public long RefreshStartTime { get; set; }

    [JsonProperty("logged_in_current_slot")]
    public bool LoggedInCurrentSlot { get; set; }

    [JsonIgnore]
    public DateTimeOffset? RefreshEndLocalTime =>
        RefreshEndTime > 0 ? DateTimeOffset.FromUnixTimeSeconds(RefreshEndTime).ToLocalTime() : null;
}

public sealed class MarketItemInfo
{
    [JsonProperty("item_id")]
    public long ItemId { get; set; }

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("icon_url")]
    public string IconUrl { get; set; } = string.Empty;

    [JsonProperty("price")]
    public int Price { get; set; }

    [JsonProperty("category_name")]
    public string CategoryName { get; set; } = string.Empty;

    [JsonProperty("category_l1")]
    public int CategoryL1 { get; set; }

    [JsonProperty("category_l2")]
    public int CategoryL2 { get; set; }

    [JsonProperty("price_multiplier")]
    public int PriceMultiplier { get; set; }
}

public sealed class MarketVisitCode
{
    [JsonProperty("code")]
    public string Code { get; set; } = string.Empty;

    [JsonProperty("remain_seconds")]
    public long RemainSeconds { get; set; }

    [JsonProperty("available")]
    public bool Available { get; set; }
}

public sealed class MarketHomeData
{
    [JsonProperty("player")]
    public MarketPlayerInfo? Player { get; set; }

    [JsonProperty("crop_countdown")]
    public MarketCountdown? CropCountdown { get; set; }

    [JsonProperty("seed_countdown")]
    public MarketCountdown? SeedCountdown { get; set; }

    [JsonProperty("goods_countdown")]
    public MarketCountdown? GoodsCountdown { get; set; }

    [JsonProperty("weekly_countdown")]
    public MarketCountdown? WeeklyCountdown { get; set; }

    [JsonProperty("crops")]
    public List<MarketItemInfo> Crops { get; set; } = [];

    [JsonProperty("seeds")]
    public List<MarketItemInfo> Seeds { get; set; } = [];

    [JsonProperty("goods")]
    public List<MarketItemInfo> Goods { get; set; } = [];

    [JsonProperty("visit_code")]
    public MarketVisitCode? VisitCode { get; set; }

    [JsonProperty("timezone")]
    public int Timezone { get; set; } = 8;

    [JsonProperty("crop_need_game_login_hint")]
    public bool CropNeedGameLoginHint { get; set; }

    [JsonProperty("last_save_time")]
    public long LastSaveTime { get; set; }
}

public sealed class MarketFilterOption
{
    [JsonProperty("id")]
    public long Id { get; set; }

    [JsonProperty("value")]
    public string Value { get; set; } = string.Empty;

    /// <summary>动态关联的远端图标地址（从 shop/home 或 market/list 自动补全）。</summary>
    [JsonIgnore]
    public string IconUrl { get; set; } = string.Empty;
}

public sealed class MarketFilterOptionsPage
{
    [JsonProperty("items")]
    public List<MarketFilterOption> Items { get; set; } = [];

    [JsonProperty("has_more")]
    public bool HasMore { get; set; }

    [JsonProperty("offset")]
    public int Offset { get; set; }
}

public sealed class MarketEntry
{
    [JsonProperty("publisher")]
    public MarketPlayerInfo Publisher { get; set; } = new();

    [JsonProperty("item")]
    public MarketItemInfo Item { get; set; } = new();

    [JsonProperty("visit_code")]
    public string VisitCode { get; set; } = string.Empty;

    [JsonProperty("stale_period")]
    public bool StalePeriod { get; set; }

    [JsonProperty("batch_id")]
    public long BatchId { get; set; }

    [JsonProperty("publish_id")]
    public string PublishId { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasVisitCode => !string.IsNullOrWhiteSpace(VisitCode);
}

public sealed class MarketListData
{
    [JsonProperty("entries")]
    public List<MarketEntry> Entries { get; set; } = [];

    [JsonProperty("page_size")]
    public int PageSize { get; set; }

    [JsonProperty("cur_batch_id")]
    public long CurBatchId { get; set; }

    [JsonProperty("prev_batch_id")]
    public long PrevBatchId { get; set; }

    [JsonProperty("cur_refresh_end_time")]
    public long CurRefreshEndTime { get; set; }
}

public sealed class MarketPublishResult
{
    [JsonProperty("publish_id")]
    public string PublishId { get; set; } = string.Empty;

    [JsonProperty("batch_id")]
    public long BatchId { get; set; }
}

public sealed class MarketApiException : Exception
{
    public int Retcode { get; }
    public bool IsAuthError => Retcode is -100 or -101 or 10001 or -10001;

    public MarketApiException(int retcode, string message)
        : base(string.IsNullOrWhiteSpace(message) ? $"米哈游市集接口返回错误 (retcode={retcode})" : message)
    {
        Retcode = retcode;
    }
}

public sealed class MarketBestPriceSummary
{
    public long ItemId { get; init; }
    public string ItemName { get; init; } = string.Empty;
    public string IconUrl { get; init; } = string.Empty;
    public int HighestPrice { get; init; }
    public int EntryCount { get; init; }
    public MarketEntry? BestEntry { get; init; }
    public MarketEntry? BestEntryWithVisitCode { get; init; }
}
