using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Integrations.Market;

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

    public static string GetDisplayNameKey(this MarketBoardType type) => type switch
    {
        MarketBoardType.Crop => "Market.Board.Crop",
        MarketBoardType.Seed => "Market.Board.Seed",
        MarketBoardType.Goods => "Market.Board.Goods",
        _ => "Market.Board.Crop"
    };
}

public sealed class MihoyoAPIEnvelope<T>
{
    [JsonRequired, JsonPropertyName("retcode")]
    public int Retcode { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("data")]
    public T? Data { get; set; }

    [JsonIgnore]
    public bool IsSuccess => Retcode == 0;
}

public sealed class MarketLoginInfo
{
    [JsonPropertyName("game")]
    public string Game { get; set; } = string.Empty;

    [JsonPropertyName("region")]
    public string Region { get; set; } = string.Empty;

    [JsonPropertyName("game_uid")]
    public string GameUid { get; set; } = string.Empty;

    [JsonPropertyName("level")]
    public int Level { get; set; }

    [JsonPropertyName("nickname")]
    public string Nickname { get; set; } = string.Empty;

    [JsonPropertyName("region_name")]
    public string RegionName { get; set; } = string.Empty;

    [JsonPropertyName("account_id")]
    public string AccountId { get; set; } = string.Empty;

    [JsonIgnore]
    public string CleanNickname => MarketNicknameFormatter.StripColorTags(Nickname);

    [JsonIgnore]
    public string ServerDisplayName => ResolveServerName(RegionName);

    public static string ResolveServerName(string? region) => region switch
    {
        "prod_gf_cn" or "rel_sdk_cn" or "beta_release01_cn" => "Market.Server.CN",
        _ => string.IsNullOrWhiteSpace(region) ? "Market.Server.Unknown" : region
    };
}

public sealed class MarketPlayerInfo
{
    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("nickname")]
    public string Nickname { get; set; } = string.Empty;

    [JsonPropertyName("avatar_id")]
    public int AvatarId { get; set; }

    [JsonPropertyName("avatar_url")]
    public string AvatarURL { get; set; } = string.Empty;

    [JsonPropertyName("region_name")]
    public string RegionName { get; set; } = string.Empty;

    [JsonIgnore]
    public string CleanNickname => MarketNicknameFormatter.StripColorTags(Nickname);

    [JsonIgnore]
    public string ServerDisplayName => MarketLoginInfo.ResolveServerName(RegionName);
}

public sealed class MarketCountdown
{
    [JsonPropertyName("server_time")]
    public long ServerTime { get; set; }

    [JsonPropertyName("refresh_end_time")]
    public long RefreshEndTime { get; set; }

    [JsonPropertyName("remain_seconds")]
    public long RemainSeconds { get; set; }

    [JsonPropertyName("refresh_start_time")]
    public long RefreshStartTime { get; set; }

    [JsonPropertyName("logged_in_current_slot")]
    public bool LoggedInCurrentSlot { get; set; }

    [JsonIgnore]
    public DateTimeOffset? RefreshEndLocalTime =>
        RefreshEndTime > 0 ? DateTimeOffset.FromUnixTimeSeconds(RefreshEndTime).ToLocalTime() : null;
}

public sealed class MarketItemInfo
{
    [JsonPropertyName("item_id")]
    public long ItemId { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("icon_url")]
    public string IconURL { get; set; } = string.Empty;

    [JsonPropertyName("price")]
    public int Price { get; set; }

    [JsonPropertyName("category_name")]
    public string CategoryName { get; set; } = string.Empty;

    [JsonPropertyName("category_l1")]
    public int CategoryL1 { get; set; }

    [JsonPropertyName("category_l2")]
    public int CategoryL2 { get; set; }

    [JsonPropertyName("price_multiplier")]
    public int PriceMultiplier { get; set; }
}

public sealed class MarketVisitCode
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("remain_seconds")]
    public long RemainSeconds { get; set; }

    [JsonPropertyName("available")]
    public bool Available { get; set; }
}

