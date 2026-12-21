using BetterPetitPlanet.GameTask.Backpack;
using BetterPetitPlanet.GameTask.Common;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.Backpack;

public sealed partial class BackpackScannerTests
{
    // Simulate two whole-row single-detent movements with real up/down scroll indicators.
    private sealed class PeriodicReplay(bool tail, bool contradictoryProbe = false)
        : IBackpackSession, ICollectibleTextRecognizer
    {
        private int _position, _destination, _clicks, _scrolls;
        private bool _tailSelected;
        private Point2d? _selectedPoint;
        public bool IsAvailable => true;
        public Task OpenAsync(string key, CancellationToken token) => Task.CompletedTask;
        public Task WaitAsync(int milliseconds, CancellationToken token) => Task.CompletedTask;
        public Task<string?> RecognizeAsync(Mat image, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(image.Width < 240 ? "消耗品" : _tailSelected ? "三色果米糕" : "飞流星");

        public Task ClickAsync(Point2d point, CancellationToken token)
        {
            _clicks++;
            _selectedPoint = point;
            _tailSelected = tail && _position == 8 && point.Y > .78 && point.X > .86;
            return Task.CompletedTask;
        }

        public Task ScrollAsync(int ticks, CancellationToken token)
        {
            _scrolls++;
            if (contradictoryProbe && _scrolls == 2 && ticks == 1) _destination = 4;
            else _destination = Math.Clamp(_position - 4 * ticks, 0, 8);
            return Task.CompletedTask;
        }

        public Mat Capture(CancellationToken token)
        {
            _position += Math.Sign(_destination - _position);
            double anchor = .138 - _position % 4 * BackpackLayout.Pitch / 4;
            var frame = BackpackVisionTests.Grid(1920, 1080, anchor, 0, repeated: true);
            BackpackVisionTests.DrawScrollArrows(frame, canScrollUp: _position > 0, canScrollDown: _position < 8);
            if (tail && _position == 8)
            {
                var center = BackpackLayout.Center(anchor + 7 * BackpackLayout.Pitch, 3);
                using var slot = BackpackLayout.Slot(center).Crop(frame);
                slot.Circle(new Point(43, 43), 25, Scalar.White, -1);
                slot.Circle(new Point(43, 43), 13, new Scalar(60, 180, 225), -1);
            }
            if (_selectedPoint is { } selected) BackpackVisionTests.DrawSelectionHalo(frame, selected);
            using var name = BackpackLayout.Detail.Crop(frame);
            name.SetTo(Scalar.All(_clicks % 2 == 0 ? 80 : 40));
            return frame;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeRowsBetweenRepeatedBoundariesKeepAllKeys(bool tail)
    {
        using var data = new ScanDirectory();
        File.WriteAllText(Path.Combine(data.Path, "collections_recipes.json"),
            """{"Kind":"recipes","Items":[{"Name":"三色果米糕"}]}""");
        var session = new PeriodicReplay(tail);
        var scanner = new BackpackScanner(session, new BackpackCatalog(data.Path), session, data.Path);
        var result = await scanner.ScanAsync(new() { Tabs = [BackpackTab.Consumables], PageLimit = 4 });
        var keys = Enumerable.Range(0, 40).Select(i => new SlotKey(BackpackTab.Consumables, i / 4, i % 4));
        Assert.Equal(keys, result.Slots.Select(s => s.Key));
        Assert.Equal(tail ? 39 : 40, result.Totals.Single(t => t.Item.Name == "飞流星").Count);
        Assert.Equal(tail ? "三色果米糕" : "飞流星", result.Slots[^1].Item?.Name);
        var root = result.DiagnosticsDirectory;
        Assert.Equal(new[] { 1, 1, 0 }, Events(root, "scroll").Select(e => e.GetProperty("rowsAdvanced").GetInt32()));
        var probes = Events(root, "boundaryProbe");
        Assert.Equal(1, probes[0].GetProperty("ticks").GetInt32());
        if (!tail) Assert.Equal(-1, probes[1].GetProperty("ticks").GetInt32());
        Assert.All(probes, e => Assert.True(e.GetProperty("confirmed").GetBoolean()));
        Assert.Empty(Events(root, "alignmentUncertain"));
    }

    [Fact]
    public async Task MovementOnSecondProbeStopsWithDiagnostics()
    {
        using var data = new ScanDirectory();
        var session = new PeriodicReplay(false, contradictoryProbe: true);
        var scanner = new BackpackScanner(session, new BackpackCatalog(data.Path), session, data.Path);
        await Assert.ThrowsAsync<InvalidDataException>(() => scanner.ScanAsync());
        string root = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(data.Path, "summary.json", SearchOption.AllDirectories)))!;
        var probe = Assert.Single(Events(root, "boundaryProbe"));
        Assert.False(probe.GetProperty("confirmed").GetBoolean());
        Assert.Empty(Events(root, "slot"));
        Assert.Equal("failed", Summary(root).GetProperty("status").GetString());
    }
}
