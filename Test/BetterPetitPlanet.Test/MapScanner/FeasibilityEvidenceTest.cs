using System;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class FeasibilityEvidenceTest
{
    public sealed class PondFrameFactAttribute : FactAttribute
    {
        public PondFrameFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BPP_NAV_POND_REPLAY_ROOT")))
                Skip = "Set BPP_NAV_POND_REPLAY_ROOT to the stage4 captures containing r12b and r14.";
        }
    }

    [Fact]
    public void ChangedCameraBasisStopsOnFirstMeasurableDisagreement()
    {
        Assert.False(FeasibilityEvidence.AgreesWithBasis(-.14, -.84, 1.02, 1.68));
        Assert.False(FeasibilityEvidence.AgreesWithBasis(.9, -.05, -.817, .432));
        Assert.True(FeasibilityEvidence.AgreesWithBasis(.05, -.84, .02, -1.6));
        Assert.True(FeasibilityEvidence.AgreesWithBasis(0, 0, .02, -1.6));
    }

    private static NavigationMotionSample[] Motion(double flow = .05) => Enumerable.Range(1, 9)
        .Select(i => new NavigationMotionSample(TimeSpan.FromMilliseconds(i * 100), .1, flow)
            { BackgroundTranslationPixels = flow, BackgroundTiles = 12 }).ToArray();

    [Fact]
    public void CollisionRequiresMapAndSustainedWorldAgreement()
    {
        Assert.True(FeasibilityEvidence.IsPhysicalStall(.05, Motion(), 1000));
        Assert.True(FeasibilityEvidence.IsPhysicalStall(.30, Motion(), 1000));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(.61, Motion(), 1000));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(2, Motion(), 1000)); // Sliding past.
        Assert.False(FeasibilityEvidence.IsPhysicalStall(.05, Motion(2), 1000));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(.05, Motion().Take(4).ToArray(), 1000));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(double.NaN, Motion(), 1000));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(.05,
            Motion().Where((_, i) => i % 3 == 0).ToArray(), 1000)); // Capture gaps.
    }

    [Fact]
    public void RunningInPlaceRequiresBackgroundAndStrongMapStall()
    {
        var animated = Motion().Select(m => m with { MeanAbsoluteDifference = 8, MeanOpticalFlowPixels = 2.99 }).ToArray();
        Assert.True(FeasibilityEvidence.IsPhysicalStall(.24, animated, 1000));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(3.53, animated, 1000));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(.24, animated, 800));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(.24,
            animated.Select(m => m with { BackgroundTranslationPixels = null }).ToArray(), 1000));
        Assert.False(FeasibilityEvidence.IsPhysicalStall(.24,
            animated.Select(m => m with { BackgroundTiles = 3 }).ToArray(), 1000));
    }

    [Fact]
    public void BackgroundMaskRejectsAvatarAnimationButDetectsCameraTranslation()
    {
        using var before = new Mat(180, 320, MatType.CV_8UC1);
        var random = new Random(9);
        for (int y = 0; y < before.Height; y++)
            for (int x = 0; x < before.Width; x++) before.Set(y, x, (byte)random.Next(256));
        using var animated = before.Clone();
        Cv2.Rectangle(animated, new Rect(110, 55, 100, 70), Scalar.White, -1);
        var still = FeasibilityEvidence.MeasureBackgroundTranslation(before, animated);
        Assert.True(still.Tiles >= 8);
        Assert.True(still.TranslationPixels < .5);
        using var shifted = new Mat();
        using var transform = Mat.Eye(2, 3, MatType.CV_64FC1).ToMat();
        transform.Set(0, 2, 3d);
        Cv2.WarpAffine(before, shifted, transform, before.Size());
        Assert.True(FeasibilityEvidence.MeasureBackgroundTranslation(before, shifted).TranslationPixels > 1);
    }

    [Fact]
    public void LoadingSpinnerRequiresThinRedArcAndRejectsSolidRedFill()
    {
        using var clear = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(60, 140, 80));
        Assert.False(FeasibilityEvidence.HasLoadingSpinner(clear));

        using var solid = clear.Clone();
        Cv2.Circle(solid, new Point(960, 514), 52, new Scalar(20, 30, 220), -1);
        Assert.False(FeasibilityEvidence.HasLoadingSpinner(solid));

        using var ring = clear.Clone();
        Cv2.Circle(ring, new Point(960, 514), 38, new Scalar(20, 30, 220), 4);
        Assert.True(FeasibilityEvidence.HasLoadingSpinner(ring));
    }

    [Theory]
    [InlineData(.95, .04, .65, .40, true)]
    [InlineData(.95, .25, .65, .40, false)]
    [InlineData(.95, .04, .38, .35, false)]
    [InlineData(.95, .04, .65, .15, false)]
    [InlineData(.5, .04, .65, .40, false)]
    public void TreeFrontRejectsDistantOffCenterAndWeakBoxes(double confidence, double offset,
        double bottom, double height, bool accepted) =>
        Assert.Equal(accepted, FeasibilityEvidence.IsTreeFront(confidence, offset, bottom, height));

    [PondFrameFact]
    public void NetworkSpinnerBlocksBothMovementAndFalseWorldRestoration()
    {
        string root = Environment.GetEnvironmentVariable("BPP_NAV_POND_REPLAY_ROOT")!;
        using var clear = Cv2.ImRead(Path.Combine(root, "r14/tour03/world_0046.png"));
        Assert.False(clear.Empty());
        Assert.False(FeasibilityEvidence.HasLoadingSpinner(clear));
        foreach (var file in new[] { "world_0047.png", "restored-world.png" })
        {
            using var busy = Cv2.ImRead(Path.Combine(root, "r14/tour03", file));
            Assert.True(FeasibilityEvidence.HasLoadingSpinner(busy));
        }
        using var modal = Cv2.ImRead(Path.Combine(root, "r14/postcheck/live_raw.png"));
        Assert.False(modal.Empty());
        Assert.True(FeasibilityEvidence.HasBlockingDialog(modal));
    }

    [PondFrameFact]
    public void CentralTerrainResolvesSouthernViewportTies()
    {
        string root = Environment.GetEnvironmentVariable("BPP_NAV_POND_REPLAY_ROOT")!;
        using var reference = Cv2.ImRead(Path.Combine(root, "r12b/west/nav_map_0001.png"));
        Point2d[] anchors = [new(471,363), new(580,370), new(592,448), new(966,305), new(1106,336),
            new(762,468), new(335,209), new(410,505), new(1233,274), new(1360,384), new(1220,213), new(746,427)];
        var a = MapPlayerLocator.GetViewportExclusions(MapPlayerLocator.Locate(reference, requireBlueLocalNameplate: true));
        foreach (var file in new[] { "r14/stage04/nav_map_0029.png", "r14/stage10/nav_map_0002.png" })
        {
            using var current = Cv2.ImRead(Path.Combine(root, file));
            var b = MapPlayerLocator.GetViewportExclusions(MapPlayerLocator.Locate(current, requireBlueLocalNameplate: true));
            Assert.Throws<InvalidDataException>(() => MapViewportRegistration.Reacquire(reference, current, anchors,
                referenceExclusions: a, currentExclusions: b));
            var matches = FeasibilityEvidence.ReacquirePondViewport(reference, current, anchors, a, b);
            Assert.True(matches.Count >= 6);
            Assert.All(matches, m => Assert.InRange(m.CurrentPixel.Y - m.ReferencePixel.Y, 80, 96));
        }
    }

    [PondFrameFact]
    public void PondLabelTracksHiddenArrowButRejectsDuplicateLabels()
    {
        string root = Environment.GetEnvironmentVariable("BPP_NAV_POND_REPLAY_ROOT")!;
        using var reference = Cv2.ImRead(Path.Combine(root, "r14/stage03/nav_map_0003.png"));
        var player = MapPlayerLocator.Locate(reference, requireBlueLocalNameplate: true).Primary!;
        Assert.NotNull(player.OrangeArrow);
        using var label = new Mat(reference, player.NameplateBBox!.Value);
        foreach (int i in new[] { 4, 5 })
        {
            using var frame = Cv2.ImRead(Path.Combine(root, $"r14/stage03/nav_map_{i:0000}.png"));
            Assert.Null(MapPlayerLocator.Locate(frame, requireBlueLocalNameplate: true).Primary);
            var fix = Assert.IsType<MapPlayerDetection>(FeasibilityEvidence.MatchPondLabel(frame, label));
            Assert.InRange(fix.PlayerPos.X, 505, 512);
            Assert.InRange(fix.PlayerPos.Y, 423, 432);
            Assert.Null(fix.OrangeArrow);
            using var duplicate = new Mat(frame, new Rect(800, 500, label.Width, label.Height));
            label.CopyTo(duplicate);
            Assert.Null(FeasibilityEvidence.MatchPondLabel(frame, label));
        }
    }
}
