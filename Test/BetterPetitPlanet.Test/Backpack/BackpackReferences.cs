using BetterPetitPlanet.GameTask.Backpack;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;
using Xunit.Abstractions;
namespace BetterPetitPlanet.Test.Backpack;

public sealed class BackpackReferences(ITestOutputHelper output)
{
    internal static string? Find()
    {
        if (Environment.GetEnvironmentVariable("BACKPACK_REFS") is { Length: > 0 } path)
            return path;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "backpack_dev", "refs");
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    [Fact]
    public void Catalog()
    {
        if (Find() is not { } path) return;
        var catalog = new BackpackCatalog(Path.Combine(path, "gameta-rich"));
        output.WriteLine($"catalog {catalog.FilesScanned} {catalog.FilesUsed} {catalog.UniqueNames} {string.Join(", ", catalog.Counts)}");
        Assert.Empty(catalog.Errors);
        Assert.Equal(34, catalog.FilesScanned);
        Assert.Equal(27, catalog.FilesUsed);
        Assert.Equal(2649, catalog.UniqueNames);
        Assert.Equal(166, catalog.Counts[BackpackTab.Consumables]);
        Assert.Equal(318, catalog.Counts[BackpackTab.Creatures]);
        Assert.Equal("橘朱顶红花苞", catalog.Calibrate(BackpackTab.Planting, "橘朵顶红花苞").CalibratedName);
        var meteor = catalog.Calibrate(BackpackTab.Consumables, "飞 流 星");
        Assert.Equal(new NameMatch("飞 流 星", "飞流星", BackpackTab.Consumables, 0, MatchSource.Category), meteor);
        Assert.True(meteor.VerifiedFor(BackpackTab.Consumables));
        Assert.False(catalog.Calibrate(BackpackTab.Other, "飞流星").VerifiedFor(BackpackTab.Other));
        Assert.Equal("三色果米糕", catalog.Calibrate(BackpackTab.Consumables, "三色黑米糕").CalibratedName);
        Assert.Equal("黄瓜种子", catalog.Calibrate(BackpackTab.Planting, "黄瓜种了").CalibratedName);
        Assert.Equal(MatchSource.Global, catalog.Calibrate(BackpackTab.Planting, "三色锦鲤").MatchSource);
    }

    [Fact]
    public void ExternalCorrectionsAndCategoryPriority()
    {
        using var data = new ScanDirectory();
        File.WriteAllText(Path.Combine(data.Path, "collections_materials.json"),
            """{"Kind":"materials","Items":[{"Name":"银杏木"},{"Name":"红花"},{"Name":"白花"}]}""");
        File.WriteAllText(Path.Combine(data.Path, "collections_fish.json"),
            """{"Kind":"fish","Items":[{"Name":"银杏鱼"}]}""");
        var file = Path.Combine(data.Path, "typos.json");
        File.WriteAllText(file, """{"exactReplacements":{"很杏朩":"银杏木"}}""");
        var catalog = new BackpackCatalog(data.Path, CollectibleOcrCorrectionMap.LoadFromFiles(file));
        var mapped = catalog.Calibrate(BackpackTab.Planting, "很 杏 朩");
        Assert.Equal(MatchSource.Correction, mapped.MatchSource);
        Assert.Equal("银杏木", mapped.CalibratedName);
        Assert.Equal("银杏木", catalog.Calibrate(BackpackTab.Planting, "银杏术").CalibratedName);
        Assert.Equal("银杏鱼", catalog.Calibrate(BackpackTab.Creatures, "银杏术").CalibratedName);
        Assert.Equal(MatchSource.Ambiguous, catalog.Calibrate(BackpackTab.Planting, "蓝花").MatchSource);
        Assert.Equal(MatchSource.Unknown, catalog.Calibrate(BackpackTab.Planting, "123").MatchSource);
    }

    [Fact]
    public async Task Video()
    {
        if (Find() is not { } path) return;
        using var video = new VideoCapture(Path.Combine(path, "backpack_scan_demo.mp4"));
        var ocr = new WindowsOcrTextRecognizer();
        if (!video.IsOpened())
        {
            output.WriteLine("Video decoder unavailable.");
            return;
        }
        var options = new BackpackScanOptions();
        string[] names = ["飞流星", "鲜笃鱼汤", "独角仙米面包", "三色果米糕", "白朱顶红种子", "橘朱顶红花苞"];
        int index = 0;
        using var frame = new Mat();
        using var planting = new Mat();
        int?[] plantingCounts = [];
        foreach (var i in new[] { 75, 150, 210, 270, 390, 475 })
        {
            video.PosFrames = i;
            Assert.True(video.Read(frame));
            var rows = BackpackLayout.DetectRows(frame);
            using var title = BackpackLayout.Title.Crop(frame);
            using var detail = BackpackLayout.Detail.Crop(frame);
            using var coins = BackpackLayout.Coins.Crop(frame);
            var gold = await BackpackNumbers.ReadAsync(coins, true);
            var counts = new List<int?>();
            foreach (double row in rows)
            for (int col = 0; col < 4; col++)
            {
                using var badge = BackpackLayout.Badge(BackpackLayout.Center(row, col)).Crop(frame);
                counts.Add((await BackpackNumbers.ReadAsync(badge, false)).Count);
            }
            output.WriteLine($"video {i} y={rows[0]:F4} coins={gold.Count} counts={string.Join(",", counts)}");
            Assert.InRange(rows.Length, 7, 8);
            Assert.Equal(7209, gold.Count);
            Assert.InRange(rows[0], .11574, .2113);
            if (ocr.IsAvailable)
            {
                Assert.Equal(i < 300 ? BackpackTab.Consumables : BackpackTab.Planting,
                    options.ResolveTitle(await ocr.RecognizeAsync(title)));
                Assert.Equal(names[index], CollectibleOcrCorrectionMap.Empty.Normalize(await ocr.RecognizeAsync(detail)));
                output.WriteLine($"OCR verified {i} {names[index]}");
            }
            index++;
            if (i == 75)
            {
                Assert.Equal(10, counts[0]);
                Assert.All(counts.Skip(1), count => Assert.Equal(1, count));
            }
            if (i == 270) Assert.Equal(new int?[] { 46, 15, 35 }, counts.TakeLast(3));
            Assert.All(counts, count => Assert.NotNull(count));
            if (i == 390)
            {
                Assert.Equal(new int?[] { 88, 22, 18, 59, 47, 45, 9, 29, 6, 9, 29, 4 }, counts.Take(12));
                frame.CopyTo(planting);
                plantingCounts = counts.ToArray();
            }
            if (i == 475)
            {
                Assert.Equal(plantingCounts, counts);
                var movement = ScrollRowAligner.Align(planting, BackpackLayout.DetectRows(planting), frame, rows);
                Assert.Equal(0, movement.RowsAdvanced);
                Assert.InRange(movement.DeltaY, .007, .012);
                Assert.False(movement.AtBottom);
            }
        }
    }
}
