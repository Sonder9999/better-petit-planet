using System.Collections.Immutable;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;
using System.Text.Json;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Static;

namespace BetterPetitPlanet.Test.NavigationV2;

public class MapSourceContractTest
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void ElevatedPondCalibrationPreservesAnyValidLowBank(bool lowBank, int expectedLayer)
    {
        var grid = IslandGridAdapter.Build(Fixture.Metadata(5, 1),
        [
            new(new(0, 0, 1), .6, 0, 1, 1, Region.OpenArea),
            new(new(1, 0, 0), 0, 0, 1, 1, Region.Water, BankLayer: 0, WaterSurface: 0),
            new(new(2, 0, 0), 0, 0, 1, 1, Region.Water, BankLayer: 0, WaterSurface: 0),
            new(new(4, 0, 0), 0, 0, 1, 1, Region.OpenArea, Hard: !lowBank)
        ], []);
        foreach (int x in new[] { 1, 2 })
        {
            var water = Assert.Single(grid.At(x, 0));
            Assert.Equal(expectedLayer, water.BankLayer);
            Assert.Equal(expectedLayer * .6, water.WaterSurfaceM);
            Assert.Equal(Surface.Blocked, water.Surface);
        }
    }

    [Fact]
    public async Task IndependentSourcesProduceIdenticalGridCostTrajectoryAndPermits()
    {
        var (island, package) = Fixture.Terrace();
        var source = StaticGridNavMapSource.FromJson(JsonSerializer.Serialize(package));
        var other = await source.LoadAsync("test");
        Assert.Equal(island.Metadata.Key, other.Metadata.Key);
        Assert.Equal(island.Cells.ToArray(), other.Cells.ToArray());
        foreach (var cell in island.Cells)
            Assert.Equal(JsonSerializer.Serialize(island.EdgesFrom(cell.Id)), JsonSerializer.Serialize(other.EdgesFrom(cell.Id)));
        var a = Fixture.Plan(island);
        var b = Fixture.Plan(other);
        Assert.Equal(JsonSerializer.Serialize(a), JsonSerializer.Serialize(b));
        Assert.Contains(a.Segments, s => s.Kind == SegmentKind.DoubleStep);
        Assert.True(a.Trajectory[^1].Pose.EstimatedDriftCells > 0);
        Assert.Equal(new[] { FixReason.Start, FixReason.KeyTarget }, a.Anchors.Select(x => x.Reason));
        var input = new MotionEvent(1, 0, MotionEventKind.Down, KeyMask.W, 0, 0, 0, true);
        var twinA = new NavigationDigitalTwin(island, new(), Fixture.Frame(Fixture.Start));
        var twinB = new NavigationDigitalTwin(other, new(), Fixture.Frame(Fixture.Start));
        Assert.Equal(twinA.Apply(input), twinB.Apply(input));
        input = input with { Kind = MotionEventKind.Up, MonoMs = 300, Seq = 2 };
        Assert.Equal(twinA.Apply(input), twinB.Apply(input));
    }

    [Fact]
    public void DualCoverageAndHardEvidenceTakePriorityOverFlags()
    {
        IslandSample Sample(int x, ushort flag = 0) => new(new(x, 0, 0), 0, flag, 1, 1, Region.OpenArea);
        var g = IslandGridAdapter.Build(Fixture.Metadata(9, 1),
        [
            Sample(0), Sample(1, 8), Sample(2, 16), Sample(3) with { Coverage = 0 },
            Sample(4) with { Second = null }, Sample(5, 16) with { Hard = true },
            Sample(6) with { Tags = Region.Dock }, Sample(7) with { Tags = Region.Water, BankLayer = 0, WaterSurface = 0 },
            Sample(8) with { Second = double.NaN }
        ], []);
        Assert.Equal(Surface.Clear, g.At(0, 0).Single().Surface);
        var buffer = g.At(1, 0).Single();
        Assert.Equal(Surface.Buffer, buffer.Surface);
        Assert.Equal(.15 * .6 / 2.9924, buffer.RiskSeconds, 9);
        Assert.True(g.At(2, 0).Single().Tags.HasFlag(Region.Crop));
        Assert.True(g.At(6, 0).Single().Tags.HasFlag(Region.Dock));
        Assert.NotNull(g.At(7, 0).Single().WaterBodyId);
        foreach (int i in new[] { 3, 4, 5, 7, 8 }) Assert.Empty(g.EdgesFrom(new(i, 0, 0)));
    }

    [Fact]
    public async Task StaticSourceRejectsCorruptionAndInvalidatesStalePlans()
    {
        var (_, package) = Fixture.Terrace();
        var c = package.Cells[0];
        foreach (var bad in new[] { c, c with { Id = new(-1, 0, 0) }, c with { Id = new(0, 8, 0) },
            c with { Id = new(0, 0, 5), RiskSeconds = -1 }, c with { Id = new(0, 0, 5), ClearanceM = double.NaN },
            c with { Id = new(0, 0, 5), ElevationM = double.PositiveInfinity } })
            Assert.Throws<InvalidDataException>(() => new StaticGridNavMapSource(package with { Cells = package.Cells.Add(bad) }));
        Assert.Throws<InvalidDataException>(() => new StaticGridNavMapSource(package with { Version = 2 }));
        Assert.Throws<InvalidDataException>(() => new StaticGridNavMapSource(package with
        {
            Links = [new(Fixture.Start, Fixture.End, EdgeKind.Stair, "bad")]
        }));
        Assert.Throws<InvalidDataException>(() => new StaticGridNavMapSource(package with
        {
            Metadata = package.Metadata with { Atlas = new("image", new string('a', 64), 1, default, 0) }
        }, new byte[] { 0 }));
        var old = await new StaticGridNavMapSource(package).LoadAsync("test");
        var updated = await new StaticGridNavMapSource(package with
        {
            Cells = package.Cells.SetItem(0, c with { RiskSeconds = 2 })
        }).LoadAsync("test");
        Assert.NotEqual(old.Metadata.Key, updated.Metadata.Key);
        Assert.Throws<NavPlanException>(() => Fixture.Plan(updated, Fixture.Empty(old)));
        Assert.Equal(new CellId(2, 4, 0), NavMath.Round(new(2.5, 3.5), 0, package.Metadata.Spec));
        Assert.Throws<ArgumentOutOfRangeException>(() => NavMath.Round(new(double.NaN, 0), 0, package.Metadata.Spec));
    }

    [Fact]
    public void OverlayIsLayerLocalVersionedAndProtectsRetreatAndStairsExceptDirectEvidence()
    {
        var first = new CellId(2, 1, 0);
        var upper = new CellId(3, 1, 1);
        var free = new CellId(1, 2, 0);
        var retreat = new CellId(0, 0, 0);
        var cells = Fixture.Rectangle(4, 3).Append(Fixture.Cell(upper));
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(4, 3), cells, [new(first, upper, EdgeKind.Stair, "ramp")]);
        Assert.Equal(2, grid.At(3, 1).Length);
        var overlay = new SessionObstacleOverlay(grid, [retreat]);
        var soft = overlay.Record(new(new(0, 1, 0), 0, BlockScope.Sweep, 10, "suspected", .4), [], 0);
        Assert.Empty(soft.Blocked);
        Assert.Single(soft.RiskSeconds);
        var hard = overlay.Record(new(new(0, 1, 0), 1, BlockScope.Session, 30, "wall"), [free], 1);
        Assert.DoesNotContain(retreat, hard.Blocked);
        Assert.DoesNotContain(free, hard.Blocked);
        Assert.DoesNotContain(new CellId(1, 1, 0), hard.Blocked);
        Assert.True(hard.Version > soft.Version);
        var direct = overlay.Record(new(upper, 1, BlockScope.Session, 20, "blocked stair"), [], 2);
        Assert.Contains(upper, direct.Blocked);
        Assert.DoesNotContain(upper with { Layer = 0 }, direct.Blocked);
        overlay.EndSweep();
        var cleared = overlay.Snapshot(3);
        Assert.True(cleared.Version > direct.Version);
        Assert.Empty(cleared.RiskSeconds);
        Assert.Contains(upper, cleared.Blocked);
        var expired = overlay.Snapshot(31);
        Assert.True(expired.Version > cleared.Version);
        Assert.Empty(expired.Blocked);
        Assert.NotEmpty(hard.Blocked);
    }
}

