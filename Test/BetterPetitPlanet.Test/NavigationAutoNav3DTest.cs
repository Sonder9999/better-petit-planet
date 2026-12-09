using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation;
using OpenCvSharp;

namespace BetterPetitPlanet.Test;

public sealed class NavigationAutoNav3DTest
{
    [Fact]
    public void CyanBeacon_DetectsConcentricBullseye_WithHighLocalContrast()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(40, 55, 45));
        var center = new Point(780, 260);
        // Dark outer halo + bright cyan ring + bright white core -> high local std (>= 32)
        Cv2.Circle(frame, center, 24, new Scalar(15, 20, 15), -1);
        Cv2.Circle(frame, center, 16, new Scalar(245, 235, 20), -1); // BGR cyan (H ~ 92)
        Cv2.Circle(frame, center, 6, new Scalar(255, 255, 255), -1);

        var result = NavigationVisionHelper.DetectCyanBeacon(frame);

        Assert.True(result.Found);
        Assert.InRange(result.CenterX, 772, 788);
        Assert.InRange(result.CenterY, 252, 268);
        Assert.True(result.LocalStdDev >= NavigationVisionHelper.BeaconMinLocalStdDev);
        Assert.False(result.IsBehindCamera);
    }

    [Fact]
    public void CyanBeacon_RejectsUniformBlueSky_BelowStdDevFloor()
    {
        // Uniform cyan-blue sky patch (HSV H~95, S~170, V~235) with near-zero local contrast (std < 32).
        using var frame = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(235, 210, 80));
        // Even a slightly brighter uniform sky blob must be rejected by std >= 32 floor.
        Cv2.Circle(frame, new Point(640, 200), 18, new Scalar(240, 215, 85), -1);

        var result = NavigationVisionHelper.DetectCyanBeacon(frame);

        Assert.False(result.Found);
    }

    [Fact]
    public void CyanBeacon_FlagsBehindCamera_WhenPinnedNearBottomEdge()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(30, 40, 35));
        var bottomCenter = new Point(640, 620); // 620 / 720 = 0.861 >= 0.80
        Cv2.Circle(frame, bottomCenter, 22, new Scalar(10, 15, 10), -1);
        Cv2.Circle(frame, bottomCenter, 15, new Scalar(250, 235, 15), -1);
        Cv2.Circle(frame, bottomCenter, 5, new Scalar(255, 255, 255), -1);

        var result = NavigationVisionHelper.DetectCyanBeacon(frame);

        Assert.True(result.Found);
        Assert.True(result.IsBehindCamera);
    }

    [Fact]
    public void RoiScaling_Scales1280x720BaselineProportionally_For16x9And16x10()
    {
        var rect1080 = NavigationVisionHelper.ScaleRoi(1920, 1080, 1080, 540, 160, 140);
        Assert.Equal(1620, rect1080.X);
        Assert.Equal(810, rect1080.Y);
        Assert.Equal(240, rect1080.Width);
        Assert.Equal(210, rect1080.Height);

        var rect16x10 = NavigationVisionHelper.ScaleRoi(1920, 1200, 640, 360, 320, 180);
        Assert.Equal(960, rect16x10.X);
        Assert.Equal(600, rect16x10.Y);
        Assert.Equal(480, rect16x10.Width);
        Assert.Equal(300, rect16x10.Height);
    }

    [Fact]
    public void ProportionalSteering_EnforcesDeadzoneClamp_AndTriggersUTurnWhenBehind()
    {
        var opt = new BeaconSteeringOptions();

        // Inside deadzone -> zero turn, move forward
        var centered = new BeaconDetectionResult(true, 650, 275, 0.508, 0.382, 400, 55, 0.9, false);
        var cmdCentered = BeaconSteeringController.ComputeSteering(centered, opt);
        Assert.Equal(0, cmdCentered.MouseDx);
        Assert.Equal(0, cmdCentered.MouseDy);
        Assert.False(cmdCentered.IsUTurn);
        Assert.True(cmdCentered.ShouldMoveForward);

        // Far right -> clamped to +MaxYawStepPx
        var farRight = new BeaconDetectionResult(true, 1220, 275, 0.95, 0.38, 400, 55, 0.9, false);
        var cmdFarRight = BeaconSteeringController.ComputeSteering(farRight, opt);
        Assert.Equal(opt.MaxYawStepPx, cmdFarRight.MouseDx);
        Assert.False(cmdFarRight.IsUTurn);
        Assert.False(cmdFarRight.ShouldMoveForward);

        // Behind camera -> U-turn and stop forward run
        var behind = new BeaconDetectionResult(true, 700, 630, 0.55, 0.875, 400, 55, 0.9, true);
        var cmdBehind = BeaconSteeringController.ComputeSteering(behind, opt);
        Assert.True(cmdBehind.IsUTurn);
        Assert.False(cmdBehind.ShouldMoveForward);
        Assert.Equal(opt.UTurnMouseDxPx, cmdBehind.MouseDx);
    }

    [Fact]
    public void ObstacleAvoidance_TriggersAfterStallThreshold_AndSteersAwayFromSea()
    {
        var sm = new ObstacleAvoidanceStateMachine(stallMadThreshold: 2.8, stallTriggerSec: 1.2, maxAttempts: 3);

        // Accumulate 1.0s of low MAD -> not triggered yet
        Assert.Null(sm.Update(frameMad: 0.9, isExpectingForward: true, dtSec: 0.5, seaOnLeft: true, seaOnRight: false));
        Assert.Null(sm.Update(frameMad: 1.1, isExpectingForward: true, dtSec: 0.5, seaOnLeft: true, seaOnRight: false));

        // Cross 1.2s threshold with sea on left -> must strafe right ("D") and try jump
        var action = sm.Update(frameMad: 0.8, isExpectingForward: true, dtSec: 0.3, seaOnLeft: true, seaOnRight: false);
        Assert.NotNull(action);
        Assert.Equal(ObstacleAvoidanceState.AvoidanceTriggered, action!.State);
        Assert.Equal("D", action.StrafeKey);
        Assert.True(action.TryJump);
        Assert.True(action.BackupMs > 0);
    }

    [Fact]
    public void ObstacleAvoidance_FailsSafelyAfterMaxAttempts_AndResetsAfterHealthyCruise()
    {
        var sm = new ObstacleAvoidanceStateMachine(stallMadThreshold: 2.5, stallTriggerSec: 1.0, maxAttempts: 2, cruiseRecoveryResetSec: 1.5);

        var a1 = sm.Update(0.5, true, 1.1);
        Assert.Equal(ObstacleAvoidanceState.AvoidanceTriggered, a1!.State);
        Assert.Equal(1, sm.ConsecutiveAttempts);

        // Healthy cruising for >= 1.5s resets consecutive attempts back to 0
        Assert.Null(sm.Update(8.0, true, 0.8));
        Assert.Null(sm.Update(8.5, true, 0.8));
        Assert.Equal(0, sm.ConsecutiveAttempts);

        // Now trigger 3 consecutive stalls (> maxAttempts = 2) -> Failed
        Assert.Equal(ObstacleAvoidanceState.AvoidanceTriggered, sm.Update(0.4, true, 1.1)!.State);
        Assert.Equal(ObstacleAvoidanceState.AvoidanceTriggered, sm.Update(0.4, true, 1.1)!.State);
        var failed = sm.Update(0.4, true, 1.1);
        Assert.NotNull(failed);
        Assert.Equal(ObstacleAvoidanceState.Failed, failed!.State);
        Assert.Equal(ObstacleAvoidanceState.Failed, sm.State);
    }

    [Fact]
    public void OuterCoastBearing_ExcludesInlandLake_AndTargetsBorderConnectedOcean()
    {
        // Land background (greenish)
        using var map = new Mat(400, 600, MatType.CV_8UC3, new Scalar(65, 135, 75));
        var oceanBgr = new Scalar(210, 145, 35); // HSV H~105, S~210, V~210

        // Outer sea strip strictly touching the East border (x = 520..599)
        Cv2.Rectangle(map, new Rect(520, 0, 80, 400), oceanBgr, -1);

        // Large inland lake right next to player on the West side (NOT touching any border!)
        Cv2.Circle(map, new Point(220, 200), 45, oceanBgr, -1);

        // Player at (300, 200): inland lake is only 35px to the West, outer ocean is 220px to the East.
        var coast = MapReturnToCoastService.FindNearestOuterCoastBearing(map, new Point2D(300, 200), applyUiMask: false);

        Assert.True(coast.Found);
        Assert.True(coast.FilteredInlandPixelCount > 4000);
        Assert.InRange(coast.CoastPointPx.X, 518, 524);
        Assert.InRange(coast.DistancePx, 215, 226);
        Assert.InRange(coast.BearingDeg, 86.0, 94.0); // Due East (~90 deg)
    }

    [Fact]
    public void NearshoreWater_IgnoresUpperBlueSky_AndDetectsLowerViewportOcean()
    {
        var seaOrSkyBlue = new Scalar(215, 150, 40);
        var landGreen = new Scalar(60, 130, 70);

        // Frame 1: Blue sky only in upper 45% (y < 0.48 * h), green land below -> must NOT detect nearshore water
        using var skyOnly = new Mat(720, 1280, MatType.CV_8UC3, landGreen);
        Cv2.Rectangle(skyOnly, new Rect(0, 0, 1280, 320), seaOrSkyBlue, -1);
        Assert.False(NavigationVisionHelper.DetectNearshoreWater(skyOnly).Detected);

        // Frame 2: Blue ocean in lower nearshore band (y >= 0.48 * h) -> must detect nearshore water
        using var withCoast = new Mat(720, 1280, MatType.CV_8UC3, landGreen);
        Cv2.Rectangle(withCoast, new Rect(0, 380, 1280, 260), seaOrSkyBlue, -1);
        var res = NavigationVisionHelper.DetectNearshoreWater(withCoast);
        Assert.True(res.Detected);
        Assert.True(res.WaterRatio >= 0.14);
    }

    [Fact]
    public void MapSpiralPlanner_FollowsSouthWestNorthEast_AndPrunesEdgeHitDirection()
    {
        var planner = new MapSpiralPlanner(maxSteps: 16, edgeHitMadThreshold: 1.5);

        Assert.True(planner.TryGetNextDirection(out var d1));
        Assert.Equal(MapPanDirection.South, d1);
        // Simulate hitting the southern map border (MAD = 0.4 < 1.5)
        planner.ReportStepMad(d1, 0.4);

        Assert.True(planner.TryGetNextDirection(out var d2));
        Assert.Equal(MapPanDirection.West, d2);
        planner.ReportStepMad(d2, 12.0);

        Assert.True(planner.TryGetNextDirection(out var d3));
        Assert.Equal(MapPanDirection.North, d3);
        planner.ReportStepMad(d3, 12.0);

        // Collect all remaining steps: South must never appear again, total steps <= 16
        var seen = new List<MapPanDirection> { d1, d2, d3 };
        while (planner.TryGetNextDirection(out var next))
        {
            Assert.NotEqual(MapPanDirection.South, next);
            planner.ReportStepMad(next, 10.0);
            seen.Add(next);
        }

        Assert.Equal(16, seen.Count);
        Assert.Contains(MapPanDirection.East, seen);
    }

    [Fact]
    public async Task BeaconNavigationService_ReleasesAllKeysInFinally_OnFocusLoss()
    {
        var fakeRuntime = new FakeNavRuntimeAdapter();
        var service = new BeaconNavigationService(fakeRuntime);
        var opt = new BeaconNavigationOptions
        {
            LoopIntervalMs = 15,
            MaxDurationSec = 10,
            EnableAutoSprint = true
        };

        var result = await service.NavigateToBeaconAsync(opt, cancellationToken: CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("焦点", result.Reason);
        Assert.Contains("W", fakeRuntime.PressedKeys);
        Assert.True(fakeRuntime.ReleaseAllCount >= 1);
        Assert.Empty(fakeRuntime.CurrentlyHeldKeys);
    }

    private sealed class FakeNavRuntimeAdapter : INavigationRuntimeAdapter
    {
        private int _frameCalls;
        public HashSet<string> PressedKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> CurrentlyHeldKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ReleaseAllCount { get; private set; }

        public bool IsForeground() => _frameCalls < 2;
        public bool EnsureForeground(int timeoutMs) => true;
        public bool IsEmergencyStopPressed() => false;

        public Mat? CaptureClientFrame(out ClientWindowRect clientRect)
        {
            _frameCalls++;
            clientRect = new ClientWindowRect(0, 0, 1280, 720);
            var frame = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(35, 50, 40));
            // Centered cyan beacon + golden sprint glow in bottom-right
            var c = new Point(640, 270);
            Cv2.Circle(frame, c, 22, new Scalar(10, 15, 10), -1);
            Cv2.Circle(frame, c, 15, new Scalar(245, 235, 20), -1);
            Cv2.Circle(frame, c, 5, new Scalar(255, 255, 255), -1);
            Cv2.Rectangle(frame, new Rect(1110, 580, 90, 80), new Scalar(20, 210, 255), -1);
            return frame;
        }

        public bool TryKeyDown(string keyName)
        {
            PressedKeys.Add(keyName);
            CurrentlyHeldKeys.Add(keyName);
            return true;
        }

        public void KeyUpSafe(string keyName) => CurrentlyHeldKeys.Remove(keyName);
        public bool TryTapKey(string keyName, int holdMs = 45) => true;
        public void MoveMouseRelative(int dx, int dy) { }
        public void ClickNormalized(ClientWindowRect clientRect, double normX, double normY, int holdMs = 40) { }
        public void DragNormalized(ClientWindowRect clientRect, double startNormX, double startNormY, double endNormX, double endNormY, int durationMs = 260) { }

        public void ReleaseAllMovementKeys()
        {
            ReleaseAllCount++;
            CurrentlyHeldKeys.Clear();
        }
    }
}
