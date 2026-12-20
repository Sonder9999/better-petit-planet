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

namespace BetterPetitPlanet.Test;

public sealed class MapScannerIntegrationTest
{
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
}
