using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.Navigation;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.Navigation;

public sealed class NavigationBaseTests
{
    [Fact]
    public void MetricField_AnisotropicBearing_MatchesIsometricWorldAngle()
    {
        // Y pixels are 2x compressed relative to X pixels (mx=0.05, my=0.10).
        // Moving (+20px, -10px) = (+1.0m East, +1.0m North) -> exact 45 deg NE.
        var metric = new MetricField(0.05, 0.10);
        double bearing = metric.BearingWorldDeg(100, 100, 120, 90);
        Assert.InRange(bearing, 44.5, 45.5);

        double dist = metric.WorldDistanceMeters(100, 100, 120, 90);
        Assert.InRange(dist, Math.Sqrt(2) - 1e-3, Math.Sqrt(2) + 1e-3);
    }

    [Fact]
    public void PoseEstimator2D_CameraLock_IgnoresMouseJitterAndInfersYawOnlyOnPureForward()
    {
        var metric = new MetricField(0.05, 0.05);
        var cal = new MotionCalibrationProfile
        {
            WalkSpeedMps = 3.0,
            SprintBurstSpeedMps = 4.5,
            SprintCruiseSpeedMps = 3.6,
            SprintBurstSec = 0.85,
            DegPerPx = 0.2
        };
        var est = new PoseEstimator2D(metric, cal);
        est.InitializePose(500, 500, 0.0, yawKnown: false, source: "test");

        // Walk straight forward 1.0s (3.0m) without turning
        est.PredictMotion(forwardAxis: 1.0, rightAxis: 0.0, isSprinting: false, isSlowWalking: false, dtSec: 1.0);
        // Anchor shows player actually moved East (+60 px = +3.0m) -> infers 90 deg
        est.ApplyMapAnchor(new PlayerArrowDetection(560, 500, 0, YawKnown: false, 0.7, PlayerDetectionKind.SmallOrangeDot));

        var snap = est.GetSnapshot();
        Assert.NotNull(snap);
        Assert.True(snap!.YawKnown);
        Assert.InRange(snap.YawDeg, 89.0, 91.0);

        // Lock camera and inject mouse jitter -> yaw must remain unchanged
        est.CameraLocked = true;
        est.PredictCameraTurn(250.0);
        Assert.InRange(est.GetSnapshot()!.YawDeg, 89.0, 91.0);

        // Unlock camera and turn +100px * 0.2 deg/px = +20 deg -> 110 deg
        est.CameraLocked = false;
        est.PredictCameraTurn(100.0);
        Assert.InRange(est.GetSnapshot()!.YawDeg, 109.0, 111.0);
    }

    [Fact]
    public void PoseEstimator2D_StrafeDoesNotPolluteInferredHeading()
    {
        var metric = new MetricField(0.05, 0.05);
        var est = new PoseEstimator2D(metric);
        est.InitializePose(400, 400, 0.0, yawKnown: true, source: "test");

        // Strafe right (not pure forward)
        est.PredictMotion(forwardAxis: 0.0, rightAxis: 1.0, isSprinting: false, isSlowWalking: false, dtSec: 1.0);
        est.ApplyMapAnchor(new PlayerArrowDetection(460, 400, 0.0, YawKnown: false, 0.7, PlayerDetectionKind.SmallOrangeDot));

        // Heading must still be 0 deg (not overwritten to 90 deg by strafe displacement)
        Assert.InRange(est.GetSnapshot()!.YawDeg, 0.0, 0.5);
    }

    [Fact]
    public void WeightedAStar_PreservesOneStepCliffJump_AndBlocksSteepCliff()
    {
        int rows = 12, cols = 12;
        var kinds = new TerrainCellKind[rows, cols];
        var elev = new int[rows, cols];

        // Put a vertical 1-step cliff at col 6, and a steep 2-step cliff in top half (rows 0..5)
        for (int r = 0; r < rows; r++)
        {
            for (int c = 6; c < cols; c++)
            {
                elev[r, c] = r < 6 ? 2 : 1;
                if (c == 6 && r < 6)
                    kinds[r, c] = TerrainCellKind.CliffSteep;
            }
        }

        var grid = new WeightedNavigationGrid(kinds, elev, cellSizePx: 20, applySoftHazardBuffer: false);

        // With jumping allowed: should route through the 1-step cliff in bottom half and preserve jump waypoint
        var path = WeightedAStarPlanner.PlanCells(grid, new GridCell(2, 2), new GridCell(9, 9), allowJump: true);
        Assert.True(path.Reachable);
        Assert.True(path.JumpCount >= 1);

        // With jumping disallowed: elevation 0 cannot reach elevation 1
        var blocked = WeightedAStarPlanner.PlanCells(grid, new GridCell(2, 2), new GridCell(9, 9), allowJump: false);
        Assert.False(blocked.Reachable);
    }

