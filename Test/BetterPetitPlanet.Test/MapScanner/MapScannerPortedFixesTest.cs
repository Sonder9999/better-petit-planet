using System;
using System.Collections.Generic;
using BetterPetitPlanet.Core.DataSources.Gameta;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class MapScannerPortedFixesTest
{
    [Fact]
    public void JsObjectLiteralParser_ParsesUnquotedKeysAndSingleQuotedStrings()
    {
        const string input = "var e={ id: 42, title: 'Starlight\\nFish', tags: ['sea', 'night'], nested: { rare: true } };export{e as default};";
        var node = JsObjectLiteralParser.ParseModuleDefaultExport(input);
        Assert.NotNull(node);
        var obj = node!.AsObject();
        Assert.Equal(42L, obj["id"]!.GetValue<long>());
        Assert.Equal("Starlight\nFish", obj["title"]!.GetValue<string>());
        Assert.Equal(2, obj["tags"]!.AsArray().Count);
        Assert.True(obj["nested"]!.AsObject()["rare"]!.GetValue<bool>());
    }

    [Fact]
    public void MapPlayerLocator_NameSimilarity_UsesNormalizedLevenshteinDistance()
    {
        Assert.Equal(1.0, MapPlayerLocator.NameSimilarity("星光小岛", "星光小岛"), 3);
        Assert.True(MapPlayerLocator.NameSimilarity("星光小岛", "星光大岛") >= 0.70);
        // Short substring should no longer score as a high-confidence match
        Assert.True(MapPlayerLocator.NameSimilarity("安", "安娜的星光小岛") < 0.30);
        Assert.Equal(0.0, MapPlayerLocator.NameSimilarity("", "星光小岛"));
    }

    [Fact]
    public void MapWorldRegistration_Align_RejectsPartialChunkDimensions()
    {
        using var stitched = new Mat(120, 120, MatType.CV_8UC3, new Scalar(200, 160, 120));
        using var valid = new Mat(120, 120, MatType.CV_8UC1, new Scalar(255));
        var measured = new ChunkGrid(
            XLines: [0.0, 32.0, 64.0],
            YLines: [0.0, 32.0, 64.0],
            ChunkWidthPx: 32.0,
            ChunkHeightPx: 32.0,
            ChunkSize: 16);
        // Width 25 is not a multiple of ChunkSize (16)
        var nonChunkAlignedWorld = new WorldGrid(Width: 25, Height: 32);
        var ground = new byte[32, 25];
        var layers = new Dictionary<string, bool[,]>();

        var result = MapWorldRegistration.Align(stitched, valid, measured, nonChunkAlignedWorld, ground, layers);
        Assert.Null(result);
    }

    [Fact]
    public void BtidNvdbParser_InferGrid_DistinguishesInitialAndExpandedIslands()
    {
        // Initial island cells stay below GzMin + 9 * 16 = 128 + 144 = 272
        var initialCells = new (short Gx, short Gz)[] { (350, 200), (400, 260) };
        var initial = BtidNvdbParser.InferGrid(initialCells, []);
        Assert.Equal(208, initial.Width);
        Assert.Equal(9 * 16, initial.Height);

        // Expanded island includes cells at gz >= 272
        var expandedCells = new (short Gx, short Gz)[] { (350, 200), (400, 290) };
        var expanded = BtidNvdbParser.InferGrid(expandedCells, []);
        Assert.Equal(208, expanded.Width);
        Assert.Equal(12 * 16, expanded.Height);
    }

    [Fact]
    public void MapUiInspector_MotionArea_ExcludesBottomLeftHudTabBand()
    {
        var size = new Size(1920, 1080);
        var area = MapUiInspector.MotionArea(size);
        Assert.True(area.Width > 0 && area.Height > 0);
        Assert.True(area.Height < size.Height);
        using var validity = MapUiInspector.TileValidity(size);
        Assert.Equal(size.Width, validity.Cols);
        Assert.Equal(size.Height, validity.Rows);
        Assert.Equal((byte)0, validity.At<byte>(size.Height - 5, 5));
        Assert.Equal((byte)255, validity.At<byte>(size.Height / 2, size.Width / 2));
    }
}
