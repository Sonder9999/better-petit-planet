using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.BlueprintGuide;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.ViewModel.Pages.Beta;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.Test.NavigationV2;
using Newtonsoft.Json;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class BlueprintGuideTest
{
    [Fact]
    public void RleAndPetitMakerV3HexiaJson_ParseTokensAndCornerTrimsAccurately()
    {
        const int w = PetitMakerBlueprintParser.HexiaWidth;
        const int h = PetitMakerBlueprintParser.HexiaHeight;
        int total = w * h;

        var tokens = Enumerable.Repeat("_", total).ToArray();
        tokens[10 * w + 20] = "t1:2:SSCS";
        tokens[10 * w + 21] = "t1:3";
        tokens[15 * w + 30] = "t2:0";
        tokens[15 * w + 31] = "t2:1";

        string encoded = PetitMakerExporter.RleEncode(tokens);
        var decoded = PetitMakerExporter.RleDecode(encoded);
        Assert.Equal(total, decoded.Count);
        Assert.Equal("t1:2:SSCS", decoded[10 * w + 20]);

        string json = JsonConvert.SerializeObject(new
        {
            version = 3,
            templateId = "hexia",
            cells = encoded,
            objects = Array.Empty<object>(),
        });

        var grid = PetitMakerBlueprintParser.ParseJson(json, "HexiaTest");
        Assert.Equal(w, grid.Width);
        Assert.Equal(h, grid.Height);
        Assert.NotNull(grid.PlazaRect);
        Assert.Equal(79, grid.PlazaRect!.Value.X);
        Assert.Equal(64, grid.PlazaRect!.Value.Y);

        Assert.Equal((byte)1, grid.Cells[10, 20].TerrainType);
        Assert.Equal((byte)2, grid.Cells[10, 20].Elevation);
        Assert.Equal((byte)1, grid.Cells[10, 21].TerrainType);
        Assert.Equal((byte)3, grid.Cells[10, 21].Elevation);
        Assert.True(grid.Cells[15, 30].IsWater);
        Assert.Equal((byte)0, grid.Cells[15, 30].Elevation);
        Assert.True(grid.Cells[15, 31].IsWater);
        Assert.Equal((byte)1, grid.Cells[15, 31].Elevation);
    }

    [Fact]
    public void CustomTemplateJson_RespectsZonesBuildableMask()
    {
        var zones = new[] { "0", "1", "2", "2", "2", "2", "2", "2", "0" };
        var cells = new[] { "_", "_", "t1:1", "t1:2", "t2:0", "_", "t1:3", "_", "_" };

        string json = JsonConvert.SerializeObject(new
        {
            version = 3,
            templateId = "custom-deadbeef",
            template = new
            {
                id = "custom-deadbeef",
                name = "MiniIsland",
                width = 3,
                height = 3,
                zones = PetitMakerExporter.RleEncode(zones),
            },
            cells = PetitMakerExporter.RleEncode(cells),
            objects = Array.Empty<object>(),
        });

        var grid = PetitMakerBlueprintParser.ParseJson(json);
        Assert.Equal("MiniIsland", grid.Name);
        Assert.Equal(3, grid.Width);
        Assert.Equal(3, grid.Height);
        Assert.False(grid.Cells[0, 0].IsBuildable);
        Assert.False(grid.Cells[0, 1].IsBuildable);
        Assert.True(grid.Cells[0, 2].IsBuildable);
        Assert.Equal((byte)1, grid.Cells[0, 2].Elevation);
        Assert.True(grid.Cells[1, 1].IsWater);
        Assert.Equal((byte)3, grid.Cells[2, 0].Elevation);
    }

    [Fact]
    public void ParseJson_RejectsUnsupportedVersionOrWrongCellCount()
    {
        string badVer = JsonConvert.SerializeObject(new { version = 2, templateId = "hexia", cells = "10*_", objects = Array.Empty<object>() });
        Assert.Throws<InvalidDataException>(() => PetitMakerBlueprintParser.ParseJson(badVer));

        string badLen = JsonConvert.SerializeObject(new { version = 3, templateId = "hexia", cells = "10*_", objects = Array.Empty<object>() });
        Assert.Throws<InvalidDataException>(() => PetitMakerBlueprintParser.ParseJson(badLen));
    }

    [Fact]
    public void BtidBinaryParser_ParsesSyntheticBufferAndRejectsInvalidMagic()
    {
        var cells = new (short Gx, short Gz)[] { (416, 208), (417, 208), (418, 209) };
        byte[] buffer = BuildSyntheticBtid(scene: 2, mapId: 12346, cells);

        var parsed = BtidNvdbParser.ParseBtid(buffer, new MapKey(2, 12346));
        Assert.Equal(3, parsed.Length);
        Assert.Equal((short)416, parsed[0].Gx);
        Assert.Equal((short)208, parsed[0].Gz);
        Assert.Equal((short)418, parsed[2].Gx);
        Assert.Equal((short)209, parsed[2].Gz);

        byte[] badMagic = (byte[])buffer.Clone();
        badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => BtidNvdbParser.ParseBtid(badMagic));
    }

    [Fact]
    public void NvdbBinaryParserAndRasterizer_Quantizes06mElevationStepsAccurately()
    {
        // Build 3 flat quads at world Y = 0.0m (L1), 0.6m (L2), 1.8m (L4)
        var grid = new WorldGrid();
        byte[] nvdb = BuildSyntheticNvdb(mapId: 12346, quads:
        [
            (X0: 0.0f, Z0: 0.0f, X1: 1.8f, Z1: 1.8f, Y: 0.0f, Flags: 1),
            (X0: 3.0f, Z0: 0.0f, X1: 4.8f, Z1: 1.8f, Y: 0.6f, Flags: 1),
            (X0: 6.0f, Z0: 0.0f, X1: 7.8f, Z1: 1.8f, Y: 1.8f, Flags: 8),
        ]);

        var polys = BtidNvdbParser.ParseNvdb(nvdb, surface: 0, key: new MapKey(2, 12346));
        Assert.Equal(3, polys.Count);

        var nav = BtidNvdbParser.RasterizeNavmesh(polys, grid, samples: 4);

        // Sample cell centers inside each 3x3 cell quad
        var (c0, r0) = grid.WorldPosition(0.9, 0.9);
        var (c1, r1) = grid.WorldPosition(3.9, 0.9);
        var (c2, r2) = grid.WorldPosition(6.9, 0.9);

        float h0 = nav.Height[(int)Math.Round(r0), (int)Math.Round(c0)];
        float h1 = nav.Height[(int)Math.Round(r1), (int)Math.Round(c1)];
        float h2 = nav.Height[(int)Math.Round(r2), (int)Math.Round(c2)];

        Assert.InRange(h0, -0.05f, 0.05f);
        Assert.InRange(h1, 0.55f, 0.65f);
        Assert.InRange(h2, 1.75f, 1.85f);
        Assert.Equal((ushort)8, nav.Flags[(int)Math.Round(r2), (int)Math.Round(c2)]);

        // Verify 0.6m tier quantization
        Assert.Equal(0, (int)Math.Floor(h0 / 0.6 + 0.5));
        Assert.Equal(1, (int)Math.Floor(h1 / 0.6 + 0.5));
        Assert.Equal(3, (int)Math.Floor(h2 / 0.6 + 0.5));
    }

    [Fact]
    public void CacheDiscovery_GlobsDynamicNavmeshHashesAndPicksLatestMtime()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bpp_cache_disc_{Guid.NewGuid():N}");
        try
        {
            string navDir = Path.Combine(tempRoot, "Navmesh", "Uid_101");
            string btidDir = Path.Combine(tempRoot, "BlockTerrainInfo", "Uid_101");
            Directory.CreateDirectory(navDir);
            Directory.CreateDirectory(btidDir);

            string olderNav = Path.Combine(navDir, "navmesh_2_12346_111111.nav");
            string newerNav = Path.Combine(navDir, "navmesh_2_12346_999999.nav");
            File.WriteAllBytes(olderNav, [1, 2, 3]);
            File.WriteAllBytes(newerNav, [4, 5, 6]);
            File.SetLastWriteTimeUtc(olderNav, DateTime.UtcNow.AddMinutes(-10));
            File.SetLastWriteTimeUtc(newerNav, DateTime.UtcNow.AddMinutes(-1));

            File.WriteAllBytes(Path.Combine(btidDir, "2_12346_OpenArea.bin"), BuildSyntheticBtid(2, 12346, [(416, 208)]));

            var sets = GameCacheSnapshotService.DiscoverCacheSets(customRootOverride: tempRoot);
            Assert.Single(sets);
            Assert.Equal("101", sets[0].Uid);
            Assert.Equal("2_12346", sets[0].MapKey.Prefix);
            Assert.Equal(newerNav, sets[0].LatestNavmeshPath);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void DiffEngine_ComputesDirectionalDeltasAndWaterStatesAccurately()
    {
        var targetCells = new BlueprintCell[5, 5];
        var liveCells = new BlueprintCell[5, 5];
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 5; x++)
            {
                targetCells[y, x] = new BlueprintCell(0, 0, true);
                liveCells[y, x] = new BlueprintCell(0, 0, true);
            }
        }

        // (0,0): aligned L2 mountain
        targetCells[0, 0] = new BlueprintCell(1, 1, true);
        liveCells[0, 0] = new BlueprintCell(1, 1, true);
        // (0,1): too low (+2)
        targetCells[0, 1] = new BlueprintCell(1, 2, true);
        liveCells[0, 1] = new BlueprintCell(0, 0, true);
        // (0,2): too high (-1)
        targetCells[0, 2] = new BlueprintCell(1, 1, true);
        liveCells[0, 2] = new BlueprintCell(1, 2, true);
        // (0,3): missing water
        targetCells[0, 3] = new BlueprintCell(2, 0, true);
        liveCells[0, 3] = new BlueprintCell(0, 0, true);
        // (0,4): extra water
        targetCells[0, 4] = new BlueprintCell(0, 0, true);
        liveCells[0, 4] = new BlueprintCell(2, 0, true);
        // (1,0): water elevation mismatch (+1)
        targetCells[1, 0] = new BlueprintCell(2, 1, true);
        liveCells[1, 0] = new BlueprintCell(2, 0, true);

        var target = new BlueprintGrid(5, 5, "custom-1", "T", targetCells, PlazaRect: new GridRect(3, 3, 2, 2));
        var live = new BlueprintGrid(5, 5, "custom-1", "L", liveCells, PlazaRect: new GridRect(3, 3, 2, 2));

        var diff = BlueprintDiffEngine.ComputeDiff(target, live);

        Assert.Equal(DiffCellKind.AlignedFeature, diff.Cells[0, 0].Kind);
        Assert.Equal(DiffCellKind.TooLow, diff.Cells[0, 1].Kind);
        Assert.Equal((sbyte)2, diff.Cells[0, 1].ElevationDelta);
        Assert.Equal(DiffCellKind.TooHigh, diff.Cells[0, 2].Kind);
        Assert.Equal((sbyte)(-1), diff.Cells[0, 2].ElevationDelta);
        Assert.Equal(DiffCellKind.MissingWater, diff.Cells[0, 3].Kind);
        Assert.Equal(DiffCellKind.ExtraWater, diff.Cells[0, 4].Kind);
        Assert.Equal(DiffCellKind.WaterElevationMismatch, diff.Cells[1, 0].Kind);
        Assert.Equal(DiffCellKind.OutOfBounds, diff.Cells[3, 3].Kind); // Plaza excluded

        Assert.Equal(1, diff.TooLowCount);
        Assert.Equal(1, diff.TooHighCount);
        Assert.Equal(1, diff.MissingWaterCount);
        Assert.Equal(1, diff.ExtraWaterCount);
        Assert.Equal(1, diff.WaterMismatchCount);
        Assert.Equal(5, diff.TotalMismatchCount);
    }

    [Fact]
    public void SavePulseDelta_TracksNewlyCompletedAndRegressedCellsBetweenSaves()
    {
        var targetCells = MakeUniformCells(4, 4, new BlueprintCell(0, 0, true));
        targetCells[0, 0] = new BlueprintCell(1, 1, true);
        targetCells[0, 1] = new BlueprintCell(1, 1, true);
        targetCells[0, 2] = new BlueprintCell(2, 0, true);

        var livePrev = MakeUniformCells(4, 4, new BlueprintCell(0, 0, true));
        livePrev[0, 0] = new BlueprintCell(1, 1, true); // already done

        var liveNext = MakeUniformCells(4, 4, new BlueprintCell(0, 0, true));
        liveNext[0, 0] = new BlueprintCell(1, 1, true);
        liveNext[0, 1] = new BlueprintCell(1, 1, true); // newly completed (+1)
        liveNext[0, 2] = new BlueprintCell(2, 0, true); // newly completed (+1)
        liveNext[2, 2] = new BlueprintCell(1, 1, true); // accidental extra block (-1 regressed)

        var target = new BlueprintGrid(4, 4, "custom-t", "T", targetCells, null);
        var prevDiff = BlueprintDiffEngine.ComputeDiff(target, new BlueprintGrid(4, 4, "custom-t", "P", livePrev, null));
        var nextDiff = BlueprintDiffEngine.ComputeDiff(target, new BlueprintGrid(4, 4, "custom-t", "N", liveNext, null));

        var pulse = BlueprintDiffEngine.ComputeSaveDelta(prevDiff, nextDiff, new DateTime(2026, 12, 12, 16, 30, 0));
        Assert.Equal(2, pulse.NewlyCompleted);
        Assert.Equal(1, pulse.Regressed);
        Assert.Equal(1, pulse.RemainingIssues);
        Assert.Contains("16:30:00", pulse.SummaryText);
        Assert.Contains("+2 完成", pulse.SummaryText);
    }

    [Fact]
    public void ZoneClustering_PartitionsDisjointFeaturesByLayerAndTracksProgress()
    {
        var targetCells = MakeUniformCells(20, 20, new BlueprintCell(0, 0, true));
        var liveCells = MakeUniformCells(20, 20, new BlueprintCell(0, 0, true));

        // Zone A: 3x3 L2 plateau in top-left (partially built: 5/9 done)
        for (int y = 1; y <= 3; y++)
            for (int x = 1; x <= 3; x++)
                targetCells[y, x] = new BlueprintCell(1, 1, true);
        for (int x = 1; x <= 3; x++)
            liveCells[1, x] = new BlueprintCell(1, 1, true);
        liveCells[2, 1] = new BlueprintCell(1, 1, true);
        liveCells[2, 2] = new BlueprintCell(1, 1, true);

        // Zone B: 2x3 lake in bottom-right (0/6 done)
        for (int y = 14; y <= 16; y++)
            for (int x = 15; x <= 16; x++)
                targetCells[y, x] = new BlueprintCell(2, 0, true);

        var target = new BlueprintGrid(20, 20, "custom-z", "Zones", targetCells, PlazaRect: new GridRect(8, 8, 4, 4));
        var live = new BlueprintGrid(20, 20, "custom-z", "Live", liveCells, PlazaRect: new GridRect(8, 8, 4, 4));

        var diff = BlueprintDiffEngine.ComputeDiff(target, live);
        Assert.Equal(2, diff.Zones.Count);

        var lake = diff.Zones.Single(z => z.LayerFilter == BlueprintLayerFilter.Water);
        Assert.Equal(6, lake.TotalCells);
        Assert.Equal(0, lake.DoneCells);
        Assert.Equal(6, lake.DiffCells);
        Assert.Equal(2, lake.Width);
        Assert.Equal(3, lake.Height);

        var plateau = diff.Zones.Single(z => z.LayerFilter == BlueprintLayerFilter.Layer1);
        Assert.Equal("1层", plateau.LayerTag);
        Assert.Equal(9, plateau.TotalCells);
        Assert.Equal(5, plateau.DoneCells);
        Assert.Equal(4, plateau.DiffCells);
        Assert.Equal(3, plateau.Width);
        Assert.Equal(3, plateau.Height);
    }

    [Fact]
    public void StaleUblk_IsRejectedWhenLiveNvdbOrBtidIsNewer()
    {
        var t0 = new DateTime(2026, 12, 12, 2, 41, 40, DateTimeKind.Utc);
        var tLiveNav = new DateTime(2026, 12, 12, 15, 35, 23, DateTimeKind.Utc);
        var tLiveBtid = new DateTime(2026, 12, 12, 15, 36, 41, DateTimeKind.Utc);

        // Stale UBLK from hours earlier must be ignored when NVDB or BTID is newer
        Assert.False(BlueprintGuideService.ShouldUseUblk(tLiveNav, tLiveBtid, t0));
        Assert.False(BlueprintGuideService.ShouldUseUblk(tLiveNav, null, t0));
        Assert.False(BlueprintGuideService.ShouldUseUblk(t0, tLiveBtid, t0));
        Assert.False(BlueprintGuideService.ShouldUseUblk(tLiveNav, tLiveBtid, null));

        // Fresh UBLK written alongside or after NVDB/BTID is allowed
        Assert.True(BlueprintGuideService.ShouldUseUblk(tLiveNav, tLiveBtid, tLiveBtid));
        Assert.True(BlueprintGuideService.ShouldUseUblk(tLiveNav, tLiveBtid, tLiveBtid.AddSeconds(-3)));
    }

    [Fact]
    public void VertexLatticeAlignment_EliminatesPlazaHalfCellSpillAndExpandsBtidPondsTo6x6()
    {
        var grid = new WorldGrid();
        // Plaza-like Y=0.6m deck spanning hx_edge=[78.583, 99.417], hy_edge=[64.5, 91.5]
        // Convert hx_edge -> world X: vx = (hx_edge - 81.0) * 0.6; hy_edge -> world Z: vz = (89.0 - hy_edge) * 0.6
        float x0 = (78.583f - 81.0f) * 0.6f;
        float x1 = (99.417f - 81.0f) * 0.6f;
        float z0 = (89.0f - 91.5f) * 0.6f;
        float z1 = (89.0f - 64.5f) * 0.6f;

        byte[] nvdb = BuildSyntheticNvdb(mapId: 12345, quads:
        [
            (X0: x0, Z0: z0, X1: x1, Z1: z1, Y: 0.6f, Flags: 1),
        ]);

        var polys = BtidNvdbParser.ParseNvdb(nvdb, surface: 0, key: new MapKey(2, 12345));
        var aligned = BtidNvdbParser.RasterizeNavmesh(polys, grid, samples: 6, vertexAligned: true);

        int rMid = IslandTerrainDiagnostics.HexiaOffsetY + 75;
        int c78 = IslandTerrainDiagnostics.HexiaOffsetX + 78;
        int c79 = IslandTerrainDiagnostics.HexiaOffsetX + 79;
        int c99 = IslandTerrainDiagnostics.HexiaOffsetX + 99;
        int c100 = IslandTerrainDiagnostics.HexiaOffsetX + 100;

        // With vertexAligned=true, x=78 and x=100 must NOT get Plaza 0.6m spillover; x=79..99 must have 0.6m
        Assert.True(float.IsNaN(aligned.Height[rMid, c78]));
        Assert.InRange(aligned.Height[rMid, c79], 0.55f, 0.65f);
        Assert.InRange(aligned.Height[rMid, c99], 0.55f, 0.65f);
        Assert.True(float.IsNaN(aligned.Height[rMid, c100]));

        // 5x5 BTID water hole [60..64] x [69..73] expands to 6x6 PetitMaker vertex pond [60..65] x [69..74]
        var btidWater = new bool[20, 20];
        var ground = new byte[20, 20];
        for (int r = 0; r < 20; r++)
            for (int c = 0; c < 20; c++)
                ground[r, c] = GameCacheTerrainFuser.ZoneGrass;
        for (int r = 5; r <= 9; r++)
            for (int c = 5; c <= 9; c++)
                btidWater[r, c] = true;

        var expanded = GameCacheTerrainFuser.ExpandBtidWaterToVertexLattice(btidWater, ground);
        int count = 0;
        for (int r = 0; r < 20; r++)
            for (int c = 0; c < 20; c++)
                if (expanded[r, c]) count++;
        Assert.Equal(36, count); // 6x6
        Assert.True(expanded[5, 5]);
        Assert.True(expanded[10, 10]);
        Assert.False(expanded[4, 5]);
        Assert.False(expanded[11, 10]);
    }

    [Fact]
    public void LayerFilterAndLabels_MatchElevationNumbersWithoutOffByOne()
    {
        Assert.Equal("平地 (0层)", new BlueprintCell(0, 0, true).FormatShortLabel());
        Assert.Equal("1层 (t1:1)", new BlueprintCell(1, 1, true).FormatShortLabel());
        Assert.Equal("2层 (t1:2)", new BlueprintCell(1, 2, true).FormatShortLabel());
        Assert.Equal("3层 (t1:3)", new BlueprintCell(1, 3, true).FormatShortLabel());
        Assert.Equal("4层 (t1:4)", new BlueprintCell(1, 4, true).FormatShortLabel());
        Assert.Equal("水体 (0层)", new BlueprintCell(2, 0, true).FormatShortLabel());

        var l0ToL2 = new DiffCell(DiffCellKind.TooLow, 2, new BlueprintCell(0, 0, true), new BlueprintCell(1, 2, true), 1);
        var l3ToL2 = new DiffCell(DiffCellKind.TooHigh, -1, new BlueprintCell(1, 3, true), new BlueprintCell(1, 2, true), 1);
        var missingWater = new DiffCell(DiffCellKind.MissingWater, 0, new BlueprintCell(0, 0, true), new BlueprintCell(2, 0, true), 2);
        var l0ToL1 = new DiffCell(DiffCellKind.TooLow, 1, new BlueprintCell(0, 0, true), new BlueprintCell(1, 1, true), 3);

        // Layer 1 tab must ONLY match cells involving t1:1, NOT flat ground + t1:2 / t1:3 / water
        Assert.False(BlueprintDiffEngine.MatchesLayerFilter(l0ToL2, BlueprintLayerFilter.Layer1));
        Assert.False(BlueprintDiffEngine.MatchesLayerFilter(l3ToL2, BlueprintLayerFilter.Layer1));
        Assert.False(BlueprintDiffEngine.MatchesLayerFilter(missingWater, BlueprintLayerFilter.Layer1));
        Assert.True(BlueprintDiffEngine.MatchesLayerFilter(l0ToL1, BlueprintLayerFilter.Layer1));

        // Layer 2 / Layer 3 / Water tabs match their exact layers
        Assert.True(BlueprintDiffEngine.MatchesLayerFilter(l0ToL2, BlueprintLayerFilter.Layer2));
        Assert.True(BlueprintDiffEngine.MatchesLayerFilter(l3ToL2, BlueprintLayerFilter.Layer2));
        Assert.True(BlueprintDiffEngine.MatchesLayerFilter(l3ToL2, BlueprintLayerFilter.Layer3));
        Assert.False(BlueprintDiffEngine.MatchesLayerFilter(l0ToL2, BlueprintLayerFilter.Layer3));
        Assert.True(BlueprintDiffEngine.MatchesLayerFilter(missingWater, BlueprintLayerFilter.Water));
        Assert.False(BlueprintDiffEngine.MatchesLayerFilter(l0ToL1, BlueprintLayerFilter.Water));
    }

    [Fact]
    public void DiffRenderer_ProducesValidFullAndCroppedBitmaps()
    {
        var targetCells = MakeUniformCells(16, 12, new BlueprintCell(0, 0, true));
        for (int y = 2; y <= 5; y++)
            for (int x = 3; x <= 6; x++)
                targetCells[y, x] = new BlueprintCell(1, 2, true);

        var target = new BlueprintGrid(16, 12, "custom-r", "Render", targetCells, PlazaRect: new GridRect(10, 4, 3, 3));
        var diff = BlueprintDiffEngine.ComputeDiff(target, live: null);

        var fullBmp = BlueprintDiffRenderer.RenderDiffBitmap(diff, BlueprintLayerFilter.DeltaOverview, cellPx: 6);
        Assert.Equal(16 * 6, fullBmp.PixelWidth);
        Assert.Equal(12 * 6, fullBmp.PixelHeight);

        var zone = Assert.Single(diff.Zones);
        var crop = BlueprintDiffRenderer.ComputeZoneCropRect(diff, zone, paddingCells: 2);
        var miniBmp = BlueprintDiffRenderer.RenderDiffBitmap(diff, BlueprintLayerFilter.Layer3, zone, cellPx: 8, cropCells: crop);
        Assert.Equal(crop.Width * 8, miniBmp.PixelWidth);
        Assert.Equal(crop.Height * 8, miniBmp.PixelHeight);
    }

    private static BlueprintCell[,] MakeUniformCells(int w, int h, BlueprintCell fill)
    {
        var cells = new BlueprintCell[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                cells[y, x] = fill;
        return cells;
    }

    private static byte[] BuildSyntheticBtid(uint scene, uint mapId, (short Gx, short Gz)[] cells)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("BTID"));
        bw.Write((uint)2);           // version
        bw.Write(scene);
        bw.Write(mapId);
        bw.Write((uint)0);           // crc
        bw.Write((uint)1);           // region count

        bw.Write((ushort)1);         // id
        bw.Write((ushort)0);         // type
        bw.Write((short)0);          // minX
        bw.Write((short)0);          // minZ
        bw.Write((short)0);          // maxX
        bw.Write((short)0);          // maxZ
        bw.Write(0f);                // cx
        bw.Write(0f);                // cz
        bw.Write((uint)cells.Length);
        foreach (var (gx, gz) in cells)
        {
            bw.Write(gx);
            bw.Write(gz);
        }
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticNvdb(
        uint mapId,
        (float X0, float Z0, float X1, float Z1, float Y, ushort Flags)[] quads)
    {
        // Build a single VAND tile containing 4 vertices and 1 quad polygon per entry
        int nVert = quads.Length * 4;
        int nPoly = quads.Length;
        int tileLen = 72 + nVert * 12 + nPoly * 32;
        var tile = new byte[tileLen];
        tile[0] = (byte)'V';
        tile[1] = (byte)'A';
        tile[2] = (byte)'N';
        tile[3] = (byte)'D';
        BinaryPrimitives.WriteInt32LittleEndian(tile.AsSpan(4, 4), 16); // version 16
        BinaryPrimitives.WriteInt32LittleEndian(tile.AsSpan(20, 4), nPoly);
        BinaryPrimitives.WriteInt32LittleEndian(tile.AsSpan(24, 4), nVert);

        int vOff = 72;
        int pOff = 72 + nVert * 12;
        for (int i = 0; i < quads.Length; i++)
        {
            var q = quads[i];
            var pts = new (float X, float Y, float Z)[]
            {
                (q.X0, q.Y, q.Z0),
                (q.X1, q.Y, q.Z0),
                (q.X1, q.Y, q.Z1),
                (q.X0, q.Y, q.Z1),
            };
            for (int k = 0; k < 4; k++)
            {
                int vo = vOff + (i * 4 + k) * 12;
                BinaryPrimitives.WriteSingleLittleEndian(tile.AsSpan(vo, 4), pts[k].X);
                BinaryPrimitives.WriteSingleLittleEndian(tile.AsSpan(vo + 4, 4), pts[k].Y);
                BinaryPrimitives.WriteSingleLittleEndian(tile.AsSpan(vo + 8, 4), pts[k].Z);
            }

            int po = pOff + i * 32;
            for (int k = 0; k < 4; k++)
                BinaryPrimitives.WriteUInt16LittleEndian(tile.AsSpan(po + k * 2, 2), (ushort)(i * 4 + k));
            BinaryPrimitives.WriteUInt16LittleEndian(tile.AsSpan(po + 24, 2), q.Flags);
            tile[po + 27] = 0; // kind = polygon
            tile[po + 28] = 4; // vertex count
        }

        byte[] nameBytes = Encoding.ASCII.GetBytes("Surface_0");
        int surfPayloadSize = 4 + nameBytes.Length + 4 + 4 + tileLen + 16;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("NVDB"));
        bw.Write(mapId);
        bw.Write((uint)0);
        bw.Write((uint)0);
        bw.Write((uint)1); // 1 surface

        bw.Write((uint)surfPayloadSize);
        bw.Write((uint)nameBytes.Length);
        bw.Write(nameBytes);
        bw.Write((uint)1); // 1 tile
        bw.Write((uint)tileLen);
        bw.Write(tile);
        bw.Write(new byte[16]); // trailing tile hash/footer
        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void BlueprintGuideDisclaimer_DefaultsToFalseAndBlocksCacheReadUntilConfirmed()
    {
        var configService = new InMemoryTestConfigService();
        Assert.False(configService.Config.General.BlueprintGuideDisclaimerAccepted);

        var spyService = new SpyBlueprintGuideService();
        var vm = new BlueprintGuidePageViewModel(spyService, configService, IslandCacheSessionTest.Session());

        Assert.True(vm.IsDisclaimerVisible);
        Assert.False(vm.IsDisclaimerChecked);
        Assert.Equal(0, spyService.DiscoverCallCount);
        Assert.False(vm.CanSyncCache);

        // Unchecked confirm must not dismiss or trigger cache discovery
        vm.ConfirmDisclaimerCommand.Execute(null);
        Assert.True(vm.IsDisclaimerVisible);
        Assert.Equal(0, spyService.DiscoverCallCount);
        Assert.Equal(0, configService.SaveCount);

        // Cancel fires NavigateHomeRequested without reading cache
        bool navigatedHome = false;
        vm.NavigateHomeRequested += (_, _) => navigatedHome = true;
        vm.CancelDisclaimerCommand.Execute(null);
        Assert.True(navigatedHome);
        Assert.Equal(0, spyService.DiscoverCallCount);

        // Checking the box and confirming persists acceptance and starts discovery
        vm.IsDisclaimerChecked = true;
        vm.ConfirmDisclaimerCommand.Execute(null);
        Assert.False(vm.IsDisclaimerVisible);
        Assert.True(configService.Config.General.BlueprintGuideDisclaimerAccepted);
        Assert.Equal(1, configService.SaveCount);
        Assert.Equal(1, spyService.DiscoverCallCount);
        Assert.True(vm.CanSyncCache);
    }

    [Fact]
    public void WaterfallDropBed_PreservesExact2CellWidthAndInfersLedgeTier1()
    {
        const int rows = 24;
        const int cols = 28;
        var height = new float[rows, cols];
        var flags = new ushort[rows, cols];
        var cov = new float[rows, cols];
        var openArea = new bool[rows, cols];
        var riverBank = new bool[rows, cols];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                cov[r, c] = 1.0f;
                openArea[r, c] = true;
                // Upper 1-layer ledge on rows 4..7 (0.6m)
                height[r, c] = (r >= 4 && r <= 7) ? 0.6f : 0.0f;
            }
        }

        // Lowland BTID 13x5 hole at cols 6..18, rows 8..12 -> expands to 14x6 (cols 6..19, rows 8..13)
        for (int r = 7; r <= 13; r++)
        {
            for (int c = 5; c <= 19; c++)
            {
                bool insideHole = r >= 8 && r <= 12 && c >= 6 && c <= 18;
                openArea[r, c] = false;
                if (!insideHole)
                    riverBank[r, c] = true;
                else
                    height[r, c] = float.NaN;
            }
        }

        // 2-cell vertex-aligned NVDB submerged waterfall notch carved into row 7 at cols 8..9
        height[7, 8] = -0.50f;
        height[7, 9] = -0.50f;

        var nav = new NavGrid(height, flags, cov);
        var layers = new Dictionary<string, bool[,]>
        {
            ["OpenArea"] = openArea,
            ["RiverBank"] = riverBank,
        };
        var snapshot = new GameCacheSnapshot(
            "test-root",
            "test-uid",
            "test.nav",
            new Dictionary<string, string>(),
            new MapKey(2, 12345));

        var fused = GameCacheTerrainFuser.FuseToTerrainModel(
            snapshot, nav, layers, grid: new WorldGrid(Width: cols, Height: rows),
            alignBtidWaterToVertexLattice: true);

        // Lowland basin expanded cleanly from 13x5 -> 14x6 at tier 0
        Assert.True(fused.InlandWaterMask[8, 6]);
        Assert.True(fused.InlandWaterMask[13, 19]);
        Assert.Equal(0, fused.WaterElevationGrid[10, 10]);

        // Waterfall stays EXACT 2 cells wide (cols 8..9 on row 7); col 10 must NOT become false extra water!
        Assert.True(fused.InlandWaterMask[7, 8]);
        Assert.True(fused.InlandWaterMask[7, 9]);
        Assert.False(fused.InlandWaterMask[7, 10]);
        Assert.Equal(1, fused.LandElevationGrid[7, 10]);

        // Waterfall cells infer tier 1 (t2:1) from flanking 1-layer ledge rather than basin tier 0
        Assert.Equal(1, fused.WaterElevationGrid[7, 8]);
        Assert.Equal(1, fused.WaterElevationGrid[7, 9]);
        Assert.NotNull(fused.WaterfallSpoutMask);
        Assert.True(fused.WaterfallSpoutMask![7, 8]);
        Assert.True(fused.WaterfallSpoutMask![7, 9]);
        Assert.False(fused.WaterfallSpoutMask![7, 10]);
    }

    [Fact]
    public void ThreeViewModes_RenderBitmapsAndHitTestWaterBodyBoundingBox()
    {
        const int rows = 20;
        const int cols = 20;
        var height = new float[rows, cols];
        var flags = new ushort[rows, cols];
        var cov = new float[rows, cols];
        var openArea = new bool[rows, cols];
        var riverBank = new bool[rows, cols];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                cov[r, c] = 1.0f;
                openArea[r, c] = true;
                height[r, c] = (r >= 2 && r <= 4) ? 1.2f : 0.0f;
            }
        }

        // 5x5 BTID hole at cols 6..10, rows 8..12 -> 6x6 vertex pond at cols 6..11, rows 8..13
        for (int r = 7; r <= 13; r++)
        {
            for (int c = 5; c <= 11; c++)
            {
                bool inside = r >= 8 && r <= 12 && c >= 6 && c <= 10;
                openArea[r, c] = false;
                if (!inside) riverBank[r, c] = true;
                else height[r, c] = float.NaN;
            }
        }

        var snapshot = new GameCacheSnapshot(
            "test-root",
            "test-uid",
            "test.nav",
            new Dictionary<string, string>(),
            new MapKey(2, 12345));
        var fused = GameCacheTerrainFuser.FuseToTerrainModel(
            snapshot,
            new NavGrid(height, flags, cov),
            new Dictionary<string, bool[,]> { ["OpenArea"] = openArea, ["RiverBank"] = riverBank },
            grid: new WorldGrid(Width: cols, Height: rows),
            alignBtidWaterToVertexLattice: true);

        var report = IslandTerrainDiagnostics.Analyze(fused);
        var liveGrid = PetitMakerBlueprintParser.FromLiveCache(fused, report, preferHexiaFrame: false);
        var waterItems = BlueprintWaterBodyMapper.BuildOverlayItems(fused, report, preferHexiaFrame: false);

        Assert.Single(waterItems);
        var pond = waterItems[0];
        Assert.Equal(6, pond.Width);
        Assert.Equal(6, pond.Height);
        Assert.Same(pond, BlueprintWaterBodyMapper.HitTest(waterItems, 8, 10));
        Assert.Null(BlueprintWaterBodyMapper.HitTest(waterItems, 1, 1));

        var diff = BlueprintDiffEngine.ComputeDiff(liveGrid, liveGrid);
        var buildBmp = BlueprintDiffRenderer.RenderDiffBitmap(diff, BlueprintLayerFilter.DeltaOverview, cellPx: 4);
        var cacheBmp = BlueprintDiffRenderer.RenderLiveCacheBitmap(fused, report, liveGrid, BlueprintLayerFilter.DeltaOverview, pond, cellPx: 4);
        var bpBmp = BlueprintDiffRenderer.RenderBlueprintOnlyBitmap(liveGrid, BlueprintLayerFilter.DeltaOverview, cellPx: 4);

        Assert.Equal(cols * 4, buildBmp.PixelWidth);
        Assert.Equal(rows * 4, buildBmp.PixelHeight);
        Assert.Equal(cols * 4, cacheBmp.PixelWidth);
        Assert.Equal(rows * 4, cacheBmp.PixelHeight);
        Assert.Equal(cols * 4, bpBmp.PixelWidth);
        Assert.Equal(rows * 4, bpBmp.PixelHeight);
    }

    [Fact]
    public void DynamicMaxLayerDetection_HandlesCacheOnlyJsonOnlyAndCombinedMax()
    {
        // Nothing loaded falls back to default (4)
        Assert.Equal(4, BlueprintDiffEngine.DetectMaxElevationLayer(null, null));

        // Cache-only: 2 layers
        var cache2 = MakeElevationGrid(8, 8, maxElev: 2);
        Assert.Equal(2, BlueprintDiffEngine.DetectMaxElevationLayer(cache2, null));

        // Cache-only: 6 layers (also verifies FromLiveCache does not clamp to 4)
        var fused6 = MakeSyntheticFusedWithElevation(10, 10, maxElev: 6);
        var report6 = IslandTerrainDiagnostics.Analyze(fused6);
        var liveGrid6 = PetitMakerBlueprintParser.FromLiveCache(fused6, report6, preferHexiaFrame: false);
        Assert.Equal((byte)6, liveGrid6.Cells[2, 2].Elevation);
        Assert.Equal(6, BlueprintDiffEngine.DetectMaxElevationLayer(liveGrid6, null));

        // JSON-only: 5 layers parsed from PetitMaker v3 JSON
        var tokens = Enumerable.Repeat("_", 16).ToArray();
        tokens[5] = "t1:5";
        string json5 = JsonConvert.SerializeObject(new
        {
            version = 3,
            templateId = "custom-5",
            template = new { id = "custom-5", name = "FiveLayer", width = 4, height = 4 },
            cells = PetitMakerExporter.RleEncode(tokens),
            objects = Array.Empty<object>(),
        });
        var bp5 = PetitMakerBlueprintParser.ParseJson(json5);
        Assert.Equal(5, BlueprintDiffEngine.DetectMaxElevationLayer(null, bp5));

        // Combined cache + JSON takes max of both
        Assert.Equal(5, BlueprintDiffEngine.DetectMaxElevationLayer(cache2, bp5));
        Assert.Equal(6, BlueprintDiffEngine.DetectMaxElevationLayer(liveGrid6, bp5));

        // Flat terrain (all 0) falls back to minimum 1 layer
        var flat = MakeElevationGrid(6, 6, maxElev: 0);
        Assert.Equal(1, BlueprintDiffEngine.DetectMaxElevationLayer(flat, null));
    }

    [Fact]
    public void ViewModelDynamicLayers_ClampsSelectionAndCyclesThroughAllDetectedLayers()
    {
        var configService = new InMemoryTestConfigService();
        configService.Config.General.BlueprintGuideDisclaimerAccepted = true;
        var spyService = new SpyBlueprintGuideService();
        var vm = new BlueprintGuidePageViewModel(spyService, configService, IslandCacheSessionTest.Session());

        // Before anything is loaded: default 1..4
        Assert.Equal(4, vm.MaxElevationLayer);
        Assert.Equal(new[] { "1层", "2层", "3层", "4层" }, vm.LayerTabs.Select(t => t.Label).ToArray());

        // Load 6-layer blueprint -> tabs expand to 1..6
        var bp6 = MakeElevationGrid(10, 10, maxElev: 6);
        vm.LoadBlueprintGrid(bp6);
        Assert.Equal(6, vm.MaxElevationLayer);
        Assert.Equal(new[] { "1层", "2层", "3层", "4层", "5层", "6层" }, vm.LayerTabs.Select(t => t.Label).ToArray());

        // CycleLayerFilter walks DeltaOverview -> 1层..6层 -> 水体 -> DeltaOverview
        var visitedLabels = new List<string> { vm.ActiveLayerLabel };
        for (int i = 0; i < 8; i++)
        {
            vm.CycleLayerFilterCommand.Execute(null);
            visitedLabels.Add(vm.ActiveLayerLabel);
        }
        Assert.Equal(
            new[] { "总览差值", "1层", "2层", "3层", "4层", "5层", "6层", "水体", "总览差值" },
            visitedLabels);

        // Select 6层 via dynamic tab command
        vm.LayerTabs[5].SelectLayerCommand.Execute(null);
        Assert.Equal(BlueprintLayerFilter.Layer(6), vm.ActiveLayerFilter);
        Assert.True(vm.LayerTabs[5].IsSelected);

        // Switch to 2-layer blueprint -> MaxElevationLayer shrinks to 2 and selection clamps from 6层 to 2层
        var bp2 = MakeElevationGrid(10, 10, maxElev: 2);
        vm.LoadBlueprintGrid(bp2);
        Assert.Equal(2, vm.MaxElevationLayer);
        Assert.Equal(new[] { "1层", "2层" }, vm.LayerTabs.Select(t => t.Label).ToArray());
        Assert.Equal(BlueprintLayerFilter.Layer(2), vm.ActiveLayerFilter);
        Assert.Equal("2层", vm.ActiveLayerLabel);
        Assert.True(vm.LayerTabs[1].IsSelected);
        Assert.False(vm.LayerTabs[0].IsSelected);

        // Combine with 7-layer live cache -> takes max(2, 7) = 7
        var fused7 = MakeSyntheticFusedWithElevation(10, 10, maxElev: 7);
        var diag7 = IslandTerrainDiagnostics.Analyze(fused7);
        var live7 = PetitMakerBlueprintParser.FromLiveCache(fused7, diag7, preferHexiaFrame: false);
        vm.ApplyLiveCacheResult(new LiveCacheLoadResult(live7, fused7, diag7, DateTime.Now));
        Assert.Equal(7, vm.MaxElevationLayer);
        Assert.Equal(7, vm.LayerTabs.Count);
        Assert.Equal("7层", vm.LayerTabs[6].Label);
    }

    [Fact]
    public void DiffRendererAndEngine_RenderLayersAbove4WithDistinctColorsAndExactFiltering()
    {
        var cells = MakeUniformCells(12, 8, new BlueprintCell(0, 0, true));
        for (int elev = 1; elev <= 8; elev++)
        {
            cells[2, elev] = new BlueprintCell(1, (byte)elev, true);
            cells[3, elev] = new BlueprintCell(1, (byte)elev, true);
        }

        var grid = new BlueprintGrid(12, 8, "custom-tall", "TallMountain", cells, PlazaRect: null);
        var diff = BlueprintDiffEngine.ComputeDiff(grid, live: null);

        // Verify zones preserve exact layer tags > 4 (not clamped to 4层)
        Assert.Contains(diff.Zones, z => z.LayerFilter == BlueprintLayerFilter.Layer(5) && z.LayerTag == "5层");
        Assert.Contains(diff.Zones, z => z.LayerFilter == BlueprintLayerFilter.Layer(6) && z.LayerTag == "6层");
        Assert.Contains(diff.Zones, z => z.LayerFilter == BlueprintLayerFilter.Layer(8) && z.LayerTag == "8层");

        // Verify exact layer matching for Layer 4 vs Layer 5
        var cellL4 = diff.Cells[2, 4];
        var cellL5 = diff.Cells[2, 5];
        Assert.True(BlueprintDiffEngine.MatchesLayerFilter(cellL4, BlueprintLayerFilter.Layer4));
        Assert.False(BlueprintDiffEngine.MatchesLayerFilter(cellL5, BlueprintLayerFilter.Layer4));
        Assert.True(BlueprintDiffEngine.MatchesLayerFilter(cellL5, BlueprintLayerFilter.Layer(5)));

        // Verify topographic colors for layers 1..12 are all distinct (no clamping to layer 4)
        var colors = Enumerable.Range(1, 12)
            .Select(BlueprintDiffRenderer.GetLandElevationColor)
            .ToList();
        Assert.Equal(12, colors.Distinct().Count());
        Assert.NotEqual(BlueprintDiffRenderer.GetLandElevationColor(4), BlueprintDiffRenderer.GetLandElevationColor(5));
        Assert.NotEqual(BlueprintDiffRenderer.GetLandElevationColor(5), BlueprintDiffRenderer.GetLandElevationColor(6));

        // Verify rendering bitmaps for layers > 4 does not throw
        var bmpOverview = BlueprintDiffRenderer.RenderBlueprintOnlyBitmap(grid, BlueprintLayerFilter.DeltaOverview, cellPx: 4);
        var bmpL6 = BlueprintDiffRenderer.RenderBlueprintOnlyBitmap(grid, BlueprintLayerFilter.Layer(6), cellPx: 4);
        var bmpDiffL8 = BlueprintDiffRenderer.RenderDiffBitmap(diff, BlueprintLayerFilter.Layer(8), cellPx: 4);
        Assert.Equal(12 * 4, bmpOverview.PixelWidth);
        Assert.Equal(8 * 4, bmpL6.PixelHeight);
        Assert.Equal(12 * 4, bmpDiffL8.PixelWidth);
    }

    private static BlueprintGrid MakeElevationGrid(int w, int h, int maxElev)
    {
        var cells = MakeUniformCells(w, h, new BlueprintCell(0, 0, true));
        for (int e = 1; e <= maxElev; e++)
        {
            int x = Math.Min(w - 1, e);
            cells[1, x] = new BlueprintCell(1, (byte)e, true);
        }
        return new BlueprintGrid(w, h, $"custom-e{maxElev}", $"TestL{maxElev}", cells, PlazaRect: null);
    }

    private static GameCacheFusionResult MakeSyntheticFusedWithElevation(int w, int h, int maxElev)
    {
        var height = new float[h, w];
        var flags = new ushort[h, w];
        var cov = new float[h, w];
        var openArea = new bool[h, w];

        for (int r = 0; r < h; r++)
        {
            for (int c = 0; c < w; c++)
            {
                cov[r, c] = 1.0f;
                openArea[r, c] = true;
                height[r, c] = 0.0f;
            }
        }

        height[2, 2] = maxElev * 0.6f;

        var snapshot = new GameCacheSnapshot(
            "test-root",
            "test-uid",
            "test.nav",
            new Dictionary<string, string>(),
            new MapKey(2, 12345));

        return GameCacheTerrainFuser.FuseToTerrainModel(
            snapshot,
            new NavGrid(height, flags, cov),
            new Dictionary<string, bool[,]> { ["OpenArea"] = openArea },
            grid: new WorldGrid(Width: w, Height: h),
            alignBtidWaterToVertexLattice: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlueprintSharesConsentSelectionAndRefreshWithIslandSession(bool readBeforeOpening)
    {
        var config = new InMemoryTestConfigService();
        var service = new SpyBlueprintGuideService();
        var source = new DiscoveredCacheSet("fixture", "test-uid", new MapKey(2, 12345),
            "nav", "btid", "test.nav", DateTime.UnixEpoch, 1);
        DiscoveredCacheSet? requested = null;
        bool failRefresh = false;
        var session = new IslandCacheSessionService((target, _) =>
        {
            if (failRefresh) throw new IOException("Synthetic read failure");
            requested = target;
            var snapshot = new GameCacheSnapshot(source.RootPath, source.Uid, source.LatestNavmeshPath,
                new Dictionary<string, string>(), source.MapKey);
            return new(true, Map: IslandCacheSessionTest.Map(), Snapshot: snapshot, Source: source);
        }, new());

        if (readBeforeOpening) await session.ReadAsync(confirm: true);
        var vm = new BlueprintGuidePageViewModel(service, config, session);
        if (!readBeforeOpening)
        {
            Assert.True(vm.IsDisclaimerVisible);
            vm.IsDisclaimerChecked = true;
            vm.ConfirmDisclaimerCommand.Execute(null);
            await vm.SyncLiveCacheCommand.ExecuteAsync(null);
        }
        Assert.True(session.State.Ready);
        Assert.False(vm.IsDisclaimerVisible);
        Assert.Same(session.State.Snapshot, service.LoadedSnapshot);
        Assert.Equal(source, vm.SelectedCacheSet);
        Assert.True(vm.HasLiveCache);
        Assert.NotNull(vm.DiffImage);
        Assert.Contains("水体", vm.CacheEcologySummaryText);
        Assert.Equal(5, vm.MaxElevationLayer);

        service.Elevation = 7;
        await session.ReadAsync();
        Assert.Same(session.State.Snapshot, service.LoadedSnapshot);
        Assert.Equal(7, vm.LayerTabs.Count);
        service.Elevation = 6;
        await vm.SyncLiveCacheCommand.ExecuteAsync(null);
        Assert.Equal(source, requested);
        Assert.Equal(6, vm.LayerTabs.Count);
        Assert.Single(vm.AvailableCacheSets);

        vm.LoadBlueprintGrid(MakeElevationGrid(10, 10, maxElev: 3));
        failRefresh = true;
        await session.ReadAsync();
        Assert.False(vm.HasLiveCache);
        Assert.False(vm.CanExportJson);
        Assert.True(vm.HasBlueprint);
        Assert.True(vm.CanSyncCache);
        failRefresh = false;
        await session.ReadAsync();
        Assert.True(vm.CanExportJson);
        Assert.NotNull(vm.CurrentDiff);
    }

    private sealed class InMemoryTestConfigService : IConfigService
    {
        public AppConfig Config { get; } = new();
        public int SaveCount { get; private set; }
        public void Save() => SaveCount++;
        public void Reload() { }
    }

    private sealed class SpyBlueprintGuideService : IBlueprintGuideService
    {
        public int DiscoverCallCount { get; private set; }
        public bool IsWatching => false;
        public string? WatchedUid => null;
        public MapKey? WatchedMapKey => null;
        public string OutputDirectoryPath => string.Empty;
        public GameCacheSnapshot? LoadedSnapshot { get; private set; }
        public int Elevation { get; set; } = 5;

        public IReadOnlyList<DiscoveredCacheSet> DiscoverCacheSets(string? customRootOverride = null)
        {
            DiscoverCallCount++;
            return Array.Empty<DiscoveredCacheSet>();
        }

        public Task<LiveCacheLoadResult> LoadLiveCacheAsync(GameCacheSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            LoadedSnapshot = snapshot;
            var fused = MakeSyntheticFusedWithElevation(10, 10, Elevation);
            var diagnostics = IslandTerrainDiagnostics.Analyze(fused);
            var grid = PetitMakerBlueprintParser.FromLiveCache(fused, diagnostics, preferHexiaFrame: false);
            return Task.FromResult(new LiveCacheLoadResult(grid, fused, diagnostics, DateTime.UnixEpoch));
        }

        public void StartWatching(DiscoveredCacheSet target) { }
        public void StopWatching() { }
        public Task<string> ExportPetitMakerJsonAsync(LiveCacheLoadResult live, string outputPath, bool includeFootprints, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public void RequestStop(long deadlineMs) { }
        public void Dispose() { }
    }
}
