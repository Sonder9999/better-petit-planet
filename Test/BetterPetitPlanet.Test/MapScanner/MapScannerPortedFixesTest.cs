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

    [Fact]
    public void MapBundleStitcher_ResistsPeriodicTextureAliasingOnLowTextureSnowRow()
    {
        // Build a synthetic 1700x1050 world:
        // - Bottom and top bands have rich varied landmarks (normal terrain)
        // - Middle band is flat bright white (snow) with a repeating 73px periodic pattern
        //   plus subtle unique landmarks near the edges.
        const int worldW = 1700;
        const int worldH = 1050;
        const int tileW = 720;
        const int tileH = 360;

        using var world = BuildSyntheticPeriodicWorld(worldW, worldH, blankMiddleBand: false);
        var rows = SliceSerpentine(world, tileW, tileH, [0, 240, 480, 720, 960], [660, 480, 300, 120], addVignette: true);
        try
        {
            var (canvas, mask, summary) = MapBundleStitcher.StitchSerpentineRows(rows, phaseResponseMin: 0.48);
            using (canvas)
            using (mask)
            {
                // True span is 1680 wide x 900 tall, minus ~56px bottom-left HUD tab mask from TileValidity => ~840 tall.
                Assert.True(canvas.Cols >= 1660, $"Expected full width ~1680 without clipping, got {canvas.Cols}");
                Assert.True(canvas.Rows >= 830, $"Expected full valid height ~844 without clipping, got {canvas.Rows}");
                Assert.InRange(summary.GlobalDx, 236.0, 244.0);
                Assert.InRange(summary.GlobalDy, 176.0, 184.0);
                Assert.True(summary.MedianResidualPx <= 1.5, $"Expected low residual, got {summary.MedianResidualPx}");
                foreach (var row in summary.RowIds)
                {
                    double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
                    foreach (int id in row)
                    {
                        minX = Math.Min(minX, summary.Positions[id][0]);
                        maxX = Math.Max(maxX, summary.Positions[id][0]);
                    }
                    Assert.InRange(maxX - minX, 945.0, 975.0);
                }
            }
        }
        finally
        {
            foreach (var list in rows.Values)
                foreach (var m in list) m.Dispose();
        }
    }

    [Fact]
    public void MapBundleStitcher_RowWidthSafetyNetRepairsFeaturelessMiddleTiles()
    {
        // Extreme adversarial case: middle row has a pure periodic pattern whose period (80px)
        // matches the exact step increment, PLUS screen vignette strongly favoring dx = 80px over dx = 240px.
        // Without the row-width + cross-row safety net, the middle row collapses by ~320px.
        const int worldW = 1700;
        const int worldH = 1050;
        const int tileW = 720;
        const int tileH = 360;

        using var world = BuildSyntheticPeriodicWorld(worldW, worldH, blankMiddleBand: true);
        var rows = SliceSerpentine(world, tileW, tileH, [0, 240, 480, 720, 960], [660, 480, 300, 120], addVignette: true);
        try
        {
            var (canvas, mask, summary) = MapBundleStitcher.StitchSerpentineRows(rows, phaseResponseMin: 0.45);
            using (canvas)
            using (mask)
            {
                Assert.True(canvas.Cols >= 1660, $"Row-width safety net should preserve full width ~1680, got {canvas.Cols}");
                Assert.True(canvas.Rows >= 830, $"Row-width safety net should preserve full valid height ~844, got {canvas.Rows}");
                Assert.InRange(summary.GlobalDx, 236.0, 244.0);
                Assert.InRange(summary.GlobalDy, 176.0, 184.0);
                Assert.True(summary.MedianResidualPx <= 2.0, $"Expected repaired residual <= 2px, got {summary.MedianResidualPx}");
                foreach (var row in summary.RowIds)
                {
                    double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
                    foreach (int id in row)
                    {
                        minX = Math.Min(minX, summary.Positions[id][0]);
                        maxX = Math.Max(maxX, summary.Positions[id][0]);
                    }
                    Assert.InRange(maxX - minX, 945.0, 975.0);
                }
            }
        }
        finally
        {
            foreach (var list in rows.Values)
                foreach (var m in list) m.Dispose();
        }
    }

    private static Mat BuildSyntheticPeriodicWorld(int w, int h, bool blankMiddleBand)
    {
        var world = new Mat(h, w, MatType.CV_8UC3, new Scalar(246, 250, 248)); // bright snow base
        var rng = new Random(42);

        // Rich unique landmarks across the whole world EXCEPT the synthetic periodic band y in [280..540]
        for (int i = 0; i < 420; i++)
        {
            int x = rng.Next(20, w - 20);
            int y = rng.Next(20, h - 20);
            if (y >= 280 && y <= 540) continue;
            int r = rng.Next(10, 34);
            var col = new Scalar(rng.Next(40, 220), rng.Next(50, 220), rng.Next(40, 220));
            if (i % 2 == 0)
                Cv2.Circle(world, new Point(x, y), r, col, -1);
            else
                Cv2.Rectangle(world, new Rect(x - r, y - r / 2, r * 2, r), col, -1);
        }

        // Periodic band y in [280..540] on pure flat white snow:
        // Repeating identical "trees" every 73px (or 80px in adversarial exact-increment mode)
        int period = blankMiddleBand ? 80 : 73;
        for (int x = 140; x < w - 140; x += period)
        {
            Cv2.Rectangle(world, new Rect(x, 310, 34, 34), new Scalar(60, 190, 120), -1);
            Cv2.Rectangle(world, new Rect(x, 360, 34, 34), new Scalar(60, 190, 120), -1);
            Cv2.Circle(world, new Point(x + 12, 322), 4, new Scalar(230, 245, 220), -1);
        }
        // Horizontal translation-invariant road border along the bottom of the band
        Cv2.Rectangle(world, new Rect(120, 495, w - 240, 18), new Scalar(155, 165, 155), -1);

        if (!blankMiddleBand)
        {
            // One small unique landmark (like a path corner / NPC) at x=820
            Cv2.Rectangle(world, new Rect(820, 455, 36, 58), new Scalar(130, 195, 225), -1);
        }

        // Unique coast edges at far west & east ends of the band so row endpoints still lock cleanly
        Cv2.Rectangle(world, new Rect(0, 0, 110, h), new Scalar(175, 145, 40), -1);
        Cv2.Rectangle(world, new Rect(w - 110, 0, 110, h), new Scalar(175, 145, 40), -1);
        for (int y = 40; y < h - 40; y += 55)
        {
            Cv2.Circle(world, new Point(55 + (y * 13) % 35, y), 14, new Scalar(90, 180, 220), -1);
            Cv2.Circle(world, new Point(w - 90 + (y * 17) % 35, y), 14, new Scalar(90, 180, 220), -1);
        }

        return world;
    }

    private static Dictionary<int, List<Mat>> SliceSerpentine(
        Mat world, int tileW, int tileH, int[] xs, int[] ys, bool addVignette)
    {
        using var vignette = new Mat(tileH, tileW, MatType.CV_32FC3);
        if (addVignette)
        {
            double halfW = tileW * 0.5;
            var colGain = new Vec3f[tileW];
            for (int tx = 0; tx < tileW; tx++)
            {
                double nx = (tx - halfW) / halfW;
                float gain = (float)(1.0 - 0.14 * nx * nx);
                colGain[tx] = new Vec3f(gain, gain, gain);
            }
            for (int ty = 0; ty < tileH; ty++)
                for (int tx = 0; tx < tileW; tx++)
                    vignette.Set(ty, tx, colGain[tx]);
        }

        var rows = new Dictionary<int, List<Mat>>();
        for (int r = 0; r < ys.Length; r++)
        {
            var list = new List<Mat>();
            bool leftToRight = r % 2 == 0;
            for (int c = 0; c < xs.Length; c++)
            {
                int x = leftToRight ? xs[c] : xs[xs.Length - 1 - c];
                var tile = new Mat(world, new Rect(x, ys[r], tileW, tileH)).Clone();
                if (addVignette)
                {
                    // Mild horizontal vignette (mimics real game map viewport edge darkening that biases periodic NCC toward small |dx|)
                    using var f = new Mat();
                    tile.ConvertTo(f, MatType.CV_32FC3);
                    Cv2.Multiply(f, vignette, f);
                    f.ConvertTo(tile, MatType.CV_8UC3);
                }
                list.Add(tile);
            }
            rows[r] = list;
        }
        return rows;
    }
}
