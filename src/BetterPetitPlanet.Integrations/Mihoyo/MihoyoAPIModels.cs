using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Integrations.Mihoyo;

public sealed class MihoyoAPIEnvelope<T>
{
    [JsonRequired, JsonPropertyName("retcode")]
    public int Retcode { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("data")]
    public T? Data { get; set; }
}

public sealed class MihoyoLoginInfoData
{
    [JsonPropertyName("game")]
    public string Game { get; set; } = string.Empty;

    [JsonPropertyName("region")]
    public string Region { get; set; } = string.Empty;

    [JsonPropertyName("game_uid")]
    public string GameUid { get; set; } = string.Empty;

    [JsonPropertyName("game_biz")]
    public string GameBiz { get; set; } = string.Empty;

    [JsonPropertyName("level")]
    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int Level { get; set; }

    [JsonPropertyName("nickname")]
    public string Nickname { get; set; } = string.Empty;

    [JsonPropertyName("region_name")]
    public string RegionName { get; set; } = string.Empty;

    [JsonPropertyName("account_id")]
    public string AccountId { get; set; } = string.Empty;
}

public sealed class MihoyoShopHomeData
{
    [JsonPropertyName("player")]
    public MihoyoPlayerDto? Player { get; set; }

    [JsonPropertyName("crop_countdown")]
    public MihoyoCountdownDto? CropCountdown { get; set; }

    [JsonPropertyName("seed_countdown")]
    public MihoyoCountdownDto? SeedCountdown { get; set; }

    [JsonPropertyName("crops")]
    public List<MihoyoMarketItemDto>? Crops { get; set; }

    [JsonPropertyName("visit_code")]
    public JsonElement? VisitCodeRaw { get; set; }

    public string ExtractVisitCode()
    {
        if (VisitCodeRaw is not { } element)
        {
            return string.Empty;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString() ?? string.Empty;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String)
            {
                return codeProp.GetString() ?? string.Empty;
            }

            if (element.TryGetProperty("visit_code", out var visitProp) && visitProp.ValueKind == JsonValueKind.String)
            {
                return visitProp.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }
}

public sealed class MihoyoPlayerDto
{
    [JsonPropertyName("uid")]
    public string Uid { get; set; } = string.Empty;

    [JsonPropertyName("nickname")]
    public string Nickname { get; set; } = string.Empty;

    [JsonPropertyName("avatar_id")]
    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int AvatarId { get; set; }

    [JsonPropertyName("avatar_url")]
    public string AvatarURL { get; set; } = string.Empty;

    [JsonPropertyName("region_name")]
    public string RegionName { get; set; } = string.Empty;
}

public sealed class MihoyoCountdownDto
{
    [JsonPropertyName("server_time")]
    [JsonConverter(typeof(FlexibleInt64Converter))]
    public long ServerTime { get; set; }

    [JsonPropertyName("refresh_start_time")]
    [JsonConverter(typeof(FlexibleInt64Converter))]
    public long RefreshStartTime { get; set; }

    [JsonPropertyName("refresh_end_time")]
    [JsonConverter(typeof(FlexibleInt64Converter))]
    public long RefreshEndTime { get; set; }

    [JsonPropertyName("remain_seconds")]
    [JsonConverter(typeof(FlexibleInt64Converter))]
    public long RemainSeconds { get; set; }

    [JsonPropertyName("logged_in_current_slot")]
    public bool LoggedInCurrentSlot { get; set; }
}

public sealed class MihoyoFilterOptionsData
{
    [JsonPropertyName("items")]
    public List<MihoyoFilterOptionDto> Items { get; set; } = new();

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("offset")]
    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int Offset { get; set; }
}

public sealed class MihoyoFilterOptionDto
{
    [JsonPropertyName("id")]
    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int Id { get; set; }

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

public sealed class MihoyoMarketListData
{
    [JsonPropertyName("entries")]
    public List<MihoyoMarketEntryDto> Entries { get; set; } = new();

    [JsonPropertyName("page_size")]
    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int PageSize { get; set; }

    [JsonPropertyName("cur_batch_id")]
    [JsonConverter(typeof(FlexibleInt64Converter))]
    public long CurBatchId { get; set; }

    [JsonPropertyName("prev_batch_id")]
    [JsonConverter(typeof(FlexibleInt64Converter))]
    public long PrevBatchId { get; set; }

    [JsonPropertyName("cur_refresh_end_time")]
    [JsonConverter(typeof(FlexibleInt64Converter))]
    public long CurRefreshEndTime { get; set; }
}

public sealed class MihoyoMarketEntryDto
{
    [JsonPropertyName("publisher")]
    public MihoyoPlayerDto? Publisher { get; set; }

    [JsonPropertyName("item")]
    public MihoyoMarketItemDto? Item { get; set; }

    [JsonPropertyName("visit_code")]
    public string VisitCode { get; set; } = string.Empty;

    [JsonPropertyName("stale_period")]
    public bool StalePeriod { get; set; }

    [JsonPropertyName("batch_id")]
    [JsonConverter(typeof(FlexibleInt64Converter))]
    public long BatchId { get; set; }

    [JsonPropertyName("publish_id")]
    public string PublishId { get; set; } = string.Empty;
}

public sealed class MihoyoMarketItemDto
{
    [JsonPropertyName("item_id")]
    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int ItemId { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("icon_url")]
    public string IconURL { get; set; } = string.Empty;

    [JsonPropertyName("price")]
    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int Price { get; set; }
}

internal sealed class FlexibleInt64Converter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.TryGetInt64(out long val) ? val : 0;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? text = reader.GetString();
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val) ? val : 0;
        }

        if (reader.TokenType == JsonTokenType.Null)
        {
            return 0;
        }

        reader.Skip();
        return 0;
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }
}

internal sealed class FlexibleInt32Converter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.TryGetInt32(out int val) ? val : 0;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? text = reader.GetString();
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) ? val : 0;
        }

        if (reader.TokenType == JsonTokenType.Null)
        {
            return 0;
        }

        reader.Skip();
        return 0;
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }
}