internal static class Fixture
{
    public static readonly CellId Start = new(1, 4, 0), End = new(8, 2, 2);
    public static MapMetadata Metadata(int w, int h) =>
        new(new("test", "1"), new(w, h, .6, .6, 0), null, null, [], true, false);
    public static NavCell Cell(CellId p) => new(p, p.Layer * .6, Region.OpenArea, Surface.Clear, 2, 0, null, null, null);
    public static IEnumerable<NavCell> Rectangle(int w, int h) =>
        from y in Enumerable.Range(0, h) from x in Enumerable.Range(0, w) select Cell(new(x, y, 0));
    public static TwinFrame Frame(CellId p, double body = 0) => new(0, 0,
        new(p.Col, p.Row, p.Layer, .6 * p.Layer, 0, body, 0, KeyMask.None, 0, 0),
        MotionPhase.Idle, true, true, true, true, 0);
    public static ObstacleView Empty(INavGridProvider grid) => new(grid.Metadata.Key, 0, [], ImmutableDictionary<CellId, double>.Empty);
    public static RoutePolicy Policy(bool diagonal = false) => new(diagonal, TravelMode.Walk, [], ImmutableDictionary<CellId, double>.Empty);

    public static RoutePlan Plan(INavGridProvider grid, ObstacleView? obstacles = null, bool reverse = false)
    {
        var view = obstacles ?? Empty(grid);
        var frame = Frame(reverse ? End : Start, reverse ? 270 : 0) with { OverlayVersion = view.Version };
        return new RoutePreRehearsalPlanner().Rehearse(grid, view,
            new(frame, [new(reverse ? Start : End, .01, true, null)], Policy(), new MotionProfile().Id));
    }

