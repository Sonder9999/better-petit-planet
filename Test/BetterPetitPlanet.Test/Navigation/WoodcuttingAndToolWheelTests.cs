using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Common.Yolo;
using BetterPetitPlanet.GameTask.Navigation;
using BetterPetitPlanet.GameTask.Woodcutting;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.Navigation;

public sealed class WoodcuttingAndToolWheelTests
{
    [Fact]
    public void ToolWheelVision_MultiResolutionScaling_DetectsOpenWheelAndHighlightedSlot()
    {
        // Verify 720p-normalized HUD scaling scales cleanly across 720p, 1080p, 1440p.
        var hud720 = ToolWheelVision.ComputeHudIconRoi(1280, 720);
        var hud1080 = ToolWheelVision.ComputeHudIconRoi(1920, 1080);
        var hud1440 = ToolWheelVision.ComputeHudIconRoi(2560, 1440);
        Assert.InRange(hud1080.Width / (double)hud720.Width, 1.45, 1.55);
        Assert.InRange(hud1440.Width / (double)hud720.Width, 1.95, 2.05);

        // Render synthetic 1920x1080 9-slot wheel with slot 3 highlighted bright yellow.
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(35, 55, 40));
        var vision = new ToolWheelVision();

        for (int slot = 0; slot < ToolWheelVision.SlotCount; slot++)
        {
            var (cx, cy) = ToolWheelVision.ComputeSlotCenter(1920, 1080, slot);
            // Cream BGR ~= (220, 240, 248); Bright Yellow BGR ~= (40, 225, 248)
            var fill = slot == 3 ? new Scalar(40, 225, 248) : new Scalar(218, 240, 248);
            Cv2.Circle(frame, new Point(cx, cy), 48, fill, -1);
        }

        // Draw a distinct dark glyph in slot 3 and register the matching reference mask.
        var (s3x, s3y) = ToolWheelVision.ComputeSlotCenter(1920, 1080, 3);
        Cv2.Rectangle(frame, new Rect(s3x - 16, s3y - 20, 32, 12), new Scalar(30, 50, 75), -1);
        Cv2.Rectangle(frame, new Rect(s3x - 5, s3y - 8, 10, 30), new Scalar(30, 50, 75), -1);

        int half = Math.Max(14, (int)Math.Round(1080 * 0.036));
        using var slot3Patch = new Mat(frame, new Rect(s3x - half, s3y - half, half * 2, half * 2));
        using var refGlyph = ToolWheelVision.ExtractDarkGlyph(slot3Patch);
        vision.RegisterReferenceGlyph(GameToolKind.Axe, refGlyph);

