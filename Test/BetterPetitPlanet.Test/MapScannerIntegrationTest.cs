using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test;

public sealed class MapScannerIntegrationTest(ITestOutputHelper output)
{
    private static string Real2KCapturesDir => TestAssetPaths.MapScannerReal2KCapturesDir!;
    private static string NewSnowy2KCapturesDir => TestAssetPaths.MapScannerSnowy2KCapturesDir!;

    [Fact]
    public void UiInspector_DetectsToggleAndStallAndRejectsWorldHud()
    {
        var uiCfg = new MapUiConfig();

        // 1. Map screen with yellow region-load toggle enabled
        using var mapFrame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(150, 90, 20)); // ocean blue
        // Dark gray bottom dock
        mapFrame[new Rect(384, 961, 1152, 86)].SetTo(new Scalar(72, 72, 72));
        // Yellow region-load toggle (BGR for HSV H~25, S~200, V~240)
        var toggleRect = MapUiInspector.ToPixelRect(1920, 1080, uiCfg.RegionLoadToggleRoi);
        mapFrame[toggleRect].SetTo(new Scalar(40, 200, 245));

        var state = MapUiInspector.InspectMapUi(mapFrame, uiCfg);
        Assert.True(state.IsMapScreen);
        Assert.True(state.RegionLoadEnabled);
        Assert.True(state.ToggleYellowRatio >= uiCfg.RegionLoadYellowThreshold);
        Assert.True(state.OceanRatio > 0.8);

        // 2. Stall detection: identical crops stall, shifted high-contrast crops do not
        using var cropA = MapUiInspector.CropSafeMap(mapFrame, uiCfg);
        using var cropB = cropA.Clone();
        Assert.True(MapUiInspector.IsStalled(cropA, cropB, 1.4));

        cropB[new Rect(50, 50, 400, 400)].SetTo(new Scalar(60, 180, 70));
        Assert.False(MapUiInspector.IsStalled(cropA, cropB, 1.4));

