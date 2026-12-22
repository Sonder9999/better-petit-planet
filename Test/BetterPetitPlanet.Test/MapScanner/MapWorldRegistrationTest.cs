using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Navigation;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.GameTask.Navigation.V2;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Planning;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using NavMapKey = BetterPetitPlanet.GameTask.Navigation.V2.Contracts.MapKey;
using Newtonsoft.Json;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class MapWorldRegistrationTest(ITestOutputHelper output)
{
    [Fact]
    public void Align_UsesFullFourEdgeOnCompleteScan_AndSouthCoastDockFallbackOnCroppedScans()
    {
        const int chunksX = 8;
        const int chunksY = 8;
        const int cellPx = 16;
        const int chunk = MapChunkGridDetector.ChunkSize;
        int w = chunksX * chunk;
        int h = chunksY * chunk;

        var world = new WorldGrid(Width: w, Height: h);
        var ground = new byte[h, w];
        var beach = new bool[h, w];
        var dockMask = new HashSet<GridCell>();

        // Build asymmetric island (rows 18..104, cols 18..108) with south beach and protruding pier at cols 54..61, rows 105..118.
        for (int r = 18; r <= 104; r++)
        {
            for (int c = 18; c <= 108; c++)
            {
                // Make NW corner recessed and SE corner rounded to break symmetry.
                if (r < 34 && c < 36) continue;
                if (r > 94 && c > 96) continue;
                bool isBorder = r <= 23 || r >= 98 || c <= 23 || c >= 103;
                ground[r, c] = isBorder ? GameCacheTerrainFuser.ZoneBeach : GameCacheTerrainFuser.ZoneGrass;
                beach[r, c] = isBorder;
            }
        }

        // Protruding wooden dock south of beach (visible core + inflated clearance margin like CoastGeometry).
        for (int r = 104; r <= 118; r++)
            for (int c = 54; c <= 61; c++)
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        dockMask.Add(new GridCell(c + dx, r + dy));

        var layers = new Dictionary<string, bool[,]> { ["Beach"] = beach };

        // Render synthetic map canvas with 1-chunk sea padding around the world (10x10 chunks total).
        int padChunks = 1;
        int imgW = (chunksX + padChunks * 2) * chunk * cellPx;
        int imgH = (chunksY + padChunks * 2) * chunk * cellPx;
        using var fullImage = new Mat(imgH, imgW, MatType.CV_8UC3, new Scalar(155, 95, 25)); // ocean blue
        using var fullValid = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.All(255));

        int ox = padChunks * chunk * cellPx;
        int oy = padChunks * chunk * cellPx;
        for (int r = 0; r < h; r++)
        {
            for (int c = 0; c < w; c++)
            {
                if (ground[r, c] == GameCacheTerrainFuser.ZoneSea) continue;
                var color = ground[r, c] == GameCacheTerrainFuser.ZoneBeach
                    ? new Scalar(170, 215, 232)
                    : new Scalar(68, 158, 86);
                Cv2.Rectangle(fullImage, new Rect(ox + c * cellPx, oy + r * cellPx, cellPx, cellPx), color, -1);
            }
        }
        // Visible wooden dock deck protruding into southern ocean.
        Cv2.Rectangle(fullImage, new Rect(ox + 54 * cellPx, oy + 104 * cellPx, 8 * cellPx, 15 * cellPx), new Scalar(80, 125, 165), -1);

        double[] fullX = Enumerable.Range(0, chunksX + padChunks * 2 + 1).Select(k => (double)(k * chunk * cellPx)).ToArray();
        double[] fullY = Enumerable.Range(0, chunksY + padChunks * 2 + 1).Select(k => (double)(k * chunk * cellPx)).ToArray();
        var measuredFull = new ChunkGrid(fullX, fullY, chunk * cellPx, chunk * cellPx, chunk);

        // 1. Complete four-edge scan -> FullFourEdge mode.
        var fullAlign = MapWorldRegistration.Align(fullImage, fullValid, measuredFull, world, ground, layers, dockMask: dockMask);
        Assert.NotNull(fullAlign);
        Assert.Equal(MapWorldRegistration.ModeFullFourEdge, fullAlign!.AlignmentMode);
        Assert.Equal(ox, fullAlign.Grid.XLines[0], 1e-3);
        Assert.Equal(oy, fullAlign.Grid.YLines[0], 1e-3);
        Assert.True(Math.Abs(fullAlign.ResidualX) <= 1 && Math.Abs(fullAlign.ResidualY) <= 1);
        Assert.True(fullAlign.LandIoU >= 0.90);

        // 2. Cropped top 48% + left 22% (masking out top and left through interior land) -> SouthCoastDockFallback mode.
        using var croppedMask = fullValid.Clone();
        int cutTopPx = oy + (int)(h * 0.48) * cellPx;
        int cutLeftPx = ox + (int)(w * 0.22) * cellPx;
        croppedMask[new Rect(0, 0, imgW, cutTopPx)].SetTo(0);
        croppedMask[new Rect(0, 0, cutLeftPx, imgH)].SetTo(0);

        var partialAlign = MapWorldRegistration.Align(fullImage, croppedMask, measuredFull, world, ground, layers, dockMask: dockMask);
        Assert.NotNull(partialAlign);
        Assert.Equal(MapWorldRegistration.ModeSouthCoastDockFallback, partialAlign!.AlignmentMode);
        Assert.Equal(ox, partialAlign.Grid.XLines[0], 1e-3);
        Assert.Equal(oy, partialAlign.Grid.YLines[0], 1e-3);
        Assert.True(Math.Abs(partialAlign.ResidualX) <= 3 && Math.Abs(partialAlign.ResidualY) <= 3);
        Assert.True(partialAlign.AnchorIoU >= 0.80);

        // 3. Cropped top 45% + right 22% -> SouthCoastDockFallback mode.
        using var croppedRightMask = fullValid.Clone();
        int cutRightPx = ox + (int)(w * 0.78) * cellPx;
        croppedRightMask[new Rect(0, 0, imgW, oy + (int)(h * 0.45) * cellPx)].SetTo(0);
        croppedRightMask[new Rect(cutRightPx, 0, imgW - cutRightPx, imgH)].SetTo(0);

        var rightPartialAlign = MapWorldRegistration.Align(fullImage, croppedRightMask, measuredFull, world, ground, layers, dockMask: dockMask);
        Assert.NotNull(rightPartialAlign);
        Assert.Equal(MapWorldRegistration.ModeSouthCoastDockFallback, rightPartialAlign!.AlignmentMode);
        Assert.Equal(ox, rightPartialAlign.Grid.XLines[0], 1e-3);
        Assert.Equal(oy, rightPartialAlign.Grid.YLines[0], 1e-3);
        Assert.True(Math.Abs(rightPartialAlign.ResidualX) <= 3 && Math.Abs(rightPartialAlign.ResidualY) <= 3);
    }

    [Fact]
    public async Task CacheOnlySession_SupportsGridLoadingTreeCandidatesRehearseAndCacheMinimapWithoutAtlas()
    {
        var metadata = new MapMetadata(
            new NavMapKey("2_10000030", "rev-no-atlas"),
            new GridSpec(8, 5, 0.6, 0.6, 0),
            Atlas: null,
            Entrance: new Anchor("entrance", new GridPoint(1, 2), 0, 0, 0, 0.45),
            Landmarks: ImmutableArray<Anchor>.Empty,
            SupportsMapUi: true,
            SupportsRescue: true);

        var samples = new List<IslandSample>();
        for (int y = 0; y < 5; y++)
            for (int x = 0; x < 8; x++)
                samples.Add(new IslandSample(new CellId(x, y, 0), 0, 0, 1, 1,
                    x == 0 ? Region.Water | Region.Ocean : x == 1 ? Region.Beach : Region.OpenArea));

        var grid = IslandGridAdapter.Build(metadata, samples, []);
        var islandMap = new IslandMap(grid, DateTime.UtcNow, [new("tree-1", new(4, 2), 0, [], 1, "cache")]);
        var cache = new IslandCacheSessionService(_ => islandMap, new MinimapRenderer());
        await cache.ReadAsync(confirm: true);

        Assert.True(cache.State.CacheLoaded);
        Assert.False(cache.State.HasAtlas);
        Assert.False(cache.State.Ready);

        // Decoupled consumers must all work without an aligned scan atlas:
        // 1. CompositeNavMapSource loads cached topology directly.
        var mapSource = new CompositeNavMapSource(cache: cache);
        var loadedGrid = await mapSource.LoadAsync("2_10000030");
        Assert.Same(grid, loadedGrid);

        // 2. Tree candidates remain accessible from cache.
        Assert.Single(cache.FindCandidates(islandMap.Summary.Key, default));

        // 3. Rehearse navigation pathfinding succeeds without Atlas.
        string tempDir = Path.Combine(Path.GetTempPath(), "bpp_decouple_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var coordinator = new NavRunCoordinator(
                mapSource,
                options: new NavRunCoordinatorOptions { Cache = cache, DiagnosticsRoot = tempDir, UseCrossProcessMutex = false });
            var req = new NavRunRequest(
                Guid.NewGuid(), NavCase.PointToPoint, RunMode.Rehearse, "2_10000030", "CN-0.2",
                ImmutableArray.Create(new NavGoal(new CellId(6, 2, 0), 0.5, true, null)),
                1, TimeSpan.FromSeconds(10), null, null);
            var res = await coordinator.RunAsync(req);
            Assert.Equal("Completed", res.Outcome);
            Assert.Equal(1, res.CompletedGoals);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 4. Cache-layer minimap renders cleanly.
        using var img = cache.Render(new IslandPreview(Size: 256));
        Assert.NotNull(img);
        Assert.False(img!.Empty());
    }

    [Fact]
    public void OfflineSampleVerification_WhenEnvConfigured_AlignsFullAndArtificiallyCroppedScans()
    {
        string? scanDir = Environment.GetEnvironmentVariable("BPP_OFFLINE_SCAN_DIR");
        string? cacheDir = Environment.GetEnvironmentVariable("BPP_OFFLINE_CACHE_DIR");
        if (string.IsNullOrWhiteSpace(scanDir) || string.IsNullOrWhiteSpace(cacheDir) ||
            !Directory.Exists(scanDir) || !Directory.Exists(cacheDir))
            return;

        string stitchedPath = Path.Combine(scanDir, IslandAtlasBinding.StitchedImageFileName);
        string validPath = Path.Combine(scanDir, IslandAtlasBinding.ValidMaskFileName);
        string regPath = Path.Combine(scanDir, IslandAtlasBinding.RegistrationFileName);
        Assert.True(File.Exists(stitchedPath), $"Missing {stitchedPath}");
        Assert.True(File.Exists(regPath), $"Missing {regPath}");

        var cacheSource = new IslandCacheNavMapSource(snapshotRoot: cacheDir);
        var discovered = cacheSource.DiscoverEligibleSets().FirstOrDefault();
        Assert.NotNull(discovered);

        var scope = new NavigationScope(discovered!.Uid, discovered.MapKey.Scene, discovered.MapKey.MapId, new WorldGrid());
        var navMap = OfflineNavigationMap.Load(discovered.RootPath, scope, new NavigationBuildOptions(),
            enableStepJumps: true, preferFreshUblkOnly: true, includeCoastGeometry: true, inferGrid: true);
        Assert.NotNull(navMap.Fusion);
        var fusion = navMap.Fusion!;
        var dockMask = navMap.Coast?.DockMask;

        using var stitched = Cv2.ImRead(stitchedPath, ImreadModes.Color);
        using var valid = File.Exists(validPath)
            ? Cv2.ImRead(validPath, ImreadModes.Grayscale)
            : new Mat(stitched.Rows, stitched.Cols, MatType.CV_8UC1, Scalar.All(255));
        var summary = JsonConvert.DeserializeObject<RegistrationSummary>(File.ReadAllText(regPath));
        var measured = MapChunkGridDetector.DetectChunkGrid(stitched) ?? summary?.ChunkGrid;
        Assert.NotNull(measured);

        // Inspect real cache reference geometry
        int minBeachR = 999, maxBeachR = -1, minLandR = 999, maxLandR = -1, minLandC = 999, maxLandC = -1;
        for (int r = 0; r < fusion.Grid.Height; r++)
            for (int c = 0; c < fusion.Grid.Width; c++)
            {
                if (fusion.CoastGround[r, c] != GameCacheTerrainFuser.ZoneSea)
                {
                    if (r < minLandR) minLandR = r;
                    if (r > maxLandR) maxLandR = r;
                    if (c < minLandC) minLandC = c;
                    if (c > maxLandC) maxLandC = c;
                }
                if (fusion.CoastGround[r, c] == GameCacheTerrainFuser.ZoneBeach)
                {
                    if (r < minBeachR) minBeachR = r;
                    if (r > maxBeachR) maxBeachR = r;
                }
            }
        int minDockR = dockMask is { Count: > 0 } ? dockMask.Min(d => d.Row) : -1;
        int maxDockR = dockMask is { Count: > 0 } ? dockMask.Max(d => d.Row) : -1;
        int minDockC = dockMask is { Count: > 0 } ? dockMask.Min(d => d.Col) : -1;
        int maxDockC = dockMask is { Count: > 0 } ? dockMask.Max(d => d.Col) : -1;
        output.WriteLine($"[CACHE] grid={fusion.Grid.Width}x{fusion.Grid.Height} landR={minLandR}..{maxLandR} landC={minLandC}..{maxLandC} beachR={minBeachR}..{maxBeachR} dockR={minDockR}..{maxDockR} dockC={minDockC}..{maxDockC} measured={measured!.ChunksX}x{measured.ChunksY} x0={measured.XLines[0]:F1} y0={measured.YLines[0]:F1}");

        // 1. Full real scan
        var full = MapWorldRegistration.Align(stitched, valid, measured!, fusion.Grid, fusion.CoastGround, fusion.Layers, dockMask: dockMask);
        Assert.NotNull(full);
        output.WriteLine($"[REAL FULL] mode={full!.AlignmentMode} iou={full.LandIoU:F3} anchorIoU={full.AnchorIoU:F3} cov={full.Coverage:F3} score={full.Score:F3} res=({full.ResidualX},{full.ResidualY}) x0={full.Grid.XLines[0]:F1} y0={full.Grid.YLines[0]:F1} dockCells={dockMask?.Count ?? 0}");

        var cases = new (string Name, double TopCut, double LeftCut, double RightCut)[]
        {
            ("CropTop40%", 0.40, 0.0, 0.0),
            ("CropTop35%+Left22%", 0.35, 0.22, 0.0),
            ("CropTop35%+Right22%", 0.35, 0.0, 0.22),
            ("CropTop45%+Left18%+Right18%", 0.45, 0.18, 0.18)
        };

        var failures = new List<string>();
        foreach (var (name, topCut, leftCut, rightCut) in cases)
        {
            using var croppedValid = valid.Clone();
            int cutTop = (int)Math.Round(stitched.Rows * topCut);
            int cutLeft = (int)Math.Round(stitched.Cols * leftCut);
            int cutRight = (int)Math.Round(stitched.Cols * rightCut);
            if (cutTop > 0) croppedValid[new Rect(0, 0, stitched.Cols, cutTop)].SetTo(0);
            if (cutLeft > 0) croppedValid[new Rect(0, 0, cutLeft, stitched.Rows)].SetTo(0);
            if (cutRight > 0) croppedValid[new Rect(stitched.Cols - cutRight, 0, cutRight, stitched.Rows)].SetTo(0);

            var aligned = MapWorldRegistration.Align(stitched, croppedValid, measured!, fusion.Grid, fusion.CoastGround, fusion.Layers, dockMask: dockMask);
            if (aligned is null)
            {
                output.WriteLine($"[REAL {name}] FAILED (null)");
                failures.Add($"{name}: null");
                continue;
            }
            double dxPx = aligned.Grid.XLines[0] - full.Grid.XLines[0];
            double dyPx = aligned.Grid.YLines[0] - full.Grid.YLines[0];
            double errCellsX = dxPx / (measured!.ChunkWidthPx / 16.0);
            double errCellsY = dyPx / (measured.ChunkHeightPx / 16.0);
            output.WriteLine($"[REAL {name}] mode={aligned.AlignmentMode} iou={aligned.LandIoU:F3} anchorIoU={aligned.AnchorIoU:F3} cov={aligned.Coverage:F3} score={aligned.Score:F3} res=({aligned.ResidualX},{aligned.ResidualY}) originErrCells=({errCellsX:F2},{errCellsY:F2}) y0={aligned.Grid.YLines[0]:F1}");
            if (Math.Abs(errCellsX) > 3.0 || Math.Abs(errCellsY) > 3.0)
                failures.Add($"{name} err=({errCellsX:F2},{errCellsY:F2})");
        }

        // Physical image crop (missing top 38% + right 20% pixels altogether, re-detecting chunk grid on cropped scan)
        int physTop = (int)Math.Round(stitched.Rows * 0.38);
        int physW = stitched.Cols - (int)Math.Round(stitched.Cols * 0.20);
        var physRect = new Rect(0, physTop, physW, stitched.Rows - physTop);
        using (var physImg = new Mat(stitched, physRect).Clone())
        using (var physValid = new Mat(valid, physRect).Clone())
        {
            var physMeasured = MapChunkGridDetector.DetectChunkGrid(physImg);
            Assert.NotNull(physMeasured);
            var physAligned = MapWorldRegistration.Align(physImg, physValid, physMeasured!, fusion.Grid, fusion.CoastGround, fusion.Layers, dockMask: dockMask);
            Assert.NotNull(physAligned);
            double physErrX = Math.Abs(physAligned!.Grid.XLines[0] - full.Grid.XLines[0]) / (measured!.ChunkWidthPx / 16.0);
            double physErrY = Math.Abs((physAligned.Grid.YLines[0] + physTop) - full.Grid.YLines[0]) / (measured.ChunkHeightPx / 16.0);
            output.WriteLine($"[REAL PhysicalCropTop38%+Right20%] mode={physAligned.AlignmentMode} iou={physAligned.LandIoU:F3} anchorIoU={physAligned.AnchorIoU:F3} cov={physAligned.Coverage:F3} res=({physAligned.ResidualX},{physAligned.ResidualY}) originErrCells=({physErrX:F2},{physErrY:F2})");
            Assert.Equal(MapWorldRegistration.ModeSouthCoastDockFallback, physAligned.AlignmentMode);
            if (physErrX > 3.0 || physErrY > 3.0)
                failures.Add($"PhysicalCrop err=({physErrX:F2},{physErrY:F2})");
        }
        Assert.Empty(failures);
    }
}
