using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class MapGridRegistrationTest
{
    // Deliberately non-default origin/extent: map pixels register directly to BTID, NOT NVDB world meters.
    private static readonly NavigationScope Scope = new("test-uid", 2, 41, new WorldGrid(100, 200, 20, 20));
    private static readonly MapRegistrationFrame Frame = new(Guid.NewGuid(), 17, 800, 600);
    private static readonly MapGridControlPoint[] Fit =
    [
        new(new(100, 100), 102, 217, "synthetic: NW"),
        new(new(400, 100), 117, 217, "synthetic: NE"),
        new(new(100, 400), 102, 202, "synthetic: SW"),
    ];
    private static readonly MapGridControlPoint[] Check = [new(new(400, 400), 117, 202, "synthetic: independent SE")];
    private static MapGridRegistration Registration() => MapGridRegistration.Create(Scope, Frame, Fit, Check);

    private static NavigationTopology Topology(GridCell? blocked = null, NavigationScope? scope = null)
    {
        scope ??= Scope;
        int h = scope.Grid.Height, w = scope.Grid.Width;
        var terrain = new int[h, w]; var elevation = new int[h, w]; var walk = new int[h, w];
        var coverage = new float[h, w];
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++) { terrain[r, c] = 3; walk[r, c] = 1; coverage[r, c] = 1; }
        if (blocked is { } b) walk[b.Row, b.Col] = 0;
        var model = new TerrainModel(32, h, w, new Dictionary<int, string>(), terrain, elevation,
            new int[h, w], walk, new Dictionary<string, object>());
        return NavigationTopology.Build(model, new NavGrid(new float[h, w], new ushort[h, w], coverage), scope);
    }

    [Fact]
    public void AbsoluteBtidControlsMapToRasterWithoutWorldTransformAndFeedPlanner()
    {
        var topology = Topology();
        var location = Registration().LocateCell(topology, Frame, new(200, 200), 1);
        Assert.Equal(MapGridLocationStatus.Success, location.Status);
        Assert.Equal(new GridCell(7, 7), location.Cell);
        Assert.Equal(0.05, location.UncertaintyCells, 8);
        Assert.True(new NavigationPlanner(topology).FindPath(location.Cell!.Value, new(10, 10)).Success);
    }

    [Theory]
    [InlineData(210, 200, 0)] // Exact half-cell tie.
    [InlineData(209, 200, 2)] // Error interval crosses the boundary.
    [InlineData(200, 200, 10)] // Half a cell of anchor uncertainty.
    public void UncertainCellIsRejectedWithoutSnapping(double x, double y, double error)
    {
        var result = Registration().LocateCell(Topology(), Frame, new(x, y), error);
        Assert.Equal(MapGridLocationStatus.AmbiguousCell, result.Status);
        Assert.Null(result.Cell);
    }

    [Fact]
    public void RejectsEveryDifferentCaptureIdentityIncludingSameSizePan()
    {
        var registration = Registration(); var topology = Topology();
        foreach (var frame in new[] { Frame with { Sequence = 18 }, Frame with { CaptureSession = Guid.NewGuid() },
                     Frame with { Width = 801 }, Frame with { Height = 601 } })
            Assert.Equal(MapGridLocationStatus.WrongFrame, registration.LocateCell(topology, frame, new(200, 200), 1).Status);
    }

    [Theory]
    [InlineData(50, 200, 0)]
    [InlineData(100, 200, 1)]
    public void DoesNotExtrapolateBeyondEvidenceHull(double x, double y, double error) =>
        Assert.Equal(MapGridLocationStatus.OutsideControlRegion,
            Registration().LocateCell(Topology(), Frame, new(x, y), error).Status);

    [Fact]
    public void NonWalkablePositionIsNotSnappedToANeighbor() =>
        Assert.Equal(MapGridLocationStatus.NotWalkable,
            Registration().LocateCell(Topology(new(7, 7)), Frame, new(200, 200), 1).Status);

    [Fact]
    public void RejectsDifferentAccountMapAndGrid()
    {
        foreach (var scope in new[] { Scope with { Uid = "other" }, Scope with { MapId = 42 },
                     Scope with { Grid = Scope.Grid with { OriginGx = 1 } } })
            Assert.Throws<ArgumentException>(() => Registration().LocateCell(Topology(scope: scope), Frame, new(200, 200), 1));
    }

    [Fact]
    public void RequiresIndependentValidationAndRejectsWrongCorrespondence()
    {
        Assert.Throws<ArgumentException>(() => MapGridRegistration.Create(Scope, Frame, Fit, []));
        Assert.Throws<ArgumentException>(() => MapGridRegistration.Create(Scope, Frame, Fit, [Fit[0]]));
        Assert.Throws<ArgumentException>(() => MapGridRegistration.Create(Scope, Frame, Fit, [Check[0] with { Gx = 118 }]));
        Assert.Throws<ArgumentException>(() => MapGridRegistration.Create(Scope, Frame, Fit,
            [Check[0] with { Source = "" }]));
    }

    [Fact]
    public void ResidualContributesToCellUncertainty()
    {
        var registration = MapGridRegistration.Create(Scope, Frame, Fit, [Check[0] with { Gx = 117.1 }]);
        Assert.Equal(0.1, registration.MaximumResidualCells, 8);
        Assert.Equal(MapGridLocationStatus.AmbiguousCell,
            registration.LocateCell(Topology(), Frame, new(209, 200), 0).Status);
    }

    [Fact]
    public void RejectsCollinearControlsAndInvalidInputs()
    {
        Assert.Throws<ArgumentException>(() => MapGridRegistration.Create(Scope, Frame,
            [Fit[0], Fit[1], Fit[2] with { Pixel = new(250, 100) }], Check));
        Assert.Throws<ArgumentException>(() => MapGridRegistration.Create(Scope, Frame with { CaptureSession = Guid.Empty }, Fit, Check));
        Assert.Throws<ArgumentException>(() => MapGridRegistration.Create(Scope, Frame,
            [Fit[0] with { Gx = double.NaN }, Fit[1], Fit[2]], Check));
        Assert.Throws<ArgumentOutOfRangeException>(() => Registration().LocateCell(Topology(), Frame, new(200, 200), double.NaN));
    }

    [Fact]
    public void StrictBtidLoadingRejectsClippingWhileVisualizationCroppingRemainsCompatible()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "registration-test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "synthetic.bin");
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(new byte[] { 66, 84, 73, 68 });
                writer.Write(2u); writer.Write(2u); writer.Write(41u); writer.Write(0u); writer.Write(1u);
                writer.Write(new byte[20]); writer.Write(2u);
                writer.Write((short)100); writer.Write((short)200);
                writer.Write((short)99); writer.Write((short)200);
            }
            var key = new MapKey(2, 41);
            var snapshot = new GameCacheSnapshot(root, "test-uid", "unused",
                new Dictionary<string, string> { ["OpenArea"] = path }) { Key = key };
            var masks = BtidNvdbParser.LoadBtidMasks(snapshot, key, Scope.Grid);
            Assert.True(masks["OpenArea"][19, 0]);
            Assert.Throws<InvalidDataException>(() => BtidNvdbParser.LoadBtidMasks(snapshot, key,
                Scope.Grid, rejectClippedCells: true));
            Assert.Throws<ArgumentException>(() => BtidNvdbParser.LoadBtidMasks(snapshot, new MapKey(2, 42), Scope.Grid));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void RegistrationSupportsMeasuredShearRatherThanAssumingScreenAxes()
    {
        MapGridControlPoint Shear(MapGridControlPoint p) => p with { Pixel = new(p.Pixel.X + 0.2 * p.Pixel.Y, p.Pixel.Y) };
        var registration = MapGridRegistration.Create(Scope, Frame, Fit.Select(Shear).ToArray(), Check.Select(Shear).ToArray());
        var result = registration.LocateCell(Topology(), Frame, new(240, 200), 1);
        Assert.Equal(MapGridLocationStatus.Success, result.Status);
        Assert.Equal(new GridCell(7, 7), result.Cell);
    }
}
