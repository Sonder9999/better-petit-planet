using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Patrol.Fishing;

namespace BetterPetitPlanet.Test.NavigationV2;

public class SetCoverSearchTest
{
    [Fact]
    public void SeaFloodUnknownAndUnreachableAreSeparateFromNearBlindSpots()
    {
        var grid = Grid(14, 12, (x, y) => y == 3 && x is 1 or 2 || x == 7 && y == 7,
            c => c.Id switch
            {
                (0, 3, _) => c with { Tags = Region.Ocean, Surface = Surface.Blocked },
                (11, 8, _) => c with { Tags = Region.Water, Surface = Surface.Unknown, ElevationM = null },
                (>= 9, >= 5, _) => c with { Surface = Surface.Blocked },
                _ => c
            });
        var plan = Solve(grid);
        Assert.Single(plan.WaterBodyIds);
        Assert.Equal(1, plan.UnknownWaterCells);
        Assert.Equal(1, plan.TotalWaterTargets);
        Assert.Equal(new CellId(7, 7, 0), Assert.Single(plan.Uncovered));
        Assert.Empty(plan.Stops);
        Assert.False(plan.ProvenMinimal);
        var blocked = Fixture.Empty(grid) with { Blocked = [default] };
        var isolated = new LakeCoveragePlanner().Solve(grid, blocked, default, CastSector.DefaultPreliminary, default);
        Assert.True(isolated.UnreachableBanks > 0);
        Assert.Empty(isolated.Stops);
    }

    [Fact]
    public void LiveTinyPondUsesClosestBankOutsideNearBlindZone()
    {
        var grid = Grid(11, 11, (x, y) => x == 5 && y == 5);
        var plan = new LakeCoveragePlanner().Solve(grid, Fixture.Empty(grid), default, CastSector.InlandLive, default);
        Assert.Single(plan.WaterBodyIds);
        Assert.Empty(plan.Uncovered);
        var stand = Assert.Single(plan.Stops).Goal.Cell;
        Assert.Equal(2, Math.Abs(stand.Col - 5) + Math.Abs(stand.Row - 5));
    }

    [Fact]
    public void LiveCastCannotCrossDikeToSecondPond()
    {
        var grid = Grid(13, 13, (x, y) => x is >= 4 and <= 8 && y is 4 or 5 or 7);
        var model = new CastSectorModel(grid, Fixture.Empty(grid), CastSector.InlandLive);
        Assert.True(model.Covers(new(6, 9, 0), 0, new(6, 7, 0)));
        Assert.False(model.Covers(new(6, 9, 0), 0, new(6, 5, 0)));
        var plan = new LakeCoveragePlanner().Solve(grid, Fixture.Empty(grid), default, CastSector.InlandLive, default);
        Assert.Equal(2, plan.Stops.Select(s => s.WaterBodyId).Distinct().Count());
        Assert.All(plan.Stops, s =>
        {
            Assert.Equal(0, s.WaterYawDeg % 90);
            var (x, y) = NavMath.Unit(s.WaterYawDeg);
            var bank = s.Goal.Cell;
            Assert.Contains(new[] { 1, 2 }, d => grid.At(bank.Col + (int)Math.Round(x * d), bank.Row + (int)Math.Round(y * d))
                .Any(c => (c.Tags & Region.Water) != 0));
        });
    }

    [Fact]
    public void InterruptedSearchKeepsFeasibleCoverWithoutClaimingOptimality()
    {
        var grid = Grid(13, 13, (x, y) => x is >= 4 and <= 8 && y is >= 4 and <= 8);
        var planner = new LakeCoveragePlanner { NodeLimit = 0 };
        var plan = planner.Solve(grid, Fixture.Empty(grid), default, CastSector.DefaultPreliminary, default);
        Assert.False(plan.ProvenMinimal);
        Assert.InRange(plan.LowerBound, 1, Stands(Solve(grid)));
        Assert.Equal(25, plan.Stops.SelectMany(s => s.Covered).Distinct().Count());
        Assert.Throws<OperationCanceledException>(() =>
            planner.Solve(grid, Fixture.Empty(grid), default, CastSector.DefaultPreliminary, new(true)));
    }

    [Fact]
    public void SmallRandomCoversMatchExhaustiveLexicographicOptimum()
    {
        var random = new Random(37);
        for (int iteration = 0; iteration < 40; iteration++)
        {
            var casts = Enumerable.Range(0, 9).Select(i => new LakeStandGenerator.Cast(
                new(i / 2, 0, 0), i % 2 * 90, random.Next(1, 128), random.Next(1, 5))).ToArray();
            var travel = casts.Select(c => c.Stand).Distinct().ToDictionary(p => p, p => (double)random.Next(1, 10));
            static int Union(LakeStandGenerator.Cast[] cs) => cs.Aggregate(0, (a, b) => a | (int)b.Bits);
            (int, int, double) Score(LakeStandGenerator.Cast[] cs)
            {
                var stands = cs.Select(c => c.Stand).Distinct().ToArray();
                return (stands.Length, cs.Length, stands.Sum(p => travel[p]) + cs.Sum(c => c.TurnSeconds));
            }
            var expected = Enumerable.Range(1, (1 << casts.Length) - 1)
                .Select(m => casts.Where((_, i) => (m & (1 << i)) != 0).ToArray())
                .Where(cs => Union(cs) == Union(casts)).Min(Score);
            var result = LakeCoveragePlanner.Search(casts, Union(casts), travel,
                new(250_000, TimeSpan.FromSeconds(2), default));
            Assert.True(result.Proven);
            Assert.Equal(expected, Score(result.Best));
            Assert.Equal(expected.Item1, result.Lower);
        }
    }