    [Fact]
    public void WeightedNavigationGrid_ShallowWaterStartRecovery_FindsDryShore()
    {
        int rows = 10, cols = 10;
        var kinds = new TerrainCellKind[rows, cols];
        var elev = new int[rows, cols];
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < cols; c++)
                kinds[r, c] = TerrainCellKind.ShallowWater;

        var grid = new WeightedNavigationGrid(kinds, elev, cellSizePx: 20);
        var recovered = grid.FindNearestWalkableCell(new GridCell(1, 5), maxRadius: 14, preferFlat: true);
        Assert.NotNull(recovered);
        Assert.Equal(4, recovered!.Value.Row);
    }

    [Fact]
    public void TspRoutePlanner_PartitionsZonesAndSkipsExcludedPois()
    {
        int rows = 20, cols = 20;
        var kinds = new TerrainCellKind[rows, cols];
        var elev = new int[rows, cols];
        var grid = new WeightedNavigationGrid(kinds, elev, cellSizePx: 20, applySoftHazardBuffer: false);

        var pois = new List<IslandPoi>
        {
            new("t1", "tree", 100, 100, 100, 100, IsFruitTree: true),
            new("t2", "tree", 320, 320, 320, 320),
            new("t3", "tree", 140, 120, 140, 120),
            new("t4", "tree", 200, 200, 200, 200, Excluded: true)
        };

        var route = TspRoutePlanner.PlanRoute(grid, new Point2D(90, 90), pois);
        Assert.Equal(3, route.Segments.Count);
        Assert.Empty(route.UnreachableIds);
        Assert.DoesNotContain(route.Segments, s => s.TargetId == "t4");
        // Should visit close pair (t1, t3) before going to far t2
        Assert.Equal("t2", route.Segments[^1].TargetId);
    }

    [Fact]
    public void PlayerMapLocator_Extracts3DofYawFromSyntheticOrangeTriangle()
    {
        using var img = new Mat(360, 640, MatType.CV_8UC3, new Scalar(70, 130, 80));
        // Draw a sharp isosceles orange triangle pointing East (+X, 90 deg)
        var pts = new[]
        {
            new Point(340, 180), // sharp tip (East)
            new Point(312, 169), // rear-left
            new Point(312, 191)  // rear-right
        };
        // Bright orange in BGR: (10, 135, 250) -> HSV ~ (16, 245, 250)
        Cv2.FillConvexPoly(img, pts, new Scalar(10, 135, 250));

        var det = PlayerMapLocator.DetectBestPlayerPose(img, applyUiMask: false);
        Assert.NotNull(det);
        Assert.Equal(PlayerDetectionKind.OrangeTriangle, det!.Kind);
        Assert.True(det.YawKnown);
        Assert.InRange(det.YawDeg, 82.0, 98.0);
    }

    [Fact]
    public void MotionCalibration_FindsFlatCorridorAndSolvesMultiSpeed()
    {
        int rows = 30, cols = 30;
        var kinds = new TerrainCellKind[rows, cols];
        var elev = new int[rows, cols];
        var grid = new WeightedNavigationGrid(kinds, elev, cellSizePx: 20, metersPerCell: 0.6, applySoftHazardBuffer: false);

        var corridor = MotionCalibrationService.FindOpenCalibrationCorridor(grid, new GridCell(15, 15), minLengthCells: 10);
        Assert.NotNull(corridor);
        Assert.True(corridor!.LengthCells >= 10);

        var solved = MotionCalibrationService.SolveFromMeasurements(
            new MetricField(0.03, 0.03),
            walkDistM: 6.4, walkSec: 2.0,
            sprintShortDistM: 3.9, sprintShortSec: 0.85,
            sprintLongDistM: 8.3, sprintLongSec: 2.0,
            slowDistM: 3.5, slowSec: 2.0,
            turnDeltaDeg: 90.0, turnMouseDxPx: 600.0);

        Assert.InRange(solved.WalkSpeedMps, 3.15, 3.25);
        Assert.InRange(solved.SlowWalkSpeedMps, 1.70, 1.80);
        Assert.InRange(solved.SprintBurstSpeedMps, 4.50, 4.65);
        Assert.InRange(solved.SprintCruiseSpeedMps, 3.75, 3.90);
        Assert.InRange(solved.DegPerPx, 0.145, 0.155);
    }

    [Fact]
    public void StallOdometry_DetectsHardStallOnStaticTexturedFrame_AndGuardsLowTexture()
    {
        using var odometry = new StallOdometry(stallMotionThresholdPx: 3.0, hardStallTicksRequired: 2);

        // Textured static frame -> repeated ticks trigger hard stall
        using var textured = new Mat(360, 640, MatType.CV_8UC3, Scalar.All(80));
        var rng = new Random(42);
        for (int i = 0; i < 120; i++)
            Cv2.Circle(textured, new Point(rng.Next(640), rng.Next(360)), 8, new Scalar(rng.Next(255), rng.Next(255), rng.Next(255)), -1);

        Assert.False(odometry.Update(textured, expectingMovement: true));
        Assert.False(odometry.Update(textured, expectingMovement: true));
        Assert.True(odometry.Update(textured, expectingMovement: true));
        Assert.True(odometry.IsHardStalled);

        // Blank low-texture frame must not trigger false stall
        odometry.Reset();
        using var blank = new Mat(360, 640, MatType.CV_8UC3, Scalar.All(128));
        Assert.False(odometry.Update(blank, expectingMovement: true));
        Assert.False(odometry.Update(blank, expectingMovement: true));
        Assert.False(odometry.Update(blank, expectingMovement: true));
        Assert.False(odometry.IsHardStalled);
    }

    [Fact]
    public void GameCacheTerrainFuser_RenderTerrainGridMap_RendersBoundedWorldGridWithNavTint()
    {
        const int rows = 144, cols = 208;
        var heights = new float[rows, cols];
        var flags = new ushort[rows, cols];
        var cov = new float[rows, cols];
        var openArea = new bool[rows, cols];
        var beach = new bool[rows, cols];

        for (int r = 40; r < 100; r++)
        {
            for (int c = 50; c < 150; c++)
            {
                openArea[r, c] = true;
                cov[r, c] = r < 70 ? 0.85f : 0.0f;
            }
        }
        beach[100, 100] = true;

        var nav = new BetterPetitPlanet.GameTask.MapScanner.Reconstruct.NavGrid(heights, flags, cov);
        var layers = new Dictionary<string, bool[,]>
        {
            ["OpenArea"] = openArea,
            ["Beach"] = beach
        };

        var (img, effectiveCellPx) = BetterPetitPlanet.GameTask.MapScanner.Reconstruct.GameCacheTerrainFuser
            .RenderTerrainGridMap(nav, layers, cellPx: 32, maxEdgePx: 4096);
        using (img)
        {
            Assert.True(img.Width <= 4096 && img.Height <= 4096);
            Assert.Equal(cols * effectiveCellPx, img.Width);
            Assert.Equal(rows * effectiveCellPx, img.Height);

            // Walkable OpenArea cell (nav.Coverage > 0) should be brighter than non-walkable OpenArea cell.
            var walkablePx = img.At<Vec3b>(50 * effectiveCellPx + 2, 80 * effectiveCellPx + 2);
            var nonWalkablePx = img.At<Vec3b>(85 * effectiveCellPx + 2, 80 * effectiveCellPx + 2);
            Assert.True(walkablePx.Item1 > nonWalkablePx.Item1);
        }
    }

    [Fact]
    public void MapChunkGridDetector_ComputeBoundedCellPx_CapsOutputAt4096Px()
    {
        var xLines = new double[14]; // 13 chunks = 208 cells
        var yLines = new double[10]; // 9 chunks = 144 cells
        for (int i = 0; i < xLines.Length; i++) xLines[i] = i * 200.0;
        for (int i = 0; i < yLines.Length; i++) yLines[i] = i * 200.0;

        var grid = new BetterPetitPlanet.GameTask.MapScanner.ChunkGrid(xLines, yLines, 200.0, 200.0, 16);
        int bounded = BetterPetitPlanet.GameTask.MapScanner.MapChunkGridDetector.ComputeBoundedCellPx(grid, requestedCellPx: 32);

        Assert.True(grid.CellsX * bounded <= BetterPetitPlanet.GameTask.MapScanner.MapChunkGridDetector.MaxRectifiedEdgePx);
        Assert.True(grid.CellsY * bounded <= BetterPetitPlanet.GameTask.MapScanner.MapChunkGridDetector.MaxRectifiedEdgePx);
        Assert.Equal(19, bounded);
    }
}
