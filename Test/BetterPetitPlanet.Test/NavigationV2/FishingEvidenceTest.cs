using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Planning;
using OpenCvSharp;

namespace BetterPetitPlanet.Test.NavigationV2;

public class FishingEvidenceTest
{
    [Fact]
    public void LegacyDefaultsAndConfigurableTourDistances()
    {
        var fishing = new FishingConfig();
        Assert.Equal(PatrolPlanner.Legacy, fishing.PatrolPlanner);
        Assert.Equal(2, fishing.CoastSimplifyCells);
        Assert.Equal(10, fishing.CoastScanStrideCells);
        Assert.False(fishing.ShouldSerializeCoastSimplifyCells());
        Assert.False(fishing.ShouldSerializeCoastScanStrideCells());
        fishing.CoastSimplifyCells = 1.2;
        fishing.CoastScanStrideCells = 4;
        Assert.True(fishing.ShouldSerializeCoastSimplifyCells());
        Assert.True(fishing.ShouldSerializeCoastScanStrideCells());
        Assert.Equal(25, new AnchorPolicy(true).ThresholdMeters);
        var config = new NavigationConfig();
        var planner = new FishingTourPlanner(new(), new(), new RoutePreRehearsalPlanner(), navigation: config);
        Assert.Equal(45, planner.AnchorDistance(false));
        Assert.Equal(80, planner.AnchorDistance(true));
        config.AnchorDistanceCoastM = 60;
        var anchor = new AnchorPolicy(true, planner.AnchorDistance(true), anchored: true);
        Assert.Null(anchor.Evaluate(59, true));
        Assert.Equal(FixReason.LongDistance, anchor.Evaluate(1, true)?.Reason);
    }

