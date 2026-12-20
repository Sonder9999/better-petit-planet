using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.Navigation;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class MapAvatarMotionTest
{
    private static CacheGridFix Fix(double col, double row) =>
        new(col, row, new((int)Math.Round(col), (int)Math.Round(row)), 0, 0, .5, 16, 12);

    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(135)]
    [InlineData(180)]
    [InlineData(225)]
    [InlineData(270)]
    [InlineData(315)]
    public void RecoversHeadingDespitePanBrightnessAndCoveredSprite(int yaw)
    {
        using var before = new Mat(540, 720, MatType.CV_8UC1);
        Cv2.Randu(before, 20, 240);
        using var after = new Mat();
        using var transform = Mat.Eye(2, 3, MatType.CV_64FC1).ToMat();
        transform.Set(0, 2, -37.0);
        transform.Set(1, 2, 21.0);
        Cv2.WarpAffine(before, after, transform, before.Size());
        after.ConvertTo(after, MatType.CV_8UC1, .65, 4);
        var (dx, dy) = NavigationMath.WorldYawToUnitVector(yaw);
        var from = new Point2d(360, 270);
        var to = new Point2d(323 + 32 * dx, 291 + 24 * dy);
        Cv2.Circle(after, new Point((int)to.X, (int)to.Y), 42, Scalar.Black, -1);
        var actual = MapAvatarMotion.Measure(before, after, from, to, Fix(0, 0), Fix(2 * dx + .4, 2 * dy - .3));
        Assert.NotNull(actual);
        Assert.InRange(Math.Abs(NavigationMath.WrapDeg180(actual.Value - yaw)), 0, .1);
    }

    [Fact]
    public void RejectsStationaryZoomTransitionWeakFixAndUntexturedMap()
    {
        using var gray = new Mat(540, 720, MatType.CV_8UC1, Scalar.Gray);
        var start = Fix(0, 0);
        var end = Fix(2, 0);
        double? Measure(CacheGridFix fix) =>
            MapAvatarMotion.Measure(gray, gray, new(340, 270), new(372, 270), start, fix);
        Assert.Null(Measure(end));
        Cv2.Randu(gray, 20, 240);
        Assert.Null(Measure(start));
        Assert.Null(Measure(end with { PxPerCellY = 16 }));
        Assert.Null(Measure(end with { Correlation = .1 }));
        Assert.Null(Measure(end with { Layer = 1 }));
        Assert.Null(Measure(end with { Col = double.NaN }));
        Assert.NotNull(Measure(end));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MarkerLossKeepsAnchorAndRejectsAvatarColouredLikeArrow(bool blue)
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(25, 115, 45));
        var ink = blue ? new Scalar(255, 170, 68) : new Scalar(205, 224, 230);
        void Label(int x)
        {
            Cv2.PutText(frame, "SLICE", new(x, 420), HersheyFonts.HersheySimplex, .9, new Scalar(22, 35, 45), 7);
            Cv2.PutText(frame, "SLICE", new(x, 420), HersheyFonts.HersheySimplex, .9, ink, 3);
        }
        MapPlayerDetection? Locate() => MapPlayerLocator.Locate(frame, requireBlueLocalNameplate: blue,
            allowNameplateOnlyFallback: true).Primary;
        Label(840);
        var hidden = Locate();
        Assert.NotNull(hidden);
        var center = hidden.PlayerPos;
        void Triangle(int y) => Cv2.FillConvexPoly(frame, new[] { new Point((int)center.X - 17, y - 8),
            new Point((int)center.X + 17, y - 8), new Point((int)center.X, y + 15) }, new Scalar(20, 125, 245));
        using var clean = frame.Clone();
        Triangle((int)center.Y);
        Assert.Null(Locate()!.OrangeArrow);
        clean.CopyTo(frame);
        Triangle((int)center.Y + 23);
        var visible = Locate();
        Assert.NotNull(visible!.OrangeArrow);
        Assert.Equal(center, visible.PlayerPos);
        clean.CopyTo(frame);
        Label(1120);
        Assert.Null(Locate());
    }
}
