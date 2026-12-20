using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class CacheSelectionAndPlayerLocatorTest
{
    [Fact]
    public void EarlyAccountCache_SelectsActualMapAndPreservesMissingFarmland()
    {
        using var fixture = new CacheFixture();
        fixture.Add("101", 12345);
        var snapshot = GameCacheSnapshotService.SyncReadOnlySnapshot(
            fixture.Destination,
            uidFilter: "101",
            customRootOverride: fixture.Source,
            requireUniqueUid: true,
            requireAllCoreLayers: true);
        Assert.Equal(new MapKey(2, 12345), snapshot.Key);
        Assert.Equal(new[] { "Farmland" }, snapshot.MissingLayers);
        var masks = BtidNvdbParser.LoadBtidMasks(snapshot, snapshot.Key, new WorldGrid(0, 0, 2, 2));
        Assert.Equal(7, masks.Count);
        Assert.False(masks["Farmland"][0, 0]);
        var reused = GameCacheSnapshotService.SyncReadOnlySnapshot(
            fixture.Destination,
            uidFilter: "101",
            customRootOverride: fixture.Source,
            requireUniqueUid: true,
            requireAllCoreLayers: true);
        Assert.Equal(snapshot.SnapshotRoot, reused.SnapshotRoot);
        Assert.Equal(snapshot.Key, reused.Key);
    }

    [Fact]
    public void MultipleAccounts_RequireExplicitUidAndNeverFallBackToAnotherAccount()
    {
        using var fixture = new CacheFixture();
        fixture.Add("101", 12345);
        fixture.Add("202", 12345);
        Assert.Throws<InvalidOperationException>(() => GameCacheSnapshotService.SyncReadOnlySnapshot(
            fixture.Destination,
            customRootOverride: fixture.Source,
            requireUniqueUid: true,
            requireAllCoreLayers: true));
        Assert.Throws<FileNotFoundException>(() => GameCacheSnapshotService.SyncReadOnlySnapshot(
            fixture.Destination,
            uidFilter: "303",
            customRootOverride: fixture.Source,
            requireUniqueUid: true,
            requireAllCoreLayers: true));
        var selected = GameCacheSnapshotService.SyncReadOnlySnapshot(
            fixture.Destination,
            uidFilter: "101",
            customRootOverride: fixture.Source,
            requireUniqueUid: true,
            requireAllCoreLayers: true);
        Assert.Equal("101", selected.Uid);
    }

    [Fact]
    public void ExplicitMap_DoesNotSilentlyChooseAnotherMap()
    {
        using var fixture = new CacheFixture();
        fixture.Add("101", 12345);
        Assert.Throws<FileNotFoundException>(() => GameCacheSnapshotService.SyncReadOnlySnapshot(
            fixture.Destination,
            key: new MapKey(2, 54321),
            uidFilter: "101",
            customRootOverride: fixture.Source,
            requireUniqueUid: true,
            requireAllCoreLayers: true));
    }

    [Fact]
    public void MissingRequiredTerrain_IsNotInvented()
    {
        using var fixture = new CacheFixture();
        fixture.Add("101", 12345);
        File.Delete(Path.Combine(fixture.Source, "BlockTerrainInfo", "Uid_101", "2_12345_Cliff.bin"));
        Assert.Throws<FileNotFoundException>(() => GameCacheSnapshotService.SyncReadOnlySnapshot(
            fixture.Destination,
            uidFilter: "101",
            customRootOverride: fixture.Source,
            requireUniqueUid: true,
            requireAllCoreLayers: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutlinedNameplate_CreamAndBlueBothAnchorLocalOrangeArrow(bool blue)
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(25, 115, 45));
        var fill = blue ? new Scalar(255, 170, 68) : new Scalar(205, 224, 230);
        Cv2.PutText(frame, "SLICE", new Point(840, 420), HersheyFonts.HersheySimplex, .9, new Scalar(22, 35, 45), 7);
        Cv2.PutText(frame, "SLICE", new Point(840, 420), HersheyFonts.HersheySimplex, .9, fill, 3);
        Cv2.FillConvexPoly(frame, new[] { new Point(874, 469), new Point(908, 469), new Point(891, 492) }, new Scalar(20, 125, 245));
        var color = blue ? BetterPetitPlanet.Core.Config.NameplateColor.Blue : BetterPetitPlanet.Core.Config.NameplateColor.White;
        var result = MapPlayerLocator.Locate(frame, "SLICE", new FixedOcr(), nameplateColor: color);
        Assert.True(result.CandidatePlateCount > 0);
        Assert.NotNull(result.Primary);
        Assert.NotNull(result.Primary.NameplateBBox);
        Assert.Equal("nameplate_anchor", result.Primary.Source);
    }

    [Fact]
    public void DefaultIdentity_SupportsCnCreamNameplateAndGlobalStrictBlueMode()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(25, 115, 45));
        Cv2.PutText(frame, "SLICE", new Point(840, 420), HersheyFonts.HersheySimplex, .9, new Scalar(22, 35, 45), 7);
        Cv2.PutText(frame, "SLICE", new Point(840, 420), HersheyFonts.HersheySimplex, .9, new Scalar(205, 224, 230), 3);
        Cv2.FillConvexPoly(frame, new[] { new Point(874, 469), new Point(908, 469), new Point(891, 492) }, new Scalar(20, 125, 245));

        Assert.NotNull(MapPlayerLocator.Locate(frame).Primary);
        Assert.NotNull(MapPlayerLocator.Locate(frame, "SLICE", new FixedOcr()).Primary);

        Assert.Null(MapPlayerLocator.Locate(frame, requireBlueLocalNameplate: true).Primary);
        Assert.Null(MapPlayerLocator.Locate(frame, "SLICE", requireBlueLocalNameplate: true).Primary);
        Assert.NotNull(MapPlayerLocator.Locate(frame, "SLICE", new FixedOcr(), requireBlueLocalNameplate: true).Primary);
    }

    [Fact]
    public void ConfiguredIdentity_SelectsMatchingLabel()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(25, 115, 45));
        foreach (var (x, fill) in new[] { (640, new Scalar(205, 224, 230)), (1040, new Scalar(255, 170, 68)) })
        {
            Cv2.PutText(frame, "SLICE", new Point(x, 420), HersheyFonts.HersheySimplex, .9, new Scalar(22, 35, 45), 7);
            Cv2.PutText(frame, "SLICE", new Point(x, 420), HersheyFonts.HersheySimplex, .9, fill, 3);
            Cv2.FillConvexPoly(frame, new[] { new Point(x + 34, 469), new Point(x + 68, 469), new Point(x + 51, 492) }, new Scalar(20, 125, 245));
        }
        Assert.True(MapPlayerLocator.Locate(frame).Primary!.PlayerPos.X < 1000);
        var local = MapPlayerLocator.Locate(frame, nameplateColor: BetterPetitPlanet.Core.Config.NameplateColor.Blue).Primary;
        Assert.NotNull(local);
        Assert.True(local.BlueNameplatePixels >= 35);
        Assert.True(local.PlayerPos.X > 1000);
    }

    [Fact]
    public void MapOcr_DoesNotOverrideVerifiedWorldHud()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(25, 115, 45));
        foreach (var roi in new[] { new Rect(45, 12, 46, 80), new Rect(1497, 12, 42, 58),
            new Rect(1589, 10, 51, 67), new Rect(1696, 8, 51, 67), new Rect(1801, 8, 53, 67) })
            Cv2.Rectangle(frame, roi, new Scalar(20, 170, 235), -1);
        var result = MapUiInspector.VerifyMapScreenWithOcr(frame, new(), new MapWordOcr());
        Assert.False(result.IsConfirmedMap);
    }

    private sealed class MapWordOcr : IOcrEngine
    {
        public string Name => "synthetic-map-word-false-positive";
        public bool IsAvailable => true;
        public string Recognize(Mat roiMat) => "房屋";
    }

    private sealed class FixedOcr : IOcrEngine
    {
        public string Name => "synthetic";
        public bool IsAvailable => true;
        public string Recognize(Mat roiMat) => "SLICE";
    }

    private sealed class CacheFixture : IDisposable
    {
        private readonly string _root = Path.Combine(AppContext.BaseDirectory, "output", "cache-test-" + Guid.NewGuid().ToString("N"));
        public string Source => Path.Combine(_root, "source");
        public string Destination => Path.Combine(_root, "snapshot");
        public void Add(string uid, int map)
        {
            string nav = Path.Combine(Source, "Navmesh", "Uid_" + uid);
            string btid = Path.Combine(Source, "BlockTerrainInfo", "Uid_" + uid);
            Directory.CreateDirectory(nav);
            Directory.CreateDirectory(btid);
            File.WriteAllBytes(Path.Combine(nav, $"navmesh_2_{map}_1.nav"), new byte[20]);
            foreach (string layer in GameCacheSnapshotService.RequiredLayers.Where(l => l != "Farmland"))
            {
                using var writer = new BinaryWriter(File.Create(Path.Combine(btid, $"2_{map}_{layer}.bin")));
                writer.Write(new byte[] { 66, 84, 73, 68 });
                writer.Write(2u); writer.Write(2u); writer.Write((uint)map); writer.Write(0u); writer.Write(0u);
            }
        }
        public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }
}
