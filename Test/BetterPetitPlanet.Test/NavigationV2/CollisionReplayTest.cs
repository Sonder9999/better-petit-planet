using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Recovery;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.NavigationV2;

public sealed class CollisionReplayTest
{
    private static Mat CreateTexturedGroundFrame(int width, int height, int shiftX, int shiftY)
    {
        // Deterministic multi-frequency cobblestone/grass ground texture across the viewport.
        var img = new Mat(height, width, MatType.CV_8UC3);
        var idx = img.GetGenericIndexer<Vec3b>();
        for (int y = 0; y < height; y++)
        {
            int sy = y - shiftY;
            for (int x = 0; x < width; x++)
            {
                int sx = x - shiftX;
                int pattern =
                    (int)(45 * Math.Sin(sx * 0.11) * Math.Cos(sy * 0.13) +
                          35 * Math.Sin((sx + sy) * 0.07) +
                          25 * Math.Cos((sx - sy * 2) * 0.05) +
                          (((sx * 73856093) ^ (sy * 19349663)) & 31));
                byte g = (byte)Math.Clamp(110 + pattern, 10, 245);
                byte r = (byte)Math.Clamp(95 + (pattern * 3) / 4, 10, 245);
                byte b = (byte)Math.Clamp(80 + pattern / 2, 10, 245);
                idx[y, x] = new Vec3b(b, g, r);
            }
        }
        return img;
    }

    [Fact]
    public void GroundFlowEstimatorAndClassifier_DistinguishFreeWallStopSlideAndLowTextureUnknown()
    {
        var estimator = new GroundFlowEstimator(new GroundFlowOptions { MinValidBlocks = 8, MetersPerNormUnit = 10.0 });
        var classifier = new CollisionClassifier(new CollisionClassifierOptions
        {
            StartupGraceSeconds = 0.30,
            MinLowFlowSamples = 4,
            MinSlideSamples = 3,
            LowForwardRatioThreshold = 0.20,
            MinSlideLateralNormPerSec = 0.012
        });

        const int W = 640, H = 360;
        const double dt = 0.10;
        const double northBearing = 0.0;

        // 1. Free forward motion (walking North => ground shifts +Y by +6 px per 0.1s).
        using var f0 = CreateTexturedGroundFrame(W, H, 0, 0);
        using var f1 = CreateTexturedGroundFrame(W, H, 0, 6);
        var freeFlow = estimator.Estimate(f0, f1, dt, northBearing, cameraYawDeg: 0);
        Assert.True(freeFlow.IsKnown);
        Assert.True(freeFlow.ValidBlocks >= 8);
        Assert.True(freeFlow.ForwardNormPerSec > 0.10, $"Expected positive forward flow, got {freeFlow.ForwardNormPerSec:F4}");
        Assert.True(Math.Abs(freeFlow.LateralNormPerSec) < 0.01);

        var freeAssess = classifier.Observe(freeFlow, elapsedMovingSeconds: 0.50);
        Assert.Equal(CollisionState.Free, freeAssess.State);
        Assert.Equal(0.0, freeAssess.CameraYawDeltaDeg);

        // 2. Flat wall head-on stop (zero forward shift, zero lateral shift for 4 consecutive samples).
        using var wallFrame = CreateTexturedGroundFrame(W, H, 0, 6);
        var wallFlow = estimator.Estimate(f1, wallFrame, dt, northBearing, cameraYawDeg: 0);
        Assert.True(wallFlow.IsKnown);
        Assert.True(Math.Abs(wallFlow.ForwardNormPerSec) < 0.005);
        Assert.True(Math.Abs(wallFlow.LateralNormPerSec) < 0.005);

        CollisionAssessment? wallAssess = null;
        for (int i = 0; i < 4; i++)
            wallAssess = classifier.Observe(wallFlow, elapsedMovingSeconds: 0.60 + i * 0.10);

        Assert.NotNull(wallAssess);
        Assert.Equal(CollisionState.WallStop, wallAssess!.State);
        Assert.Equal(0.0, wallAssess.CameraYawDeltaDeg);

        // 3. Angled shore slide (forward drops to ~0, sustained lateral shift to right => ground shifts -X by -6 px).
        classifier.Reset();
        classifier.Observe(freeFlow, elapsedMovingSeconds: 0.50); // establish cruise peak
        using var slideFrame = CreateTexturedGroundFrame(W, H, -6, 6);
        var slideFlow = estimator.Estimate(f1, slideFrame, dt, northBearing, cameraYawDeg: 0);
        Assert.True(slideFlow.IsKnown);
        Assert.True(slideFlow.LateralNormPerSec > 0.05, $"Expected positive right lateral slide, got {slideFlow.LateralNormPerSec:F4}");

        CollisionAssessment? slideAssess = null;
        for (int i = 0; i < 3; i++)
            slideAssess = classifier.Observe(slideFlow, elapsedMovingSeconds: 0.60 + i * 0.10);

        Assert.NotNull(slideAssess);
        Assert.Equal(CollisionState.Slide, slideAssess!.State);
        Assert.True(slideAssess.MeanLateralNormPerSec > 0.05);
        Assert.Equal(0.0, slideAssess.CameraYawDeltaDeg);

        // 4. Low-texture uniform frame => Unknown (must NOT classify as WallStop or Stuck).
        using var flatA = new Mat(H, W, MatType.CV_8UC3, new Scalar(120, 120, 120));
        using var flatB = new Mat(H, W, MatType.CV_8UC3, new Scalar(120, 120, 120));
        var lowTex = estimator.Estimate(flatA, flatB, dt, northBearing, cameraYawDeg: 0);
        Assert.False(lowTex.IsKnown);
        Assert.Equal("LowTexture", lowTex.Reason);

        var unknownAssess = classifier.Observe(lowTex, elapsedMovingSeconds: 1.0);
        Assert.Equal(CollisionState.Unknown, unknownAssess.State);
        Assert.Equal(0.0, unknownAssess.CameraYawDeltaDeg);
    }