    [Fact]
    public void RehearsalCarriesFallbackDistanceAcrossShortLegs()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(10, 10), Fixture.Rectangle(10, 10), []);
        var planner = new RoutePreRehearsalPlanner();
        var policy = Fixture.Policy() with { AnchorDistanceM = 2 };
        var start = Fixture.Frame(Fixture.Start, 90);
        var first = planner.Rehearse(grid, Fixture.Empty(grid), new(start, [new(new(3, 4, 0), .1, false, null)],
            policy, new MotionProfile().Id));
        Assert.Equal(1.2, first.DistanceSinceFixM, 6);
        var second = planner.Rehearse(grid, Fixture.Empty(grid), new(start with { State = first.Segments[^1].ExpectedEnd },
            [new(new(5, 4, 0), .1, false, null)], policy, new MotionProfile().Id)
            { DistanceSinceFixM = first.DistanceSinceFixM });
        Assert.Equal(FixReason.LongDistance, second.Anchors[^1].Reason);
        Assert.Equal(0, second.DistanceSinceFixM);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(135)]
    public void WaterlineProjectsOnlyNormalAndDoesNotMoveTwin(double normal)
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(10, 10), Fixture.Rectangle(10, 10), []);
        var initial = Fixture.Frame(Fixture.Start);
        var state = initial.State with { EstimatedDriftCells = 4 };
        var twin = new NavigationDigitalTwin(grid, new(), initial with { State = state });
        TwinState Align(double yaw) => twin.Apply(new MotionEvent(twin.Current.Seq + 1, 0,
            MotionEventKind.Waterline, KeyMask.None, 0, 0, 0, true) { ShoreNormalDeg = yaw }).State;
        double tangent = state.DriftAlong(normal + 90);
        Assert.True(tangent > 0);
        var aligned = Align(normal);
        Assert.Equal(state.Col, aligned.Col);
        Assert.Equal(state.Row, aligned.Row);
        Assert.Equal(0, aligned.DriftAlong(normal), 9);
        Assert.Equal(tangent, aligned.DriftAlong(normal + 90), 9);
        Assert.Equal(tangent, Align(normal).EstimatedDriftCells, 9);
        Assert.Equal(0, Align(normal + 90).EstimatedDriftCells, 9);
    }

    [Fact]
    public void WaterEvidenceUsesExpectedSideAndIgnoresInvalidFrames()
    {
        using var image = new Mat(200, 200, MatType.CV_8UC3, new Scalar(40, 120, 90));
        using var empty = new Mat();
        var config = new FishingConfig { SideCastAllowed = true };
        Assert.False(LiveFishingStopRunner.MissingWater(empty, 90, 0, config));
        Assert.True(LiveFishingStopRunner.MissingWater(image, 90, 0, config));
        Cv2.Rectangle(image, new Rect(120, 76, 40, 48), new Scalar(200, 160, 30), -1);
        Assert.False(LiveFishingStopRunner.MissingWater(image, 90, 0, config));
        Assert.True(LiveFishingStopRunner.MissingWater(image, 270, 0, config));
        Assert.False(LiveFishingStopRunner.MissingWater(image, 180, 0, config));
    }

    private sealed class Locator(CellId target, ViewReplay input) : IPositionFixProvider
    {
        public Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct)
        {
            Assert.Equal(FixReason.Recovery, reason);
            return Task.FromResult(new PositionFix(grid.Metadata.Key, new(target.Col, target.Row), target.Layer,
                target.Layer * .6, null, 0, 1, input.Now, "landing"));
        }
    }

    private sealed class Rescue : IUnstuckService
    {
        internal RescueIntent? Intent;
        public Task<RescueResult> UnstuckAsync(RescueIntent intent, CancellationToken ct)
        {
            Intent = intent;
            return Task.FromResult(new RescueResult(RescueText.Nearby, true, true, true, null, null, "test"));
        }
    }

    [Fact]
    public async Task StairAnchorsOnceInCurrentViewAndOnlyRescueResetsNorth()
    {
        CellId low = new(1, 1, 0), high = new(1, 0, 1);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(3, 3), [Fixture.Cell(low), Fixture.Cell(high)],
            [new(low, high, EdgeKind.Stair, "stair"), new(high, low, EdgeKind.Stair, "return")]);
        var profile = new MotionProfile();
        await using var input = new ViewReplay();
        var twin = new NavigationDigitalTwin(grid, profile, Fixture.Frame(low));
        var camera = new ReversibleCamera(input, twin, TimeSpan.Zero, () => input.Now, input.Delay);
        await camera.TurnContinuousAsync(90, default);
        int moves = input.Dx.Count;
        var ground = new GroundMotion(input, twin, clockMs: () => input.Now, delayAsync: input.Delay);
        var rescue = new Rescue();
        var executor = new RouteExecutor(grid, new RoutePreRehearsalPlanner(), new SessionObstacleOverlay(grid),
            twin, ground, camera, new(true, 45, true), localizer: new Locator(high, input), unstuck: rescue,
            clockMs: () => input.Now) { ReplanDriftCells = 3 };
        var policy = Fixture.Policy() with { KeepViewOnStep = true, AllowMapFixInView = true, AnchorDistanceM = 45 };
        var result = await executor.ExecuteAsync(new(twin.Current, [new(high, .1, false, null)], policy, profile.Id), null, default);
        Assert.True(result.Succeeded, result.FailureCode);
        Assert.Equal(1, executor.MapOpens);
        Assert.Equal(1, twin.Current.State.Layer);
        Assert.InRange(twin.Current.State.CameraYawDeg, 89, 91);
        Assert.True(await executor.LocateForTourAsync(default));
        Assert.Equal(moves, input.Dx.Count);
        Assert.InRange(twin.Current.State.CameraYawDeg, 89, 91);
        Assert.True(await executor.UnstuckForTourAsync(default));
        Assert.Equal(RescueIntent.NorthOnly, rescue.Intent);
        Assert.Equal(0, twin.Current.State.CameraYawDeg);
        Assert.Equal(3, executor.MapOpens);
    }
}
