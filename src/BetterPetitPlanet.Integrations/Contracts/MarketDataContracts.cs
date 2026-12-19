using System.Collections.Generic;

namespace BetterPetitPlanet.Integrations.Contracts;

public enum MarketBoardType { Crop, Seed }

public enum MarketAuthState { Unknown, Authenticated, Expired, MissingCookie }

public sealed record MarketCountdown(
    long ServerTimeUnix,
    long RefreshStartUnix,
    long RefreshEndUnix,
    long RemainSeconds,
    bool LoggedInCurrentSlot);

public sealed record MarketPlayerInfo(
    string Uid,
    string Nickname,
    string RegionName,
    string AvatarURL,
    string VisitCode);

public sealed record MarketMyCropItem(
    int ItemId,
    string Name,
    string IconURL,
    int Price);

public sealed record MarketPublishOutcome(
    bool Success,
    string? Message = null);

public sealed record MarketHomeStatus(
    MarketAuthState AuthState,
    MarketPlayerInfo? Player,
    MarketCountdown? CropCountdown,
    MarketCountdown? SeedCountdown,
    string? ErrorMessage = null,
    IReadOnlyList<MarketMyCropItem>? MyCrops = null);

public sealed record MarketFilterOption(int ItemId, string Name)
{
    public override string ToString() => Name;
}

public sealed record MarketListing(
    string PublishId,
    long BatchId,
    MarketBoardType BoardType,
    int ItemId,
    string ItemName,
    string ItemIconURL,
    int Price,
    string PublisherUid,
    string PublisherNickname,
    string PublisherAvatarURL,
    string VisitCode,
    bool IsStalePeriod);

public sealed record MarketBatchResult(
    IReadOnlyList<MarketListing> Entries,
    long CurrentBatchId,
    long PreviousBatchId,
    long RefreshEndUnix,
    int PageSize,
    string? ErrorMessage = null);
