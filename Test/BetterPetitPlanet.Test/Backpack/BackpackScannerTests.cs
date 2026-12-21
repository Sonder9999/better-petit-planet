using System.Text.Json;
using BetterPetitPlanet.GameTask.Backpack;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.Backpack;

public sealed partial class BackpackScannerTests
{
    private sealed class Replay : IBackpackSession, ICollectibleTextRecognizer, IDisposable
    {
        private readonly Mat[] _pages =
        [
            BackpackVisionTests.Grid(1920, 1080, .138, 0, true),
            BackpackVisionTests.Grid(1920, 1080, .136, 1, true)
        ];
        private int _page;
        private Point2d? _selectedPoint;
        public bool IsAvailable => true;
        public string? OpenKey { get; private set; }
        public string Title { get; set; } = "· 消 耗 品";
        public string? Label { get; init; } = "飞 流 星";
        public string? SecondRowLabel { get; init; }
        private bool _secondRow;
        public bool Stale { get; init; }
        public bool PreviewOnly { get; init; }
        public Exception? FailOcr { get; init; }
        public int FailOnRead { get; init; } = 1;
        public Mat First => _pages[0];
        public int Clicks { get; private set; }
        public int Scrolls { get; private set; }
        public int NameReads { get; private set; }
        public bool ChangeTab { get; init; } = true;

        public Replay()
        {
            BackpackVisionTests.DrawScrollArrows(_pages[0], canScrollUp: false, canScrollDown: true);
            BackpackVisionTests.DrawScrollArrows(_pages[1], canScrollUp: true, canScrollDown: false);
        }

        public Task<string?> RecognizeAsync(Mat image, CancellationToken cancellationToken = default)
        {
            bool title = image.Width < _pages[0].Width * .12;
            int read = title ? 0 : ++NameReads;
            if (FailOcr != null && read == FailOnRead) throw FailOcr;
            return Task.FromResult(title ? Title : _secondRow ? SecondRowLabel ?? Label : Label);
        }

        public Mat Capture(CancellationToken token)
        {
            var copy = _pages[_page].Clone();
            if (!Stale && _selectedPoint is { } selected)
                BackpackVisionTests.DrawSelectionHalo(copy, selected);
            return copy;
        }
        public Task WaitAsync(int milliseconds, CancellationToken token) => Task.CompletedTask;
        public Task OpenAsync(string key, CancellationToken token)
        {
            OpenKey = key;
            return Task.CompletedTask;
        }
        public Task ClickAsync(Point2d point, CancellationToken token)
        {
            if (point.X > .94)
            {
                Assert.Equal(BackpackLayout.TabCenter(BackpackTab.Planting), point);
                if (ChangeTab) Title = "种 植 及 材 料";
                return Task.CompletedTask;
            }
            Clicks++;
            _selectedPoint = point;
            _secondRow = _page == 0 && point.Y is > .2 and < .26;
            using var name = (PreviewOnly ? BackpackLayout.Preview : BackpackLayout.Detail).Crop(_pages[_page]);
            if (!Stale) name.SetTo(Scalar.All(Clicks % 2 == 0 ? 80 : 40));
            return Task.CompletedTask;
        }
        public Task ScrollAsync(int ticks, CancellationToken token)
        {
            Scrolls++;
            _page = ticks > 0 ? 0 : 1;
            return Task.CompletedTask;
        }
        public void Dispose()
        {
            foreach (var page in _pages) page.Dispose();
        }
    }

    private static BackpackScanner Scanner(Replay session, ScanDirectory data) =>
        new(session, new BackpackCatalog(data.Path), session, data.Path);

