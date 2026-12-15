using BetterPetitPlanet.GameTask.Backpack;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.Backpack;

public sealed class BackpackVisionTests
{
    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void DetectsCurvedRowsAndFractionalScroll(int width, int height)
    {
        using var first = Grid(width, height, .138, 0);
        using var next = Grid(width, height, .169, 5);
        var oldRows = BackpackLayout.DetectRows(first);
        var rows = BackpackLayout.DetectRows(next);
        Assert.InRange(oldRows[0], .136, .14);
        Assert.InRange(rows[0], .167, .171);
        Assert.All(rows, y => Assert.InRange(y, BackpackLayout.First, BackpackLayout.Last));
        Assert.InRange(BackpackLayout.X0(.138), .730, .734);
        Assert.InRange(BackpackLayout.X0(.52), .716, .720);
        Assert.InRange(BackpackLayout.X0(.81), .721, .725);
        var shift = ScrollRowAligner.Align(first, oldRows, next, rows);
        Assert.Equal(5, shift.RowsAdvanced);
        Assert.InRange(shift.DeltaY, .443, .45);
        Assert.False(shift.AtBottom);
        Assert.True(ScrollRowAligner.Align(next, rows, next, rows).AtBottom);
        using var slight = Grid(width, height, .166, 5);
        Assert.True(ScrollRowAligner.Align(next, rows, slight, BackpackLayout.DetectRows(slight)).AtBottom);
    }

    internal static Mat Grid(int width, int height, double anchor, int firstRow, bool sparse = false,
        bool repeated = false)
    {
        var frame = new Mat(height, width, MatType.CV_8UC3, Scalar.All(245));
        for (int i = -1; i <= 8; i++)
        for (int col = 0; col < 4; col++)
        {
            var p = BackpackLayout.Center(anchor + i * BackpackLayout.Pitch, col);
            var center = new Point((int)Math.Round(p.X * width), (int)Math.Round(p.Y * height));
            int row = firstRow + i;
            int radius = (int)Math.Round(height * .03982);
            frame.Circle(center, radius, Scalar.All(195), -1);
            if (!sparse && !repeated)
                frame.Circle(center, radius * 2 / 3, new Scalar((row * 83) % 190, (row * 57) % 157, 115), -1);
            else if (repeated || col == 0)
            {
                // One repeated item per row. Small changes outside the icon disambiguate the overlap.
                frame.Circle(center, radius / 2, Scalar.All(40), -1);
                frame.Circle(center + new Point(0, -radius / 4), radius / 5, Scalar.All(230), -1);
            }
            else if (col == 3)
                frame.Circle(center, radius, Scalar.All(135 + row * 7), -1);
        }
        return frame;
    }

    [Fact]
    public void MaskIgnoresSelectionAndBadgeButRetainsColor()
    {
        using var slot = new Mat(172, 172, MatType.CV_8UC3, Scalar.All(180));
        slot.Circle(new Point(86, 86), 44, new Scalar(5, 30, 210), -1);
        var clean = new IconPreprocessor(slot);
        slot.Circle(new Point(86, 86), 82, new Scalar(5, 200, 250), 5);
        slot.Rectangle(new Rect(101, 113, 65, 50), Scalar.All(10), -1);
        Assert.True(clean.Score(new(slot)) > .999);
        slot.Circle(new Point(86, 86), 44, new Scalar(170, 200, 10), -1);
        Assert.True(clean.Score(new(slot)) < .86);
    }

    [Theory]
    [InlineData(0, false, StarRating.None)]
    [InlineData(1, false, StarRating.One)]
    [InlineData(2, false, StarRating.Two)]
    [InlineData(3, false, StarRating.Three)]
    [InlineData(3, true, StarRating.ThreeShiny)]
    public void CreatureMarksAreDistinct(int stars, bool shine, StarRating expected)
    {
        using var slot = new Mat(128, 128, MatType.CV_8UC3, Scalar.All(200));
        for (int i = 0; i < stars; i++)
            slot.Circle(new Point(20 + i * 23, 105), 8, new Scalar(0, 195, 255), -1);
        if (shine) slot.Circle(new Point(103, 22), 8, new Scalar(255, 255, 0), -1);
        Assert.Equal(expected, CreatureRating.Read(slot));
    }

    [Fact]
    public void SimilarIdentitiesHardenBothThresholdsAfterReload()
    {
        using var data = new ScanDirectory();
        using var slot = new Mat(86, 86, MatType.CV_8UC3, Scalar.All(215));
        slot.Circle(new Point(43, 43), 24, Scalar.All(35), -1);
        var one = new IconPreprocessor(slot);
        var library = new BackpackIconLibrary(data.Path);
        var a = new ItemIdentity(BackpackTab.Planting, "黄瓜种子", StarRating.None);
        Assert.False(library.Learn(a, one));
        Assert.True(library.Match(a.Tab, a.Rating, one).Accepted);
        Assert.False(library.Match(BackpackTab.Consumables, a.Rating, one).Accepted);
        slot.Circle(new Point(15, 43), 4, Scalar.All(55), -1);
        var two = new IconPreprocessor(slot);
        var b = a with { Name = "番茄种子" };
        Assert.True(library.Learn(b, two));
        library.Learn(a, one);
        var reloaded = new BackpackIconLibrary(data.Path);
        Assert.Equal(1, reloaded.ConfusionCount);
        foreach (var icon in new[] { one, two })
        {
            var hit = reloaded.Match(a.Tab, a.Rating, icon);
            Assert.True(hit.Hardened);
            Assert.Equal(.96, hit.THigh);
            Assert.Equal(.09, hit.MSafe);
            Assert.NotNull(hit.Top2);
            Assert.False(hit.Accepted);
        }
        Assert.False(new IconMatch(new(a, .91), null, .92, .06, false).Accepted);
        foreach (var rating in Enum.GetValues<StarRating>().Skip(1))
        {
            var creature = new ItemIdentity(BackpackTab.Creatures, "三色锦鲤", rating);
            Assert.False(reloaded.Match(creature.Tab, rating, one).Accepted);
            Assert.False(reloaded.Learn(creature, one));
            Assert.Equal(creature, reloaded.Match(creature.Tab, rating, one).Top1!.Item);
        }
    }

    [Fact]
    public async Task BlankBadgeSkipsOcrAndBlankCoinIsUnknown()
    {
        using var badge = new Mat(68, 80, MatType.CV_8UC3, Scalar.All(100));
        Assert.Equal(new Quantity(false, 1), await BackpackNumbers.ReadAsync(badge, false));
        Assert.Null((await BackpackNumbers.ReadAsync(badge, true)).Count);
    }
}

internal sealed class ScanDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(AppContext.BaseDirectory,
        "backpack-test", Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}
