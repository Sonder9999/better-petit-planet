using System;
using System.Collections.Generic;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.GameTask.Navigation;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class DeadReckoningKinematicsTest
{
    [Fact]
    public void BoundarySlideDoesNotSupplyAFreeTravelBearing()
    {
        Assert.True(CoastalPatrolExecutor.IsBoundarySlide(8, 5, -2, 10));
        Assert.True(CoastalPatrolExecutor.IsBoundarySlide(8, 7, 4.5, 6));
        Assert.False(CoastalPatrolExecutor.IsBoundarySlide(8, 7, 6.8, 2));
        Assert.False(CoastalPatrolExecutor.IsBoundarySlide(1, 1, 0, 1));
        Assert.Equal(new GridCell(12, 8), CoastalPatrolExecutor.ContactPatch(new(10, 8), 90));
    }

    [Fact]
    public void RetreatMovesIntoClearanceUsingActualCameraOctants()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(24, 24);
        var hard = new bool[24, 24];
        for (int col = 0; col < 24; col++) hard[11, col] = true;
        var perception = new RichCachePerception(new bool[24,24], hard, new bool[24,24], new bool[24,24], new bool[24,24], new float[24,24]);
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: perception), []) { Perception = perception };
        Assert.Equal(0d, CoastalPatrolExecutor.ChooseSafeRetreatYaw(map, new(10, 10), 90, 0));
        var yaw = CoastalPatrolExecutor.ChooseSafeRetreatYaw(map, new(10, 10), 90, 17);
        Assert.NotNull(yaw);
        Assert.Equal(0, (yaw.Value - 17) % 45, 5);
        for (int r = 9; r <= 11; r++)
            for (int c = 9; c <= 11; c++) hard[r,c] = r != 10 || c != 10;
        Assert.Null(CoastalPatrolExecutor.ChooseSafeRetreatYaw(map, new(10, 10), 90, 0));
    }

    [Theory]
    [InlineData(5.0, LabMoveMode.Walk, 1800, 1920)]
    [InlineData(15.0, LabMoveMode.Walk, 5200, 5320)]
    [InlineData(25.73, LabMoveMode.Walk, 8840, 8960)]
    [InlineData(31.92, LabMoveMode.Walk, 10940, 11060)]
    [InlineData(16.6, LabMoveMode.Sprint, 3880, 4000)]
    public void CalibratedHoldDurationsMatchRound10BLiveSweeps(double meters, LabMoveMode mode, int minMs, int maxMs)
    {
        int holdMs = DeadReckoningKinematics.ComputeHoldMs(meters, mode);
        Assert.InRange(holdMs, minMs, maxMs);
    }

    [Fact]
    public void ShortWalkDeadTimeTapersDownWithoutOvershootingOneCellSteps()
    {
        int oneCellMs = DeadReckoningKinematics.ComputeHoldMs(NavigationMath.MetersPerCell, LabMoveMode.Walk);
        int longMs = DeadReckoningKinematics.ComputeHoldMs(6.0, LabMoveMode.Walk);
        Assert.InRange(oneCellMs, 280, 320);
        Assert.InRange(longMs, 2180, 2230);
        Assert.True(DeadReckoningKinematics.ComputeTurnPenaltyMeters(90.0) > DeadReckoningKinematics.ComputeTurnPenaltyMeters(45.0));
        Assert.Equal(0.0, DeadReckoningKinematics.ComputeTurnPenaltyMeters(10.0));
    }

    [Fact]
    public void BearingTrimReducesUncertaintyGrowthAndExpandsOpenCorridorBudget()
    {
        double untrimmed = DeadReckoningKinematics.ComputeUncertaintyDeltaCells(15.0, 0.0, isBearingTrimmed: false);
        double trimmed = DeadReckoningKinematics.ComputeUncertaintyDeltaCells(15.0, 0.0, isBearingTrimmed: true);
        Assert.True(trimmed < untrimmed);

        var (openDist, openUnc) = DeadReckoningKinematics.ComputeAdaptiveReprobeBudget(3.0, isBearingTrimmed: true);
        var (tightDist, tightUnc) = DeadReckoningKinematics.ComputeAdaptiveReprobeBudget(1.0, isBearingTrimmed: true);
        Assert.True(openDist >= 28.0);
        Assert.True(tightDist <= 14.0);
        Assert.True(openUnc > tightUnc);

        using var tracker = new PoseTracker(new GameProcessDetector(new ConfigService()), null, new("test"), NullLogger.Instance);
        tracker.ApplyMapReprobe(-90, absoluteCol: 10, absoluteRow: 10, isCacheRegistered: true);
        Assert.False(tracker.Current.IsBearingTrimmed);
        tracker.ApplyMeasuredBearingCorrection(2.5);
        Assert.True(tracker.Current.IsBearingTrimmed);
        tracker.PredictAfterMove(0, 15.0, 0);
        Assert.False(tracker.ShouldReprobe(openDist, openUnc));
        tracker.PredictAfterCameraTurn(45.0);
        Assert.False(tracker.Current.IsBearingTrimmed);
    }

    [Fact]
    public void CorridorClearanceDetectsOpenBeachVersusTightColliderNeck()
    {
        const int w = 24, h = 24;
        var (model, nav, scope) = NavigationTopologyTest.Flat(w, h);
        var hard = new bool[h, w];
        var water = new bool[h, w];
        // Put a single hard collider right beside row 14 (1 cell south of row 13)
        hard[14, 12] = true;
        var perception = new RichCachePerception(water, hard, new bool[h, w], new bool[h, w], new bool[h, w], new float[h, w]);
        var topo = NavigationTopology.Build(model, nav, scope, perception: perception, enableStepJumps: false);
        var coast = CoastGeometry.Extract(model, nav, perception, scope.Grid.MetersPerCell);
        var map = new OfflineNavigationMap(topo, [])
        {
            Terrain = model,
            Nav = nav,
            Perception = perception,
            Coast = coast
        };

        double openClearance = DeadReckoningKinematics.ComputeCorridorClearanceCells(map, null, new GridCell(5, 6), new GridCell(18, 6));
        double tightClearance = DeadReckoningKinematics.ComputeCorridorClearanceCells(map, null, new GridCell(5, 13), new GridCell(18, 13));
        Assert.True(openClearance >= 3.5);
        Assert.Equal(1.0, tightClearance, 3);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [Fact]
    public async Task LiveColdStart480msForwardProbeVerifiesRegisteredMotionWhenRequested()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("BPP_LIVE_COLDSTART_PROBE"), "1", StringComparison.Ordinal))
            return;

        // testhost.exe lacks BetterPetitPlanet.exe's PerMonitorV2 manifest; set DPI awareness so 2560x1440 capture is unclipped.
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

        var detector = new GameProcessDetector(new ConfigService());
        Assert.True(detector.FindMainWindowHandle() != IntPtr.Zero, "PetitPlanet.exe must be running.");
        var owner = new InputOwner("LiveProbeTest");
        using var island = new IslandNavigationContext(NullLogger.Instance);
        Assert.True(island.EnsureLoaded(), "Read-only island cache must load.");
        Assert.True(island.HasAtlas, "Aligned square atlas must load.");

        using var ocr = new BetterPetitPlanet.GameTask.AutoPick.Ocr.DirectMlOcrEngine();
        using var tracker = new PoseTracker(detector, ocr, owner, NullLogger.Instance, island,
            new PoseTrackingOptions { AllowMapZoomClicks = false, RequireBlueLocalNameplate = false });
        var diag = NavDiagnosticSession.Create("live_coldstart_480ms_probe");

        var prevGuard = HardwareInputSimulator.ForegroundGuard;
        var prevPhysical = HardwareInputSimulator.PhysicalKeyGuard;
        HardwareInputSimulator.ForegroundGuard = () => detector.IsGameForeground();
        HardwareInputSimulator.PhysicalKeyGuard = (_, _, _) => false;
        try
        {
            IntPtr hwnd = detector.FindMainWindowHandle();
            ShowWindow(hwnd, 9);
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            keybd_event(0x12, 0, 2, UIntPtr.Zero);
            detector.ActivateGameWindow();
            await Task.Delay(300);
            Assert.True(detector.IsGameForeground(), "PetitPlanet.exe did not become foreground window.");
            // Warm up WGC capture pipeline (same as BetterPetitPlanet.exe startup).
            for (int w = 0; w < 25; w++)
            {
                using var warm = AutomationFrameHelper.CaptureClientFrame(hwnd, out _, allowScreenFallback: true);
                if (warm is not null && !warm.Empty()) break;
                await Task.Delay(120);
            }
            var first = await tracker.ReprobeViaMapAsync(null, assumeZeroBodyOffset: true, diagnostics: diag);
            Assert.True(first.RegisteredCacheCell.HasValue, $"First reprobe failed: {first.Message}");

            // If standing right on the shoreline (< 4 cells from ocean/cliff), step inland to the nearest open clearing first.
            bool HasClearance(GridCell start)
            {
                var map = island.Map!;
                var perception = map.Perception!;
                for (int y = -4; y <= 4; y++)
                for (int x = -4; x <= 4; x++)
                {
                    if (x * x + y * y > 16) continue;
                    var cell = new GridCell(start.Col + x, start.Row + y);
                    if (map.Topology.GetCell(cell) is not { } node ||
                        !(Math.Abs(node.HeightMeters - tracker.Current.ElevationM) < 0.15) ||
                        perception.InlandWater[cell.Row, cell.Col] || perception.HardColliders[cell.Row, cell.Col] ||
                        map.Coast?.DockMask.Contains(cell) == true)
                        return false;
                }
                return true;
            }

            if (!HasClearance(first.RegisteredCacheCell!.Value))
            {
                var mover = new VectorMover(detector, owner, tracker, NullLogger.Instance);
                var origin = first.RegisteredCacheCell.Value;
                var map = island.Map!;
                GridCell? clearing = null;
                double bestD = double.PositiveInfinity;
                for (int r = 5; r < map.Topology.Rows - 5; r++)
                for (int c = 5; c < map.Topology.Cols - 5; c++)
                {
                    var cand = new GridCell(c, r);
                    double d = double.Hypot(c - origin.Col, r - origin.Row);
                    if (d < bestD && d >= 4.0 && d <= 20.0 && HasClearance(cand))
                    {
                        bestD = d;
                        clearing = cand;
                    }
                }
                Assert.True(clearing.HasValue, "Could not find a nearby 4-cell clear area.");
                double yaw = NavigationMath.DeltaCellToWorldYawDeg(clearing.Value.Col - origin.Col, clearing.Value.Row - origin.Row);
                await mover.WalkAlongWorldYawAsync(yaw, bestD * NavigationMath.MetersPerCell, LabMoveMode.Walk,
                    enableLowFreqReprobe: false, verifyEndpointWithMap: false);
                first = await tracker.ReprobeViaMapAsync(null, assumeZeroBodyOffset: true, diagnostics: diag);
                Assert.NotNull(first.RegisteredCacheCell);
            }

            // Simulate arrow-occluded cold-start first fix to exercise the exact 480ms W probe branch.
            var simulatedFirst = first with { Succeeded = false, ArrowOccluded = true };
            var probe = await tracker.RunArrowFreeHeadingProbeAsync(simulatedFirst, null, diag, default);
            Assert.True(probe.Succeeded, probe.Message);
            Assert.NotNull(probe.RegisteredCacheCell);
            Assert.True(probe.HeadingSource is MapHeadingSource.OrangeArrow or MapHeadingSource.RegisteredMotion);
            Assert.True(tracker.Current.IsAnchored);
            Assert.True(double.Hypot(probe.MeasuredDeltaCol ?? 0, probe.MeasuredDeltaRow ?? 0) >= 0.8,
                $"480ms W probe should produce measurable displacement, got dCol={probe.MeasuredDeltaCol:F2}, dRow={probe.MeasuredDeltaRow:F2}.");
            Assert.Empty(HardwareInputSimulator.GetOwnedKeys());
        }
        finally
        {
            HardwareInputSimulator.ReleaseOwnedKeys(owner);
            HardwareInputSimulator.ForegroundGuard = prevGuard;
            HardwareInputSimulator.PhysicalKeyGuard = prevPhysical;
        }
    }
}
