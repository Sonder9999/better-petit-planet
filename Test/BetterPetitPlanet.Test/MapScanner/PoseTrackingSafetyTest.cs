using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.Navigation;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class PoseTrackingSafetyTest
{
    [Theory]
    [InlineData(LabMoveMode.Walk)]
    [InlineData(LabMoveMode.Sprint)]
    [InlineData(LabMoveMode.SlowWalk)]
    public void HeldDistanceRampsAndCapsAtCalibratedEndpoint(LabMoveMode mode)
    {
        int duration = DeadReckoningKinematics.ComputeHoldMs(6, mode);
        double At(double ms) => DeadReckoningKinematics.EstimateHeldMeters(ms, duration, 6, mode);
        Assert.Equal(0d, At(0));
        Assert.True(At(100) < 6.0 * 100 / duration);
        Assert.InRange(At(duration / 2.0), 2.5, 3.0);
        Assert.Equal(6d, At(duration));
        Assert.Equal(6d, At(duration + 100));
    }

    [Fact]
    public void HeldTicksPublishBeforeReleaseAndChargeOneTurn()
    {
        using var tracker = new PoseTracker(new GameProcessDetector(new ConfigService()), null, new("test"), NullLogger.Instance);
        var origin = tracker.ApplyMapReprobe(-90, absoluteCol: 4, absoluteRow: 5, isCacheRegistered: true);
        var move = new VectorMover.HeldMove(tracker, new(90), LabMoveMode.Walk, 1200, 3);
        move.Advance(480, "D", null);
        var partial = tracker.Current;
        Assert.InRange(partial.GridCol, 4.1, 8.9);
        Assert.Equal(5d, partial.GridRow, 8);
        Assert.Equal(90d, partial.LastBodyOffsetDeg, 8);
        move.Advance(480, "D", null);
        Assert.Same(partial, tracker.Current);
        move.Advance(1200, "D", null);
        move.Finish(1200, aborted: false, stalled: false, yielded: false);
        var end = tracker.Current;
        Assert.Equal(9d, end.GridCol, 8);
        Assert.Equal(3d, end.DistanceSinceLastReprobeM, 8);
        Assert.Equal(origin.UncertaintyCells + DeadReckoningKinematics.ComputeUncertaintyDeltaCells(3, 90, false), end.UncertaintyCells, 8);
        Assert.Equal(origin.ReprobeCount, end.ReprobeCount);
        Assert.Equal(0, tracker.TotalMapOpens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartialHoldUsesActualKeyIntervalsAndCamera(bool yielded)
    {
        using var tracker = new PoseTracker(new GameProcessDetector(new ConfigService()), null, new("test"), NullLogger.Instance);
        tracker.ApplyMapReprobe(0, absoluteCol: 0, absoluteRow: 0);
        var keys = new VectorMoveModulator(22.5);
        var move = new VectorMover.HeldMove(tracker, keys, LabMoveMode.Walk, 1800, 4);
        move.Advance(350, "W", null);
        var first = tracker.Current;
        Assert.True(first.GridCol > 0);
        Assert.Equal(0d, first.GridRow, 8);
        move.Advance(600, "W", "D");
        move.Finish(600, aborted: !yielded, stalled: false, yielded: yielded);
        var end = tracker.Current;
        Assert.True(end.GridRow > 0);
        Assert.Equal(end.GridRow, end.GridCol - first.GridCol, 8);
        Assert.Equal(move.Meters, end.DistanceSinceLastReprobeM, 8);
        Assert.InRange(move.Meters, 0.1, 1.33);
    }

    [Fact]
    public void EarlyYieldAndConfirmedStallDiscardUnverifiedTail()
    {
        using var tracker = new PoseTracker(new GameProcessDetector(new ConfigService()), null, new("test"), NullLogger.Instance);
        var origin = tracker.ApplyMapReprobe(-90, absoluteCol: 6, absoluteRow: 8);
        var early = new VectorMover.HeldMove(tracker, new(0), LabMoveMode.Sprint, 1400, 6);
        early.Advance(90, "W", null);
        early.Finish(90, aborted: false, stalled: false, yielded: true);
        Assert.Same(origin, tracker.Current);
        Assert.Equal(0d, early.Meters);

        var move = new VectorMover.HeldMove(tracker, new(0), LabMoveMode.Walk, 2400, 6);
        move.Advance(460, "W", null);
        move.MarkMovingSample();
        var moving = tracker.Current;
        move.Advance(1500, "W", null);
        move.Finish(1500, aborted: false, stalled: true, yielded: false);
        Assert.Equal(moving.GridRow, tracker.Current.GridRow, 8);
        Assert.Equal(moving.UncertaintyCells, tracker.Current.UncertaintyCells, 8);
        Assert.Equal(moving.DistanceSinceLastReprobeM, move.Meters, 8);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MapFixReplacesPredictionAndRejectsLateTicks(bool absolute)
    {
        using var tracker = new PoseTracker(new GameProcessDetector(new ConfigService()), null, new("test"), NullLogger.Instance);
        tracker.ApplyMapReprobe(-90, absoluteCol: 10, absoluteRow: 20, isCacheRegistered: true);
        var move = new VectorMover.HeldMove(tracker, new(90), LabMoveMode.Walk, 2000, 5);
        move.Advance(700, "D", null);
        var fix = absolute
            ? tracker.ApplyMapReprobe(null, deltaCol: 99, deltaRow: 99, absoluteCol: 13, absoluteRow: 21, isCacheRegistered: true)
            : tracker.ApplyMapReprobe(null, deltaCol: 3, deltaRow: 1);
        move.Advance(1200, "D", null);
        move.Finish(1500, aborted: false, stalled: true, yielded: false);
        Assert.Same(fix, tracker.Current);
        Assert.Equal(13d, fix.GridCol);
        Assert.Equal(21d, fix.GridRow);
        Assert.Equal(0d, fix.DistanceSinceLastReprobeM);
        Assert.Equal(0.35, fix.UncertaintyCells);
        Assert.Equal(2, fix.ReprobeCount);
        Assert.Equal(14d, tracker.ApplyMapReprobe(null, deltaCol: 1, deltaRow: 0).GridCol);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void TrackerOptionsControlOccludedNameplateIdentity(bool requireBlue, bool blue, bool found)
    {
        using var tracker = new PoseTracker(new GameProcessDetector(new ConfigService()), null,
            new("test"), NullLogger.Instance, options: new() { NameplateColor = requireBlue ? NameplateColor.Blue : NameplateColor.White });
        using var frame = Nameplate(420, blue);
        var result = tracker.LocateMapPlayer(frame);
        Assert.Equal(found, result.Primary is not null);
        if (found) Assert.Null(result.Primary!.OrangeArrow);
        Assert.Equal(NameplateColor.White, new PoseTrackingOptions().NameplateColor);
    }

    [Fact]
    public void TemplateRecoveryPreservesIdentityChecksAndCannotTrainItself()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(70));
        var box = new Rect(850, 420, 144, 30);
        Cv2.PutText(frame, "Test", new Point(865, 444), HersheyFonts.HersheySimplex, .8, Scalar.All(145), 2);
        using var label = new Mat(frame, box);
        var template = label.ToBytes(".png");
        MapPlayerLocateFrameResult Locate(bool strict, byte[]? known) => MapPlayerLocator.Locate(frame,
            requireBlueLocalNameplate: strict, allowNameplateOnlyFallback: true,
            allowGlobalOrangeFallback: false, knownPlate: known);
        Assert.Null(Locate(false, null).Primary);
        var recovered = Locate(false, template);
        Assert.Equal(box, recovered.Primary?.NameplateBBox);
        Assert.Equal(0, recovered.CandidatePlateCount);
        Assert.Null(Locate(true, template).Primary);
    }

    [Fact]
    public void LocalArrowSearchCannotPairBlueLabelWithBottomTabTriangle()
    {
        using var frame = Nameplate(710, true);
        Cv2.FillConvexPoly(frame, new[] { new Point(874, 750), new Point(908, 750), new Point(891, 773) },
            new Scalar(20, 125, 245));
        var result = MapPlayerLocator.Locate(frame, requireBlueLocalNameplate: true);
        Assert.DoesNotContain(result.AllDetections, d => d.OrangeArrow is not null);
        Assert.Null(result.Primary);
    }

    [Fact]
    public void BrightOrangeArrowSeparatesFromAdjacentDarkBrownPondWall()
    {
        using var frame = Nameplate(420, blue: false);
        // Dark brown pond bank rim (V~85) touching the right tip of the bright orange arrow (V~250).
        Cv2.Rectangle(frame, new Rect(910, 458, 120, 12), new Scalar(15, 38, 92), -1);
        Cv2.FillConvexPoly(frame, new[] { new Point(895, 444), new Point(895, 480), new Point(924, 462) },
            new Scalar(12, 130, 252));
        var result = MapPlayerLocator.Locate(frame, requireBlueLocalNameplate: false, allowNameplateOnlyFallback: true);
        Assert.NotNull(result.Primary);
        Assert.NotNull(result.Primary!.OrangeArrow);
        Assert.InRange(Math.Abs(result.Primary.OrangeArrow!.FacingAngleDeg), 0, 12);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(.44, true)]
    [InlineData(.45, false)]
    [InlineData(.80, false)]
    [InlineData(double.NaN, true)]
    public void SuccessfulNameplateRegistrationSkipsPrecisionZoom(double? correlation, bool expected) =>
        Assert.Equal(expected, PoseTracker.NeedsPrecisionZoom(correlation));

    [Fact]
    public void LandingElevationMustConfirmBothDirections()
    {
        Assert.True(StepJumpExecutor.LandingElevationMatches(0, .6, .6));
        Assert.True(StepJumpExecutor.LandingElevationMatches(.6, 0, -.6));
        Assert.False(StepJumpExecutor.LandingElevationMatches(0, 0, .6));
        Assert.False(StepJumpExecutor.LandingElevationMatches(0, double.NaN, .6));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(220)]
    public void ZoomSliderRemainsReadableOnDimNightMap(int value)
    {
        using var hsv = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        Cv2.Rectangle(hsv, new Rect(0, 360, 200, 35), new Scalar(25, 180, value), -1);
        Cv2.Rectangle(hsv, new Rect(50, 470, 40, 150), new Scalar(25, 180, value), -1);
        using var bgr = new Mat();
        Cv2.CvtColor(hsv, bgr, ColorConversionCodes.HSV2BGR);
        var zoom = IslandNavigationContext.EstimateMapZoomFraction(bgr);
        Assert.NotNull(zoom);
        Assert.InRange(zoom.Value, .52, .54);
    }

    [Fact]
    public void CoastalReprobeBudgetAllowsTypicalStopLeg()
    {
        using var tracker = new PoseTracker(new GameProcessDetector(new ConfigService()), null, new("test"), NullLogger.Instance);
        tracker.ApplyMapReprobe(-90, absoluteCol: 0, absoluteRow: 0);
        tracker.PredictAfterMove(90, 14, 0);
        Assert.False(tracker.ShouldReprobe(CoastalPatrolExecutor.ReprobeDistanceMeters, CoastalPatrolExecutor.ReprobeUncertaintyCells));
        tracker.PredictAfterMove(90, 6, 0);
        Assert.True(tracker.ShouldReprobe(CoastalPatrolExecutor.ReprobeDistanceMeters, CoastalPatrolExecutor.ReprobeUncertaintyCells));
    }

    [Fact]
    public void ZoomSliderIgnoresConnectedTexturedSand()
    {
        using var hsv = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var random = new Random(27);
        for (int y = 362; y < 632; y++)
            for (int x = 39; x < 105; x++)
                hsv.Set(y, x, new Vec3b(25, 180, (byte)random.Next(110, 235)));
        Cv2.Rectangle(hsv, new Rect(50, 562, 40, 45), new Scalar(25, 180, 220), -1);
        using var bgr = new Mat();
        Cv2.CvtColor(hsv, bgr, ColorConversionCodes.HSV2BGR);
        Assert.InRange(IslandNavigationContext.EstimateMapZoomFraction(bgr)!.Value, .07, .08);
    }

    [Theory]
    [InlineData(.62, 12, 8, .9, 2.85, false)]
    [InlineData(2.85, 12, 8, .9, 2.85, false)]
    [InlineData(.1, 12, .2, .05, 2.85, true)]
    [InlineData(2.5, 12, 8, .9, 15, true)]
    [InlineData(.1, 2, .2, .05, 2.85, false)]
    public void SandRequiresCorroboratedStall(double flow, int tiles, double mad, double opticalFlow, double peak, bool expected) =>
        Assert.Equal(expected, VectorMover.IsStallEvidence(flow, tiles, mad, opticalFlow, peak, LabMoveMode.Walk));

    [Fact]
    public void PositionAloneNeverCalibratesHeadingAndMotionPreservesCameraDuringStrafing()
    {
        using var tracker = new PoseTracker(new GameProcessDetector(new ConfigService()), null, new("test"), NullLogger.Instance);
        var position = tracker.ApplyMapReprobe(null, absoluteCol: 4, absoluteRow: 5, isCacheRegistered: true);
        Assert.True(position.IsCacheRegistered);
        Assert.False(position.IsAnchored);
        var forward = tracker.ApplyMapReprobe(null, assumeZeroBodyOffset: true, measuredBodyYaw: 358);
        Assert.True(forward.IsAnchored);
        Assert.Equal(358, forward.CameraYawDeg);
        var right = tracker.ApplyMapReprobe(null, preserveCameraYaw: true, measuredBodyYaw: 87);
        Assert.Equal(358, right.CameraYawDeg);
        Assert.Equal(87, right.BodyYawDeg);
        Assert.Equal(89, right.LastBodyOffsetDeg);
        Assert.True(tracker.ApplyMapReprobe(null).IsAnchored);
        Assert.False(tracker.ApplyMapReprobe(null, assumeZeroBodyOffset: true).IsAnchored);
    }

    [Fact]
    public void CoastalFastSafePanOnlyMovesViolatingAxisAndOrdersPredictedSweepKeys()
    {
        // nx=0.175 is already inside [0.08, 0.925], only ny=0.177 violates [0.20, 0.56]: drop horizontal "A".
        var (keyH, keyV) = MapPlayerNavigationController.FilterFastSafePanAxes(
            nx: 0.175, ny: 0.177, fastMinX: 0.08, fastMaxX: 0.925, fastMinY: 0.20, fastMaxY: 0.56,
            keyH: "A", keyV: "W");
        Assert.Null(keyH);
        Assert.Equal("W", keyV);

        // Southwest coast (11, 143) on 208x192 predicts "A" then "S" first.
        var (pSw, sSw) = PoseTracker.ComputeEdgeSweepKeys(11, 143, 208, 192);
        Assert.Equal("A", pSw);
        Assert.Equal("S", sSw);
        Assert.Equal(new[] { "A", "S", "W", "D" }, MapPlayerNavigationController.BuildUnhideSweepOrder(pSw, sSw));
        Assert.Equal(new[] { "S", "A", "W", "D" }, MapPlayerNavigationController.BuildUnhideSweepOrder(pSw, null, "A"));
        Assert.Equal("W", MapPlayerNavigationController.BuildUnhideSweepOrder("D", "W", "D")[0]);

        // Center keeps default S -> A -> W -> D bottom-HUD unhide order.
        var (pCtr, sCtr) = PoseTracker.ComputeEdgeSweepKeys(104, 96, 208, 192);
        Assert.Null(pCtr);
        Assert.Null(sCtr);
        Assert.Equal(new[] { "S", "A", "W", "D" }, MapPlayerNavigationController.BuildUnhideSweepOrder(pCtr, sCtr));
    }

    [Fact]
    public void ClippedOffScreenPlayerNameMatchesTargetSuffixWithoutSelectingNpc()
    {
        var offScreen = new MapPlayerDetection
        {
            State = MapPlayerLocateState.OffScreen,
            NameText = "杏菜",
            WhiteArrow = new MapWhiteArrowInfo(new Rect(10, 176, 20, 20), new Point2d(20, 186), new Point2d(-1, 0), 180, "LEFT", 180, 0.85, 0.25, 0.9),
            Confidence = 0.85,
            Source = "nameplate_anchor"
        };
        var npc = new MapPlayerDetection
        {
            State = MapPlayerLocateState.InView,
            NameText = "格连",
            Confidence = 0.90,
            Source = "nameplate_anchor"
        };
        var selected = MapPlayerLocator.SelectPrimary([npc, offScreen], "八奈見杏菜", 1.33, requireBlueLocalNameplate: false);
        Assert.Same(offScreen, selected);
        Assert.Same(offScreen, MapPlayerLocator.SelectPrimary([npc, offScreen], null, 1.33, false));

        // An InView partial non-matching NPC must still be rejected.
        var onlyNpc = MapPlayerLocator.SelectPrimary([npc], "八奈見杏菜", 1.33, requireBlueLocalNameplate: false);
        Assert.Null(onlyNpc);

        // A nameless global_orange_fallback (e.g. orange house roof) must NEVER spoof a known targetName.
        var roof = new MapPlayerDetection
        {
            State = MapPlayerLocateState.InView,
            NameText = null,
            Confidence = 0.90,
            Source = "global_orange_fallback"
        };
        Assert.Null(MapPlayerLocator.SelectPrimary([roof], "八奈見杏菜", 1.33, requireBlueLocalNameplate: false));
    }

    [Fact]
    public void MaximumZoomPanUsesSignedBoundedOffsetsAndIgnoresCenteredPlayers()
    {
        Assert.True(MapPlayerNavigationController.IsMaximumZoom(.974));
        Assert.False(MapPlayerNavigationController.IsMaximumZoom(.91));
        Assert.False(MapPlayerNavigationController.IsMaximumZoom(null));
        Assert.Equal((0, 0), MapPlayerNavigationController.PredictPan(new(2, 1), true));
        Assert.Equal((-850, 850), MapPlayerNavigationController.PredictPan(new(-300, 300), false));
        var (x, y) = MapPlayerNavigationController.PredictPan(new(70, -50), true);
        Assert.True(x > 0 && y < 0);
    }

    [Fact]
    public void AutoLearnPlayerNameRejectsAmbiguousMultiDetectionFramesWithAdjacentNpc()
    {
        var crispArrow = new MapOrangeArrowInfo(new Rect(0, 0, 20, 20), new Point2d(10, 10), new Point2d(20, 10),
            new Point2d(1, 0), 0, 400, 30, 20, 0.94, 12, 240, 220, 165, 35, false, 0.92);
        var npc = new MapPlayerDetection { State = MapPlayerLocateState.InView, NameText = "安然", OrangeArrow = crispArrow, Confidence = 0.85 };
        var player = new MapPlayerDetection { State = MapPlayerLocateState.InView, NameText = "八奈見杏菜", OrangeArrow = crispArrow, Confidence = 0.90 };

        var ambiguous = new MapPlayerLocateFrameResult(MapPlayerLocateState.InView, npc, [npc, player], 2, 50, 40, 2560, 1440);
        Assert.False(PoseTracker.ShouldAutoLearnPlayerName(ambiguous, npc));

        var unambiguous = new MapPlayerLocateFrameResult(MapPlayerLocateState.InView, player, [player], 1, 50, 40, 2560, 1440);
        Assert.True(PoseTracker.ShouldAutoLearnPlayerName(unambiguous, player));
    }

    [Fact]
    public void AvatarCoreWarmBlobDoesNotEclipseAdjacentOrbitingOrangeArrow()
    {
        using var frame = Nameplate(500, blue: false);
        // Avatar-core warm-lit hair blob centered directly under nameplate (dist < 12 * scale)
        Cv2.FillConvexPoly(frame, [new Point(874, 530), new Point(892, 530), new Point(883, 544)], new Scalar(0, 75, 175));
        // Real bright-orange orbiting arrow to the right of avatar center (dist ~ 28 px)
        Cv2.FillConvexPoly(frame, [new Point(904, 518), new Point(904, 550), new Point(926, 534)], new Scalar(0, 82, 238));
        var hit = MapPlayerLocator.Locate(frame, allowNameplateOnlyFallback: true).Primary;
        Assert.NotNull(hit);
        Assert.NotNull(hit!.OrangeArrow);
        Assert.InRange(hit.OrangeArrow!.Centroid.X, 905, 922);
    }

    private static Mat Nameplate(int baseline, bool blue)
    {
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(25, 115, 45));
        Cv2.PutText(frame, "ALICE", new Point(840, baseline), HersheyFonts.HersheySimplex, .9, new Scalar(22, 35, 45), 7);
        Cv2.PutText(frame, "ALICE", new Point(840, baseline), HersheyFonts.HersheySimplex, .9,
            blue ? new Scalar(255, 170, 68) : new Scalar(205, 224, 230), 3);
        return frame;
    }
}
