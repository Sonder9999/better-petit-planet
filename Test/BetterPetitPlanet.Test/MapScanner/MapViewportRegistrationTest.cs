using System;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class MapViewportRegistrationTest
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    public void RecoversFromOccludedAnchorPoolWithSubpixelAlignment(int occluded, bool mask)
    {
        using var reference = new Mat(500, 900, MatType.CV_8UC1);
        Cv2.Randu(reference, Scalar.Black, Scalar.White);
        using var current = new Mat();
        using var affine = Mat.FromArray(new double[,] { { 1, 0, 37 }, { 0, 1, -19 } });
        Cv2.WarpAffine(reference, current, affine, reference.Size());
        Point2d[] pool = [new(100, 100), new(400, 100), new(700, 100), new(100, 250),
            new(700, 250), new(100, 400), new(400, 400), new(700, 400)];
        var exclusions = pool.Take(occluded).Select(p => new Rect((int)p.X + 37 - 22, (int)p.Y - 19 - 22, 45, 45)).ToArray();
        foreach (var rect in exclusions) current.Rectangle(rect, Scalar.All(127), -1);
        var matches = MapViewportRegistration.Reacquire(reference, current, pool,
            currentExclusions: mask ? exclusions : null);
        Assert.Equal(8 - occluded, matches.Count);
        foreach (var match in matches)
        {
            Assert.True(double.Hypot(match.CurrentPixel.X - match.ReferencePixel.X - 37,
                match.CurrentPixel.Y - match.ReferencePixel.Y + 19) < .1);
            Assert.True(match.Correlation >= .98);
        }
        var scope = new NavigationScope("123", 2, 41, new WorldGrid(0, 0, 100, 100));
        var controls = pool.Select(p => new MapGridControlPoint(p, p.X / 10, p.Y / 10, "synthetic static pool")).ToArray();
        var frame = new MapRegistrationFrame(Guid.NewGuid(), 1, reference.Width, reference.Height);
        var registered = MapViewportRegistration.Register(scope, frame, reference, current, controls,
            currentExclusions: mask ? exclusions : null);
        Assert.Equal(8 - occluded, registered.ControlPoints.Count);
        Assert.Equal(10, registered.Transform.PixelsPerGridX, 6);
        Assert.Equal(10, registered.Transform.PixelsPerGridZ, 6);
        current.Rectangle(new Rect(378, 359, 45, 45), Scalar.All(127), -1);
        current.Rectangle(new Rect(678, 359, 45, 45), Scalar.All(127), -1);
        current.Rectangle(new Rect(78, 359, 45, 45), Scalar.All(127), -1);
        current.Rectangle(new Rect(678, 209, 45, 45), Scalar.All(127), -1);
        Assert.Throws<InvalidDataException>(() => MapViewportRegistration.Reacquire(reference, current, pool));
    }

    [Fact]
    public void RejectsTwoCompetingFourAnchorViewports()
    {
        using var reference = new Mat(500, 900, MatType.CV_8UC1);
        Cv2.Randu(reference, Scalar.Black, Scalar.White);
        using var current = new Mat(reference.Size(), reference.Type(), Scalar.Black);
        Point2d[] pool = [new(100, 100), new(400, 100), new(100, 250), new(400, 250),
            new(600, 100), new(800, 100), new(600, 400), new(800, 400)];
        for (int i = 0; i < pool.Length; i++)
        {
            var p = pool[i];
            using var src = new Mat(reference, new Rect((int)p.X - 16, (int)p.Y - 16, 33, 33));
            using var dst = new Mat(current, new Rect((int)p.X - 16 + (i < 4 ? 25 : -25), (int)p.Y - 16, 33, 33));
            src.CopyTo(dst);
        }
        Assert.Throws<InvalidDataException>(() => MapViewportRegistration.Reacquire(reference, current, pool));
    }

    [Theory]
    [InlineData(5, -3)]
    [InlineData(432, -51)]
    [InlineData(-411, 39)]
    public void ReidentifiesStaticLandmarksOnTranslatedCaptureButRejectsUnrelatedImage(int dx, int dy)
    {
        using var reference = new Mat(500, 1240, MatType.CV_8UC3);
        Cv2.Randu(reference, new Scalar(0, 0, 0), new Scalar(255, 255, 255));
        using var current = new Mat();
        using var affine = Mat.FromArray(new double[,] { { 1, 0, dx }, { 0, 1, dy } });
        Cv2.WarpAffine(reference, current, affine, reference.Size());
        var scope = new NavigationScope("123", 2, 41, new WorldGrid(0, 0, 30, 30));
        MapGridControlPoint[] controls =
        [
            new(new(450, 100), 5, 25, "synthetic NW"), new(new(750, 100), 20, 25, "synthetic NE"),
            new(new(450, 400), 5, 10, "synthetic SW"), new(new(750, 400), 20, 10, "synthetic SE"),
        ];
        var frame = new MapRegistrationFrame(Guid.NewGuid(), 1, reference.Width, reference.Height);
        var registration = MapViewportRegistration.Register(scope, frame, reference, current, controls);
        Assert.Equal(450 + dx, registration.ControlPoints[0].Pixel.X);
        Assert.Equal(100 + dy, registration.ControlPoints[0].Pixel.Y);
        Assert.Equal(20, registration.Transform.PixelsPerGridX, 6);
        using var unrelated = new Mat(reference.Size(), MatType.CV_8UC3, Scalar.Black);
        Assert.Throws<InvalidDataException>(() => MapViewportRegistration.Register(scope, frame, reference, unrelated, controls));
    }

    [Fact]
    public void IgnoresAnIdenticalPatchInAnExcludedRegion()
    {
        using var reference = new Mat(320, 900, MatType.CV_8UC1);
        Cv2.Randu(reference, Scalar.Black, Scalar.White);
        using var current = reference.Clone();
        var overlay = new Rect(534, 132, 33, 33);
        using var template = new Mat(reference, new Rect(134, 132, 33, 33));
        using var duplicate = new Mat(current, overlay);
        template.CopyTo(duplicate);
        Point2d[] landmarks = [new(150, 148)];

        Assert.Throws<InvalidDataException>(() => MapViewportRegistration.Reacquire(reference, current, landmarks));
        var match = Assert.Single(MapViewportRegistration.Reacquire(reference, current, landmarks,
            currentExclusions: [overlay]));
        Assert.Equal(landmarks[0], match.CurrentPixel);
        Assert.True(match.Correlation >= .98);
        Assert.Throws<InvalidDataException>(() => MapViewportRegistration.Reacquire(current, reference,
            [new Point2d(550, 148)], referenceExclusions: [overlay]));
    }
}
