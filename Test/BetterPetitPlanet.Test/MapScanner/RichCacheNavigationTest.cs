using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class RichCacheNavigationTest(ITestOutputHelper output)
{
    public sealed class DiagnosticRenderFactAttribute : FactAttribute
    {
        public DiagnosticRenderFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BPP_NAV_CACHE_SNAPSHOT")) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BPP_NAV_DIAGNOSTIC_OUTPUT_DIR")))
                Skip = "Set BPP_NAV_CACHE_SNAPSHOT and BPP_NAV_DIAGNOSTIC_OUTPUT_DIR to render offline navigation diagnostic preview.";
        }
    }

    [DiagnosticRenderFact]
    public void RenderOfflineRichCachePerceptionPondsAndJumpEdgesDiagnostic()
    {
        string root = Path.GetFullPath(Environment.GetEnvironmentVariable("BPP_NAV_CACHE_SNAPSHOT")!);
        string outDir = Path.GetFullPath(Environment.GetEnvironmentVariable("BPP_NAV_DIAGNOSTIC_OUTPUT_DIR")!);
        Directory.CreateDirectory(outDir);

        string dir = Assert.Single(Directory.GetDirectories(Path.Combine(root, "Navmesh"), "Uid_*"));
        string uid = Path.GetFileName(dir)[4..];
        string file = Assert.Single(Directory.GetFiles(dir, "*.nav"));
        string[] parts = Path.GetFileNameWithoutExtension(file).Split('_');
        int scene = int.Parse(parts[1]);
        int mapId = int.Parse(parts[2]);

        var key = new MapKey(scene, mapId);
        var layerPaths = GameCacheSnapshotService.RequiredLayers
            .Select(layer => (Layer: layer, Path: Path.Combine(root, "BlockTerrainInfo", "Uid_" + uid, $"{key.Prefix}_{layer}.bin")))
            .Where(p => File.Exists(p.Path))
            .ToDictionary(p => p.Layer, p => p.Path, StringComparer.Ordinal);
        var tempSnap = new GameCacheSnapshot(root, uid, file, layerPaths, key);
        var btidCells = BtidNvdbParser.ReadLayers(tempSnap, key).Values.SelectMany(c => c);
        var s0Polys = BtidNvdbParser.ParseNvdb(GameCacheSnapshotService.ReadAllBytesShared(file), surface: 0, key: key);
        var grid = BtidNvdbParser.InferGrid(btidCells, s0Polys);
        var scope = new NavigationScope(uid, scene, mapId, grid);

        var map = OfflineNavigationMap.Load(root, scope, enableStepJumps: true, preferFreshUblkOnly: true);
        var bodies = PondPlanner.Cluster(map);

        // Pick a generic walkable start cell near the island center (zero hardcoded coordinates)
        var center = new GridCell(grid.Width / 2, grid.Height / 2);
        GridCell? start = null;
        int bestDist = int.MaxValue;
        for (int r = 0; r < map.Topology.Rows; r++)
        {
            for (int c = 0; c < map.Topology.Cols; c++)
            {
                var cell = new GridCell(c, r);
                if (!map.Topology.IsWalkable(cell) || map.Topology.GetSoftCost(cell) > 0f) continue;
                int d = cell.ManhattanDistance(center);
                if (d < bestDist)
                {
                    bestDist = d;
                    start = cell;
                }
            }
        }
        Assert.NotNull(start);

        var planner = new NavigationPlanner(map.Topology);
        var tour = bodies.Count > 0
            ? PondPlanner.Tour(planner, start.Value, bodies, bodies.Count)
            : Array.Empty<PondLeg>();

        // Audit actual vertical step deltas across adjacent (1-cell) and seam-separated (2-cell) walkable pairs
        var stepDeltaHist = new SortedDictionary<int, int>();
        var seamRejectReasons = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var jumpSamples = new List<string>();
        for (int r = 0; r < map.Topology.Rows; r++)
        {
            for (int c = 0; c < map.Topology.Cols; c++)
            {
                var a = new GridCell(c, r);
                if (!map.Topology.IsWalkable(a)) continue;
                float ha = map.Topology.GetCell(a)!.HeightMeters;
                foreach (var (dc, dr) in new[] { (1, 0), (0, 1) })
                {
                    var mid = new GridCell(c + dc, r + dr);
                    var far = new GridCell(c + 2 * dc, r + 2 * dr);
                    if (map.Topology.IsWalkable(mid))
                    {
                        float hb = map.Topology.GetCell(mid)!.HeightMeters;
                        float d = Math.Abs(hb - ha);
                        if (d > 0.20f && d <= 1.30f)
                        {
                            int cm = (int)Math.Round(d * 100);
                            stepDeltaHist[cm] = stepDeltaHist.GetValueOrDefault(cm) + 1;
                        }
                    }
                    else if (map.Topology.Contains(far) && map.Topology.IsWalkable(far))
                    {
                        float hb = map.Topology.GetCell(far)!.HeightMeters;
                        float d = Math.Abs(hb - ha);
                        if (d > 0.20f && d <= 1.30f)
                        {
                            int cm = (int)Math.Round(d * 100);
                            stepDeltaHist[cm] = stepDeltaHist.GetValueOrDefault(cm) + 1;
                            if (d <= 0.65f && !map.Topology.GetEdges(a).Any(e => e.Kind == NavigationEdgeKind.Jump && e.To == far))
                            {
                                var rawMid = map.Topology.GetRawEvidence(mid);
                                bool midCliff = map.Terrain!.CliffMaskGrid[mid.Row, mid.Col] != 0;
                                bool midHard = map.Perception!.HardColliders[mid.Row, mid.Col];
                                bool midWater = map.Perception.InlandWater[mid.Row, mid.Col];
                                float scA = map.Topology.GetSoftCost(a);
                                float scB = map.Topology.GetSoftCost(far);
                                float s1A = map.Surface1Coverage?[a.Row, a.Col] ?? 1f;
                                float s1B = map.Surface1Coverage?[far.Row, far.Col] ?? 1f;
                                var backA = new GridCell(a.Col - dc, a.Row - dr);
                                var backB = new GridCell(far.Col + dc, far.Row + dr);
                                float scBackA = map.Topology.Contains(backA) ? map.Topology.GetSoftCost(backA) : -1f;
                                float scBackB = map.Topology.Contains(backB) ? map.Topology.GetSoftCost(backB) : -1f;
                                string reason =
                                    midWater ? "mid_water" :
                                    midHard ? "mid_hard" :
                                    midCliff ? "mid_cliff" :
                                    rawMid.Coverage < 0.15f ? "mid_low_cov" :
                                    s1A < 0.35f || s1B < 0.35f ? "low_s1" :
                                    scA >= 1.5f || scB >= 1.5f ? "landing_soft_cost" :
                                    !map.Topology.IsWalkable(backA) || !map.Topology.IsWalkable(backB) ? "back_unwalkable" :
                                    scBackA >= 1.5f || scBackB >= 1.5f ? "back_soft_cost" :
                                    "other";
                                seamRejectReasons[reason] = seamRejectReasons.GetValueOrDefault(reason) + 1;
                            }
                        }
                    }
                }
                foreach (var e in map.Topology.GetEdges(a))
                {
                    if (e.Kind == NavigationEdgeKind.Jump && (e.To.Col > a.Col || e.To.Row > a.Row) && jumpSamples.Count < 12)
                    {
                        float hb = map.Topology.GetCell(e.To)!.HeightMeters;
                        jumpSamples.Add($"({a.Col},{a.Row})@{ha:F2}m->({e.To.Col},{e.To.Row})@{hb:F2}m (d={hb - ha:+0.00;-0.00}m)");
                    }
                }
            }
        }

        var (image, summary) = NavigationDiagnosticsRenderer.Render(map, bodies, tour, start, scale: 8);
        using (image)
        {
            string pngPath = Path.Combine(outDir, "rich_cache_nav_preview.png");
            string jsonPath = Path.Combine(outDir, "rich_cache_nav_summary.json");
            Assert.True(Cv2.ImWrite(pngPath, image));
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
            {
                Summary = summary,
                StartCell = start,
                StepDeltaCmHistogram = stepDeltaHist,
                SeamRejectReasons = seamRejectReasons,
                SampleJumpEdges = jumpSamples,
                WaterBodies = bodies.Select(b => new
                {
                    b.Id,
                    WaterCells = b.Water.Count,
                    StandCount = b.Stands.Count,
                    MinCol = b.Water.Min(w => w.Col),
                    MinRow = b.Water.Min(w => w.Row),
                    MaxCol = b.Water.Max(w => w.Col),
                    MaxRow = b.Water.Max(w => w.Row),
                }),
                Tour = tour.Select(l => new
                {
                    l.BodyId,
                    Stand = l.Stand.Cell,
                    l.Stand.Facing,
                    Edges = l.Path.Edges.Count,
                    Jumps = l.Path.Edges.Count(e => e.Kind == NavigationEdgeKind.Jump),
                    Cost = Math.Round(l.Path.Cost, 2),
                }),
            }, new JsonSerializerOptions { WriteIndented = true }));

            output.WriteLine($"DIAGNOSTIC_PREVIEW={pngPath}");
            output.WriteLine($"MAP={summary.MapKeyPrefix} UID={summary.Uid} GRID={summary.Cols}x{summary.Rows} UBLK={summary.UsedUblk} STALE_UBLK_SKIPPED={summary.SkippedStaleUblk}");
            output.WriteLine($"WALKABLE={summary.WalkableCells} WATER={summary.WaterCells} HARD_S0_RED={summary.HardColliderCells} SOFT_S1_PINK={summary.Surface1ClearanceCells} FURNITURE={summary.FurniturePriorCells} FLOWERS={summary.FlowerCells} BUFFERS={summary.SoftBufferCells} FP_FLOWER={summary.FalseHardOnFlowerCells} FP_BUF={summary.FalseHardOnBufferCells}");
            output.WriteLine($"PONDS={summary.WaterBodyCount} STANDS={summary.ReachableStandCount} JUMP_PAIRS={summary.JumpEdgePairCount} TOUR_LEGS={summary.PlannedTourLegs} TOUR_JUMPS={tour.Sum(l => l.Path.Edges.Count(e => e.Kind == NavigationEdgeKind.Jump))}");
            output.WriteLine("STEP_DELTA_CM=" + string.Join(", ", stepDeltaHist.Select(kv => $"{kv.Key}cm:{kv.Value}")));
            output.WriteLine("SEAM_REJECTS=" + string.Join(", ", seamRejectReasons.Select(kv => $"{kv.Key}:{kv.Value}")));
            output.WriteLine("JUMP_SAMPLES=" + string.Join(" | ", jumpSamples));
        }

        Assert.Equal(0, summary.FalseHardOnFlowerCells);
        Assert.Equal(0, summary.FalseHardOnBufferCells);
        Assert.True(summary.WaterBodyCount > 0);
        Assert.True(summary.HardColliderCells > 0);
    }
    [NavigationRealCacheTest.LocalCacheFact]
    public void CapturedSnapshotUsesDualSurfacesWaterAndFurnitureInActualNavigation()
    {
        string root = Environment.GetEnvironmentVariable("BPP_NAV_CACHE_SNAPSHOT")!;
        string dir = Assert.Single(Directory.GetDirectories(Path.Combine(root, "Navmesh"), "Uid_*"));
        string uid = Path.GetFileName(dir)[4..];
        string file = Assert.Single(Directory.GetFiles(dir, "*.nav"));
        string[] parts = Path.GetFileNameWithoutExtension(file).Split('_');
        var scope = new NavigationScope(uid, int.Parse(parts[1]), int.Parse(parts[2]), new WorldGrid());
        var map = OfflineNavigationMap.Load(root, scope);
        var p = Assert.IsType<RichCachePerception>(map.Perception);
        Assert.Contains(true, p.HardColliders.Cast<bool>());
        Assert.Contains(true, p.FurniturePriors.Cast<bool>());
        Assert.Contains(true, p.Flowers.Cast<bool>());
        Assert.Contains(true, p.SoftBuffers.Cast<bool>());
        int count = 0;
        for (int r = 0; r < map.Topology.Rows; r++)
            for (int c = 0; c < map.Topology.Cols; c++)
            {
                if (p.InlandWater[r, c]) { count++; Assert.False(map.Topology.IsWalkable(new(c, r))); }
                if (p.HardColliders[r, c]) Assert.False(map.Topology.IsWalkable(new(c, r)));
                var raw = map.Topology.GetRawEvidence(new(c, r));
                if ((p.Flowers[r, c] || p.SoftBuffers[r, c]) && raw.Coverage >= .75f)
                    Assert.True(map.Topology.IsWalkable(new(c, r)));
            }
        string fishing = Path.Combine(root, "BlockTerrainInfo", "Uid_" + uid, $"{scope.Scene}_{scope.MapId}_Fishing.bin");
        Assert.True(count > BtidNvdbParser.ParseBtid(File.ReadAllBytes(fishing)).Length);
    }

    private static (NavGrid Nav, Dictionary<string, bool[,]> Layers, byte[,] Ground) Flat(int rows = 7, int cols = 7)
    {
        var nav = new NavGrid(new float[rows, cols], new ushort[rows, cols], new float[rows, cols], new float[rows, cols]);
        var layers = GameCacheSnapshotService.RequiredLayers.ToDictionary(s => s, _ => new bool[rows, cols]);
        var ground = new byte[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                nav.Coverage[r, c] = nav.Surface1Coverage![r, c] = 1;
                nav.Flags[r, c] = 1; layers["OpenArea"][r, c] = true; ground[r, c] = 2;
            }
        return (nav, layers, ground);
    }

    [Fact]
    public void NativeFiveCentimeterDualSurfaceHolesCatchSubcellTrunkAndPreserveGrid()
    {
        var grid = new WorldGrid(0, 0, 7, 7, OriginGx: 0, OriginGz: 0);
        var nav = BtidNvdbParser.RasterizeDualSurfaceNavmesh(Nvdb(.13, .20), grid);
        Assert.InRange(nav.Coverage[3, 3], .35f, .9499f);
        Assert.True(nav.Surface1Coverage![3, 3] < nav.Coverage[3, 3]);
        Assert.Equal(4, nav.SubcellScale);
        Assert.Contains((byte)2, nav.SubcellColliderMap!.Cast<byte>());
        Assert.Equal(1, nav.Coverage[1, 1]);
        var (_, layers, ground) = Flat();
        var perception = RichCachePerception.Build(ground, new bool[7, 7], nav, layers);
        Assert.True(perception.HardColliders[3, 3]);
        Assert.False(perception.HardColliders[1, 1]);
    }

    [Fact]
    public void AbsentSecondSurfaceFallsBackButMalformedSecondSurfaceFailsClosed()
    {
        var grid = new WorldGrid(0, 0, 7, 7, OriginGx: 0, OriginGz: 0);
        var nav = BtidNvdbParser.RasterizeDualSurfaceNavmesh(Nvdb(.13), grid);
        Assert.Null(nav.Surface1Coverage);
        Assert.InRange(nav.Coverage[3, 3], .35f, .9499f);
        var bytes = Nvdb(.13, .20);
        Assert.Throws<InvalidDataException>(() => BtidNvdbParser.RasterizeDualSurfaceNavmesh(bytes[..^300], grid));
    }

    [Theory]
    [InlineData(8)] [InlineData(16)]
    public void AreaFlagsRemainWalkableAndNeverBecomeFurnitureOrHardObstaclesByThemselves(ushort flag)
    {
        var (nav, layers, ground) = Flat();
        nav.Flags[3, 3] = flag;
        var p = RichCachePerception.Build(ground, new bool[7, 7], nav, layers);
        var snapshot = new GameCacheSnapshot("unused", "123", "unused.nav", new Dictionary<string, string>());
        var fused = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, layers);
        var scope = new NavigationScope("123", 2, 31, new WorldGrid(Width: 7, Height: 7));
        Assert.True(NavigationTopology.Build(fused.Model, nav, scope, perception: p).IsWalkable(new(3, 3)));
        Assert.False(p.HardColliders[3, 3]);
        Assert.False(p.FurniturePriors[3, 3]);
        Assert.Equal(flag == 16, p.Flowers[3, 3]);
        Assert.Equal(flag == 8, p.SoftBuffers[3, 3]);
    }

    [Fact]
    public void SurfaceOneOnlySafetyDilationIsSoftAndGenuineGeometryStillBlocksInsideAreaEight()
    {
        var (nav, layers, ground) = Flat();
        nav.Flags[3, 3] = 8; nav.Coverage[3, 3] = .8f; nav.Surface1Coverage![3, 3] = .6f;
        nav.Surface1Coverage[1, 1] = .7f;
        var p = RichCachePerception.Build(ground, new bool[7, 7], nav, layers);
        Assert.True(p.HardColliders[3, 3]);
        Assert.False(p.HardColliders[1, 1]);
        Assert.True(p.Surface1Clearance![1, 1]);
        Assert.True(p.SoftCosts[1, 1] >= 1.5f);
    }

    [Fact]
    public void ModalFlowerEdgeBleedRemainsPassableAsInReferenceFuser()
    {
        var (nav, layers, ground) = Flat();
        nav.Flags[3, 3] = 16; nav.Coverage[3, 3] = .8f; nav.Surface1Coverage![3, 3] = .6f;
        layers["OpenArea"][3, 3] = false;
        var snapshot = new GameCacheSnapshot("unused", "123", "unused.nav", new Dictionary<string, string>());
        var fused = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, layers);
        Assert.True(fused.Perception!.Flowers[3, 3]);
        Assert.False(fused.Perception.HardColliders[3, 3]);
        Assert.False(fused.Perception.FurniturePriors[3, 3]);
        Assert.Equal(1, fused.Model.WalkableGrid[3, 3]);
        var scope = new NavigationScope("123", 2, 31, new WorldGrid(Width: 7, Height: 7));
        Assert.True(NavigationTopology.Build(fused.Model, nav, scope, perception: fused.Perception).IsWalkable(new(3, 3)));
    }

    [Fact]
    public void SmallNativeVoxelCutoutIsNotLostByCellCoverageAggregation()
    {
        var (nav, layers, ground) = Flat();
        var sub = new byte[28, 28]; sub[12, 12] = 2;
        nav = nav with { SubcellColliderMap = sub, SubcellScale = 4 };
        nav.Coverage[3, 3] = .98f; nav.Surface1Coverage![3, 3] = .90f;
        Assert.True(RichCachePerception.Build(ground, new bool[7, 7], nav, layers).HardColliders[3, 3]);
    }

    [Fact]
    public void RiverBankEnclosureAndFishingSeedRestoreConnectedSubmergedWaterOnly()
    {
        var (nav, layers, ground) = Flat(12, 12);
        for (int r = 2; r <= 6; r++)
            for (int c = 2; c <= 6; c++)
            {
                layers["RiverBank"][r, c] = r is 2 or 6 || c is 2 or 6;
                if (r is > 2 and < 6 && c is > 2 and < 6) layers["OpenArea"][r, c] = false;
            }
        nav.Height[6, 4] = nav.Height[7, 4] = nav.Height[8, 4] = -.56f;
        nav.Height[10, 10] = -.56f; // Disconnected submerged component must not turn into water.
        layers["Fishing"][1, 9] = true;
        nav.Height[2, 9] = -.56f;
        var water = GameCacheTerrainFuser.DetectInlandWater(ground, nav, layers);
        Assert.True(water[3, 3]); Assert.True(water[5, 5]);
        Assert.True(water[7, 4]); Assert.True(water[8, 4]);
        Assert.True(water[1, 9]); Assert.True(water[2, 9]);
        Assert.False(water[10, 10]); Assert.False(water[0, 0]);
    }

    [Fact]
    public void FurniturePriorExcludesWaterBanksCliffsFlowersPavingAndHardHoles()
    {
        var (nav, layers, ground) = Flat(15, 15);
        foreach (var (r, c) in new[] { (3, 3), (3, 7), (3, 11), (7, 3), (7, 7), (11, 11) })
            layers["OpenArea"][r, c] = false;
        var water = new bool[15, 15]; water[3, 3] = true;
        layers["Cliff"][3, 7] = true;
        nav.Flags[3, 11] = 16;
        nav.Coverage[7, 3] = .8f; nav.Surface1Coverage![7, 3] = .6f;
        var p = RichCachePerception.Build(ground, water, nav, layers);
        Assert.False(p.FurniturePriors[3, 3]); Assert.False(p.FurniturePriors[3, 7]);
        Assert.False(p.FurniturePriors[3, 11]); Assert.False(p.FurniturePriors[7, 3]);
        Assert.True(p.FurniturePriors[7, 7]); Assert.True(p.FurniturePriors[11, 11]);
        Assert.True(p.SoftCosts[7, 7] >= 6);
    }

    [Fact]
    public void AStarProactivelyAvoidsFurnitureButCanTraverseItWhenNoAlternativeExists()
    {
        var (nav, layers, ground) = Flat(7, 9);
        for (int c = 3; c <= 5; c++) layers["OpenArea"][3, c] = false;
        var snapshot = new GameCacheSnapshot("unused", "123", "unused.nav", new Dictionary<string, string>());
        var fused = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, layers);
        var scope = new NavigationScope("123", 2, 31, new WorldGrid(Width: 9, Height: 7));
        var topology = NavigationTopology.Build(fused.Model, nav, scope, perception: fused.Perception);
        var path = new NavigationPlanner(topology).FindPath(new(1, 3), new(7, 3));
        Assert.True(path.Success);
        Assert.DoesNotContain(path.Cells, c => c.Row == 3 && c.Col is >= 3 and <= 5);
        Assert.True(topology.IsWalkable(new(4, 3)));
        // Restrict ground to a single row; soft evidence must not destroy reachability.
        for (int r = 0; r < 7; r++)
            for (int c = 0; c < 9; c++) if (r != 3) fused.Model.WalkableGrid[r, c] = 0;
        topology = NavigationTopology.Build(fused.Model, nav, scope, perception: fused.Perception);
        Assert.True(new NavigationPlanner(topology).FindPath(new(1, 3), new(7, 3)).Success);
    }

    [Fact]
    public void UblkAbsentOrMalformedFallsBackAndFieldsSixSevenEightRetainTheirLattices()
    {
        Assert.Null(UblkTerrainParser.TryParseFile(null, new WorldGrid()));
        Assert.False(UblkTerrainParser.TryReadHeader(new byte[40], out _));
        Assert.Throws<InvalidDataException>(() => UblkTerrainParser.Parse(new byte[40], new WorldGrid()));
        var parsed = UblkTerrainParser.Parse(Ublk(), new WorldGrid(0, 0, 8, 8));
        Assert.Equal(1, parsed.ChunkCount);
        Assert.Equal(2, parsed.VertexElevation[4, 0]);
        Assert.Equal(1, parsed.VertexWater[4, 0]);
        Assert.Equal(9, parsed.CellRoad[4, 0]);
        Assert.True(parsed.VertexCovered[4, 0]);
        Assert.False(parsed.VertexCovered[0, 0]);
        var (nav, layers, ground) = Flat(8, 8);
        var p = RichCachePerception.Build(ground, new bool[8, 8], nav, layers, parsed);
        Assert.True(p.InlandWater[4, 0]);
        Assert.False(p.InlandWater[0, 0]);
        // Partial UBLK coverage must retain existing BTID water outside the chunk.
        var fallback = new bool[8, 8]; fallback[0, 0] = true;
        Assert.True(RichCachePerception.Build(ground, fallback, nav, layers, parsed).InlandWater[0, 0]);
    }

    [Fact]
    public void OptionalUblkRejectsWrongIdentityAndMalformedFilesAndRetainsMissingWaterEvidence()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "rich-cache-tests", Guid.NewGuid().ToString("N"));
        string dir = Path.Combine(root, "SceneCache", "SceneUgcCache");
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "terrain.cache");
            File.WriteAllBytes(path, Ublk());
            Assert.Equal(path, UblkTerrainParser.FindMatchingFile(root, new MapKey(2, 31), "123"));
            Assert.Null(UblkTerrainParser.FindMatchingFile(root, new MapKey(2, 32), "123"));
            Assert.Null(UblkTerrainParser.FindMatchingFile(root, new MapKey(2, 31), "456"));
            File.WriteAllBytes(path, new byte[40]);
            Assert.Null(UblkTerrainParser.TryParseFile(path, new WorldGrid()));
            File.WriteAllBytes(path, Ublk()[..^5]);
            Assert.Null(UblkTerrainParser.TryParseFile(path, new WorldGrid()));
            var parsed = UblkTerrainParser.Parse(Ublk(), new WorldGrid(0, 0, 8, 8));
            var (nav, layers, ground) = Flat(8, 8);
            var fallback = new bool[8, 8]; fallback[4, 0] = true;
            // Elevation-only chunks cannot replace BTID water with default zeroes.
            parsed = parsed with { VertexWater = new byte[8, 8], WaterCovered = new bool[8, 8] };
            Assert.True(RichCachePerception.Build(ground, fallback, nav, layers, parsed).InlandWater[4, 0]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void StaleUblkDetectionPrefersFreshNvdbAndBtid()
    {
        var now = new DateTime(2026, 12, 12, 12, 40, 0, DateTimeKind.Utc);
        Assert.True(OfflineNavigationMap.IsUblkFresh(now, now, now));
        Assert.True(OfflineNavigationMap.IsUblkFresh(now, now, now.AddSeconds(-3)));
        Assert.False(OfflineNavigationMap.IsUblkFresh(now, now, now.AddMinutes(-30)));
        Assert.False(OfflineNavigationMap.IsUblkFresh(now.AddMinutes(-30), now, now.AddMinutes(-10)));
    }

    private static byte[] Ublk()
    {
        static byte[] Field(byte tag, byte[] value) => new[] { tag, (byte)value.Length }.Concat(value).ToArray();
        byte[] chunk = Field(10, [8, 0, 16, 0])
            .Concat(Field(50, Enumerable.Repeat((byte)2, 25).ToArray()))
            .Concat(Field(58, Enumerable.Repeat((byte)1, 25).ToArray()))
            .Concat(Field(66, Enumerable.Repeat((byte)9, 16).ToArray())).ToArray();
        using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("UBLK")); w.Write(31u); w.Write(2u); w.Write(123u);
        w.Write(new byte[20]); w.Write((uint)(chunk.Length + 2)); w.Write(Field(10, chunk));
        return ms.ToArray();
    }

    // Synthetic cell-edge aligned 7x7 NVDB covering [0,7]x[0,7] with a central trunk cutout at cell (3,3) center (3.5,3.5).
    private static byte[] Nvdb(params double[] radii)
    {
        using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("NVDB")); w.Write(31u); w.Write(0u); w.Write(0u); w.Write((uint)radii.Length);
        foreach (double radius in radii)
        {
            double d = radius / .6;
            var rects = new[] { (0.0, 0.0, 7.0, 3.5 - d), (0.0, 3.5 + d, 7.0, 7.0),
                (0.0, 3.5 - d, 3.5 - d, 3.5 + d), (3.5 + d, 3.5 - d, 7.0, 3.5 + d) };
            using var tile = new MemoryStream(); using (var tw = new BinaryWriter(tile, Encoding.UTF8, true))
            {
                var header = new byte[72]; Encoding.ASCII.GetBytes("VAND").CopyTo(header, 0);
                BitConverter.GetBytes(16).CopyTo(header, 4); BitConverter.GetBytes(4).CopyTo(header, 20);
                BitConverter.GetBytes(16).CopyTo(header, 24); tw.Write(header);
                foreach (var (x0, y0, x1, y1) in rects)
                    foreach (var (x, y) in new[] { (x0, y0), (x1, y0), (x1, y1), (x0, y1) })
                    { tw.Write((float)(x * .6)); tw.Write(0f); tw.Write((float)((7.0 - y) * .6)); }
                for (int i = 0; i < 4; i++)
                {
                    var poly = new byte[32];
                    for (int j = 0; j < 4; j++) BitConverter.GetBytes((ushort)(i * 4 + j)).CopyTo(poly, j * 2);
                    poly[24] = 1; poly[28] = 4; tw.Write(poly);
                }
            }
            byte[] tb = tile.ToArray(); byte[] name = Encoding.ASCII.GetBytes("NavmeshSurface");
            w.Write((uint)(4 + name.Length + 4 + 4 + tb.Length + 16)); w.Write((uint)name.Length); w.Write(name);
            w.Write(1u); w.Write((uint)tb.Length); w.Write(tb); w.Write(new byte[16]);
        }
        return ms.ToArray();
    }
}
