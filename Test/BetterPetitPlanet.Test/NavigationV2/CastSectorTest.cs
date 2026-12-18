using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Patrol.Fishing;

namespace BetterPetitPlanet.Test.NavigationV2;

public class CastSectorTest
{
    private static readonly CellId Stand = new(10, 12, 0);

    [Theory]
    [InlineData(0, 2, false)] // center inside the near blind zone
    [InlineData(0, 3, false)] // center legal, near edge too close
    [InlineData(0, 4, true)]
    [InlineData(0, 7, true)]
    [InlineData(0, 8, false)] // center legal, far edge too distant
    [InlineData(0, 9, false)]
    [InlineData(4, 5, false)] // outside the reduced half-angle
    [InlineData(3, 6, false)] // center inside, corner outside
    [InlineData(2, 6, true)]
    public void AllNineSamplesMustFit(int east, int north, bool expected)
    {
        var target = new CellId(Stand.Col + east, Stand.Row - north, 0);
        var model = Model(target);
        Assert.Equal(expected, model.Covers(Stand, 0, target));
        Assert.Equal(expected, model.Covers(Stand, 360, target));
        Assert.False(CastSector.DefaultPreliminary.IsCalibrated);
    }

    [Fact]
    public void WallsAndOverlayBlockButWaterAndLowDryBanksAdmitRays()
    {
        var target = new CellId(10, 6, 0);
        Assert.True(Model(target).Covers(Stand, 0, target));
        Assert.True(Model(target, Region.Water).Covers(Stand, 0, target));
        Assert.False(Model(target, Region.OpenArea).Covers(Stand, 0, target));
        Assert.False(Model(target, Region.Cliff).Covers(Stand, 0, target));
        Assert.False(Model(target, overlay: true).Covers(Stand, 0, target));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(90, 90)]
    [InlineData(180, 180)]
    [InlineData(270, -90)]
    [InlineData(315, 0)]
    public void OrthogonalViewCanBeRestored(int yaw, int expected)
    {
        double view = CastSectorModel.ViewYawDeg(yaw);
        Assert.Equal(expected, view);
        Assert.Equal(0, NavMath.Wrap180(view + -view));
        Assert.InRange(Math.Abs(NavMath.Wrap180(view - yaw)), 0, 45);
    }

    private static CastSectorModel Model(CellId target, Region? barrier = null, bool overlay = false)
    {
        var mid = new CellId(10, 9, 0);
        var cells = Fixture.Rectangle(21, 15).Select(c => c.Id == target
            ? c with { Tags = Region.Water, Surface = Surface.Blocked }
            : c.Id == mid && barrier.HasValue ? c with { Tags = barrier.Value, Surface = Surface.Blocked } : c);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(21, 15), cells, []);
        var view = Fixture.Empty(grid);
        return new(grid, overlay ? view with { Blocked = [mid] } : view, CastSector.DefaultPreliminary);
    }
}
