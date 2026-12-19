using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Automation.Modules.MapScanner.Reconstruct;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Localization;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public sealed partial class MapScannerPipeline(AppPathResolver paths, IConfigService config, VisionOverrides vision,
    TimeProvider clock, ILocalizationService? localization = null)
{
    private static readonly JsonSerializerOptions OutputJSON = new() { WriteIndented = true };
    private const string TileMaskFile = "valid_mask.png";
    private const string CaptureRoot = "diagnostics/map-scanner/captures";
    private const string CaptureStagingRoot = "diagnostics/map-scanner/capture-staging";
    private const string ExportRoot = "map-scanner/exports";
    private readonly ILocalizationService _localization = localization ?? new JSONLocalizationService(paths, config);

    public MapPlayerSearch CreatePlayerSearch() => new(vision.Current);

    public string CapturesDirectory => paths.DataPath(CaptureRoot);
    internal string CaptureStagingDirectory => paths.DataPath(CaptureStagingRoot);
    public string ExportDirectory => paths.DataPath(ExportRoot);
    internal string CacheDirectory => paths.DataPath("cache/map-scanner/terrain");

    public bool IsDevCacheFusionEnabled => DevCacheFusionEnabled(config.Config.MapScanner,
        Environment.GetEnvironmentVariable("BPP_DEV_CACHE_FUSION"));

    internal static bool DevCacheFusionEnabled(MapScannerConfig settings, string? environmentValue) =>
        settings.ExposeDevCacheFusion || string.Equals(environmentValue, "1", StringComparison.Ordinal);

    [GeneratedRegex(@"^tile_([0-9]+)_r([0-9]+)_c([0-9]+)\.png$", RegexOptions.CultureInvariant)]
    private static partial Regex TileName();

    public Task<MapScanReport> StitchCapturesAsync(string captureId, CancellationToken stop = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(captureId);
        if (captureId != Path.GetFileName(captureId) || captureId is "." or "..")
            throw new ArgumentException("MapCaptureIdInvalid", nameof(captureId));

        string captures = paths.DataPath(Path.Combine(CaptureRoot, captureId));
        string staging = paths.DataPath(Path.Combine(CaptureStagingRoot, captureId));
        var settings = ReadSettings();
        var thresholds = vision.Current;
        return Task.Run(() =>
        {
            if (Directory.Exists(staging))
                throw new InvalidOperationException("MapCaptureInProgress");
            return Export(captures, settings, thresholds, null, stop);
        }, stop);
    }

    internal async Task<MapScanReport> RunLiveScanAsync(MapCaptureAdapter capture, MapScannerInput input,
        System.Drawing.Size clientSize, Action<MapScannerTelemetry> progress, CancellationToken stop)
    {
        var settings = ReadSettings();
        var scan = settings.Config;
        var thresholds = vision.Current;
        string captureId = NewId();
        string captures = paths.DataPath(Path.Combine(CaptureRoot, captureId));
        string staging = paths.DataPath(Path.Combine(CaptureStagingRoot, captureId));
        progress(new(MapScannerStage.PreparingMap));
        bool grid;
        using (var first = await capture.ReadSettledAsync(stop).ConfigureAwait(false))
        {
            var map = MapUIInspector.Inspect(first, thresholds);
            if (!map.IsMap)
                throw new InvalidOperationException("MapScreenUnconfirmed");
            grid = map.HasGrid;
        }

        if (!grid)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await input.ClickAsync(MapUIInspector.GridToggle, clientSize, scan.ClickHoverMs, stop).ConfigureAwait(false);
                await SettleAsync(500).ConfigureAwait(false);
                using var toggled = await capture.ReadSettledAsync(stop).ConfigureAwait(false);
                if (MapUIInspector.Inspect(toggled, thresholds).HasGrid)
                {
                    grid = true;
                    break;
                }
            }
            if (!grid)
                throw new InvalidOperationException("MapGridUnavailable");
        }
        for (int i = 0; i < scan.TargetZoomClicks; i++)
        {
            await input.ClickAsync(MapUIInspector.ZoomPlus, clientSize, scan.ClickHoverMs, stop).ConfigureAwait(false);
            await SettleAsync(180).ConfigureAwait(false);
        }
        if (scan.TargetZoomClicks > 0)
            await SettleAsync(250).ConfigureAwait(false);

        int tileCount = 0;
        Directory.CreateDirectory(CapturesDirectory);
        Directory.CreateDirectory(staging);
        try
        {
            await CaptureTilesAsync().ConfigureAwait(false);
        }
        finally
        {
            // Publish diagnostic captures once at least one tile exists; remove empty staging dirs on early abort.
            if (tileCount > 0)
                Directory.Move(staging, captures);
            else
                CleanupStaging(staging);
        }

        return Export(captures, settings, thresholds, progress, stop);

        async Task CaptureTilesAsync()
        {
            progress(new(MapScannerStage.SeekingCorner));
            using var initial = await capture.ReadSettledAsync(stop).ConfigureAwait(false);
            RequireGrid(initial, thresholds);
            using var initialTile = MapUIInspector.CropSafeMap(initial);
            using var tileValid = MapUIInspector.TileValidity(initialTile.Size());
            WritePNG(Path.Combine(staging, TileMaskFile), tileValid);
            using var south = await SeekBoundaryAsync(initialTile, GameAction.MoveBackward).ConfigureAwait(false);
            Mat? beforeCandidate = null;
            var current = await SeekBoundaryAsync(south, GameAction.MoveLeft).ConfigureAwait(false);

            try
            {
                for (int row = 0; row < scan.MaxRows; row++)
                {
                    int saved = 0;
                    SaveTile(current, row, saved++);
                    bool right = row % 2 == 0;
                    var side = right ? GameAction.MoveRight : GameAction.MoveLeft;
                    bool reachedSide = false;
                    for (int col = 1; col <= scan.MaxCols; col++)
                    {
                        using var next = await AdvanceAsync(current, side, scan.HorizontalHoldMs).ConfigureAwait(false);
                        bool skipped = false;
                        if (beforeCandidate is not null)
                        {
                            skipped = next is not null && MapCoastalScan.CanSkip(beforeCandidate, current, next, right, thresholds);
                            if (!skipped) SaveTile(current, row, saved++);
                            beforeCandidate.Dispose();
                            beforeCandidate = null;
                        }
                        if (next is null)
                        {
                            reachedSide = true;
                            break;
                        }
                        if (col == scan.MaxCols) break;
                        if (!skipped && MapCoastalScan.IsUniformCoast(next, tileValid, thresholds))
                            beforeCandidate = MapCoastalScan.Thumbnail(current);
                        else
                            SaveTile(next, row, saved++);
                        next.CopyTo(current);
                    }
                    if (!reachedSide)
                        throw new InvalidOperationException("MapColumnLimitReached");

                    var north = await AdvanceAsync(current, GameAction.MoveForward, scan.VerticalHoldMs).ConfigureAwait(false);
                    if (north is null)
                        return;
                    current.Dispose();
                    current = north;
                }
                throw new InvalidOperationException("MapRowLimitReached");
            }
            finally
            {
                beforeCandidate?.Dispose();
                current.Dispose();
            }
        }

        Task SettleAsync(int milliseconds) => Task.Delay(TimeSpan.FromMilliseconds(milliseconds), clock, stop);

        async Task<Mat> PanAsync(GameAction action, int holdMs)
        {
            await input.PanAsync(action, holdMs, stop).ConfigureAwait(false);
            await SettleAsync(scan.PostMoveSettleMs).ConfigureAwait(false);
            using var frame = await capture.ReadSettledAsync(stop).ConfigureAwait(false);
            RequireGrid(frame, thresholds);
            return MapUIInspector.CropSafeMap(frame);
        }

        async Task<Mat> SeekBoundaryAsync(Mat first, GameAction action)
        {
            var previous = first.Clone();
            int stalls = 0;
            try
            {
                for (int step = 0; step < scan.CornerSeekMaxSteps; step++)
                {
                    using var next = await PanAsync(action, scan.CornerSeekHoldMs).ConfigureAwait(false);
                    stalls = MapUIInspector.IsStalled(previous, next, scan.StallMadThreshold) ? stalls + 1 : 0;
                    if (stalls >= scan.StallConfirmSteps)
                        return next.Clone();
                    next.CopyTo(previous);
                }
                throw new InvalidOperationException("MapCornerNotFound");
            }
            finally { previous.Dispose(); }
        }

        async Task<Mat?> AdvanceAsync(Mat previous, GameAction action, int holdMs)
        {
            for (int attempt = 0; attempt < scan.StallConfirmSteps; attempt++)
            {
                var next = await PanAsync(action, holdMs).ConfigureAwait(false);
                try
                {
                    if (next.Size() != previous.Size())
                        throw new InvalidOperationException("MapTileSizeChanged");
                    if (!MapUIInspector.IsStalled(previous, next, scan.StallMadThreshold))
                        return next;
                }
                catch
                {
                    next.Dispose();
                    throw;
                }
                next.Dispose();
            }
            return null;
        }

        void SaveTile(Mat tile, int row, int col)
        {
            stop.ThrowIfCancellationRequested();
            string file = FormattableString.Invariant($"tile_{tileCount:D3}_r{row:D2}_c{col:D2}.png");
            WritePNG(Path.Combine(staging, file), tile);
            progress(new(MapScannerStage.CapturingTiles, ++tileCount, row + 1, col + 1, Preview(tile)));
        }
    }

    private MapScanReport Export(string captures, ScanSettings settings, VisionThresholds thresholds, Action<MapScannerTelemetry>? progress,
        CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        progress?.Invoke(new(MapScannerStage.Stitching));
        var rows = new Dictionary<int, List<Mat>>();
        string id = NewId();
        string output = paths.DataPath(Path.Combine(ExportRoot, id));
        string staging = paths.DataPath(Path.Combine(ExportRoot, ".pending-" + id));
        try
        {
            int tileCount = 0;
            foreach (var tile in Directory.EnumerateFiles(captures, "tile_*.png").Select(ParseTile).OrderBy(tile => tile.Index))
            {
                stop.ThrowIfCancellationRequested();
                if (!rows.TryGetValue(tile.Row, out var row))
                {
                    row = [];
                    rows.Add(tile.Row, row);
                }
                if (tile.Index != tileCount || tile.Col != row.Count || tile.Row != rows.Count - 1)
                    throw new InvalidDataException("MapTileSequenceInvalid");
                var image = Cv2.ImDecode(File.ReadAllBytes(tile.Path), ImreadModes.Color);
                if (image.Empty())
                {
                    image.Dispose();
                    throw new InvalidDataException("MapTileImageInvalid");
                }
                row.Add(image);
                tileCount++;
            }

            if (tileCount == 0)
                throw new InvalidDataException("MapTilesUnavailable");
            progress?.Invoke(new(MapScannerStage.Stitching, tileCount));
            string maskPath = Path.Combine(captures, TileMaskFile);
            using var tileValid = File.Exists(maskPath) ? Cv2.ImDecode(File.ReadAllBytes(maskPath), ImreadModes.Grayscale) : null;
            var (stitched, mask, registration) = MapBundleStitcher.StitchSerpentineRows(
                rows, settings.Config.PhaseResponseMin, stop, thresholds, tileValid);
            using var stitchedImage = stitched;
            using var validMask = mask;
            stop.ThrowIfCancellationRequested();
            Directory.CreateDirectory(staging);

            const string imageFile = "live_stitched.png";
            const string registrationFile = "live_registration.json";
            string? squareFile = null, comparisonFile = null, saveFile = null, terrainImageFile = null, terrainFile = null;
            ChunkGrid? grid = null;
            TerrainModel? terrain = null;
            if (settings.Config.EnableChunkGridRectification)
            {
                progress?.Invoke(new(MapScannerStage.RectifyingGrid, tileCount));
                grid = MapChunkGridDetector.DetectChunkGrid(stitched, thresholds: thresholds);
            }
            if (grid is not null)
            {
                const int squareCellPx = 32;
                var fused = settings.Development ? TryFuseTerrain(settings, squareCellPx, stop) : null;
                if (fused is not null)
                {
                    var alignment = MapWorldRegistration.Align(stitched, validMask, grid, fused.Grid,
                        fused.CoastGround, fused.Layers, thresholds, stop);
                    if (alignment is null)
                    {
                        Trace.TraceWarning("MapCacheAlignmentUnconfirmed");
                        fused = null;
                    }
                    else
                    {
                        grid = alignment.Grid;
                        registration = registration with { WorldAlignment = alignment };
                    }
                }
                var (square, squareValid, gridMask) = MapChunkGridDetector.RectifyToSquareChunks(
                    stitched, grid, squareCellPx, validMask, thresholds);
                using var squareImage = square;
                using var squareMask = squareValid;
                using var gridLines = gridMask;
                squareFile = "live_stitched_square.png";
                WritePNG(Path.Combine(staging, squareFile), square);
                registration = registration with { ChunkGrid = grid };

                if (settings.Development)
                {
                    progress?.Invoke(new(MapScannerStage.ModelingTerrain, tileCount));
                    terrain = fused?.Model ??
                        MapTerrainModeler.BuildTerrainModel(square, squareCellPx, squareValid, gridMask, smoothIsolated: true,
                            thresholds: thresholds);
                    int chunkSize = grid.ChunkSize;
                    var headings = new MapComparisonHeadings(
                        _localization.GetString("MapScanner.Comparison.Rectified", new Dictionary<string, object?>
                        {
                            ["ChunkColumns"] = terrain.Cols / chunkSize,
                            ["ChunkRows"] = terrain.Rows / chunkSize,
                            ["ChunkSize"] = chunkSize
                        }),
                        _localization.GetString("MapScanner.Comparison.Terrain", new Dictionary<string, object?>
                        {
                            ["Columns"] = terrain.Cols,
                            ["Rows"] = terrain.Rows
                        }));
                    using var comparison = PetitMakerExporter.RenderGridComparison(square, terrain, chunkSize, 6, headings);
                    comparisonFile = "live_grid_comparison.png";
                    saveFile = "live_petitmaker_save.json";
                    WritePNG(Path.Combine(staging, comparisonFile), comparison);
                    File.WriteAllText(Path.Combine(staging, saveFile), PetitMakerExporter.ExportPetitMakerSaveJSON(terrain, grid, indented: true));
                }
            }
            else if (settings.Development)
            {
                progress?.Invoke(new(MapScannerStage.ModelingTerrain, tileCount));
                terrain = MapTerrainModeler.BuildTerrainModel(stitched, settings.Config.GridCellPx, validMask, thresholds: thresholds);
            }

            if (terrain is not null)
            {
                stop.ThrowIfCancellationRequested();
                using var terrainPreview = MapTerrainModeler.RenderModelPreview(terrain, scale: 8);
                terrainImageFile = "live_terrain_preview.png";
                terrainFile = "live_terrain_model.json";
                WritePNG(Path.Combine(staging, terrainImageFile), terrainPreview);
                File.WriteAllText(Path.Combine(staging, terrainFile), JsonSerializer.Serialize(terrain.ToSerializableDict(), OutputJSON));
            }

            progress?.Invoke(new(MapScannerStage.Exporting, tileCount, PreviewPng: Preview(stitched)));
            WritePNG(Path.Combine(staging, imageFile), stitched);
            if (tileValid is not null)
                WritePNG(Path.Combine(staging, "live_valid_mask.png"), validMask);
            File.WriteAllText(Path.Combine(staging, registrationFile), JsonSerializer.Serialize(registration, OutputJSON));
            stop.ThrowIfCancellationRequested();
            Directory.Move(staging, output);

            return new(tileCount, registration.Positions.Length, stitched.Width, stitched.Height, registration.MedianResidualPx,
                captures, Path.Combine(output, imageFile), Path.Combine(output, registrationFile), OutputPath(squareFile),
                OutputPath(terrainImageFile), OutputPath(terrainFile), OutputPath(comparisonFile), OutputPath(saveFile),
                grid, [.. registration.ExcludedOceanFringeTiles]);
        }
        finally
        {
            foreach (var row in rows.Values)
                foreach (var image in row)
                    image.Dispose();

            CleanupStaging(staging);
        }
        string? OutputPath(string? file) => file is null ? null : Path.Combine(output, file);
    }

    private GameCacheFusionResult? TryFuseTerrain(ScanSettings settings, int cellPx, CancellationToken stop)
    {
        try
        {
            return UseCacheDuringScan ? LoadCache(paths.GameCacheSearchRoots(settings.GameExecutablePath), cellPx, stop) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException or OpenCVException)
        {
            Trace.TraceWarning("MapCacheFusionUnavailable ErrorType={0}", error.GetType().Name);
            return null;
        }
    }

    private ScanSettings ReadSettings()
    {
        var current = config.Config;
        var settings = current.MapScanner;
        var safe = settings with
        {
            HorizontalHoldMs = Math.Clamp(settings.HorizontalHoldMs, 10, 1_000),
            VerticalHoldMs = Math.Clamp(settings.VerticalHoldMs, 10, 1_000),
            CornerSeekHoldMs = Math.Clamp(settings.CornerSeekHoldMs, 10, 1_000),
            PostMoveSettleMs = Math.Clamp(settings.PostMoveSettleMs, 0, 3_000),
            ClickHoverMs = Math.Clamp(settings.ClickHoverMs, 0, 80),
            CornerSeekMaxSteps = Math.Clamp(settings.CornerSeekMaxSteps, 1, 50),
            TargetZoomClicks = Math.Clamp(settings.TargetZoomClicks, 0, 16),
            MaxRows = Math.Clamp(settings.MaxRows, 1, 48),
            MaxCols = Math.Clamp(settings.MaxCols, 1, 48),
            StallConfirmSteps = Math.Clamp(settings.StallConfirmSteps, 1, 6),
            StallMadThreshold = double.IsFinite(settings.StallMadThreshold) ? Math.Clamp(settings.StallMadThreshold, 0, 12) : 2,
            PhaseResponseMin = double.IsFinite(settings.PhaseResponseMin) ? Math.Clamp(settings.PhaseResponseMin, 0, 1) : .55,
            GridCellPx = Math.Clamp(settings.GridCellPx, 8, 128)
        };
        return new(safe, DevCacheFusionEnabled(settings, Environment.GetEnvironmentVariable("BPP_DEV_CACHE_FUSION")),
            current.General.GameExecutablePath);
    }

    private string NewId() => FormattableString.Invariant($"{clock.GetUtcNow():yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}");

    private static void RequireGrid(Mat frame, VisionThresholds thresholds)
    {
        if (!MapUIInspector.Inspect(frame, thresholds).HasGrid)
            throw new InvalidOperationException("MapGridUnavailable");
    }

    private static void WritePNG(string path, Mat image)
    {
        if (!Cv2.ImEncode(".png", image, out var png))
            throw new IOException("MapImageEncodingFailed");
        File.WriteAllBytes(path, png);
    }

    private static ImmutableArray<byte> Preview(Mat image)
    {
        using var resized = new Mat();
        double scale = Math.Min(1, Math.Min(960d / image.Width, 540d / image.Height));
        Cv2.Resize(image, resized, new(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale))),
            interpolation: InterpolationFlags.Area);
        return Cv2.ImEncode(".png", resized, out var bytes) ? ImmutableArray.CreateRange(bytes) : [];
    }

    private static (int Index, int Row, int Col, string Path) ParseTile(string file)
    {
        var match = TileName().Match(Path.GetFileName(file));
        if (!match.Success || !int.TryParse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture, out int index) ||
            !int.TryParse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture, out int row) ||
            !int.TryParse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture, out int col))
            throw new InvalidDataException("MapTileNameInvalid");
        return (index, row, col, file);
    }

    private sealed record ScanSettings(MapScannerConfig Config, bool Development, string? GameExecutablePath);
}
