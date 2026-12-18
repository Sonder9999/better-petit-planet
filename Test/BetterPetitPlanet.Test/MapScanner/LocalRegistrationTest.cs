using System.Diagnostics;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.Navigation;
using OpenCvSharp;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class LocalRegistrationTest(ITestOutputHelper output)
{
    [Fact]
    public void CurvatureRescueKeepsCropOriginWhenPredictionIsNearRightEdge()
    {
        var (terrain, nav, scope) = NavigationTopologyTest.Flat(208, 144);
        var map = new OfflineNavigationMap(NavigationTopology.Build(terrain, nav, scope), []);
        using var atlas = new Mat(144 * 8, 208 * 8, MatType.CV_8UC3, new Scalar(90, 145, 90));
        var random = new Random(715);
        for (int i = 0; i < 2200; i++)
            Cv2.Circle(atlas, new Point(random.Next(atlas.Width), random.Next(atlas.Height)), random.Next(4, 28),
                new Scalar(random.Next(40, 200), random.Next(70, 220), random.Next(50, 210)), -1);
        var player = new Point2d(1700, 500);
        using var transform = Mat.FromArray(new double[,] { { 15.0 / 8, 0, player.X - 180 * 15 },
            { 0, 13.65 / 8, player.Y - 90 * 13.65 } });
        using var frame = new Mat();
        Cv2.WarpAffine(atlas, frame, transform, new Size(1920, 1080), InterpolationFlags.Linear);
        Cv2.Rectangle(frame, new Rect(30, 350, 80, 290), Scalar.Black, -1);
        Cv2.Rectangle(frame, new Rect(40, 578, 50, 45), new Scalar(0, 220, 220), -1);
        using var context = new IslandNavigationContext(map, atlas);
        var reference = context.TryLocalizeOnGrid(frame, player);
        Assert.NotNull(reference);

        // Preserve the player-centered terrain and corrupt the rest of the viewport,
        // modelling wide-zoom curvature. The selected crop has a different origin.
        using var distorted = frame.Clone();
        var preserved = new Rect(1008, 295, 768, 410);
        distorted.SetTo(new Scalar(95, 135, 40));
        using (var source = new Mat(frame, preserved))
        using (var destination = new Mat(distorted, preserved)) source.CopyTo(destination);
        Cv2.Rectangle(distorted, new Rect(40, 578, 50, 45), new Scalar(0, 220, 220), -1);
        var actual = context.TryLocalizeOnGrid(distorted, player, predictedCell: new(180, 90));
        Assert.NotNull(actual);
        output.WriteLine($"Reference={reference} CurvatureRescue={actual}");
        Assert.InRange(double.Hypot(actual.Col - reference.Col, actual.Row - reference.Row), 0, 0.8);
    }

    [Fact]
    public void FeaturelessOceanCannotReturnPerfectNormalizedCorrelation()
    {
        var (terrain, nav, scope) = NavigationTopologyTest.Flat(208, 144);
        var map = new OfflineNavigationMap(NavigationTopology.Build(terrain, nav, scope), []);
        using var atlas = new Mat(144 * 8, 208 * 8, MatType.CV_8UC3, new Scalar(95, 135, 40));
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(95, 135, 40));
        using var context = new IslandNavigationContext(map, atlas);
        Assert.Null(context.TryLocalizeOnGrid(frame, new(960, 540), predictedCell: new(100, 70)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, -4)]
    [InlineData(-6, 5)]
    public void PredictedRoiPreservesGlobalAccuracyAndReducesRegistrationTime(int dc, int dr)
    {
        var (terrain, nav, scope) = NavigationTopologyTest.Flat(208, 144);
        var map = new OfflineNavigationMap(NavigationTopology.Build(terrain, nav, scope), []);
        using var atlas = new Mat(144 * 8, 208 * 8, MatType.CV_8UC3, new Scalar(90, 145, 90));
        var random = new Random(715);
        for (int i = 0; i < 2200; i++)
            Cv2.Circle(atlas, new Point(random.Next(atlas.Width), random.Next(atlas.Height)), random.Next(4, 28),
                new Scalar(random.Next(40, 200), random.Next(70, 220), random.Next(50, 210)), -1);
        using var transform = Mat.FromArray(new double[,] { { 15.0 / 8, 0, 960 - 100 * 15 },
            { 0, 13.65 / 8, 540 - 70 * 13.65 } });
        using var frame = new Mat();
        Cv2.WarpAffine(atlas, frame, transform, new Size(1920, 1080), InterpolationFlags.Linear);
        // Minimum-zoom chrome keeps the same scale band as a live map.
        Cv2.Rectangle(frame, new Rect(30, 350, 80, 290), Scalar.Black, -1);
        Cv2.Rectangle(frame, new Rect(40, 578, 50, 45), new Scalar(0, 220, 220), -1);
        using var global = new IslandNavigationContext(map, atlas);
        using var local = new IslandNavigationContext(map, atlas);
        var player = new Point2d(960, 540);
        var clock = Stopwatch.StartNew();
        var reference = global.TryLocalizeOnGrid(frame, player);
        double globalSeconds = clock.Elapsed.TotalSeconds;
        var samples = new List<double>();
        CacheGridFix? fix = null;
        for (int i = 0; i < 3; i++)
        {
            clock.Restart();
            fix = local.TryLocalizeOnGrid(frame, player, predictedCell: new(100 + dc, 70 + dr));
            samples.Add(clock.Elapsed.TotalSeconds);
        }
        output.WriteLine($"Zoom={IslandNavigationContext.EstimateMapZoomFraction(frame)} Global={reference} Local={fix} Times={string.Join(',', samples)}");
        Assert.NotNull(reference);
        Assert.NotNull(fix);
        Assert.InRange(double.Hypot(fix.Col - 100, fix.Row - 70), 0, 0.6);
        Assert.InRange(double.Hypot(fix.Col - reference.Col, fix.Row - reference.Row), 0, 0.8);
        Assert.True(fix.Correlation >= 0.45);
        Assert.InRange(fix.PxPerCellX, 14.55, 15.45);
        Assert.InRange(fix.PxPerCellY, 13.24, 14.06);
        double median = samples.Order().ElementAt(1);
        output.WriteLine($"Global={globalSeconds:F3}s LocalMedian={median:F3}s Corr={fix.Correlation:F3}");
        Assert.True(median < 0.6, $"Local registration took {median:F3}s");
        Assert.True(median < globalSeconds, $"Local={median:F3}s Global={globalSeconds:F3}s");

        // A prediction outside the ROI must recover via the full-map fallback.
        var fallback = local.TryLocalizeOnGrid(frame, player, predictedCell: new(10, 10));
        Assert.NotNull(fallback);
        Assert.InRange(double.Hypot(fallback.Col - reference.Col, fallback.Row - reference.Row), 0, 0.8);
    }
}
