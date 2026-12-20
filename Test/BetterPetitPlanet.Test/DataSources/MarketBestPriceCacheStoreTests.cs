using System;
using System.IO;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using Xunit;

namespace BetterPetitPlanet.Test.DataSources;

public sealed class MarketBestPriceCacheStoreTests
{
    [Fact]
    public void MergeAndSave_PreservesHigherPriceAcrossLowerBatchesInSameSlot()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"bpp_best_cache_{Guid.NewGuid():N}.json");
        try
        {
            var store = new MarketBestPriceCacheStore(tempFile);
            const long slotEnd = 1800003600;
            const long now = 1800000000;

            var batch1 = new[]
            {
                MakeListing(30215, "小麦", 24, "CODE_W24"),
                MakeListing(120082, "辣椒", 24, "CODE_C24"),
                MakeListing(120027, "水稻", 24, "CODE_R24")
            };
            var merged1 = store.MergeAndSave(MarketBoardType.Crop, slotEnd, batch1, now);
            Assert.Equal(3, merged1.Count);
            Assert.All(merged1, x => Assert.Equal(24, x.Price));

            // 下一批换一批价格回落到 19 / 21，缓存仍应保留本时段最高价 24
            var batch2 = new[]
            {
                MakeListing(30215, "小麦", 19, "CODE_W19"),
                MakeListing(120082, "辣椒", 21, "CODE_C21"),
                MakeListing(120027, "水稻", 24, "")
            };
            var merged2 = store.MergeAndSave(MarketBoardType.Crop, slotEnd, batch2, now + 60);
            Assert.Equal(3, merged2.Count);
            Assert.All(merged2, x => Assert.Equal(24, x.Price));
            Assert.All(merged2, x => Assert.False(string.IsNullOrWhiteSpace(x.VisitCode)));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void LoadValidBest_InvalidatesExpiredOrPreviousSlotCache()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"bpp_best_cache_{Guid.NewGuid():N}.json");
        try
        {
            var store = new MarketBestPriceCacheStore(tempFile);
            const long yesterdaySlotEnd = 1800003600;
            const long yesterdayNow = 1800000000;

            store.MergeAndSave(
                MarketBoardType.Crop,
                yesterdaySlotEnd,
                [MakeListing(30215, "小麦", 24, "OLD_CODE")],
                yesterdayNow);

            // 超过截止时间：必须作废
            var expired = store.LoadValidBest(MarketBoardType.Crop, yesterdaySlotEnd, nowUnix: yesterdaySlotEnd + 1);
            Assert.Empty(expired);

            // 切换到新时段（RefreshEndUnix 变化）：必须作废旧时段最高价
            const long newSlotEnd = yesterdaySlotEnd + 28800;
            var newSlotMerged = store.MergeAndSave(
                MarketBoardType.Crop,
                newSlotEnd,
                [MakeListing(30215, "小麦", 18, "NEW_CODE")],
                nowUnix: yesterdaySlotEnd + 100);
            var wheat = Assert.Single(newSlotMerged);
            Assert.Equal(18, wheat.Price);
            Assert.Equal("NEW_CODE", wheat.VisitCode);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    private static MarketListing MakeListing(int itemId, string name, int price, string visitCode) =>
        new(
            PublishId: $"{itemId}_{price}_{visitCode}",
            BatchId: 1,
            BoardType: MarketBoardType.Crop,
            ItemId: itemId,
            ItemName: name,
            ItemIconUrl: string.Empty,
            Price: price,
            PublisherUid: "DEMO_PUB_001",
            PublisherNickname: "测试岛主",
            PublisherAvatarUrl: string.Empty,
            VisitCode: visitCode,
            IsStalePeriod: false);
}