    public static (INavGridProvider Island, StaticGridPackage Package) Terrace()
    {
        var m = Metadata(10, 6);
        var samples = new List<IslandSample>();
        var cells = new List<NavCell>();
        for (int y = 0; y < 6; y++)
        for (int x = 0; x < 10; x++)
        {
            if (x is 3 or 5 && y != 2 || x == 4 && y is not (1 or 2 or 3)) continue;
            var id = new CellId(x, y, x <= 2 ? 0 : x >= 6 ? 2 : 1);
            bool seam = x is 3 or 5, narrow = x == 4 && y == 2;
            samples.Add(new(id, id.Layer * .6, 0, seam ? .5 : 1, 1, Region.OpenArea, Seam: seam, Narrow: narrow));
            double clearance = x is 1 or 7 or 8 && y is >= 1 and <= 4 ? .3 + .6 : .3;
            cells.Add(Cell(id) with { Narrow = narrow, StepSeam = seam,
                Surface = seam ? Surface.Blocked : Surface.Clear, ClearanceM = seam ? 0 : clearance });
        }
        var a = new CellId(2, 2, 0);
        var mid = new CellId(4, 2, 1);
        var b = new CellId(6, 2, 2);
        GridLink Step(CellId from, CellId to) => new(from, to, EdgeKind.Step, "step");
        ImmutableArray<GridLink> links = [Step(a, mid), Step(mid, b), Step(b, mid), Step(mid, a)];
        return (IslandGridAdapter.Build(m, samples, links), new(1, m, [.. cells], links));
    }
}
