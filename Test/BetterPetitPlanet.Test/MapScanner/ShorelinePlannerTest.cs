using System.IO;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.GameTask.Navigation;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class ShorelinePlannerTest
{
    [Fact]
    public void OutlierBankScaleNeedsIndependentConfirmation()
    {
        Assert.False(CameraServo.AcceptBankScale(15, 7.09, null));
        Assert.False(CameraServo.AcceptBankScale(15, 7.09, 17));
        Assert.True(CameraServo.AcceptBankScale(15, 7.09, 7.3));
        Assert.True(CameraServo.AcceptBankScale(15, 16.61, null));
    }

    [Fact]
    public void ReverseBearingNeedsTwoRegisteredConsistentArrows()
    {
        var fix = new MapReprobeObservation(true, string.Empty, 359, 120, default, 32, 29, 0, 0, .55,
            true, null, 0, RegisteredCacheCell: new(4, 2), HeadingSource: MapHeadingSource.OrangeArrow);
        Assert.True(CameraServo.ConfirmReverseBearing(fix, fix with { ArrowWorldYawDeg = 2 }));
        Assert.False(CameraServo.ConfirmReverseBearing(fix, fix with { ArrowWorldYawDeg = 10 }));
        Assert.False(CameraServo.ConfirmReverseBearing(fix, fix with { RegisteredCacheCell = new(3, 2) }));
        Assert.False(CameraServo.ConfirmReverseBearing(fix, fix with { ArrowOccluded = true }));
    }

    [Fact]
    public void TemporaryDikeContactBlocksOnlyThisSweepAndApronCorrectionNeedsDualCoverage()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat();
        var mask = Perception(7, 5);
        mask.SoftCosts[2, 3] = 6;
        mask.InlandWater[2, 5] = true;
        var surface = new float[5, 7];
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: mask), [])
            { Perception = mask, Surface1Coverage = surface };
        var p = NavigationPose.Unanchored with { IsCacheRegistered = true, GridCol = 2, GridRow = 2 };
        var stop = new WaterlineStop(new(3, 2), 1, 90, .9) { Water = new(5, 2) };
        var avoid = new HashSet<GridCell> { stop.Cell };
        var planner = new NavigationPlanner(map.Topology);
        Assert.DoesNotContain(stop.Cell, planner.FindPath(p.NearestCell, new(4, 2), avoid: avoid).Cells);
        Assert.True(planner.FindPath(p.NearestCell, stop.Cell).Success);
        Assert.False(UniversalPatrolSession.CanCorrectShoreStand(map, stop, p, null));
        surface[2, 3] = 1;
        Assert.True(UniversalPatrolSession.CanCorrectShoreStand(map, stop, p, null));
        Assert.False(UniversalPatrolSession.CanCorrectShoreStand(map, stop, p, null, avoid));
        mask.HardColliders[1, 3] = true;
        Assert.False(UniversalPatrolSession.CanCorrectShoreStand(map, stop, p, null));
    }

    [Fact]
    public void LongerCoastalCorrectionStillNeedsMeasuredDryArrival()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat();
        var mask = Perception(7, 5);
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: mask), []) { Perception = mask };
        var p = NavigationPose.Unanchored with { IsCacheRegistered = true, GridCol = 1, GridRow = 2 };
        var stop = new WaterlineStop(new(4, 2), null, 90, .9);
        Assert.True(UniversalPatrolSession.CanCorrectShoreStand(map, stop, p, null));
        Assert.False(UniversalPatrolSession.VerifiedShoreStand(map, stop, p, 1));
        var arrived = p with { GridCol = 4 };
        Assert.True(UniversalPatrolSession.VerifiedShoreStand(map, stop, arrived, 1));
        Assert.False(UniversalPatrolSession.VerifiedShoreStand(map, stop, arrived, .84));
        Assert.False(UniversalPatrolSession.VerifiedShoreStand(map, stop, arrived, 1.66));
        mask.InlandWater[2, 2] = true;
        Assert.False(UniversalPatrolSession.CanCorrectShoreStand(map, stop, p, null));
    }

    [Fact]
    public void SoftClearanceAllowsStationaryCalibrationButBlocksTravel()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat();
        var mask = Perception(7, 5);
        mask.SoftCosts[2, 3] = 2;
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: mask), []) { Perception = mask };
        var pose = NavigationPose.Unanchored with { IsCacheRegistered = true, GridCol = 3, GridRow = 2 };
        Assert.True(UniversalPatrolSession.CanCalibrateView(map, pose, null));
        Assert.False(UniversalPatrolSession.ClearShoreChord(map, pose, new(4, 2), null));
        Assert.False(UniversalPatrolSession.CanCalibrateView(map, pose with { DistanceSinceLastReprobeM = .5 }, null));
        mask.HardColliders[2, 3] = true;
        Assert.False(UniversalPatrolSession.CanCalibrateView(map, pose, null));
    }

    [Theory]
    [InlineData(false, 22.2, 226.8, true)]
    [InlineData(true, 22.2, 226.8, false)]
    [InlineData(false, 350, 15, false)]
    [InlineData(false, 335, 20, true)]
    public void CalibrateOnlyLargeUnlearnedTurns(bool learned, double current, double target, bool expected) =>
        Assert.Equal(expected, UniversalPatrolSession.NeedsSweepCalibration(learned, current, target));

    [Fact]
    public void FullLengthDiagonalRequiresArrowAndTravelAgreementToRecoverYaw()
    {
        var start = NavigationPose.Unanchored with { IsCacheRegistered = true, CameraYawDeg = 314.4 };
        var fix = new MapReprobeObservation(true, string.Empty, 84, 314.4, default, 15, 12.9, 3.6, -1.1, .495,
            true, null, 0, RegisteredCacheCell: new(4, 2), HeadingSource: MapHeadingSource.OrangeArrow);
        double? Error(MapReprobeObservation observation, double yaw = .5) =>
            CoastalPatrolExecutor.CorroboratedTurnError(start, yaw, 3.92, observation);
        Assert.Equal(84.6, Error(fix)!.Value, 2);
        Assert.Null(Error(fix with { ArrowWorldYawDeg = 1 }));
        Assert.Null(Error(fix with { ArrowOccluded = true }));
        Assert.Null(Error(fix with { HeadingSource = MapHeadingSource.RegisteredMotion }));
        Assert.Null(Error(fix with { MeasuredDeltaCol = .9 }));
        Assert.Null(Error(fix with { PhaseCorrelationResponse = .31 }));
        Assert.Null(Error(fix, 12));
    }

    [Theory]
    [InlineData(168.2, -.1, .3, false)]
    [InlineData(90, .1, -.3, false)]
    [InlineData(90, .6, 1.2, false)]
    [InlineData(90, 1.1, .1, true)]
    [InlineData(225, -.8, .7, true)]
    [InlineData(0, null, -1d, false)]
    public void ContactPatchRequiresMeasuredEscape(double yaw, double? x, double? y, bool confirmed) =>
        Assert.Equal(confirmed, CoastalPatrolExecutor.HasMeasuredEscape(yaw, x, y));

    [Fact]
    public void NearbyViewAcrossRimPermitsObservationOnly()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(10, 10);
        var mask = Perception(10, 10);
        mask.InlandWater[6, 3] = true;
        nav.Coverage[6, 4] = .55f;
        nav.Coverage[5, 5] = .65f;
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: mask), []) { Perception = mask };
        var stop = new WaterlineStop(new(5, 6), 1, 270, .9) { Water = new(3, 6) };
        var pose = NavigationPose.Unanchored with { IsCacheRegistered = true, GridCol = 6, GridRow = 5, ElevationM = 0 };
        Assert.True(UniversalPatrolSession.HasNearbyBankView(map, stop, pose, null));
        Assert.False(UniversalPatrolSession.VerifiedShoreStand(map, stop, pose, 1.55));
        Assert.False(UniversalPatrolSession.CanCorrectShoreStand(map, stop, pose, null));
        Assert.False(UniversalPatrolSession.HasNearbyBankView(map, stop, pose with { ElevationM = .6 }, null));
        Assert.False(UniversalPatrolSession.HasNearbyBankView(map, stop, pose with { DistanceSinceLastReprobeM = .1 }, null));
        mask.HardColliders[5, 5] = true;
        Assert.False(UniversalPatrolSession.HasNearbyBankView(map, stop, pose, null));
    }

    [Fact]
    public void PartialStepAllowsOnlyAMeasuredRetreatOntoSupportedLowerGround()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat();
        var mask = Perception(7, 5);
        nav.Coverage[2, 3] = .5f;
        nav.Height[2, 3] = .3f;
        nav.Height[2, 4] = .6f;
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: mask), [])
            { Perception = mask, Surface1Coverage = nav.Coverage };
        var pose = NavigationPose.Unanchored with { IsCacheRegistered = true, GridCol = 2.6, GridRow = 2, ElevationM = .3 };
        Assert.Equal(new GridCell(2, 2), InlandPatrolExecutor.FindStepRetreat(map, pose, null));
        Assert.Null(InlandPatrolExecutor.FindStepRetreat(map, pose with { GridCol = 3.4 }, null));
        Assert.Null(InlandPatrolExecutor.FindStepRetreat(map, pose with { ElevationM = double.NaN }, null));
        Assert.Null(InlandPatrolExecutor.FindStepRetreat(map, pose, new HashSet<GridCell> { new(2, 2) }));
        mask.InlandWater[2, 3] = true;
        Assert.Null(InlandPatrolExecutor.FindStepRetreat(map, pose, null));
    }

    [Fact]
    public void RimRecoveryRequiresAdjacentClearGroundAtTheMeasuredHeight()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat();
        var mask = Perception(7, 5);
        var start = new GridCell(3, 2);
        nav.Coverage[2, 3] = .5f;
        nav.Height[2, 3] = .3f;
        nav.Height[2, 4] = .6f;
        mask.HardColliders[1, 3] = mask.InlandWater[3, 3] = true;
        OfflineNavigationMap Build() => new(NavigationTopology.Build(model, nav, scope, perception: mask), []) { Perception = mask };
        Assert.Null(InlandPatrolExecutor.FindRimExit(Build(), start, null, .3));
        nav.Height[2, 3] = .1f;
        var map = Build();
        Assert.Equal(new GridCell(2, 2), InlandPatrolExecutor.FindRimExit(map, start, null, .1));
        Assert.Null(InlandPatrolExecutor.FindRimExit(map, start, new HashSet<GridCell> { new(2, 2) }, .1));
        Assert.Null(InlandPatrolExecutor.FindRimExit(map, start, null, double.NaN));
    }

    [Fact]
    public void EntryUsesWalkCostAcrossSeparatedBanks()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(18, 20);
        var mask = Perception(18, 20);
        mask.InlandWater[10, 8] = mask.InlandWater[10, 1] = true;
        for (int y = 0; y < 16; y++) model.WalkableGrid[y, 6] = 0;
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: mask), [])
            { Perception = mask };
        var route = ShorelinePlanner.Sweep(map, new(5, 10), false, null, default);
        Assert.Equal(new GridCell(2, 10), route.First().Cell);
        Assert.Contains(route, s => s.Water == new GridCell(8, 10));
    }

    [Fact]
    public void SweepFollowsConnectedSideBeforeCrossingAGap()
    {
        static WaterlineStop Stand(int x, int y) => new(new(x, y), 1, 90, .9);
        WaterlineStop[] ring = [Stand(8, 1), Stand(2, 2), Stand(2, 6), Stand(6, 7), Stand(8, 4)];
        Assert.Equal(-1, ShorelinePlanner.SweepDirection(ring, 0, .6));
        Assert.Equal(1, ShorelinePlanner.SweepDirection(ring, 1, .6));
        Assert.Equal(1, ShorelinePlanner.SweepDirection(ring, 0, .4));
    }

    [Fact]
    public void CheckPositionBeforeLongRouteFoldsBackTowardAnchor()
    {
        GridCell start = new(12, 1), corner = new(1, 7);
        Assert.True(CoastalPatrolExecutor.NeedsBendFix(start, corner, new(1, 0), 10));
        Assert.False(CoastalPatrolExecutor.NeedsBendFix(start, corner, new(1, 10), 10));
        Assert.False(CoastalPatrolExecutor.NeedsBendFix(start, corner, new(1, 0), 2));
    }

    [Theory]
    [InlineData(21.46, 17.80, true)]
    [InlineData(18.07, 22.74, true)]
    [InlineData(6.27, 1.10, false)]
    [InlineData(2.5, 2.5, false)]
    [InlineData(16, 3, false)]
    public void RejectsSevereTransferDriftBeforeRecordingContacts(double travel, double drift, bool reject) =>
        Assert.Equal(reject, CoastalPatrolExecutor.HasSevereTravelDrift(travel, drift));

    [Fact]
    public async Task ObserversCollectInterestInOrderWithoutRunningInputHandlers()
    {
        var calls = new List<int>();
        ShorelineObserver Watch(int id) => new((_, _) =>
        {
            calls.Add(id);
            return Task.FromResult(id != 2);
        }, (_, _) => throw new InvalidOperationException());
        var observers = new[] { Watch(1), Watch(2), Watch(3) };
        var stop = new WaterlineStop(new(3, 3), null, 90, 1);
        var interested = await UniversalPatrolSession.ObserveShoreAsync(observers, stop, default);
        Assert.Equal(new[] { 1, 2, 3 }, calls);
        Assert.Equal(new[] { observers[0], observers[2] }, interested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            UniversalPatrolSession.ObserveShoreAsync(observers, stop, new CancellationToken(true)));
        Assert.Equal(3, calls.Count);
    }

    [Fact]
    public void ChordsCannotCutAcrossWaterAndPredictionsCannotAuthorizeHandoffs()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(12, 12);
        var mask = Perception(12, 12);
        mask.InlandWater[5, 6] = true;
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: mask), [])
            { Perception = mask };
        var stand = new GridCell(5, 5);
        var stop = new WaterlineStop(stand, 1, 90, .3) { Water = new(6, 5) };
        var pose = NavigationPose.Unanchored with { IsCacheRegistered = true, GridCol = 5, GridRow = 5,
            ElevationM = map.Topology.GetCell(stand)!.HeightMeters };
        Assert.True(UniversalPatrolSession.ClearShoreChord(map, pose, new(5, 8), null));
        Assert.False(UniversalPatrolSession.ClearShoreChord(map, pose, new(6, 6), null));
        Assert.True(UniversalPatrolSession.VerifiedShoreStand(map, stop, pose, .3));
        Assert.False(UniversalPatrolSession.VerifiedShoreStand(map, stop, pose, .1));
        Assert.False(UniversalPatrolSession.VerifiedShoreStand(map, stop, pose with { DistanceSinceLastReprobeM = .2 }, .3));
        var offset = pose with { GridCol = 4 };
        Assert.True(UniversalPatrolSession.CanCorrectShoreStand(map, stop, offset, null));
        Assert.False(UniversalPatrolSession.CanCorrectShoreStand(map, stop, offset with { GridCol = 3 }, null));
        Assert.False(UniversalPatrolSession.CanCorrectShoreStand(map, stop, offset with { GridCol = 6 }, null));
        Assert.False(UniversalPatrolSession.CanCorrectShoreStand(map, stop, offset with { DistanceSinceLastReprobeM = .4 }, null));
    }

    [Fact]
    public void TranslatedBeachFollowsBothSidesAndHeadOfBayWithoutDockStops()
    {
        static GridCell[] SweepAt(int shift)
        {
            const int w = 76, h = 64;
            var (model, nav, scope) = NavigationTopologyTest.Flat(w, h);
            var ocean = new bool[h, w];
            var dock = new HashSet<GridCell>();
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int col = x - shift, row = y - shift;
                    bool sea = col < 8 || col > 59 || row < 8 || row > 47 ||
                        (col is >= 26 and <= 41 && row < 30);
                    ocean[y, x] = sea;
                    model.TerrainGrid[y, x] = sea ? 0 : 2;
                    model.WalkableGrid[y, x] = sea ? 0 : 1;
                    if (col is >= 30 and <= 36 && row >= 44) dock.Add(new(x, y));
                }
            var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope), [])
                { Terrain = model, Coast = new(ocean, dock) };
            var stops = ShorelinePlanner.Sweep(map, new(16 + shift, 24 + shift), true, null, default);
            Assert.All(stops, s =>
            {
                Assert.Null(s.Water);
                Assert.DoesNotContain(s.Cell, dock);
                Assert.InRange(s.WaterlineMeters, .85, 1.65);
                Assert.Equal(WaterlinePatrolPlanner.DistanceToOceanMeters(map, s.Cell), s.WaterlineMeters, 5);
            });
            return stops.Select(s => new GridCell(s.Cell.Col - shift, s.Cell.Row - shift)).ToArray();
        }

        var cells = SweepAt(0);
        Assert.Equal(cells, SweepAt(7));
        Assert.Contains(cells, c => c.Col is 23 or 24 && c.Row is >= 14 and <= 24);
        Assert.Contains(cells, c => c.Col is 43 or 44 && c.Row is >= 14 and <= 24);
        Assert.Contains(cells, c => c.Row is 31 or 32 && c.Col is >= 29 and <= 38);
    }

    [Theory]
    [InlineData(.4)]
    [InlineData(.8)]
    public void SinglePondCoversAllBanksWithMeterSpacedSteps(double scale)
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(48, 20);
        scope = scope with { Grid = scope.Grid with { MetersPerCell = scale } };
        var mask = Perception(48, 20);
        for (int y = 5; y <= 14; y++)
            for (int x = 5; x <= 42; x++) mask.InlandWater[y, x] = true;
        var map = new OfflineNavigationMap(NavigationTopology.Build(model, nav, scope, perception: mask), [])
            { Perception = mask };
        var stops = ShorelinePlanner.Sweep(map, new(24, 15), false, null, default);
        Assert.Equal(new[] { 0d, 90, 180, 270 }, stops.Select(s => s.WaterFacingYawDeg).Distinct().Order());
        Assert.All(stops, s =>
        {
            Assert.Equal(1, s.PondId);
            var water = Assert.IsType<GridCell>(s.Water);
            Assert.True(mask.InlandWater[water.Row, water.Col]);
            Assert.Equal(WaterlinePatrolPlanner.Yaw(water.Col - s.Cell.Col, water.Row - s.Cell.Row), s.WaterFacingYawDeg);
            Assert.Equal(scale / 2, s.WaterlineMeters, 5);
        });
        var north = stops.Where(s => s.Cell.Row == 4).ToArray();
        Assert.True(north.Length >= 5);
        Assert.All(north.Zip(north.Skip(1)), pair =>
            Assert.InRange(pair.First.Cell.ManhattanDistance(pair.Second.Cell) * scale, 2, 3));
    }

    [Fact]
    public void NewBlockersCloseOnlyAccessToSecondPondAndRemoveOneBankOfFirst()
    {
        var (model, nav, scope) = NavigationTopologyTest.Flat(25, 13);
        var mask = Perception(25, 13);
        mask.InlandWater[6, 5] = mask.InlandWater[6, 19] = true;
        for (int y = 0; y < 13; y++)
            if (y != 6) model.WalkableGrid[y, 12] = 0;
        var topology = NavigationTopology.Build(model, nav, scope, perception: mask);
        var map = new OfflineNavigationMap(topology, []) { Perception = mask };
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var obstacles = new DynamicObstacleStore(root.FullName, scope);
            var origin = new GridCell(2, 6);
            Assert.Equal(8, ShorelinePlanner.Sweep(map, origin, false, obstacles, default).Count);
            obstacles.RecordObstacle(topology, new(12, 6), inflationRadius: 0);
            obstacles.RecordObstacle(topology, new(5, 5), inflationRadius: 0);
            var stops = ShorelinePlanner.Sweep(map, origin, false, obstacles, default);
            Assert.Equal(3, stops.Count);
            Assert.All(stops, s => Assert.Equal(new GridCell(5, 6), s.Water));
            Assert.DoesNotContain(stops, s => s.Cell == new GridCell(5, 5));
        }
        finally { root.Delete(recursive: true); }
    }

    private static RichCachePerception Perception(int w, int h) => new(new bool[h, w], new bool[h, w],
        new bool[h, w], new bool[h, w], new bool[h, w], new float[h, w]);
}
