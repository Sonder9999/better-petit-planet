using BetterPetitPlanet.Automation.Primitives;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Localization;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public sealed partial class MapScannerPipeline(AppPathResolver paths, IConfigService config, VisionOverrides vision,
    TimeProvider clock, IMapRevisionSource cache, ILocalizationService? localization = null)
{
    private static readonly JsonSerializerOptions OutputJSON = new() { WriteIndented = true };
    private const string TileMaskFile = "valid_mask.png";
    private const string CaptureRoot = "diagnostics/map-scanner/captures";
    private const string CaptureStagingRoot = "diagnostics/map-scanner/capture-staging";
    private const string ExportRoot = "map-scanner/exports";
    private readonly ILocalizationService _localization = localization ?? new JSONLocalizationService(paths, config);

    public MapPlayerSearch CreatePlayerSearch() => new(vision.Current, config.Config.MapScanner.NameplateColor);

    public string CapturesDirectory => paths.DataPath(CaptureRoot);
    internal string CaptureStagingDirectory => paths.DataPath(CaptureStagingRoot);
    public string ExportDirectory => paths.DataPath(ExportRoot);

    [GeneratedRegex(@"^tile_([0-9]+)_r([0-9]+)_c([0-9]+)\.png$", RegexOptions.CultureInvariant)]
    internal static partial Regex TileName();

    private MapCaptureStore CaptureStore => new(ExportDirectory, CapturesDirectory);
    public string[] ListCaptures() => CaptureStore.List().OrderByDescending(id => Path.GetFileName(id), StringComparer.Ordinal).ToArray();

    public string? FindStitchedImageForCapture(string? captureId)
    {
        if (string.IsNullOrWhiteSpace(captureId)) return null;
        try
        {
            string capturesDir = CaptureStore.Resolve(captureId);
            string? scanDir = string.Equals(Path.GetFileName(capturesDir), MapCaptureStore.NestedCapturesDir, StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(capturesDir)
                : capturesDir;
            if (scanDir is not null)
            {
                string stitched = Path.Combine(scanDir, "live_stitched.png");
                if (File.Exists(stitched)) return stitched;
                string square = Path.Combine(scanDir, "live_stitched_square.png");
                if (File.Exists(square)) return square;
            }
        }
        catch { /* ignore invalid or missing capture id */ }
        return null;
    }

    public string ResolveCapturesOpenDirectory(string? captureId)
    {
        if (!string.IsNullOrWhiteSpace(captureId))
        {
            try
            {
                string resolved = CaptureStore.Resolve(captureId);
                if (Directory.Exists(resolved)) return resolved;
            }
            catch { /* fall back to export directory */ }
        }
        return ExportDirectory;
    }

    public Task<MapScanReport> StitchCapturesAsync(string captureId, CancellationToken stop = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(captureId);
        string captures = CaptureStore.Resolve(captureId);
        string staging = Path.Combine(CaptureStagingDirectory, Path.GetFileName(captureId));
        string? uidFromCapture = null;
        var parts = captureId.Split('/', '\\');
        if (parts.Length == 2 && parts[0].StartsWith("uid_", StringComparison.OrdinalIgnoreCase))
        {
            string rawUid = parts[0][4..];
            if (!string.Equals(rawUid, "default", StringComparison.OrdinalIgnoreCase))
                uidFromCapture = rawUid;
        }
        var settings = ReadSettings();
        var thresholds = vision.Current;
        return Task.Run(() =>
        {
            if (Directory.Exists(staging))
                throw new InvalidOperationException("MapCaptureInProgress");
            using var binding = BindForScan(settings, stop);
            return Export(captures, settings, thresholds, null, binding?.Revision, stop, uidFromCapture);
        }, stop);
    }

    internal async Task<MapScanReport> RunLiveScanAsync(MapCaptureAdapter capture, MapScannerInput input,
        System.Drawing.Size clientSize, Action<MapScannerTelemetry> progress, CancellationToken stop)
    {
        var scan = ReadSettings();
        using var binding = BindForScan(scan, stop);
        var thresholds = vision.Current;
        string captureId = NewId();
        string? uid = (binding?.Revision ?? cache.Current)?.Snapshot.UID;
        string staging = paths.DataPath(Path.Combine(CaptureStagingRoot, captureId));
        progress(new(MapScannerStage.PreparingMap));
        IMapUiPrimitives ui = new MapUiPrimitives(capture, input, clientSize, scan, clock, thresholds);
        await ui.EnsureMapOpenAsync(stop).ConfigureAwait(false);
        await ui.EnsureRegionOverlayEnabledAsync(stop).ConfigureAwait(false);
        if (scan.TargetZoomClicks > 0)
        {
            await ui.EnsureMaxZoomAsync(stop).ConfigureAwait(false);
            if (!capture.HasGrid)
                await ui.EnsureRegionOverlayEnabledAsync(stop).ConfigureAwait(false);
        }
        await ui.ParkCursorNeutralAsync(stop).ConfigureAwait(false);
        progress(new(MapScannerStage.SeekingCorner));
        await ui.MoveToBottomLeftAsync(stop).ConfigureAwait(false);
        await ui.ParkCursorNeutralAsync(stop).ConfigureAwait(false);

        int tileCount = 0;
        Directory.CreateDirectory(staging);
        MapScanReport report;
        try
        {
            await CaptureTilesAsync().ConfigureAwait(false);
            report = Export(staging, scan, thresholds, progress, binding?.Revision, stop, uid, captureId);
        }
        catch
        {
            if (tileCount > 0)
                CaptureStore.PublishFailed(staging, uid);
            else
                CleanupStaging(staging);
            throw;
        }
        return report with { CapturesDirectory = CaptureStore.AttachAndPruneSucceeded(Path.GetDirectoryName(report.StitchedImagePath)!, staging, uid, scan.KeepScanCaptureImages) };

        async Task CaptureTilesAsync()
        {
            using var initial = await ReadActiveGridFrameAsync().ConfigureAwait(false);
            using var initialTile = MapUIInspector.CropSafeMap(initial);
            using var tileValid = MapUIInspector.TileValidity(initialTile.Size());
            WritePNG(Path.Combine(staging, TileMaskFile), tileValid);
            Mat? beforeCandidate = null;
            var current = initialTile.Clone();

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

        async Task<Mat> ReadActiveGridFrameAsync()
        {
            var frame = await capture.ReadSettledAsync(stop).ConfigureAwait(false);
            if (capture.HasGrid)
                return frame;
            frame.Dispose();

            // Tolerate a transient mouse bump over the region-load toggle instead of aborting the whole scan.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                stop.ThrowIfCancellationRequested();
                await SettleAsync(180).ConfigureAwait(false);
                var recheck = await capture.ReadSettledAsync(stop).ConfigureAwait(false);
                if (capture.HasGrid)
                    return recheck;
                recheck.Dispose();

                await ui.EnsureRegionOverlayEnabledAsync(stop).ConfigureAwait(false);
                await ui.ParkCursorNeutralAsync(stop).ConfigureAwait(false);
                var recovered = await capture.ReadSettledAsync(stop).ConfigureAwait(false);
                if (capture.HasGrid)
                    return recovered;
                recovered.Dispose();
            }

            throw new InvalidOperationException("MapGridUnavailable");
        }

        async Task<Mat> PanAsync(GameAction action, int holdMs)
        {
            await input.PanAsync(action, holdMs, stop).ConfigureAwait(false);
            await SettleAsync(scan.PostMoveSettleMs).ConfigureAwait(false);
            using var frame = await ReadActiveGridFrameAsync().ConfigureAwait(false);
            return MapUIInspector.CropSafeMap(frame);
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

    private MapScanReport Export(string captures, MapScannerConfig settings, VisionThresholds thresholds, Action<MapScannerTelemetry>? progress,
        MapRevision? revision, CancellationToken stop, string? uid = null, string? preferredId = null)
    {
        stop.ThrowIfCancellationRequested();
        progress?.Invoke(new(MapScannerStage.Stitching));
        var rows = new Dictionary<int, List<Mat>>();
        string id = string.IsNullOrWhiteSpace(preferredId) ? NewId() : preferredId;
        string bucket = MapCaptureStore.BucketName(uid ?? revision?.Snapshot.UID ?? cache.Current?.Snapshot.UID);
        string bucketDir = paths.DataPath(Path.Combine(ExportRoot, bucket));
        Directory.CreateDirectory(bucketDir);
        string output = Path.Combine(bucketDir, id);
        string staging = Path.Combine(bucketDir, ".pending-" + id);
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
                rows, settings.PhaseResponseMin, stop, thresholds, tileValid);
            using var stitchedImage = stitched;
            using var validMask = mask;
            stop.ThrowIfCancellationRequested();
            Directory.CreateDirectory(staging);

            const string imageFile = "live_stitched.png";
            const string registrationFile = "live_registration.json";
            string? squareFile = null, comparisonFile = null, saveFile = null, terrainImageFile = null, terrainFile = null;
            ChunkGrid? grid = null;
            TerrainModel? terrain = null;
            if (settings.EnableChunkGridRectification)
            {
                progress?.Invoke(new(MapScannerStage.RectifyingGrid, tileCount));
                grid = MapChunkGridDetector.DetectChunkGrid(stitched, thresholds: thresholds);
            }
            if (grid is not null)
            {
                const int squareCellPx = 32;
                if (revision is not null && !cache.IsCurrent(revision.RevisionId))
                {
                    Trace.TraceWarning("MapCacheRevisionStaleFallback");
                    revision = null;
                }
                var fused = revision?.FusedTerrain;
                if (fused is not null)
                {
                    var alignment = MapWorldRegistration.Align(stitched, validMask, grid, fused.Grid,
                        fused.CoastGround, fused.Layers, thresholds, stop);
                    if (alignment is null)
                    {
                        Trace.TraceWarning("MapCacheAlignmentUnconfirmed");
                        fused = null;
                        revision = null;
                    }
                    else
                    {
                        grid = alignment.Grid;
                        registration = registration with { WorldAlignment = alignment, RevisionId = revision!.RevisionId };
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
            else
            {
                progress?.Invoke(new(MapScannerStage.ModelingTerrain, tileCount));
                terrain = MapTerrainModeler.BuildTerrainModel(stitched, settings.GridCellPx, validMask, thresholds: thresholds);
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
            if (!validMask.Empty())
                WritePNG(Path.Combine(staging, "live_valid_mask.png"), validMask);
            File.WriteAllText(Path.Combine(staging, registrationFile), JsonSerializer.Serialize(registration, OutputJSON));
            stop.ThrowIfCancellationRequested();
            // Once aligned, the export contains revision-specific terrain. A stale publish must fail.
            if (revision is not null && registration.WorldAlignment is not null)
                cache.Publish(revision.RevisionId, () => Directory.Move(staging, output));
            else
                Directory.Move(staging, output);

            return new(tileCount, registration.Positions.Length, stitched.Width, stitched.Height, registration.MedianResidualPx,
                captures, Path.Combine(output, imageFile), Path.Combine(output, registrationFile), OutputPath(squareFile),
                OutputPath(terrainImageFile), OutputPath(terrainFile), OutputPath(comparisonFile), OutputPath(saveFile),
                grid, [.. registration.ExcludedOceanFringeTiles], registration.RevisionId);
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

    private MapScannerConfig ReadSettings()
    {
        var settings = config.Config.MapScanner;
        return settings with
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
    }

    private string NewId() => FormattableString.Invariant($"{clock.GetUtcNow():yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}");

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
}

