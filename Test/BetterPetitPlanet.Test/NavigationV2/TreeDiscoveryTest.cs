using System.Collections.Immutable;
using BetterPetitPlanet.GameTask.Common.Yolo;
using Cache = BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;
using BetterPetitPlanet.GameTask.Navigation.V2;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.GameTask.Patrol.Trees;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.NavigationV2;

public class TreeDiscoveryTest(ITestOutputHelper output)
{
    private static TreeCandidate Tree(int x, int y, int layer = 0) =>
        new($"{x},{y}", new(x, y), layer, [new(x, y, layer)], .6, "fixture");

    [Theory]
    [InlineData(1, 0, false, false)] // .30 m
    [InlineData(2, 0, false, true)]  // .90 m
    [InlineData(3, 0, false, true)]  // 1.50 m
    [InlineData(4, 0, false, false)] // 2.10 m
    [InlineData(3, 1, false, false)]
    [InlineData(3, 0, true, false)]
    public void DistanceIsMeasuredFromFootprintBoundaryAndRequiresRetreat(
        int gap, int layer, bool blockedExit, bool expected)
    {
        var tree = Tree(2, 4) with { Footprint = [new(2, 4, 0), new(3, 4, 0)] };
        CellId start = new(3 + gap, 4, layer), exit = new(start.Col + 1, 4, layer);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(10, 8), [Fixture.Cell(start), Fixture.Cell(exit)], []);
        var view = Fixture.Empty(grid);
        if (blockedExit) view = view with { Blocked = [exit] };
        var ring = ChopRing.DefaultPreliminary;
        Assert.False(ring.IsCalibrated);
        var (stands, skipped) = new TreeStandPlanner().OrderTrees(grid, view, start, [tree], ring, default);
        if (!expected)
        {
            Assert.Empty(stands);
            Assert.Equal(tree, Assert.Single(skipped));
            return;
        }
        var stand = Assert.Single(stands);
        Assert.Equal((gap - .5) * .6, stand.DistanceM, 8);
        Assert.Equal(new NavGoal(start, 1.15, false, 270), stand.Goal);
        Assert.Empty(skipped);
    }

    [Fact]
    public void MeleeStandsUseTrunkCenterAndPreferTheSouthSide()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(12, 12), Fixture.Rectangle(12, 12), []);
        var tree = Tree(6, 6) with { Footprint = [new(6, 6, 0), new(6, 5, 0)] };
        var (stands, _) = new TreeStandPlanner().OrderTrees(grid, Fixture.Empty(grid), new(3, 6, 0),
            [tree], ChopRing.CalibratedMelee, default);
        var stand = Assert.Single(stands);
        Assert.InRange(stand.DistanceM, .55, .91);
        Assert.InRange(Math.Abs(NavMath.Wrap180(stand.TrunkYawDeg)), 0, 60);
        Assert.Equal(.70, stand.Goal.ToleranceCells);
    }

    [Theory]
    [InlineData("water")]
    [InlineData("cliff")]
    [InlineData("dock")]
    [InlineData("narrow")]
    [InlineData("seam")]
    [InlineData("stair")]
    [InlineData("obstacle")]
    [InlineData("disconnected")]
    public void UnsafeOrUnreachableStandIsSkipped(string reason)
    {
        var stand = Fixture.Cell(new(4, 3, 0));
        stand = reason switch
        {
            "water" => stand with { Tags = Region.Water, Surface = Surface.Blocked },
            "cliff" => stand with { Tags = Region.Cliff, Surface = Surface.Blocked },
            "dock" => stand with { Tags = Region.Dock },
            "narrow" => stand with { Narrow = true },
            "seam" => stand with { StepSeam = true, Surface = Surface.Blocked },
            "stair" => stand with { StairOnly = true },
            _ => stand
        };
        CellId entrance = new(5, 3, 0), isolated = new(8, 3, 0);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(10, 8),
            [stand, Fixture.Cell(entrance), Fixture.Cell(isolated)], []);
        var obstacles = Fixture.Empty(grid);
        if (reason == "obstacle") obstacles = obstacles with { Blocked = [stand.Id] };
        var result = new TreeStandPlanner().OrderTrees(grid, obstacles,
            reason == "disconnected" ? isolated : entrance, [Tree(1, 3)], ChopRing.DefaultPreliminary, default);
        Assert.Empty(result.Stands);
        Assert.Single(result.Skipped);
    }

    [Fact]
    public void ScatteredTreesFollowNearestReachableStandWithFourPickupQuadrants()
    {
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(36, 28), Fixture.Rectangle(36, 28), []);
        TreeCandidate a = Tree(6, 6), b = Tree(17, 12), c = Tree(30, 22);
        var result = new TreeStandPlanner().OrderTrees(grid, Fixture.Empty(grid), new(1, 4, 0),
            [c, a, b], ChopRing.DefaultPreliminary, default);
        Assert.Empty(result.Skipped);
        Assert.Equal(new[] { a, b, c }, result.Stands.Select(s => s.Tree));
        foreach (var stand in result.Stands)
        {
            var p = stand.Tree.Trunk;
            var goal = stand.Goal;
            Assert.InRange(stand.DistanceM, .9, 2);
            Assert.Equal(NavMath.Bearing(p.Col - goal.Cell.Col, p.Row - goal.Cell.Row), goal.FacingDeg);
            Assert.Equal(4, stand.PickupRing.Select(g => (g.Cell.Col < p.Col, g.Cell.Row < p.Row)).Distinct().Count());
            Assert.All(stand.PickupRing, g =>
            {
                Assert.DoesNotContain(g.Cell, stand.Tree.Footprint);
                Assert.Equal(stand.Tree.Layer, g.Cell.Layer);
            });
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(24)]
    public void AtlasUsesRegisteredScaleOffsetAndSeasonalBlobs(int scale)
    {
        var atlas = new Atlas("fixture", new string('A', 64), scale, new(-3, -2), 0);
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(60, 18) with { Atlas = atlas },
            Fixture.Rectangle(60, 18), []);
        using var image = new Mat(20 * scale, 64 * scale, MatType.CV_8UC3, new Scalar(80, 110, 80));
        var trees = Enumerable.Range(0, 6).Select(i => Tree(5 + i * 9, 9)).ToImmutableArray();
        Scalar[] crowns = [new(32, 190, 50), new(30, 178, 230), new(40, 48, 205), new(242, 243, 240)];
        for (int i = 0; i < crowns.Length; i++)
            Cv2.Circle(image, new Point((8 + 9 * i) * scale, (i % 2 == 0 ? 9 : 11) * scale),
                scale, crowns[i], -1);
        Cv2.Line(image, new Point(44 * scale, 8 * scale), new Point(44 * scale, 11 * scale),
            Scalar.All(145), Math.Max(1, scale / 6));
        // A wide path on a textured background is not a crown.
        Cv2.Rectangle(image, new Rect(50 * scale, 8 * scale, 6 * scale, 3 * scale), crowns[1], -1);
        var filter = new AtlasCanopyFilter(atlasLoader: _ => image.Clone());
        var retained = filter.FilterCanopies(grid, trees, default);
        Assert.Equal(trees.Take(4).Select(t => t.Id), retained.Select(t => t.Id));
        Assert.All(retained, t => Assert.True(t.Confidence > .6));
        var permissive = new AtlasCanopyFilter(atlasLoader: _ => image.Clone(), retainUnrenderedFlora: true);
        var pending = permissive.FilterCanopies(grid, trees, default);
        Assert.Equal(trees.Select(t => t.Id), pending.Select(t => t.Id));
        Assert.All(pending.Skip(4), t => Assert.Equal(.35, t.Confidence));
        Assert.Equal(trees, new AtlasCanopyFilter(atlasLoader: _ => null).FilterCanopies(grid, trees, default));
    }

    private static readonly Arrival Stand = new(new(new(5, 8, 0), 1.15, false, 0),
        Fixture.Frame(new(5, 8, 0)), null, 0, true);

    private static YoloDetection Box(string key, float confidence = .9f, double center = .5) =>
        new(YoloModelKind.Tree, 0, key, key, confidence, 0, 0, 0, 0, center - .1, .2, .2, .45, "");

    [Theory]
    [InlineData("tree_mature", true)]
    [InlineData("tree_medium", false)]
    [InlineData("tree_sapling", false)]
    [InlineData("bamboo", true)]
    [InlineData("cactus", true)]
    [InlineData("TREE_MATURE", false)]
    public async Task OnlyConsistentMatureTreeIsAuthorized(string key, bool expected)
    {
        int n = 0;
        var filter = new AtlasCanopyFilter(detect: _ =>
            ValueTask.FromResult<TreeDetectionFrame?>(new($"frame-{++n}", [Box(key)])));
        Assert.Equal(expected, await filter.VerifyMatureAsync(Tree(5, 5), Stand, default));
        if (expected) Assert.Equal(3, n);
    }

    [Fact]
    public async Task BottomClippedMediumTreeDoesNotVetoMatureTarget()
    {
        int n = 0;
        var clippedMedium = new YoloDetection(YoloModelKind.Tree, 1, "tree_medium", "tree_medium", 0.85f,
            0, 0, 0, 0, 0.40, 0.72, 0.20, 0.26, "");
        var mature = Box("tree_mature", 0.88f, 0.50);
        var filter = new AtlasCanopyFilter(detect: _ =>
            ValueTask.FromResult<TreeDetectionFrame?>(new($"frame-{++n}", [clippedMedium, mature])));
        Assert.True(await filter.VerifyMatureAsync(Tree(5, 5), Stand, default));
        Assert.Equal(3, n);
    }

    [Theory]
    [InlineData(.55f, true)]
    [InlineData(.50f, true)]
    [InlineData(.49f, true)]
    [InlineData(.45f, true)]
    [InlineData(.44f, false)]
    [InlineData(.30f, false)]
    public async Task MatureTreeRequiresCalibratedConfidence(float confidence, bool expected)
    {
        int n = 0;
        var filter = new AtlasCanopyFilter(detect: _ =>
            ValueTask.FromResult<TreeDetectionFrame?>(new($"frame-{++n}", [Box("tree_mature", confidence)])));
        Assert.Equal(expected, await filter.VerifyMatureAsync(Tree(5, 5), Stand, default));
        if (expected) Assert.Equal(3, n);
    }

    [Fact]
    public async Task RejectsMissingModelLowConfidenceAmbiguityWrongBearingAndFrameChanges()
    {
        var tree = Tree(5, 5);
        Assert.False(await new AtlasCanopyFilter().VerifyMatureAsync(tree, Stand, default));
        Assert.False(await new AtlasCanopyFilter(detect: _ => throw new InvalidOperationException())
            .VerifyMatureAsync(tree, Stand, default));
        var mature = Box("tree_mature");
        await Reject(_ => [mature with { Confidence = .3f }]);
        await Reject(_ => [mature, Box("bamboo")]);
        await Reject(_ => [Box("tree_mature", center: .75)]);
        await Reject(i => i == 2 ? [] : [mature]);
        await Reject(i => i == 2 ? [Box("tree_medium")] : [mature]);
        await Reject(i => [Box("tree_mature", center: i == 2 ? .56 : .49)]);
        await Reject(_ => [mature], true);
        await Reject(_ => [mature], target: Tree(8, 8));

        async Task Reject(Func<int, YoloDetection[]> items, bool frozen = false, TreeCandidate? target = null)
        {
            int n = 0;
            var filter = new AtlasCanopyFilter(detect: _ =>
            {
                n++;
                return ValueTask.FromResult<TreeDetectionFrame?>(new(frozen ? "same" : $"frame-{n}", items(n)));
            });
            Assert.False(await filter.VerifyMatureAsync(target ?? tree, Stand, default));
        }
    }

    [Fact]
    public void DualSurfaceExtractionSeparatesCloseCoresAndRejectsWaterBuildingsAndPureMargins()
    {
        const int w = 24, h = 12;
        var grid = GridEdgeBuilder.Build(Fixture.Metadata(w, h), Fixture.Rectangle(w, h), []);
        var sub = new byte[h * 4, w * 4];
        var c0 = new float[h, w];
        var c1 = new float[h, w];
        var nav = new Cache.NavGrid(new float[h, w], new ushort[h, w], c0, c1, sub, 4);
        var perception = new Cache.RichCachePerception(new bool[h, w], new bool[h, w], new bool[h, w],
            new bool[h, w], new bool[h, w], new float[h, w]);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++) c0[y, x] = c1[y, x] = 1;
        for (int x = 3; x <= 5; x++)
        {
            c0[5, x] = .75f;
            c1[5, x] = .6f;
            sub[21, x * 4 + 1] = sub[21, x * 4 + 2] = 2;
            sub[21, x * 4] = sub[21, x * 4 + 3] = 1;
        }
        perception.InlandWater[5, 7] = true;
        // Leave one dry cell between the independent pair and the water test.
        c0[5, 7] = .75f;
        c1[5, 7] = .6f;
        sub[21, 29] = sub[21, 30] = 2;
        sub[21, 3 * 4 + 3] = sub[21, 4 * 4] = 2;
        for (int x = 10; x < 17; x++)
        {
            c0[5, x] = .5f;
            c1[5, x] = .3f;
            for (int j = 0; j < 4; j++) sub[21, x * 4 + j] = 2;
        }
        c1[7, 8] = .5f;
        sub[29, 33] = 1;
        var result = IslandObjectAnchorSource.Extract(grid, nav, perception, default);
        Assert.Equal(2, result.Length);
        Assert.Equal(2, result[0].Footprint.Length);
        Assert.Equal(new GridPoint(3.5, 4.875), result[0].Trunk);
        Assert.Single(result[1].Footprint);
        Assert.Empty(IslandObjectAnchorSource.Extract(grid, nav with { Surface1Coverage = null }, perception, default));
    }

    [IslandFact]
    public async Task IslandAnchorsCanBeFilteredAndPlannedWhenCacheExists()
    {
        string id = IslandFactAttribute.LatestMapId;
        var source = new IslandCacheNavMapSource();
        var maps = new CompositeNavMapSource();
        var grid = await maps.LoadAsync(id);
        var anchors = new IslandObjectAnchorSource(source).FindCandidates(grid.Metadata.Key, default);
        output.WriteLine($"anchors={anchors.Length} atlas={grid.Metadata.Atlas?.PixelsPerCell}");
        output.WriteLine(string.Join(", ", anchors.GroupBy(a => a.Footprint.Length).Select(g => $"{g.Key}={g.Count()}")));
        var entrance = grid.Metadata.Entrance!;
        var start = NavMath.Round(entrance.Point, entrance.Layer, grid.Metadata.Spec);
        output.WriteLine($"start={start} edges={grid.EdgesFrom(start).Length}");
        Assert.NotEmpty(anchors);
        Assert.All(anchors, tree => Assert.InRange(tree.Footprint.Length, 1, 6));
        var candidates = new AtlasCanopyFilter(maps).FilterCanopies(grid, anchors, default);
        var (stands, skipped) = new TreeStandPlanner().OrderTrees(grid, Fixture.Empty(grid), start,
            candidates, ChopRing.DefaultPreliminary, default);
        output.WriteLine($"retained={candidates.Length} stands={stands.Length} skipped={skipped.Length}");
        output.WriteLine($"uncertain={candidates.Count(t => t.Confidence < .4)}");
        output.WriteLine($"navmesh={source.DiscoverEligibleSets().First(s => s.MapKey.Prefix == id).LastWriteUtc.ToLocalTime():s}");
        if (grid.Metadata.Atlas is { } atlas && maps.TryGetAtlasImagePath(atlas.AssetId, out string path))
            output.WriteLine($"atlas timestamp={File.GetLastWriteTime(path):s}");
        Assert.NotEmpty(stands);
        Assert.Equal(candidates.Length, stands.Length + skipped.Length);
    }
}