    private static JsonElement ReadJson(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    private static JsonElement Summary(string root) => ReadJson(File.ReadAllText(Path.Combine(root, "summary.json")));
    private static JsonElement[] Events(string root, string type) => File.ReadLines(Path.Combine(root, "events.jsonl"))
        .Select(ReadJson).Where(e => e.GetProperty("type").GetString() == type).Select(e => e.GetProperty("data")).ToArray();

    [Fact]
    public async Task ScrollOverlapCountedOnceAndWarmRunAvoidsClicks()
    {
        using var data = new ScanDirectory();
        var catalog = new BackpackCatalog(data.Path);
        using var session = new Replay();
        var options = new BackpackScanOptions { Tabs = [BackpackTab.Consumables] };
        var result = await new BackpackScanner(session, catalog, session, data.Path).ScanAsync(options);
        Assert.Equal("E", session.OpenKey);
        Assert.Equal(Enumerable.Range(0, 9), result.Slots.Select(s => s.Key.LogicalRow));
        Assert.Equal(1, session.Clicks);
        Assert.Equal(2, session.NameReads);
        Assert.Equal(new BackpackTotal(new(BackpackTab.Consumables, "飞流星", StarRating.None), 9, 9, false),
            Assert.Single(result.Totals));
        var root = result.DiagnosticsDirectory;
        var events = File.ReadLines(Path.Combine(root, "events.jsonl")).Select(ReadJson).ToArray();
        Assert.All(events, e => Assert.True(e.GetProperty("timestamp").TryGetDateTimeOffset(out _)));
        var slots = events.Where(e => e.GetProperty("type").GetString() == "slot").Select(e => e.GetProperty("data")).ToList();
        Assert.Equal(9, slots.Count);
        Assert.All(Events(root, "category"), e =>
        {
            Assert.True(e.GetProperty("locked").GetBoolean());
            Assert.Equal("Consumables", e.GetProperty("actual").GetString());
        });
        Assert.All(Events(root, "page"), e =>
        {
            Assert.Equal(JsonValueKind.Null, e.GetProperty("coins").ValueKind);
            Assert.True(File.Exists(Path.Combine(root, e.GetProperty("review").GetString()!)));
        });
        Assert.Equal(27, Events(root, "empty").Length);
        Assert.True(slots[0].GetProperty("clicked").GetBoolean());
        Assert.False(slots[0].GetProperty("confusion").GetBoolean());
        Assert.Equal(1, slots[0].GetProperty("quantity").GetProperty("count").GetInt32());
        var name = slots[0].GetProperty("name");
        Assert.Equal("飞流星", name.GetProperty("calibratedName").GetString());
        Assert.Equal("Consumables", name.GetProperty("catalogCategory").GetString());
        Assert.Equal("Category", name.GetProperty("matchSource").GetString());
        Assert.Equal(0, name.GetProperty("matchDistance").GetInt32());
        Assert.Equal("飞 流 星", slots[0].GetProperty("name").GetProperty("rawOcrText").GetString());
        Assert.True(slots[1].GetProperty("match").GetProperty("accepted").GetBoolean());
        Assert.Contains(events, e => e.GetProperty("type").GetString() == "scroll" &&
            e.GetProperty("data").GetProperty("deltaY").GetDouble() > .095);
        var summary = ReadJson(File.ReadAllText(Path.Combine(root, "summary.json")));
        Assert.Equal("completed", summary.GetProperty("status").GetString());
        Assert.Equal(9, summary.GetProperty("totalItems").GetInt32());
        Assert.Equal(36, summary.GetProperty("totalSlots").GetInt32());
        Assert.Equal(27, summary.GetProperty("emptySlots").GetInt32());
        Assert.Equal(9, summary.GetProperty("occupiedSlots").GetInt32());
        Assert.Equal(9, summary.GetProperty("identifiedItems").GetInt32());
        Assert.Equal(0, summary.GetProperty("unknownQuantities").GetInt32());
        Assert.Equal(1, summary.GetProperty("fallbackAttempts").GetInt32());
        Assert.Equal(0, summary.GetProperty("detailTimeouts").GetInt32());
        Assert.Equal(1, summary.GetProperty("ocrFallbacks").GetInt32());
        Assert.Equal(8d / 9, summary.GetProperty("fastPathRate").GetDouble());
        using var repeat = new Replay();
        var second = await new BackpackScanner(repeat, new BackpackCatalog(data.Path), repeat, data.Path)
            .ScanAsync(options with { OpenKey = "Tab" });
        Assert.Equal("Tab", repeat.OpenKey);
        Assert.Equal(0, repeat.Clicks);
        Assert.Equal(result.Totals, second.Totals);
    }

    [Fact]
    public async Task SimilarNewIconTriggersOcrAndLogsHardenedPair()
    {
        using var data = new ScanDirectory();
        File.WriteAllText(Path.Combine(data.Path, "collections_recipes.json"),
            """{"Kind":"recipes","Items":[{"Name":"三色果米糕"}]}""");
        using var session = new Replay { SecondRowLabel = "三色果米糕" };
        var point = BackpackLayout.Center(BackpackLayout.DetectRows(session.First)[1], 0);
        using var slot = BackpackLayout.Slot(point).Crop(session.First);
        slot.Circle(new Point(18, 43), 8, Scalar.All(40), -1);
        var result = await Scanner(session, data).ScanAsync(new() { Tabs = [BackpackTab.Consumables] });
        var slots = Events(result.DiagnosticsDirectory, "slot");
        var near = slots[1].GetProperty("match");
        Assert.InRange(near.GetProperty("top1").GetProperty("score").GetDouble(), .92, .96);
        Assert.True(slots[1].GetProperty("clicked").GetBoolean());
        Assert.True(slots[1].GetProperty("confusion").GetBoolean());
        Assert.Equal("三色果米糕", result.Slots[1].Item?.Name);
        var match = slots[2].GetProperty("match");
        Assert.True(match.GetProperty("hardened").GetBoolean());
        Assert.True(match.GetProperty("top2").GetProperty("score").GetDouble() > .86);
        Assert.True(slots[2].GetProperty("clicked").GetBoolean());
        Assert.Equal(1, new BackpackIconLibrary(data.Path).ConfusionCount);
    }

    [Fact]
    public async Task FailedCoinReadRetainsLastValidBalance()
    {
        using var data = new ScanDirectory();
        using var session = new Replay();
        using var coins = BackpackLayout.Coins.Crop(session.First);
        coins.SetTo(Scalar.Black);
        using var bitmap = new System.Drawing.Bitmap(coins.Width, coins.Height,
            System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var font = new System.Drawing.Font("Arial", 20, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.DrawString("7209", font, System.Drawing.Brushes.White, 5, 4);
        }
        using var rendered = OpenCvSharp.Extensions.BitmapConverter.ToMat(bitmap);
        rendered.CopyTo(coins);
        var result = await Scanner(session, data).ScanAsync(new() { Tabs = [BackpackTab.Consumables] });
        var pages = Events(result.DiagnosticsDirectory, "page");
        Assert.Equal(2, pages.Length);
        Assert.Equal(7209, pages[0].GetProperty("coins").GetInt32());
        Assert.Equal(JsonValueKind.Null, pages[1].GetProperty("coins").ValueKind);
        Assert.True(File.Exists(Path.Combine(result.DiagnosticsDirectory, pages[1].GetProperty("review").GetString()!)));
        Assert.Equal(7209, result.Coins);
        Assert.Equal(7209, Summary(result.DiagnosticsDirectory).GetProperty("coins").GetInt32());
    }

    [Theory]
    [InlineData(0, "title")]
    [InlineData(1, "detail")]
    [InlineData(2, "detailCheck")]
    public async Task OcrExceptionPreservesOriginalAndReview(int read, string stage)
    {
        using var data = new ScanDirectory();
        var error = new IOException("OCR failed");
        using var session = new Replay { FailOcr = error, FailOnRead = read };
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => Scanner(session, data).ScanAsync()));
        var root = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(data.Path, "summary.json", SearchOption.AllDirectories)))!;
        var failure = Assert.Single(Events(root, "ocrFailure"));
        Assert.Equal(stage, failure.GetProperty("stage").GetString());
        Assert.Equal("Consumables", failure.GetProperty("tab").GetString());
        Assert.Equal(error.Message, Assert.Single(Events(root, "error")).GetProperty("message").GetString());
        void CheckPng(string field, RelativeRegion region)
        {
            string file = failure.GetProperty(field).GetString()!;
            Assert.Equal("review_queue", Path.GetDirectoryName(file));
            using var png = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(root, file)), ImreadModes.Color);
            using var expected = region.Crop(session.First);
            Assert.Equal(expected.Size(), png.Size());
            Assert.Equal(0, Cv2.Norm(expected, png, NormTypes.L1));
        }
        CheckPng("review", read == 0 ? BackpackLayout.Title : BackpackLayout.Detail);
        if (read > 0)
        {
            Assert.Equal(new SlotKey(BackpackTab.Consumables, 0, 0),
                failure.GetProperty("key").Deserialize<SlotKey>(BackpackIconLibrary.Json));
            CheckPng("slotReview", BackpackLayout.Slot(BackpackLayout.Center(BackpackLayout.DetectRows(session.First)[0], 0)));
        }
        var summary = Summary(root);
        Assert.Equal("failed", summary.GetProperty("status").GetString());
        Assert.Equal(0, summary.GetProperty("identifiedItems").GetInt32());
        Assert.False(File.Exists(Path.Combine(data.Path, "backpack_icons", "index.json")));
    }

    [Fact]
    public async Task CancelledRecognizerDoesNotQueueOcrFailure()
    {
        using var data = new ScanDirectory();
        using var session = new Replay { FailOcr = new OperationCanceledException() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Scanner(session, data).ScanAsync());
        var root = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(data.Path, "summary.json", SearchOption.AllDirectories)))!;
        Assert.Empty(Events(root, "ocrFailure"));
        Assert.Empty(Events(root, "error"));
        Assert.Equal("cancelled", Summary(root).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("黄瓜种了", true)]
    [InlineData("三色锦鲤", false)]
    [InlineData("草鱼", false)]
    [InlineData("未知物品名称", false)]
    public async Task NewTabOnlyTrainsLocalMatches(string label, bool local)
    {
        using var data = new ScanDirectory();
        using var session = new Replay { Label = label };
        File.WriteAllText(Path.Combine(data.Path, "collections_crops.json"),
            """{"Kind":"crops","Items":[{"Name":"黄瓜"},{"Name":"草莓"}]}""");
        File.WriteAllText(Path.Combine(data.Path, "collections_fish.json"),
            """{"Kind":"fish","Items":[{"Name":"三色锦鲤"},{"Name":"草鱼"}]}""");
        var result = await Scanner(session, data).ScanAsync(new() { Tabs = [BackpackTab.Planting] });
        var summary = ReadJson(File.ReadAllText(Path.Combine(result.DiagnosticsDirectory, "summary.json")));
        // Planting seeds/buds/seedlings always require detail verification (RequiresDetail), so each slot runs OCR.
        Assert.Equal(local ? 9 : 0, summary.GetProperty("catalogHits").GetInt32());
        Assert.Equal(local ? 0 : 9, summary.GetProperty("unknown").GetInt32());
        Assert.Equal(local, File.Exists(Path.Combine(data.Path, "backpack_icons", "index.json")));
        Assert.All(result.Slots, slot =>
        {
            Assert.Equal(BackpackTab.Planting, slot.Key.TabId);
            Assert.Equal(local ? "黄瓜种子" : null, slot.Item?.Name);
            if (label == "草鱼") Assert.Equal(BackpackTab.Creatures, slot.Name.ConflictingCategory);
            else if (label == "未知物品名称") Assert.Equal(MatchSource.Unlisted, slot.Name.MatchSource);
            else if (!local) Assert.Equal(MatchSource.Global, slot.Name.MatchSource);
        });
    }

    [Fact]
    public async Task FailedTabSwitchStopsBeforeAnyItemInteraction()
    {
        using var data = new ScanDirectory();
        using var session = new Replay { ChangeTab = false };
        await Assert.ThrowsAsync<TimeoutException>(() => Scanner(session, data).ScanAsync(new() { Tabs = [BackpackTab.Planting] }));
        Assert.Equal(0, session.Clicks);
        Assert.Equal(0, session.Scrolls);
        var file = Assert.Single(Directory.GetFiles(data.Path, "summary.json", SearchOption.AllDirectories));
        Assert.Equal("failed", ReadJson(File.ReadAllText(file)).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleOrFailedDetailQueuedWithoutTraining(bool stale)
    {
        using var data = new ScanDirectory();
        using var session = new Replay { Stale = stale, Label = stale ? "飞流星" : null };
        var result = await Scanner(session, data).ScanAsync(new() { Tabs = [BackpackTab.Consumables] });
        // Non-stale failed OCR also performs one alternate-padding retry pair (4 reads/slot).
        Assert.Equal(stale ? 0 : 36, session.NameReads);
        var root = result.DiagnosticsDirectory;
        var summary = Summary(root);
        Assert.Equal(9, summary.GetProperty("fallbackAttempts").GetInt32());
        Assert.Equal(9, summary.GetProperty("unidentifiedItems").GetInt32());
        Assert.Equal(stale ? 9 : 0, summary.GetProperty("detailTimeouts").GetInt32());
        Assert.Equal(stale ? 0 : 9, summary.GetProperty("ocrFallbacks").GetInt32());
        Assert.Equal(Events(root, "staleDetail").Length, summary.GetProperty("detailTimeouts").GetInt32());
        Assert.Equal(Events(root, "detail").Length, summary.GetProperty("ocrFallbacks").GetInt32());
        Assert.All(result.Slots, s =>
        {
            Assert.Null(s.Item);
            Assert.True(File.Exists(Path.Combine(result.DiagnosticsDirectory, s.Review!)));
        });
        Assert.Empty(result.Totals);
        Assert.False(File.Exists(Path.Combine(data.Path, "backpack_icons", "index.json")));
    }

    [Fact]
    public async Task CancellationWritesSummaryWithoutOpening()
    {
        using var data = new ScanDirectory();
        using var session = new Replay();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Scanner(session, data).ScanAsync(token: new(true)));
        Assert.Null(session.OpenKey);
        var file = Assert.Single(Directory.GetFiles(data.Path, "summary.json", SearchOption.AllDirectories));
        Assert.Equal("cancelled", ReadJson(File.ReadAllText(file)).GetProperty("status").GetString());
    }
}
