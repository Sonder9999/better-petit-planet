using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.MapScanner;

/// <summary>Opt-in READ-ONLY local cache test. Never discovers processes, captures frames, or sends input.</summary>
public sealed class NavigationRealCacheTest(ITestOutputHelper output)
{
    public sealed class LocalCacheFactAttribute : FactAttribute
    {
        public LocalCacheFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BPP_NAV_CACHE_SNAPSHOT")))
                Skip = "Set BPP_NAV_CACHE_SNAPSHOT to a read-only snapshot containing exactly one UID/map.";
        }
    }

    [LocalCacheFact]
    public void InspectActualBtidExtentsAndPrepareConservativeTopologyWithoutInventedStairs()
    {
        string root = Path.GetFullPath(Environment.GetEnvironmentVariable("BPP_NAV_CACHE_SNAPSHOT")!);
        string uidDirectory = Assert.Single(Directory.GetDirectories(Path.Combine(root, "Navmesh"), "Uid_*"));
        string uid = Path.GetFileName(uidDirectory)["Uid_".Length..];
        string navPath = Assert.Single(Directory.GetFiles(uidDirectory, "navmesh_*.nav"));
        string[] parts = Path.GetFileNameWithoutExtension(navPath).Split('_');
        var key = new MapKey(int.Parse(parts[1]), int.Parse(parts[2]));
        var paths = GameCacheSnapshotService.RequiredLayers.Select(layer => (Layer: layer,
                Path: Path.Combine(root, "BlockTerrainInfo", "Uid_" + uid, $"{key.Prefix}_{layer}.bin")))
            .Where(p => File.Exists(p.Path)).ToDictionary(p => p.Layer, p => p.Path);
        var snapshot = new GameCacheSnapshot(root, uid, navPath, paths) { Key = key };
        Assert.True(paths.Count >= 6);
        var grid = new WorldGrid();
        var union = new HashSet<(short Gx, short Gz)>();
        foreach (var (layer, path) in paths)
        {
            var cells = BtidNvdbParser.ParseBtid(File.ReadAllBytes(path), key);
            Assert.NotEmpty(cells);
            union.UnionWith(cells);
            output.WriteLine($"{layer}: cells={cells.Length}, GX=[{cells.Min(p => p.Gx)},{cells.Max(p => p.Gx)}], GZ=[{cells.Min(p => p.Gz)},{cells.Max(p => p.Gz)}]");
        }
        output.WriteLine($"UID={uid}, map={key.Prefix}, distinct BTID cells={union.Count}, absent layers={string.Join(',', snapshot.MissingLayers)}");
        var masks = BtidNvdbParser.LoadBtidMasks(snapshot, key, grid, rejectClippedCells: true);
        Assert.Throws<InvalidDataException>(() => BtidNvdbParser.LoadBtidMasks(snapshot, key,
            grid with { Width = 1 }, rejectClippedCells: true));
        Assert.Throws<ArgumentException>(() => BtidNvdbParser.LoadBtidMasks(snapshot,
            key with { MapId = key.MapId + 1 }, grid, rejectClippedCells: true));
        var polygons = BtidNvdbParser.ParseNvdb(File.ReadAllBytes(navPath), key: key);
        Assert.True(polygons.Count > 100);
        var vertices = polygons.SelectMany(p => p.Vertices).ToArray();
        output.WriteLine($"NVDB: polygons={polygons.Count}, X=[{vertices.Min(v => v.X)},{vertices.Max(v => v.X)}], Z=[{vertices.Min(v => v.Z)},{vertices.Max(v => v.Z)}]");
        var nav = BtidNvdbParser.RasterizeNavmesh(polygons, grid);
        var fused = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, masks, grid: grid);
        var topology = NavigationTopology.Build(fused.Model, nav, new NavigationScope(uid, key.Scene, key.MapId, grid));
        Assert.Empty(topology.Stairs);
        Assert.Equal(0, topology.ProtectedCellCount);
        Assert.True(topology.WalkableCellCount > 1000);
        var remaining = new HashSet<GridCell>();
        for (int r = 0; r < topology.Rows; r++)
            for (int c = 0; c < topology.Cols; c++)
                if (topology.IsWalkable(new(c, r))) remaining.Add(new(c, r));
        var components = new List<List<GridCell>>();
        while (remaining.Count > 0)
        {
            var start = remaining.First(); remaining.Remove(start);
            var cells = new List<GridCell>(); var queue = new Queue<GridCell>(); queue.Enqueue(start);
            while (queue.TryDequeue(out var cell))
            {
                cells.Add(cell);
                foreach (var edge in topology.GetEdges(cell))
                {
                    Assert.Equal(NavigationEdgeKind.Ground, edge.Kind);
                    Assert.Equal(topology.GetCell(cell)!.Layer, topology.GetCell(edge.To)!.Layer);
                    if (remaining.Remove(edge.To)) queue.Enqueue(edge.To);
                }
            }
            components.Add(cells);
        }
        var largest = components.OrderByDescending(c => c.Count).First();
        output.WriteLine($"Conservative topology: walkable={topology.WalkableCellCount}, components={components.Count}, largest={string.Join(',', components.Select(c => c.Count).OrderDescending().Take(8))}, stairs=0");
        var goal = largest.MaxBy(c => c.ManhattanDistance(largest[0]));
        var pathResult = new NavigationPlanner(topology).FindPath(largest[0], goal);
        Assert.True(pathResult.Success);
        output.WriteLine($"Offline ground path in largest component: {pathResult.Cells.Count} cells.");
        var counts = vertices.GroupBy(v => Math.Round(v.Y, 2)).OrderByDescending(g => g.Count()).Take(8);
        output.WriteLine("Most frequent raw vertex heights: " + string.Join(", ", counts.Select(g => $"{g.Key}:{g.Count()}")));
    }
}