public sealed class MarketHomeData
{
    [JsonPropertyName("player")]
    public MarketPlayerInfo? Player { get; set; }

    [JsonPropertyName("crop_countdown")]
    public MarketCountdown? CropCountdown { get; set; }

    [JsonPropertyName("seed_countdown")]
    public MarketCountdown? SeedCountdown { get; set; }

    [JsonPropertyName("goods_countdown")]
    public MarketCountdown? GoodsCountdown { get; set; }

    [JsonPropertyName("weekly_countdown")]
    public MarketCountdown? WeeklyCountdown { get; set; }

    [JsonPropertyName("crops")]
    public List<MarketItemInfo> Crops { get; set; } = [];

    [JsonPropertyName("seeds")]
    public List<MarketItemInfo> Seeds { get; set; } = [];

    [JsonPropertyName("goods")]
    public List<MarketItemInfo> Goods { get; set; } = [];

    [JsonPropertyName("visit_code")]
    public MarketVisitCode? VisitCode { get; set; }

    [JsonPropertyName("timezone")]
    public int Timezone { get; set; } = 8;

    [JsonPropertyName("crop_need_game_login_hint")]
    public bool CropNeedGameLoginHint { get; set; }

    [JsonPropertyName("last_save_time")]
    public long LastSaveTime { get; set; }
}

public sealed class MarketFilterOption
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    /// <summary>动态关联的远端图标地址（从 shop/home 或 market/list 自动补全）。</summary>
    [JsonIgnore]
    public string IconURL { get; set; } = string.Empty;
}

public sealed class MarketFilterOptionsPage
{
    [JsonPropertyName("items")]
    public List<MarketFilterOption> Items { get; set; } = [];

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("offset")]
    public int Offset { get; set; }
}

public sealed class MarketEntry
{
    [JsonPropertyName("publisher")]
    public MarketPlayerInfo Publisher { get; set; } = new();

    [JsonPropertyName("item")]
    public MarketItemInfo Item { get; set; } = new();

    [JsonPropertyName("visit_code")]
    public string VisitCode { get; set; } = string.Empty;

    [JsonPropertyName("stale_period")]
    public bool StalePeriod { get; set; }

    [JsonPropertyName("batch_id")]
    public long BatchId { get; set; }

    [JsonPropertyName("publish_id")]
    public string PublishId { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasVisitCode => !string.IsNullOrWhiteSpace(VisitCode);
}

public sealed class MarketListData
{
    [JsonPropertyName("entries")]
    public List<MarketEntry> Entries { get; set; } = [];

    [JsonPropertyName("page_size")]
    public int PageSize { get; set; }

    [JsonPropertyName("cur_batch_id")]
    public long CurBatchId { get; set; }

    [JsonPropertyName("prev_batch_id")]
    public long PrevBatchId { get; set; }

    [JsonPropertyName("cur_refresh_end_time")]
    public long CurRefreshEndTime { get; set; }
}

public sealed class MarketPublishResult
{
    [JsonPropertyName("publish_id")]
    public string PublishId { get; set; } = string.Empty;

    [JsonPropertyName("batch_id")]
    public long BatchId { get; set; }
}

public sealed class MarketAPIException : Exception
{
    public int Retcode { get; }
    public bool IsAuthError => Retcode is -100 or -101 or 10001 or -10001 or 401;

    public MarketAPIException(int retcode)
        : base(retcode is -100 or -101 or 10001 or -10001 or 401 ? "Market.AuthExpired" : "Market.RequestRejected")
    {
        Retcode = retcode;
    }
}

public sealed class MarketBestPriceSummary
{
    public long ItemId { get; init; }
    public string ItemName { get; init; } = string.Empty;
    public string IconURL { get; init; } = string.Empty;
    public int HighestPrice { get; init; }
    public int EntryCount { get; init; }
    public MarketEntry? BestEntry { get; init; }
    public MarketEntry? BestEntryWithVisitCode { get; init; }
}