    private static INavGridProvider Grid(int width, int height, Func<int, int, bool> wet,
        Func<NavCell, NavCell>? land = null) =>
        GridEdgeBuilder.Build(Fixture.Metadata(width, height), Fixture.Rectangle(width, height).Select(c =>
            wet(c.Id.Col, c.Id.Row) ? c with { Tags = Region.Water, Surface = Surface.Blocked,
                BankLayer = 0, WaterSurfaceM = 0, ElevationM = -.56 } : land?.Invoke(c) ?? c), []);

    private static CoveragePlan Solve(INavGridProvider grid, CellId start = default) =>
        new LakeCoveragePlanner().Solve(grid, Fixture.Empty(grid), start, CastSector.DefaultPreliminary, default);

    private static int Stands(CoveragePlan plan) => plan.Stops.Select(s => s.Goal.Cell).Distinct().Count();

    private static void CheckFull(CoveragePlan plan, int targets)
    {
        Assert.Equal(targets, plan.TotalWaterTargets);
        Assert.Empty(plan.Uncovered);
        Assert.Equal(1, plan.ModelCoverageRatio);
        Assert.True(plan.ProvenMinimal);
        Assert.Equal(Stands(plan), plan.LowerBound);
        Assert.Equal(targets, plan.Stops.SelectMany(s => s.Covered).Distinct().Count());
        Assert.True(plan.Stops[^1].Goal.KeyTarget);
        Assert.All(plan.Stops, s =>
        {
            Assert.Equal(1.15, s.Goal.ToleranceCells);
            Assert.Equal(CastSectorModel.ViewYawDeg(s.WaterYawDeg), s.ViewYawDeg);
            Assert.Contains(s.WaterBodyId!.Value, plan.WaterBodyIds);
        });
    }

    [Theory]
    [InlineData(5, 1, 2)]
    [InlineData(18, 3, 4)]
    public void RectangleRequiresProvenWholeLakeCover(int length, int min, int max)
    {
        var grid = Grid(length + 8, 13, (x, y) => x >= 4 && x < length + 4 && y is >= 4 and <= 8);
        var plan = Solve(grid);
        CheckFull(plan, length * 5);
        Assert.InRange(Stands(plan), min, max);
    }

    [Fact]
    public void AdjacentLakesShareDikeAndCoverBothBlindSides()
    {
        var grid = Grid(19, 13, (x, y) => x is >= 4 and <= 8 or >= 10 and <= 14 && y is >= 4 and <= 8);
        var plan = Solve(grid);
        CheckFull(plan, 50);
        Assert.Equal(2, plan.WaterBodyIds.Length);
        Assert.Contains(plan.Stops, s => s.Goal.Cell.Col != 9);
        Assert.Contains(new CellId(8, 6, 0), plan.Stops.SelectMany(s => s.Covered));
        Assert.Contains(new CellId(10, 6, 0), plan.Stops.SelectMany(s => s.Covered));
        foreach (var group in plan.Stops.GroupBy(s => s.Goal.Cell))
            Assert.Equal(group, plan.Stops.SkipWhile(s => s.Goal.Cell != group.Key).Take(group.Count()));
        Assert.Equal(3, Stands(plan));
        Assert.Contains(plan.Stops.GroupBy(s => s.Goal.Cell),
            g => g.Key.Col == 9 && g.Select(s => s.WaterBodyId).Distinct().Count() == 2);
    }

    [Fact]
    public void WaterfallTerraceAndMislabeledHighGroundAreExcludedBeforeSearch()
    {
        var grid = Grid(13, 13, (x, y) => x is >= 4 and <= 8 && y is >= 4 and <= 8,
            c => c.Id.Row < 4 ? c with { Id = c.Id with { Layer = 1 }, ElevationM = .6 } :
                c.Id.Col == 9 ? c with { ElevationM = .45 } : c);
        var lake = Assert.Single(new LakeStandGenerator(grid, Fixture.Empty(grid), default).Lakes());
        Assert.All(lake.Banks, b => Assert.True(b.Layer == 0 && b.Col != 9));
        var plan = Solve(grid, new(2, 10, 0));
        CheckFull(plan, 25);
        Assert.All(plan.Stops, s => Assert.Equal(0, s.Goal.Cell.Layer));
    }
}
