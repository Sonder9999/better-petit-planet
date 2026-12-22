using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Backpack;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.Backpack;

public sealed class BackpackSceneAndFixesTests
{
    [Fact]
    public void BetaFlagAndInstallRootAssetsAreEnabled()
    {
        Assert.True(BetaFeatureFlags.BackpackScanner);
        Assert.True(BetaFeatureFlags.AnyDailyAutomationEnabled);
        Assert.True(BackpackSceneDetector.HasTemplates);

        string assetsDir = AppPathResolver.BackpackAssetsDirectory;
        Assert.True(Directory.Exists(assetsDir), $"Missing backpack_assets at {assetsDir}");
        Assert.True(File.Exists(Path.Combine(assetsDir, "items_full.json")));
        Assert.True(File.Exists(Path.Combine(assetsDir, "recognition_dataset", "dataset_index.json")));

        var summary = BackpackScanner.InspectAssets();
        Assert.True(summary.HasDataset);
        Assert.True(summary.HasCatalog);
        Assert.True(summary.DatasetTemplates > 3000);
    }

    [Fact]
    public void ScrollbarThumbTrackerDistinguishesArrowsThumbAndEdges()
    {
        using var single = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(202, 224, 234));
        var s0 = ScrollbarThumbTracker.Read(single);
        Assert.False(s0.HasScrollbar);
        Assert.True(s0.AtTop);
        Assert.True(s0.AtBottom);

        using var atTop = single.Clone();
        BackpackVisionTests.DrawScrollArrows(atTop, canScrollUp: false, canScrollDown: true);
        var s1 = ScrollbarThumbTracker.Read(atTop);
        Assert.False(s1.HasScrollbar);
        Assert.True(s1.AtTop);
        Assert.False(s1.AtBottom);

        using var atBottom = single.Clone();
        BackpackVisionTests.DrawScrollArrows(atBottom, canScrollUp: true, canScrollDown: false);
        var s2 = ScrollbarThumbTracker.Read(atBottom);
        Assert.False(s2.HasScrollbar);
        Assert.False(s2.AtTop);
        Assert.True(s2.AtBottom);

        using var withThumb = single.Clone();
        Cv2.Rectangle(withThumb, new Rect(1780, 200, 6, 160), new Scalar(140, 160, 170), -1);
        var s3 = ScrollbarThumbTracker.Read(withThumb);
        Assert.True(s3.HasScrollbar);
        Assert.NotNull(s3.ThumbCenterNorm);
        Assert.False(s3.AtTop);
        Assert.False(s3.AtBottom);
    }

    [Fact]
    public void CatalogMapsUpdatedBagTypesAndSpecialNames()
    {
        Assert.Equal(BackpackTab.Consumables, BackpackCatalog.MapGameItemTab(18, null));
        Assert.Equal(BackpackTab.Consumables, BackpackCatalog.MapGameItemTab(19, null));
        Assert.Equal(BackpackTab.Consumables, BackpackCatalog.MapGameItemTab(44, null));
        Assert.Equal(BackpackTab.Consumables, BackpackCatalog.MapGameItemTab(60, null));
        Assert.Equal(BackpackTab.Creatures, BackpackCatalog.MapGameItemTab(63, null));
        Assert.Equal(BackpackTab.Other, BackpackCatalog.MapGameItemTab(59, null));
        Assert.Equal(BackpackTab.Other, BackpackCatalog.MapGameItemTab(-1, "抽奖券"));

        using var data = new ScanDirectory();
        File.WriteAllText(Path.Combine(data.Path, "items.json"),
            """
            [
              {"Id":1,"zh_Hans":"露卡","bag_type":110,"Category":""},
              {"Id":2,"zh_Hans":"活动兑换券","bag_type":110,"Category":""},
              {"Id":3,"zh_Hans":"惊喜礼盒","bag_type":6,"Category":""}
            ]
            """);
        var catalog = new BackpackCatalog(data.Path, itemTablePath: Path.Combine(data.Path, "items.json"));
        Assert.Equal(BackpackTab.Consumables, catalog.Calibrate(BackpackTab.Consumables, "露卡").CatalogCategory);
        Assert.Equal(BackpackTab.Other, catalog.Calibrate(BackpackTab.Other, "活动兑换券").CatalogCategory);
        Assert.Equal(BackpackTab.Other, catalog.Calibrate(BackpackTab.Other, "惊喜礼盒").CatalogCategory);
    }

    [Fact]
    public void SceneDetectorIdentifiesInventoryAndWorldHud()
    {
        using var blank = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        Assert.Equal(BackpackSceneState.Unknown, BackpackSceneDetector.Detect(blank).State);

        using var world = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(70, 130, 80));
        foreach (var rect in new[]
        {
            new Rect(45, 12, 46, 80),
            new Rect(1497, 12, 42, 58),
            new Rect(1589, 10, 51, 67),
            new Rect(1696, 8, 51, 67),
            new Rect(1801, 8, 53, 67)
        })
        {
            Cv2.Rectangle(world, rect, new Scalar(40, 200, 240), -1);
        }
        Assert.Equal(BackpackSceneState.WorldPlayable, BackpackSceneDetector.Detect(world).State);

        // Bright sunlit snow terrain (warm cream-white HSV) with intact top world HUD must still be WorldPlayable.
        using var snowyWorld = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(212, 232, 238));
        foreach (var rect in new[]
        {
            new Rect(45, 12, 46, 80),
            new Rect(1497, 12, 42, 58),
            new Rect(1589, 10, 51, 67),
            new Rect(1696, 8, 51, 67),
            new Rect(1801, 8, 53, 67)
        })
        {
            Cv2.Rectangle(snowyWorld, rect, new Scalar(40, 200, 240), -1);
        }
        Assert.Equal(BackpackSceneState.WorldPlayable, BackpackSceneDetector.Detect(snowyWorld).State);

        // Common ToolWheelDetector + SceneStateDetector must also reject uniform sunlit snow as ToolWheelOpen.
        using var templateBank = BetterPetitPlanet.GameTask.AutoFishing.FishingTemplateBank.LoadFromDirectory();
        using var wheelDet = new BetterPetitPlanet.GameTask.AutoFishing.ToolWheelDetector(templateBank);
        var snowWheel = wheelDet.Detect(snowyWorld, matchSlots: false);
        Assert.False(snowWheel.IsOpen);
        var snowScene = BetterPetitPlanet.GameTask.Common.SceneStateDetector.Detect(snowyWorld, snowWheel);
        Assert.Equal(BetterPetitPlanet.GameTask.Common.GameSceneState.WorldPlayable, snowScene.State);
    }
}