        var state = vision.DetectWheelState(frame);
        Assert.True(state.IsWheelOpen);
        Assert.Equal(9, state.VisibleSlotCount);
        Assert.Equal(3, state.HighlightedSlotIndex);
        Assert.Equal(GameToolKind.Axe, state.Slots[3].MatchedTool);
    }

    [Fact]
    public void WoodcuttingVision_LockBadgeDualCriteria_AcceptsCompactRingAndRejectsFlatSnow()
    {
        // Compact bright gold/warm-white ring in center interaction band -> Locked.
        using var lockedFrame = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(45, 70, 50));
        Cv2.Circle(lockedFrame, new Point(640, 360), 22, new Scalar(90, 235, 250), -1);
        var locked = WoodcuttingVision.DetectShakeLockBadge(lockedFrame);
        Assert.True(locked.IsLocked);
        Assert.True(locked.CompactnessScore >= 0.52);

        // Vast bright sunlit snow filling the entire center -> Rejected by brightRatio upper bound.
        using var snowFrame = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(210, 240, 250));
        var snow = WoodcuttingVision.DetectShakeLockBadge(snowFrame);
        Assert.False(snow.IsLocked);
    }

    [Fact]
    public void WoodcuttingVision_ChopHitFeedback_DetectsImpactDelta()
    {
        using var before = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(50, 90, 55));
        using var same = before.Clone();
        var noHit = WoodcuttingVision.DetectChopHitFeedback(before, same);
        Assert.False(noHit.HitConfirmed);

        using var after = before.Clone();
        Cv2.Rectangle(after, new Rect(520, 250, 220, 180), new Scalar(180, 220, 240), -1);
        var hit = WoodcuttingVision.DetectChopHitFeedback(before, after);
        Assert.True(hit.HitConfirmed);
        Assert.True(hit.MotionEnergy >= 4.2);
    }

    [Fact]
    public void DailyWoodcuttingProgressStore_Respects0600ResetBoundary()
    {
        string tmpFile = Path.Combine(Path.GetTempPath(), $"bpp_wc_test_{Guid.NewGuid():N}.json");
        try
        {
            var store = new DailyWoodcuttingProgressStore(tmpFile);
            var beforeSix = new DateTimeOffset(2026, 12, 10, 5, 59, 0, TimeSpan.FromHours(8));
            var afterSix = new DateTimeOffset(2026, 12, 10, 6, 1, 0, TimeSpan.FromHours(8));

            Assert.Equal("2026-12-09", DailyWoodcuttingProgressStore.ComputeCycleKey(beforeSix));
            Assert.Equal("2026-12-10", DailyWoodcuttingProgressStore.ComputeCycleKey(afterSix));

            store.MarkCompleted("island_a", "tree_1", beforeSix);
            Assert.Contains("tree_1", store.GetCompletedIds("island_a", beforeSix));
            Assert.DoesNotContain("tree_1", store.GetCompletedIds("island_a", afterSix));
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task WoodcuttingStateMachine_FullRoute_ShakesChopsAutoEatsAndPicksUp()
    {
        var grid = CreateFlatGrid(20, 20, cellPx: 20);
        var metric = MetricField.FromUniformCell(20, 20);
        var pose = new PoseEstimator2D(metric, new MotionCalibrationProfile());
        pose.InitializePose(60, 60, 90.0, yawKnown: true);
        var pois = new List<IslandPoi>
        {
            new("tree_01", "tree", 160, 60, 140, 60, IsFruitTree: true)
        };

        string tmpFile = Path.Combine(Path.GetTempPath(), $"bpp_wc_sm_{Guid.NewGuid():N}.json");
        try
        {
            var store = new DailyWoodcuttingProgressStore(tmpFile);
            var fake = new FakeWoodcuttingActuator { TriggerLowStaminaOnSwing = 2 };
            var sm = new WoodcuttingStateMachine(fake);

            var options = new WoodcuttingOptions
            {
                Mode = WoodcuttingMode.ChopAndShake,
                ShakeBeforeChop = true,
                EnablePickupSweep = true,
                AutoEatEnabled = true,
                AutoEatDelayMs = 10,
                MaxChopSwingsPerTree = 3
            };

            var stats = await sm.RunRouteAsync(
                grid, pose, new MotionCalibrationProfile(), pois, options, "test_map", store);

            Assert.Equal(WoodcuttingStage.Completed, stats.Stage);
            Assert.Equal(1, stats.CompletedTreeCount);
            Assert.Equal(1, stats.ShakeCount);
            Assert.Equal(3, stats.ChopSwingCount);
            Assert.Equal(1, stats.AutoEatCount);
            Assert.Contains(GameToolKind.Hand, fake.SwitchedTools);
            Assert.Contains(GameToolKind.Axe, fake.SwitchedTools);
            Assert.Contains("Z", fake.TappedKeys);
            Assert.Contains("F", fake.TappedKeys);
            Assert.Contains("tree_01", store.GetCompletedIds("test_map"));
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task WoodcuttingStateMachine_StallRecovery_BansEdgeAndReplans()
    {
        var grid = CreateFlatGrid(36, 20, cellPx: 20);
        var metric = MetricField.FromUniformCell(20, 20);
        var pose = new PoseEstimator2D(metric, new MotionCalibrationProfile());
        pose.InitializePose(40, 200, 90.0, yawKnown: true);
        var pois = new List<IslandPoi>
        {
            new("tree_02", "tree", 660, 200, 640, 200)
        };

        string tmpFile = Path.Combine(Path.GetTempPath(), $"bpp_wc_stall_{Guid.NewGuid():N}.json");
        try
        {
            var store = new DailyWoodcuttingProgressStore(tmpFile);
            var fake = new FakeWoodcuttingActuator { ForceStaticTexturedFrames = true };
            var sm = new WoodcuttingStateMachine(fake);

            var options = new WoodcuttingOptions
            {
                Mode = WoodcuttingMode.ChopOnly,
                ShakeBeforeChop = false,
                EnablePickupSweep = false,
                MaxStuckRecoveriesPerSegment = 1
            };

            var stats = await sm.RunRouteAsync(
                grid, pose, new MotionCalibrationProfile(), pois, options, "stall_map", store);

            Assert.True(stats.StuckRecoveryCount >= 1);
            Assert.True(grid.BlockedEdgeCount >= 1);
            Assert.Contains("S", fake.HeldMoveKeys);
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    private static WeightedNavigationGrid CreateFlatGrid(int cols, int rows, int cellPx)
    {
        var kinds = new TerrainCellKind[rows, cols];
        var elev = new int[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                kinds[r, c] = TerrainCellKind.Flat;
        return new WeightedNavigationGrid(kinds, elev, cellPx, MetricField.DefaultMetersPerCell, applySoftHazardBuffer: false);
    }

    private sealed class FakeWoodcuttingActuator : IWoodcuttingActuator
    {
        public List<GameToolKind> SwitchedTools { get; } = [];
        public List<string> TappedKeys { get; } = [];
        public List<string> HeldMoveKeys { get; } = [];
        public int TriggerLowStaminaOnSwing { get; set; } = -1;
        public bool ForceStaticTexturedFrames { get; set; }

        private int _clickCount;
        private int _frameTick;

        public Mat? CaptureFrame()
        {
            _frameTick++;
            var mat = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(50, 80, 50));
            if (ForceStaticTexturedFrames)
            {
                // Rich static checkerboard texture so StallOdometry triggers hard stall.
                for (int y = 300; y < 560; y += 24)
                    for (int x = 280; x < 980; x += 24)
                        if (((x / 24) + (y / 24)) % 2 == 0)
                            Cv2.Rectangle(mat, new Rect(x, y, 20, 20), new Scalar(200, 210, 220), -1);
            }
            else if (_frameTick % 2 == 0)
            {
                // Alternate impact flash so ChopHitFeedback confirms hits.
                Cv2.Rectangle(mat, new Rect(540, 260, 180, 160), new Scalar(200, 230, 240), -1);
            }
            return mat;
        }

        public IReadOnlyList<YoloDetection> DetectTrees(Mat frameBgr) =>
        [
            new YoloDetection(
                YoloModelKind.Tree,
                0,
                "tree_mature",
                "成熟大树",
                0.92f,
                580f,
                220f,
                700f,
                500f,
                580.0 / 1280.0,
                220.0 / 720.0,
                120.0 / 1280.0,
                280.0 / 720.0,
                "#22C55E")
        ];

        public Task<bool> EnsureToolAsync(GameToolKind tool, CancellationToken ct)
        {
            SwitchedTools.Add(tool);
            return Task.FromResult(true);
        }

        public bool TurnCameraByDeg(double deltaDeg, double degPerPx) => true;

        public Task HoldMoveAsync(string keyName, int durationMs, bool sprint, bool jumpFirst, CancellationToken ct)
        {
            HeldMoveKeys.Add(keyName);
            return Task.CompletedTask;
        }

        public void TapKey(string keyName, int holdMs = 45) => TappedKeys.Add(keyName);

        public void LeftClick(int holdMs = 45) => _clickCount++;

        public Task DelayAsync(int ms, CancellationToken ct) => Task.CompletedTask;

        public WoodcuttingToastKind InspectToast(Mat frameBgr)
        {
            if (TriggerLowStaminaOnSwing > 0 && _clickCount == TriggerLowStaminaOnSwing + 1)
            {
                TriggerLowStaminaOnSwing = -1; // trigger once
                return WoodcuttingToastKind.LowStamina;
            }
            return WoodcuttingToastKind.None;
        }
    }
}