        // 3. WorldPlayable HUD rejection: gold icons in top-left + 4 top-right slots
        using var worldFrame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(72, 72, 72));
        var goldBgr = new Scalar(30, 190, 240);
        worldFrame[new Rect(45, 12, 46, 80)].SetTo(goldBgr);
        worldFrame[new Rect(1497, 12, 42, 58)].SetTo(goldBgr);
        worldFrame[new Rect(1589, 10, 51, 67)].SetTo(goldBgr);
        worldFrame[new Rect(1696, 8, 51, 67)].SetTo(goldBgr);
        worldFrame[new Rect(1801, 8, 53, 67)].SetTo(goldBgr);

        var worldState = MapUiInspector.InspectMapUi(worldFrame, uiCfg);
        Assert.False(worldState.IsMapScreen);

        // 4. OCR-based map verification (accepts "区域负荷显示", rejects world screen)
        var (okMap, mapEv) = MapUiInspector.VerifyMapScreenWithOcr(mapFrame, uiCfg, new StubOcr("区域负荷显示"));
        Assert.True(okMap);
        Assert.Contains("区域负荷显示", mapEv);

        var (okWorld, _) = MapUiInspector.VerifyMapScreenWithOcr(worldFrame, uiCfg, new StubOcr("活动中心"));
        Assert.False(okWorld);
    }

    private sealed class StubOcr(string response) : IOcrEngine
    {
        public string Name => "StubOcr";
        public bool IsAvailable => true;
        public string Recognize(Mat roiMat) => response;
    }

    [Fact]
    public void PetitMakerExporter_HashRleAndSavePayloadMatchSpec()
    {
        // FNV-1a known check & deterministic custom template ID
        Assert.Equal("811c9dc5", PetitMakerExporter.Fnv1aHex(""));

        string[] tokens = ["0", "0", "0", "2", "2", "1", "0", "0"];
        string encoded = PetitMakerExporter.RleEncode(tokens);
        Assert.Equal("3*0,2*2,1,2*0", encoded);
        Assert.Equal(tokens, PetitMakerExporter.RleDecode(encoded));

        // Build a synthetic 32x32 terrain model with grass, beach, layer-2 mountain, and inland pond
        var terrain = new int[32, 32];
        var elevation = new int[32, 32];
        var cliff = new int[32, 32];
        var walkable = new int[32, 32];

        for (int r = 4; r < 28; r++)
        {
            for (int c = 4; c < 28; c++)
            {
                bool isBorder = r == 4 || r == 27 || c == 4 || c == 27;
                terrain[r, c] = isBorder ? 2 : 3; // beach ring around grass
                elevation[r, c] = isBorder ? 0 : 1;
                walkable[r, c] = 1;
            }
        }
        // Inland pond
        for (int r = 10; r < 14; r++)
            for (int c = 10; c < 14; c++)
                terrain[r, c] = 1;
        // Layer-2 highland plateau
        for (int r = 18; r < 22; r++)
            for (int c = 18; c < 22; c++)
                elevation[r, c] = 2;

        var model = new TerrainModel(32, 32, 32, MapTerrainModeler.ClassLegend, terrain, elevation, cliff, walkable, new Dictionary<string, object>());
        var save = PetitMakerExporter.ExportPetitMakerSave(model, planetName: "OfflineTestIsland");

        Assert.Equal(3, save["version"]);
        string tid = Assert.IsType<string>(save["templateId"]);
        Assert.StartsWith("custom-", tid);

        var stats = Assert.IsType<Dictionary<string, object>>(save["stats"]);
        Assert.Equal(16, (int)stats["inlandWaterCells"]);
        Assert.Equal(16, (int)stats["mountainCells"]);
        Assert.True((int)stats["beachCells"] > 0);
        Assert.True((int)stats["grassCells"] > 0);
    }

    [LocalAssetFact(TestAssetKeys.MapScannerReal2KCapturesDir)]
    public async Task OfflineStitchCaptures_Real2KScan_ProducesValidMosaicChunkGridAndPetitMakerSave()
    {
        string tempOut = Path.Combine(Path.GetTempPath(), $"bpp_map_scanner_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempOut);

        try
        {
            var pipeline = new MapScannerPipeline(new MapScannerOptions { ExportTerrainAndPetitMaker = true });
            var stagesSeen = new List<MapScannerStage>();
            var report = await pipeline.StitchCapturesAsync(
                Real2KCapturesDir,
                tempOut,
                onProgress: u => stagesSeen.Add(u.Stage),
                cancellationToken: CancellationToken.None);

            output.WriteLine($"Mode: {report.Mode}");
            output.WriteLine($"Tiles: {report.FramesStitched}/{report.FramesSampled}");
            output.WriteLine($"Canvas: {report.CanvasWidth}x{report.CanvasHeight}");
            output.WriteLine($"Median residual: {report.MedianResidualPx:F3} px");
            if (report.ChunkGrid is { } g)
                output.WriteLine($"ChunkGrid: {g.ChunksX}x{g.ChunksY} chunks ({g.CellsX}x{g.CellsY} cells), pitch={g.ChunkWidthPx:F1}x{g.ChunkHeightPx:F1}");

            Assert.Equal("stitch-captures", report.Mode);
            Assert.True(report.FramesSampled >= 200, $"Expected >=200 tiles, got {report.FramesSampled}");
            Assert.True(report.FramesStitched >= 180, $"Expected >=180 stitched tiles, got {report.FramesStitched}");
            Assert.True(report.MedianResidualPx < 3.0, $"Median residual too high: {report.MedianResidualPx}");
            Assert.True(report.CanvasWidth > 2000 && report.CanvasHeight > 2000);

            Assert.True(File.Exists(report.StitchedImagePath));
            Assert.True(File.Exists(report.TerrainPreviewPath));
            Assert.True(File.Exists(report.TerrainJsonPath));
            Assert.True(File.Exists(report.RegistrationJsonPath));

            Assert.NotNull(report.ChunkGrid);
            Assert.True(report.ChunkGrid!.ChunksX >= 4 && report.ChunkGrid.ChunksY >= 4);
            Assert.NotNull(report.PetitMakerSavePath);
            Assert.True(File.Exists(report.PetitMakerSavePath!));
            Assert.True(File.Exists(report.GridComparisonPath!));

            var pmJson = JObject.Parse(await File.ReadAllTextAsync(report.PetitMakerSavePath!));
            Assert.Equal(3, pmJson["version"]!.Value<int>());
            Assert.StartsWith("custom-", pmJson["templateId"]!.Value<string>());
            Assert.Contains(MapScannerStage.Completed, stagesSeen);
        }
        finally
        {
            try { Directory.Delete(tempOut, recursive: true); } catch { }
        }
    }

    [LocalAssetFact(TestAssetKeys.MapScannerSnowy2KCapturesDir)]
    public async Task OfflineStitchCaptures_NewSnowy2KScan_ProducesValidSquareMosaic()
    {
        string outDir = Path.Combine(Path.GetTempPath(), $"bpp_map_scanner_snowy_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outDir);

        try
        {
            var pipeline = new MapScannerPipeline(new MapScannerOptions());
            var report = await pipeline.StitchCapturesAsync(
                NewSnowy2KCapturesDir,
                outDir,
                onProgress: null,
                cancellationToken: CancellationToken.None);

            output.WriteLine($"NewSnowy2K Mode: {report.Mode}");
            output.WriteLine($"Tiles: {report.FramesStitched}/{report.FramesSampled}");
            output.WriteLine($"Canvas: {report.CanvasWidth}x{report.CanvasHeight}");
            output.WriteLine($"Median residual: {report.MedianResidualPx:F3} px");
            if (report.ChunkGrid is { } g)
                output.WriteLine($"ChunkGrid: {g.ChunksX}x{g.ChunksY} chunks ({g.CellsX}x{g.CellsY} cells), pitch={g.ChunkWidthPx:F1}x{g.ChunkHeightPx:F1}");

            Assert.True(report.FramesStitched >= 150, $"Expected >=150 stitched tiles, got {report.FramesStitched}");
            Assert.True(report.MedianResidualPx < 2.0, $"Median residual too high: {report.MedianResidualPx}");
            Assert.NotNull(report.ChunkGrid);
            Assert.True(File.Exists(report.SquareStitchedPath!));
            Assert.Null(report.TerrainPreviewPath);
            Assert.Null(report.TerrainJsonPath);
            Assert.Null(report.GridComparisonPath);
            Assert.Null(report.PetitMakerSavePath);
            Assert.False(File.Exists(Path.Combine(outDir, "live_petitmaker_save.json")));
            Assert.False(File.Exists(Path.Combine(outDir, "live_terrain_preview.png")));
            Assert.False(File.Exists(Path.Combine(outDir, "live_terrain_model.json")));
            Assert.False(File.Exists(Path.Combine(outDir, "live_grid_comparison.png")));
        }
        finally
        {
            try { Directory.Delete(outDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GameCacheFusion_CopiesReadOnlySnapshotAndFusesBtidNvdb()
    {
        string tempSnap = Path.Combine(Path.GetTempPath(), $"bpp_btid_snap_{Guid.NewGuid():N}");
        try
        {
            var grid = new WorldGrid();
            GameCacheSnapshot snapshot;
            try
            {
                snapshot = GameCacheSnapshotService.SyncReadOnlySnapshot(tempSnap, gameExecutablePath: null, key: null);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                output.WriteLine($"Skipping local game cache test: {ex.Message}");
                return;
            }

            var masks = BtidNvdbParser.LoadBtidMasks(snapshot, snapshot.MapKey, grid);
            var ublk = UblkTerrainParser.TryParseFile(snapshot.UblkCachePath, grid);
            var nav = BtidNvdbParser.RasterizeDualSurfaceNavmesh(
                File.ReadAllBytes(snapshot.NavmeshPath), grid, snapshot.MapKey);

            var fused = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, masks, cellPx: 32, grid: grid, ublk: ublk);
            var diag = IslandTerrainDiagnostics.Analyze(fused);

            output.WriteLine($"Map={snapshot.MapKey.Prefix}, UID={fused.Uid}, Nav={fused.NavmeshName}, UBLK={diag.HasUblkTerrain} (chunks={ublk?.ChunkCount ?? 0}, roads={fused.RoadCells})");
            output.WriteLine($"Grass={fused.GrassCells}, Beach={fused.BeachCells}, InlandWater={fused.InlandWaterCells}, Fishing={fused.FishingCells}, Colliders={fused.PhysicalColliderCells}, Flowers={fused.PassableFlowerCells}");
            output.WriteLine($"WaterBodies={diag.TotalWaterBodies} (Valid={diag.ValidFishingBodies}, Invalid={diag.InvalidFishingBodies}, Ground={diag.GroundPondCount}, Waterfall={diag.WaterfallPoolCount}, Highland={diag.HighlandPondCount})");
            output.WriteLine($"BugHabitat: flowers={diag.BugHabitat.PlantArrayCells} ({diag.BugHabitat.PlantArrayZoneCount} zones, {diag.BugHabitat.PlantArrayChunks}), flowerBuf={diag.BugHabitat.PassableFlowerBufferCells}, colliders={diag.BugHabitat.PhysicalColliderCells}, openGrass={diag.BugHabitat.OpenGrassCells} ({diag.BugHabitat.OpenGrassPercent}%), roads={diag.BugHabitat.RoadCells}");
            output.WriteLine($"Buildings={diag.Buildings.Count}, HexiaAligned={diag.IsHexiaAligned}");
            foreach (var wb in diag.WaterBodies)
                output.WriteLine($"  {wb.Id} [{wb.ChunkLabel}] {wb.KindLabel} {wb.Width}x{wb.Height} (spout={wb.HasWaterfallSpout}, ublk={wb.UsesUblkDimensions}) fish={wb.FishingSpawnCells} -> {wb.StatusLabel} | {wb.Advice}");

            Assert.Equal(192, fused.Model.Rows);
            Assert.Equal(208, fused.Model.Cols);
            Assert.True(fused.GrassCells > 1000);
            Assert.True(fused.BeachCells > 100);
            Assert.True(diag.TotalWaterBodies > 0);
            Assert.NotNull(nav.Surface1Coverage);
            Assert.NotNull(nav.SubcellColliderMap);

            // Verify passable flowers and clean flower buffers stay walkable while physical colliders are blocked
            for (int r = 0; r < fused.Model.Rows; r++)
            {
                for (int c = 0; c < fused.Model.Cols; c++)
                {
                    if (fused.PassableFlowerMask![r, c])
                        Assert.Equal(1, fused.Model.WalkableGrid[r, c]);
                    if (fused.FlowerBufferMask![r, c])
                        Assert.Equal(1, fused.Model.WalkableGrid[r, c]);
                    if (fused.PhysicalColliderMask![r, c])
                        Assert.Equal(0, fused.Model.WalkableGrid[r, c]);
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempSnap, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StandaloneCacheExport_GeneratesDiagnosticsMapReportAndValidPetitMakerJson()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bpp_cache_export_{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempRoot, "out");
        string snapDir = Path.Combine(tempRoot, "snap");
        try
        {
            CacheExportReport report;
            try
            {
                report = await MapScannerPipeline.ExportFromGameCacheAsync(
                    outDir,
                    snapDir,
                    gameExecutablePath: null,
                    includeFootprintsAndBuildings: true);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                output.WriteLine($"Skipping standalone cache export test: {ex.Message}");
                return;
            }

            Assert.True(File.Exists(report.DiagnosticsImagePath));
            Assert.True(File.Exists(report.DiagnosticsJsonPath));
            Assert.True(File.Exists(report.TerrainPreviewPath));
            Assert.True(File.Exists(report.PetitMakerSavePath));

            string json = await File.ReadAllTextAsync(report.PetitMakerSavePath);
            Assert.True(PetitMakerExporter.TryValidateSaveFileJson(json, out var summary, out var err), err);
            Assert.NotNull(summary);
            Assert.Equal(3, summary!.Version);

            var root = JObject.Parse(json);
            output.WriteLine($"Exported templateId={summary.TemplateId}, objects={summary.ObjectCount}, jsonBytes={json.Length}");
            if (report.Diagnostics.MapKeyPrefix == "2_10000030")
            {
                Assert.True(report.Diagnostics.IsHexiaAligned);
                Assert.True(report.Diagnostics.HasUblkTerrain);
                Assert.True(report.Diagnostics.RoadCells > 1500);
                Assert.True(report.Diagnostics.PhysicalColliderCells > 100);
                Assert.Equal("hexia", summary.TemplateId);
                Assert.Equal(20, report.Diagnostics.TotalWaterBodies);
                Assert.Equal(16, report.Diagnostics.ValidFishingBodies);
                Assert.Equal(4, report.Diagnostics.InvalidFishingBodies);
                Assert.Equal(8, report.Diagnostics.HighlandPondCount);
                Assert.Equal(4, report.Diagnostics.WaterfallPoolCount);
                Assert.Equal(8, report.Diagnostics.GroundPondCount);
                Assert.All(report.Diagnostics.WaterBodies, wb =>
                {
                    Assert.True(wb.UsesUblkDimensions);
                    if (wb.IsFishingValid)
                    {
                        Assert.Equal(6, wb.Width);
                        Assert.Equal(6, wb.Height);
                    }
                    else
                    {
                        Assert.Equal(WaterBodyKind.WaterfallPool, wb.Kind);
                        Assert.True(wb.HasWaterfallSpout);
                        Assert.Equal(6, wb.Width);
                        Assert.Equal(5, wb.Height);
                    }
                });
                Assert.True(report.Diagnostics.BugHabitat.PlantArrayCells > 500);
                Assert.True(report.Diagnostics.BugHabitat.PassableFlowerBufferCells > 500);
                Assert.True(summary.ObjectCount > 1000); // buildings + UBLK paved roads
                Assert.NotNull(root["annotations"]);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