    [Fact]
    public void RecoveryPolicy_EnforcesBudgetsSafeRetreatUnknownGuardAndZeroCameraYawMutation()
    {
        var grid = BuildTestGrid(supportsRescue: true);
        var overlay = new SessionObstacleOverlay(grid);
        var policy = new RecoveryPolicy();
        var profile = new MotionProfile();

        var initial = new TwinFrame(
            Seq: 0, MonoMs: 1000,
            State: new TwinState(2.0, 2.0, 0, 0.0, CameraYawDeg: 45.0, BodyYawDeg: 0.0, SpeedMps: 0, KeyMask.None, 0.1, CameraOffsetFromNorthDeg: 45.0),
            Phase: MotionPhase.Idle, PositionValid: true, BodyKnown: true, NorthTrusted: true, PitchLocked: true, OverlayVersion: 0);
        var twin = new NavigationDigitalTwin(grid, profile, initial);
        var recentDry = new List<CellId> { new(2, 3, 0), new(2, 2, 0) };
        var obstacleA = new CellId(2, 1, 0);

        // A. Unknown must NEVER write to overlay.
        long vBefore = overlay.Snapshot(1100).Version;
        var unknownAssess = new CollisionAssessment(CollisionState.Unknown, 0, 0, 0, null, 2, 0, 0, 1, "LowTexture");
        var unknownDec = policy.Decide(grid, overlay, twin.Current, unknownAssess, obstacleA, recentDry, "plan-1", 1100);
        Assert.Equal(RecoveryActionKind.RetryCaptureOrStop, unknownDec.Action);
        Assert.False(unknownDec.OverlayUpdated);
        Assert.Equal(vBefore, overlay.Snapshot(1100).Version);
        Assert.Equal(0.0, unknownDec.CameraYawDeltaDeg);

        // B. Contact A attempt 1 -> soft sweep penalty, safe dry retreat to (2,3,0), never water (1,2,0).
        var wallAssess = new CollisionAssessment(CollisionState.WallStop, 0.05, 0, 0, 0, 12, 4, 0, 0, "WallStop");
        var d1 = policy.Decide(grid, overlay, twin.Current, wallAssess, obstacleA, [new(1, 2, 0), new(2, 3, 0), new(2, 2, 0)], "plan-1", 1200);
        Assert.Equal(RecoveryActionKind.RetreatAndRehearse, d1.Action);
        Assert.Equal(new CellId(2, 3, 0), d1.RetreatCell);
        Assert.True(d1.OverlayUpdated);
        Assert.Equal(1, d1.ContactAttempts);
        Assert.Equal(1, d1.LegRecoveries);
        Assert.Contains(obstacleA, overlay.Snapshot(1200).RiskSeconds.Keys);
        Assert.DoesNotContain(obstacleA, overlay.Snapshot(1200).Blocked);

        // Apply contact event to twin and verify camera yaw is strictly untouched.
        twin.Apply(CollisionClassifier.BuildContactEvent(twin.Current.Seq + 1, 1250, wallAssess));
        Assert.Equal(45.0, twin.Current.State.CameraYawDeg, 9);
        Assert.Equal(45.0, twin.Current.State.CameraOffsetFromNorthDeg, 9);

        // C. Contact A attempt 2 -> promoted to hard block.
        var d2 = policy.Decide(grid, overlay, twin.Current, wallAssess, obstacleA, recentDry, "plan-2", 1300);
        Assert.Equal(2, d2.ContactAttempts);
        Assert.Equal(2, d2.LegRecoveries);
        Assert.Contains(obstacleA, overlay.Snapshot(1300).Blocked);

        // D. Contact A attempt 3 exceeds per-contact budget (max 2) -> escalates to Unstuck.
        var d3 = policy.Decide(grid, overlay, twin.Current, wallAssess, obstacleA, recentDry, "plan-3", 1400, rescueCooldownReady: true);
        Assert.Equal(RecoveryActionKind.Unstuck, d3.Action);
        Assert.Contains("ContactDetourBudgetExhausted", d3.Reason);

        // E. New leg: MaxRecoveriesPerLeg distinct contacts consume per-leg budget, next fails when rescue unavailable.
        var noRescueGrid = BuildTestGrid(supportsRescue: false);
        var noRescueOverlay = new SessionObstacleOverlay(noRescueGrid);
        policy.BeginNewLeg();
        CellId[] distinctContacts = [new(3, 1, 0), new(3, 2, 0), new(3, 3, 0), new(3, 4, 0), new(4, 1, 0)];
        for (int i = 0; i < distinctContacts.Length; i++)
        {
            var dec = policy.Decide(noRescueGrid, noRescueOverlay, twin.Current, wallAssess, distinctContacts[i], recentDry, $"p-{i}", 2000 + i * 100);
            Assert.NotEqual(RecoveryActionKind.Fail, dec.Action);
        }
        var d4 = policy.Decide(noRescueGrid, noRescueOverlay, twin.Current, wallAssess, new CellId(4, 2, 0), recentDry, "p-over", 2600);
        Assert.Equal(RecoveryActionKind.Fail, d4.Action);
        Assert.Contains("LegRecoveryBudgetExhausted", d4.Reason);
        Assert.Equal(45.0, twin.Current.State.CameraYawDeg, 9);
    }

    private static INavGridProvider BuildTestGrid(bool supportsRescue)
    {
        var cells = new List<NavCell>();
        for (int c = 0; c < 6; c++)
        for (int r = 0; r < 6; r++)
        {
            bool isWater = c == 1 && r == 2;
            cells.Add(new NavCell(
                new CellId(c, r, 0),
                ElevationM: 0.0,
                Tags: isWater ? Region.Water : Region.OpenArea,
                Surface: isWater ? Surface.Blocked : Surface.Clear,
                ClearanceM: isWater ? 0.0 : 0.6,
                RiskSeconds: 0.0,
                WaterBodyId: isWater ? 1 : null,
                BankLayer: null,
                WaterSurfaceM: null));
        }
        var meta = new MapMetadata(
            new MapKey("collision-fixture", "1"),
            new GridSpec(6, 6, 0.6, 0.6, 0),
            Atlas: null,
            Entrance: null,
            Landmarks: ImmutableArray<Anchor>.Empty,
            SupportsMapUi: false,
            SupportsRescue: supportsRescue);
        return GridEdgeBuilder.Build(meta, cells, []);
    }
}
