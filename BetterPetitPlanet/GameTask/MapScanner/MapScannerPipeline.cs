using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OpenCvSharp;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.MapScanner;

public sealed record MapScannerProgressUpdate(
    MapScannerStage Stage,
    double ProgressPercent,
    string Message,
    int CapturedTiles = 0,
    int CurrentRow = 0,
    int CurrentCol = 0,
    Mat? PreviewMat = null);

/// <summary>
/// Orchestrates live serpentine M-map capture and offline tile-directory stitching/modeling.
/// </summary>
public sealed partial class MapScannerPipeline
{
    private readonly MapScannerOptions _options;
    private readonly IMapWindowAdapter? _window;
    private readonly IMapInputAdapter? _input;
    private readonly IOcrEngine? _ocrEngine;
    private readonly ILogger? _logger;

    [GeneratedRegex(@"^tile_(\d+)_r(\d+)_c(\d+)\.png$", RegexOptions.CultureInvariant)]
    private static partial Regex TileNameRegex();

    public MapScannerPipeline(
        MapScannerOptions options,
        IMapWindowAdapter? window = null,
        IMapInputAdapter? input = null,
        ILogger? logger = null,
        IOcrEngine? ocrEngine = null)
    {
        _options = options;
        _window = window;
        _input = input;
        _logger = logger;
        _ocrEngine = ocrEngine;
    }

    public async Task<MapScanReport> RunLiveScanAsync(
        string capturesRootDir,
        string outputDir,
        Action<MapScannerProgressUpdate>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (_window is null || _input is null)
            throw new InvalidOperationException("实时扫描需要窗口与输入适配器。");

        if (!_window.TryFindWindow(out var rect))
            throw new InvalidOperationException("未检测到《星布谷地》游戏窗口，请先启动游戏。");

        onProgress?.Invoke(new MapScannerProgressUpdate(MapScannerStage.PreparingMap, 2, "正在激活游戏窗口并验证 M 大地图界面..."));
        if (!_window.EnsureForeground(3000))
            throw new InvalidOperationException("无法将游戏窗口切至前台，请确认程序以与游戏相同的管理员权限运行。");

        rect = _window.GetClientRect();
        string uidFolder = ResolveCaptureUidFolder(_options.CacheUid, _options.GameExecutablePath);
        string uidCapturesDir = Path.Combine(capturesRootDir, uidFolder);
        string scanDir = Path.Combine(uidCapturesDir, $"scan_{DateTime.Now:yyyyMMdd_HHmmss}");
        Directory.CreateDirectory(scanDir);
        _logger?.LogDebug("Saving raw map tiles to {Dir}", scanDir);

        var rows = new Dictionary<int, List<Mat>>();
        int tileIdx = 0;
        bool scanSucceeded = false;

        try
        {
            using var preparedFrame = await EnsureMapAndGridOpenAsync(rect, onProgress, cancellationToken).ConfigureAwait(false);

            onProgress?.Invoke(new MapScannerProgressUpdate(MapScannerStage.SeekingCorner, 8, "正在归位至大地图左下角锚点 (S -> A)..."));
            using var bottomFrame = await SeekAxisBoundaryAsync(preparedFrame, _options.PanDownKey, cancellationToken).ConfigureAwait(false);
            using var cornerFrame = await SeekAxisBoundaryAsync(bottomFrame, _options.PanLeftKey, cancellationToken).ConfigureAwait(false);

            var current = MapUiInspector.CropSafeMap(cornerFrame, _options.Ui);
            using var tileValid = MapUiInspector.TileValidity(current.Size());
            Cv2.ImWrite(Path.Combine(scanDir, "valid_mask.png"), tileValid);
            Mat? beforeCandidate = null;

            void SaveTile(int row, Mat tile)
            {
                if (!rows.TryGetValue(row, out var list))
                {
                    list = [];
                    rows[row] = list;
                }
                int col = list.Count;
                string path = Path.Combine(scanDir, $"tile_{tileIdx:D3}_r{row:D2}_c{col:D2}.png");
                if (!Cv2.ImWrite(path, tile))
                    throw new IOException($"无法保存地图瓦片: {path}");
                list.Add(tile);
                tileIdx++;
                double pct = Math.Min(65.0, 12.0 + (row / (double)Math.Max(1, _options.MaxRows)) * 53.0);
                onProgress?.Invoke(new MapScannerProgressUpdate(
                    MapScannerStage.CapturingTiles,
                    pct,
                    $"S 型采集中：第 {row + 1} 行 · 第 {col + 1} 列（共 {tileIdx} 张）",
                    CapturedTiles: tileIdx,
                    CurrentRow: row + 1,
                    CurrentCol: col + 1,
                    PreviewMat: tile));
            }

            async Task<Mat?> AdvanceAsync(string key, int holdMs, Mat previous)
            {
                for (int attempt = 0; attempt < _options.StallConfirmSteps; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var rawNextFrame = await PanStepAsync(key, holdMs, cancellationToken).ConfigureAwait(false);
                    using var nextFrame = await EnsureActiveScanFrameAsync(rawNextFrame, cancellationToken).ConfigureAwait(false);

                    var tile = MapUiInspector.CropSafeMap(nextFrame, _options.Ui);
                    if (!MapUiInspector.IsStalled(previous, tile, _options.StallMadThreshold))
                        return tile;
                    tile.Dispose();
                }
                return null;
            }

            bool reachedTop = false;
            try
            {
                for (int row = 0; row < _options.MaxRows; row++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SaveTile(row, current);
                    bool movingRight = row % 2 == 0;
                    string key = movingRight ? _options.PanRightKey : _options.PanLeftKey;
                    bool hitSide = false;

                    for (int colStep = 0; colStep < _options.MaxCols - 1; colStep++)
                    {
                        var next = await AdvanceAsync(key, _options.HorizontalHoldMs, current).ConfigureAwait(false);
                        bool skipped = false;
                        if (beforeCandidate is not null)
                        {
                            skipped = next is not null && MapCoastalScan.CanSkip(beforeCandidate, current, next, movingRight);
                            if (!skipped)
                            {
                                SaveTile(row, current);
                            }
                            else
                            {
                                current.Dispose();
                            }
                            beforeCandidate.Dispose();
                            beforeCandidate = null;
                        }

                        if (next is null)
                        {
                            _logger?.LogDebug("Row {Row} reached {Dir} boundary after {Count} tiles.",
                                row, movingRight ? "right" : "left", rows[row].Count);
                            hitSide = true;
                            break;
                        }

                        if (!skipped && MapCoastalScan.IsUniformCoast(next, tileValid))
                        {
                            beforeCandidate = MapCoastalScan.Thumbnail(current);
                            current = next;
                        }
                        else
                        {
                            current = next;
                            SaveTile(row, current);
                        }
                    }

                    if (beforeCandidate is not null)
                    {
                        SaveTile(row, current);
                        beforeCandidate.Dispose();
                        beforeCandidate = null;
                    }

                    if (!hitSide)
                        throw new InvalidOperationException($"第 {row + 1} 行达到最大列数上限仍未确认地图边缘。");

                    var upTile = await AdvanceAsync(_options.PanUpKey, _options.VerticalHoldMs, current).ConfigureAwait(false);
                    if (upTile is null)
                    {
                        _logger?.LogInformation("Reached top boundary after row {Row} ({Tiles} tiles total).", row, tileIdx);
                        reachedTop = true;
                        break;
                    }
                    current = upTile;
                }
            }
            finally
            {
                beforeCandidate?.Dispose();
            }

            if (!reachedTop)
                throw new InvalidOperationException("达到最大行数上限仍未确认地图顶部边缘。");

            var report = await Task.Run(
                () => ProcessRowsAndWriteOutputs(rows, "scan-live", scanDir, outputDir, onProgress, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            scanSucceeded = true;
            CleanupCapturesAfterSuccess(uidCapturesDir, scanDir, _options.KeepScanCaptureImages);
            return _options.KeepScanCaptureImages ? report : report with { CapturesDirectory = string.Empty };
        }
        catch
        {
            if (tileIdx > 0 && Directory.Exists(scanDir))
                RetainLatestFailedCapture(uidCapturesDir, scanDir);
            throw;
        }
        finally
        {
            _input.ReleaseAllKeys();
            DisposeRows(rows);
            if (!scanSucceeded && tileIdx == 0 && Directory.Exists(scanDir))
            {
                try { Directory.Delete(scanDir, recursive: true); }
                catch { /* best-effort cleanup of empty capture dir on early abort */ }
            }
        }
    }

    internal static string ResolveCaptureUidFolder(string? explicitUid, string? gameExecutablePath)
    {
        string? uid = explicitUid;
        if (string.IsNullOrWhiteSpace(uid))
        {
            try
            {
                uid = GameCacheSnapshotService.DiscoverCacheSets(gameExecutablePath: gameExecutablePath)
                    .OrderByDescending(s => s.LastWriteUtc)
                    .FirstOrDefault()?.Uid;
            }
            catch
            {
                // Best-effort UID discovery; fall back to default bucket.
            }
        }

        if (string.IsNullOrWhiteSpace(uid))
            return "uid_default";

        string sanitized = new string(uid.Trim().Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrEmpty(sanitized) ? "uid_default" : $"uid_{sanitized}";
    }

    internal static void CleanupCapturesAfterSuccess(string uidCapturesDir, string currentSuccessDir, bool keepCurrentSuccess)
    {
        if (!Directory.Exists(uidCapturesDir))
            return;

        foreach (string dir in Directory.EnumerateDirectories(uidCapturesDir))
        {
            bool isCurrent = BetterPetitPlanet.Core.Services.DiagnosticPolicy.PathsEqual(dir, currentSuccessDir);
            if (isCurrent && keepCurrentSuccess)
                continue;

            try { Directory.Delete(dir, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }

    internal static void RetainLatestFailedCapture(string uidCapturesDir, string currentFailedDir)
    {
        if (!Directory.Exists(uidCapturesDir) || !Directory.Exists(currentFailedDir))
            return;

        string targetFailedDir = currentFailedDir.EndsWith("_failed", StringComparison.OrdinalIgnoreCase)
            ? currentFailedDir
            : currentFailedDir + "_failed";

        try
        {
            if (!BetterPetitPlanet.Core.Services.DiagnosticPolicy.PathsEqual(currentFailedDir, targetFailedDir))
            {
                if (Directory.Exists(targetFailedDir))
                    Directory.Delete(targetFailedDir, recursive: true);
                Directory.Move(currentFailedDir, targetFailedDir);
            }
        }
        catch
        {
            targetFailedDir = currentFailedDir;
        }

        // Keep only the latest failed scan directory (plus at most 1 prior successful scan directory).
        foreach (string dir in Directory.EnumerateDirectories(uidCapturesDir, "*_failed"))
        {
            if (BetterPetitPlanet.Core.Services.DiagnosticPolicy.PathsEqual(dir, targetFailedDir))
                continue;
            try { Directory.Delete(dir, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }

    public Task<MapScanReport> StitchCapturesAsync(
        string capturesDir,
        string outputDir,
        Action<MapScannerProgressUpdate>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(capturesDir))
                throw new DirectoryNotFoundException($"瓦片目录不存在: {capturesDir}");

            onProgress?.Invoke(new MapScannerProgressUpdate(MapScannerStage.Stitching, 10, "正在加载离线瓦片目录..."));
            var files = Directory.GetFiles(capturesDir, "tile_*.png")
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .ToArray();
            if (files.Length == 0)
                throw new InvalidOperationException($"目录中未找到 tile_XXX_rYY_cZZ.png 瓦片文件: {capturesDir}");

            var rows = new Dictionary<int, List<Mat>>();
            try
            {
                for (int tileNumber = 0; tileNumber < files.Length; tileNumber++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string filePath = files[tileNumber];
                    string name = Path.GetFileName(filePath);
                    var m = TileNameRegex().Match(name);
                    if (!m.Success)
                        throw new InvalidOperationException($"瓦片命名格式不符: {name}");

                    int index = int.Parse(m.Groups[1].Value);
                    int row = int.Parse(m.Groups[2].Value);
                    int col = int.Parse(m.Groups[3].Value);
                    if (!rows.TryGetValue(row, out var tileList))
                    {
                        tileList = [];
                        rows[row] = tileList;
                    }
                    if (index != tileNumber || col != tileList.Count || row != rows.Count - 1)
                        throw new InvalidOperationException($"瓦片序列缺失或乱序: {name}");

                    var image = Cv2.ImRead(filePath, ImreadModes.Color);
                    if (image.Empty())
                        throw new IOException($"无法读取瓦片图像: {filePath}");
                    tileList.Add(image);
                }

                onProgress?.Invoke(new MapScannerProgressUpdate(
                    MapScannerStage.Stitching, 25, $"已加载 {files.Length} 张瓦片（{rows.Count} 行），开始透视矫正与平差拼接...",
                    CapturedTiles: files.Length));

                return ProcessRowsAndWriteOutputs(rows, "stitch-captures", capturesDir, outputDir, onProgress, cancellationToken);
            }
            finally
            {
                DisposeRows(rows);
            }
        }, cancellationToken);
    }

    private MapScanReport ProcessRowsAndWriteOutputs(
        IReadOnlyDictionary<int, List<Mat>> rows,
        string mode,
        string capturesDir,
        string outputDir,
        Action<MapScannerProgressUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(outputDir);
        int tileCount = rows.Values.Sum(r => r.Count);

        onProgress?.Invoke(new MapScannerProgressUpdate(
            MapScannerStage.Stitching, 70, $"正在执行 2D 全局平差与动态规划接缝合成（{tileCount} 张瓦片）...",
            CapturedTiles: tileCount));

        var (stitched, validMask, regSummary) = MapBundleStitcher.StitchSerpentineRows(
            rows, _options.PhaseResponseMin, _logger);

        using (stitched)
        using (validMask)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ChunkGrid? chunkGrid = null;
            if (_options.EnableChunkGridRectification)
            {
                onProgress?.Invoke(new MapScannerProgressUpdate(
                    MapScannerStage.RectifyingGrid, 82, "正在检测 16×16 区域加载区块网格并进行正方形矫正...",
                    CapturedTiles: tileCount, PreviewMat: stitched));
                chunkGrid = MapChunkGridDetector.DetectChunkGrid(stitched, logger: _logger);
            }

            bool exportTerrainAndPetitMaker = _options.ExportTerrainAndPetitMaker || _options.UseGameCacheTerrainFusion;
            TerrainModel? model = null;
            Mat? preview = null;
            string? squarePath = null;
            string? comparisonPath = null;
            string? petitmakerPath = null;
            string? previewPath = null;
            string? modelPath = null;
            var notes = new List<string>
            {
                "anchor=bottom-left",
                "mode=settled-overlap-s-curve",
                $"calibrated_step_px=({regSummary.GlobalDx:F2}, {regSummary.GlobalDy:F2})",
                $"median_residual_px={regSummary.MedianResidualPx:F3}",
                $"excluded_ocean_fringe_tiles={regSummary.ExcludedOceanFringeTiles.Length}",
            };

            if (chunkGrid is not null)
            {
                const int rectCellPx = 32;
                GameCacheFusionResult? fusedCache = exportTerrainAndPetitMaker
                    ? TryBuildGameCacheFusion(rectCellPx, onProgress, tileCount, notes)
                    : null;
                if (fusedCache is not null)
                {
                    var dockMask = fusedCache.Perception is not null
                        ? CoastGeometry.Extract(fusedCache.Model, fusedCache.Nav, fusedCache.Perception, fusedCache.Grid.MetersPerCell).DockMask
                        : null;
                    var alignment = MapWorldRegistration.Align(
                        stitched, validMask, chunkGrid, fusedCache.Grid, fusedCache.CoastGround, fusedCache.Layers, cancellationToken, dockMask);
                    if (alignment is null)
                    {
                        _logger?.LogWarning("[MapScanner] 本地缓存网格与扫描拼接画布未能确认对齐，已回退纯视觉建模");
                        notes.Add("game_cache_alignment=unconfirmed_fallback");
                        fusedCache = null;
                    }
                    else
                    {
                        chunkGrid = alignment.Grid;
                        alignment = alignment with { MapKeyPrefix = fusedCache.Snapshot.MapKey.Prefix };
                        regSummary = regSummary with { ChunkGrid = chunkGrid, WorldAlignment = alignment };
                        notes.Add($"world_alignment=mode:{alignment.AlignmentMode},iou:{alignment.LandIoU:F3},anchor:{(alignment.AnchorIoU ?? alignment.LandIoU):F3},cov:{alignment.Coverage:F3},res:({alignment.ResidualX},{alignment.ResidualY})");
                    }
                }

                onProgress?.Invoke(new MapScannerProgressUpdate(
                    exportTerrainAndPetitMaker ? MapScannerStage.ModelingTerrain : MapScannerStage.RectifyingGrid, 88,
                    exportTerrainAndPetitMaker
                        ? $"已识别 {chunkGrid.ChunksX}×{chunkGrid.ChunksY} 区块网格，正在构建 2.5D 高程模型..."
                        : $"已识别 {chunkGrid.ChunksX}×{chunkGrid.ChunksY} 区块网格，正在生成正方形矫正图...",
                    CapturedTiles: tileCount));

                var (squareBgr, squareValid, gridLineMask) = MapChunkGridDetector.RectifyToSquareChunks(
                    stitched, chunkGrid, cellPx: rectCellPx, validMask: validMask);
                using (squareBgr)
                using (squareValid)
                using (gridLineMask)
                {
                    squarePath = Path.Combine(outputDir, "live_stitched_square.png");
                    if (!Cv2.ImWrite(squarePath, squareBgr))
                        throw new IOException($"无法保存输出图像: {squarePath}");

                    if (exportTerrainAndPetitMaker)
                    {
                        model = fusedCache?.Model ?? MapTerrainModeler.BuildTerrainModel(
                            squareBgr, cellPx: rectCellPx, validMask: squareValid,
                            excludeMask: gridLineMask, smoothIsolated: true);
                        preview = MapTerrainModeler.RenderModelPreview(model, scale: 8, chunkSize: MapChunkGridDetector.ChunkSize);
                        using var comparison = PetitMakerExporter.RenderGridComparison(
                            squareBgr, model, chunkSize: MapChunkGridDetector.ChunkSize, previewScale: 6);
                        var pmSave = PetitMakerExporter.ExportPetitMakerSave(model, chunkGrid: chunkGrid);

                        onProgress?.Invoke(new MapScannerProgressUpdate(
                            MapScannerStage.Exporting, 94, "正在写出拼接图、2.5D 地形图与 PetitMaker v3 JSON...",
                            CapturedTiles: tileCount));

                        comparisonPath = Path.Combine(outputDir, "live_grid_comparison.png");
                        petitmakerPath = Path.Combine(outputDir, "live_petitmaker_save.json");

                        if (!Cv2.ImWrite(comparisonPath, comparison))
                            throw new IOException($"无法保存输出图像: {comparisonPath}");
                        File.WriteAllText(petitmakerPath, JsonConvert.SerializeObject(pmSave, Formatting.Indented));
                    }
                    else
                    {
                        onProgress?.Invoke(new MapScannerProgressUpdate(
                            MapScannerStage.Exporting, 94, "正在写出拼接原图与正方形矫正图...",
                            CapturedTiles: tileCount));
                    }

                    regSummary = regSummary with { ChunkGrid = chunkGrid };
                    notes.Add($"chunk_grid={chunkGrid.ChunksX}x{chunkGrid.ChunksY}_chunks_{MapChunkGridDetector.ChunkSize}x{MapChunkGridDetector.ChunkSize}");
                    notes.Add($"chunk_pitch_px=({chunkGrid.ChunkWidthPx:F1}, {chunkGrid.ChunkHeightPx:F1})");
                }
            }
            else if (exportTerrainAndPetitMaker)
            {
                onProgress?.Invoke(new MapScannerProgressUpdate(
                    MapScannerStage.ModelingTerrain, 88, "未检测到完整区块网格，正在基于拼接画布构建 2.5D 地形模型...",
                    CapturedTiles: tileCount));
                model = MapTerrainModeler.BuildTerrainModel(stitched, cellPx: _options.GridCellPx, validMask: validMask);
                preview = MapTerrainModeler.RenderModelPreview(model, scale: 12);
            }
            else
            {
                onProgress?.Invoke(new MapScannerProgressUpdate(
                    MapScannerStage.Exporting, 94, "正在写出全岛拼接原图...",
                    CapturedTiles: tileCount));
            }

            using (preview)
            {
                string stitchedPath = Path.Combine(outputDir, "live_stitched.png");
                string validMaskPath = Path.Combine(outputDir, "live_valid_mask.png");
                string regPath = Path.Combine(outputDir, "live_registration.json");

                if (!Cv2.ImWrite(stitchedPath, stitched))
                    throw new IOException($"无法保存输出图像: {stitchedPath}");
                if (!Cv2.ImWrite(validMaskPath, validMask))
                    _logger?.LogWarning("[MapScanner] 无法保存有效区域掩码: {Path}", validMaskPath);

                if (exportTerrainAndPetitMaker && preview is not null && model is not null)
                {
                    previewPath = Path.Combine(outputDir, "live_terrain_preview.png");
                    modelPath = Path.Combine(outputDir, "live_terrain_model.json");
                    if (!Cv2.ImWrite(previewPath, preview))
                        throw new IOException($"无法保存输出图像: {previewPath}");
                    File.WriteAllText(modelPath, JsonConvert.SerializeObject(model.ToSerializableDict(), Formatting.Indented));
                }

                File.WriteAllText(regPath, JsonConvert.SerializeObject(regSummary, Formatting.Indented));

                onProgress?.Invoke(new MapScannerProgressUpdate(
                    MapScannerStage.Completed, 100,
                    $"完成！拼接 {regSummary.Positions.Length}/{tileCount} 张瓦片，画布 {stitched.Cols}×{stitched.Rows}，中位残差 {regSummary.MedianResidualPx:F2} px",
                    CapturedTiles: tileCount, PreviewMat: stitched));

                return new MapScanReport(
                    Mode: mode,
                    FramesSampled: tileCount,
                    FramesStitched: regSummary.Positions.Length,
                    CanvasWidth: stitched.Cols,
                    CanvasHeight: stitched.Rows,
                    MedianResidualPx: regSummary.MedianResidualPx,
                    CapturesDirectory: capturesDir,
                    OutputDirectory: outputDir,
                    StitchedImagePath: stitchedPath,
                    TerrainPreviewPath: previewPath,
                    TerrainJsonPath: modelPath,
                    RegistrationJsonPath: regPath,
                    SquareStitchedPath: squarePath,
                    GridComparisonPath: comparisonPath,
                    PetitMakerSavePath: petitmakerPath,
                    ChunkGrid: chunkGrid,
                    Notes: notes);
            }
        }
    }

    private async Task<Mat> PanStepAsync(string key, int holdMs, CancellationToken cancellationToken)
    {
        await _input!.PressAndHoldAsync(key, holdMs, cancellationToken).ConfigureAwait(false);
        await Task.Delay(_options.PostMoveSettleMs, cancellationToken).ConfigureAwait(false);
        return _window!.CaptureClientFrame();
    }

    private static readonly NormalizedPoint MapCenterZoomPoint = new(0.50, 0.45);
    private static readonly NormalizedPoint NeutralCursorParkPoint = new(0.50, 0.015);
    private const double MaxZoomConfirmedThreshold = 0.94;

    private async Task<Mat> EnsureMapAndGridOpenAsync(
        MapClientRect rect,
        Action<MapScannerProgressUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        // Let the user's Start-button click release and hand drift settle before touching the mouse.
        await _input!.WaitForMouseSettledAsync(900, cancellationToken).ConfigureAwait(false);

        var frame = _window!.CaptureClientFrame();
        var (isMap, evidence) = MapUiInspector.VerifyMapScreenWithOcr(frame, _options.Ui, _ocrEngine);
        _logger?.LogInformation("Map screen check: isMap={IsMap}, evidence={Evidence}", isMap, evidence);

        // If user clicked Start from the 3D world HUD without pressing M first, open the M map automatically.
        if (!isMap && MapUiInspector.InspectMapUi(frame, _options.Ui).HasWorldHud && !string.IsNullOrWhiteSpace(_options.OpenMapKey))
        {
            onProgress?.Invoke(new MapScannerProgressUpdate(MapScannerStage.PreparingMap, 2.5, $"检测到游戏主界面，正在自动按 {_options.OpenMapKey} 打开大地图..."));
            await _input.TapKeyAsync(_options.OpenMapKey, 80, cancellationToken).ConfigureAwait(false);
            for (int wait = 0; wait < 6 && !isMap; wait++)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                frame.Dispose();
                frame = _window.CaptureClientFrame();
                (isMap, evidence) = MapUiInspector.VerifyMapScreenWithOcr(frame, _options.Ui, _ocrEngine);
            }
        }

        if (!isMap)
        {
            frame.Dispose();
            throw new InvalidOperationException($"未检测到星球大地图界面（{evidence}）。请先在自己星球按 M 打开大地图，再点击「开始全岛扫描」。");
        }

        onProgress?.Invoke(new MapScannerProgressUpdate(MapScannerStage.PreparingMap, 3, $"已确认大地图界面：{evidence}"));
        var state = MapUiInspector.InspectMapUi(frame, _options.Ui);

        frame = await EnsureRegionLoadEnabledAsync(frame, state, onProgress, cancellationToken).ConfigureAwait(false);

        if (_options.TargetZoomClicks > 0)
        {
            frame = await EnsureMaxZoomAsync(frame, onProgress, cancellationToken).ConfigureAwait(false);
            // Re-verify region-load toggle after zoom in case a stray mouse bump toggled it off.
            state = MapUiInspector.InspectMapUi(frame, _options.Ui);
            if (!state.RegionLoadEnabled)
            {
                frame = await EnsureRegionLoadEnabledAsync(frame, state, onProgress, cancellationToken).ConfigureAwait(false);
            }
        }

        // Park cursor at an inert top-center margin so it never hovers pins/buttons during WASD panning.
        var latestRect = _window.GetClientRect();
        await _input.ParkCursorNormalizedAsync(latestRect, NeutralCursorParkPoint, cancellationToken).ConfigureAwait(false);
        return frame;
    }

    private async Task<Mat> EnsureRegionLoadEnabledAsync(
        Mat initialFrame,
        MapUiState initialState,
        Action<MapScannerProgressUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        var frame = initialFrame;
        var state = initialState;

        for (int attempt = 0; attempt < 4 && !state.RegionLoadEnabled; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_window!.IsForeground())
                _window.EnsureForeground(1500);

            // If a stray mouse bump accidentally closed the map back to World HUD, reopen M before retrying.
            if (!state.IsMapScreen && state.HasWorldHud && !string.IsNullOrWhiteSpace(_options.OpenMapKey))
            {
                await _input!.TapKeyAsync(_options.OpenMapKey, 80, cancellationToken).ConfigureAwait(false);
                await Task.Delay(700, cancellationToken).ConfigureAwait(false);
                frame.Dispose();
                frame = _window.CaptureClientFrame();
                state = MapUiInspector.InspectMapUi(frame, _options.Ui);
                if (state.RegionLoadEnabled) break;
            }

            var liveRect = _window.GetClientRect();
            onProgress?.Invoke(new MapScannerProgressUpdate(
                MapScannerStage.PreparingMap, 4,
                attempt == 0 ? "正在开启右上角「区域负荷显示」开关..." : $"正在重试开启「区域负荷显示」开关（第 {attempt + 1} 次）..."));

            await _input!.ClickNormalizedAsync(liveRect, _options.Ui.RegionLoadToggleClick, _options.ClickHoverMs, cancellationToken).ConfigureAwait(false);

            for (int poll = 0; poll < 5; poll++)
            {
                await Task.Delay(120, cancellationToken).ConfigureAwait(false);
                frame.Dispose();
                frame = _window.CaptureClientFrame();
                state = MapUiInspector.InspectMapUi(frame, _options.Ui);
                if (state.RegionLoadEnabled) break;
            }
        }

        if (!state.RegionLoadEnabled)
        {
            frame.Dispose();
            throw new InvalidOperationException("未能成功开启「区域负荷显示」开关，请确认当前处于游戏 M 地图界面且窗口未被遮挡。");
        }

        return frame;
    }

    private async Task<Mat> EnsureMaxZoomAsync(
        Mat initialFrame,
        Action<MapScannerProgressUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        var frame = initialFrame;
        double? zoom = MapZoomReader.EstimateZoomFraction(frame);
        if (zoom is >= MaxZoomConfirmedThreshold)
        {
            _logger?.LogInformation("Map already at max zoom (fraction={Zoom:F3}), skipping zoom input.", zoom.Value);
            return frame;
        }

        onProgress?.Invoke(new MapScannerProgressUpdate(
            MapScannerStage.PreparingMap, 6, "正在将大地图放大至最大倍率..."));

        // Prefer mouse-wheel zoom over the large map area: immune to small user cursor nudges
        // and verified visually via MapZoomReader instead of blind button clicking.
        // Live PetitPlanet advances ~0.14 zoom fraction per wheel notch, so up to 12 notches reaches 1.0 cleanly.
        bool wheelEffective = false;
        double bestZoom = zoom ?? -1.0;
        for (int notch = 0; notch < 12; notch++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_window!.IsForeground())
                _window.EnsureForeground(1500);

            var liveRect = _window.GetClientRect();
            bool delivered = await _input!.ScrollWheelNormalizedAsync(liveRect, MapCenterZoomPoint, 120, cancellationToken).ConfigureAwait(false);
            if (!delivered) break;

            await Task.Delay(90, cancellationToken).ConfigureAwait(false);
            frame.Dispose();
            frame = _window.CaptureClientFrame();
            double? updated = MapZoomReader.EstimateZoomFraction(frame);
            if (updated.HasValue)
            {
                if (updated.Value > bestZoom + 0.02)
                    wheelEffective = true;
                bestZoom = Math.Max(bestZoom, updated.Value);
                if (updated.Value >= MaxZoomConfirmedThreshold)
                {
                    _logger?.LogInformation("Confirmed max map zoom via scroll wheel after {Notches} notch(es) (fraction={Zoom:F3}).",
                        notch + 1, updated.Value);
                    await Task.Delay(180, cancellationToken).ConfigureAwait(false);
                    frame.Dispose();
                    return _window.CaptureClientFrame();
                }
            }
            // If wheel had zero effect after 2 notches, fall back to '+' button clicks immediately.
            if (notch >= 1 && !wheelEffective)
                break;
        }

        // Fallback: hardened '+' button clicks with early exit as soon as max zoom is visually confirmed.
        int clicks = _options.TargetZoomClicks;
        for (int i = 0; i < clicks; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_window!.IsForeground())
                _window.EnsureForeground(1500);

            var liveRect = _window.GetClientRect();
            await _input!.ClickNormalizedAsync(liveRect, _options.Ui.ZoomPlusClick, _options.ClickHoverMs, cancellationToken).ConfigureAwait(false);
            await Task.Delay(160, cancellationToken).ConfigureAwait(false);

            frame.Dispose();
            frame = _window.CaptureClientFrame();
            double? updated = MapZoomReader.EstimateZoomFraction(frame);
            if (updated is >= MaxZoomConfirmedThreshold)
            {
                _logger?.LogInformation("Confirmed max map zoom via '+' click {Click}/{Total} (fraction={Zoom:F3}).",
                    i + 1, clicks, updated.Value);
                break;
            }
        }

        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        frame.Dispose();
        return _window!.CaptureClientFrame();
    }

    /// <summary>
    /// Validates that the game window is still foreground and the region-load grid is enabled.
    /// Tolerates transient glitches (e.g. user bumping the mouse over the toggle or brief focus dip)
    /// by attempting bounded recovery instead of discarding all captured tiles on a single bad frame.
    /// </summary>
    private async Task<Mat> EnsureActiveScanFrameAsync(Mat capturedFrame, CancellationToken cancellationToken)
    {
        if (_window!.IsForeground() && MapUiInspector.InspectMapUi(capturedFrame, _options.Ui).RegionLoadEnabled)
            return capturedFrame.Clone();

        _logger?.LogWarning("[MapScanner] 扫描过程中检测到焦点波动或区域负荷网格关闭，尝试自动恢复...");
        for (int attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_window.IsForeground())
            {
                if (!_window.EnsureForeground(1500))
                    break;
            }

            await Task.Delay(180, cancellationToken).ConfigureAwait(false);
            using var checkFrame = _window.CaptureClientFrame();
            var state = MapUiInspector.InspectMapUi(checkFrame, _options.Ui);
            if (state.RegionLoadEnabled && _window.IsForeground())
                return checkFrame.Clone();

            if (state.IsMapScreen && !state.RegionLoadEnabled)
            {
                var liveRect = _window.GetClientRect();
                await _input!.ClickNormalizedAsync(liveRect, _options.Ui.RegionLoadToggleClick, _options.ClickHoverMs, cancellationToken).ConfigureAwait(false);
                await Task.Delay(350, cancellationToken).ConfigureAwait(false);
                using var afterToggle = _window.CaptureClientFrame();
                if (_window.IsForeground() && MapUiInspector.InspectMapUi(afterToggle, _options.Ui).RegionLoadEnabled)
                {
                    await _input.ParkCursorNormalizedAsync(liveRect, NeutralCursorParkPoint, cancellationToken).ConfigureAwait(false);
                    _logger?.LogInformation("[MapScanner] 已自动重新开启区域负荷网格，继续采集。");
                    return afterToggle.Clone();
                }
            }
        }

        throw new InvalidOperationException("扫描被中断（游戏失去焦点或区域加载网格已关闭）。");
    }

    private async Task<Mat> SeekAxisBoundaryAsync(Mat startFrame, string key, CancellationToken cancellationToken)
    {
        Mat currFrame = startFrame.Clone();
        Mat prevCrop = MapUiInspector.CropSafeMap(currFrame, _options.Ui);
        int stalls = 0;

        try
        {
            for (int step = 0; step < _options.CornerSeekMaxSteps; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var rawNextFrame = await PanStepAsync(key, _options.CornerSeekHoldMs, cancellationToken).ConfigureAwait(false);
                var nextFrame = await EnsureActiveScanFrameAsync(rawNextFrame, cancellationToken).ConfigureAwait(false);
                var nextCrop = MapUiInspector.CropSafeMap(nextFrame, _options.Ui);
                bool stalled = MapUiInspector.IsStalled(prevCrop, nextCrop, _options.StallMadThreshold);

                currFrame.Dispose();
                prevCrop.Dispose();
                currFrame = nextFrame;
                prevCrop = nextCrop;

                if (stalled)
                {
                    stalls++;
                    if (stalls >= _options.StallConfirmSteps)
                    {
                        _logger?.LogInformation("Boundary reached for key={Key} after {Steps} steps.", key, step + 1);
                        prevCrop.Dispose();
                        return currFrame;
                    }
                }
                else
                {
                    stalls = 0;
                }
            }

            throw new InvalidOperationException($"无法确认方向键 {key} 的地图边界。");
        }
        catch
        {
            currFrame.Dispose();
            prevCrop.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Standalone read-only local game cache export and ecological diagnostics (water bodies,
    /// Fishing.bin spawn validation, bug habitat analysis, building footprints, PetitMaker v3 JSON).
    /// Completely independent of M-map live scanning and image stitching.
    /// </summary>
    public static Task<CacheExportReport> ExportFromGameCacheAsync(
        string outputDir,
        string snapshotDir,
        string? gameExecutablePath = null,
        bool includeFootprintsAndBuildings = true,
        string? customJsonOutputPath = null,
        Action<MapScannerProgressUpdate>? onProgress = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(outputDir);

            onProgress?.Invoke(new MapScannerProgressUpdate(
                MapScannerStage.ModelingTerrain, 15, "正在只读拷贝本地 BTID/NVDB 游戏地形缓存..."));

            var snapshot = GameCacheSnapshotService.SyncReadOnlySnapshot(
                snapshotDir, gameExecutablePath, key: null, logger);

            onProgress?.Invoke(new MapScannerProgressUpdate(
                MapScannerStage.ModelingTerrain, 40, $"已定位 {snapshot.MapKey.Prefix} (UID {snapshot.Uid})，正在解析 UBLK/BTID 与双层 Navmesh..."));

            var layers = BtidNvdbParser.ReadLayers(snapshot, snapshot.MapKey);
            byte[] nvdbBytes = File.ReadAllBytes(snapshot.NavmeshPath);
            var s0Polys = BtidNvdbParser.ParseNvdb(nvdbBytes, surface: 0, key: snapshot.MapKey);
            var grid = BtidNvdbParser.InferGrid(layers.Values.SelectMany(cells => cells), s0Polys);
            var masks = BtidNvdbParser.BuildMasks(layers, grid);
            var ublk = UblkTerrainParser.TryParseFile(snapshot.UblkCachePath, grid);
            var nav = BtidNvdbParser.RasterizeSurfaces(nvdbBytes, grid, snapshot.MapKey, s0Polys);

            cancellationToken.ThrowIfCancellationRequested();
            var fused = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, masks, cellPx: 32, grid: grid, ublk: ublk);

            onProgress?.Invoke(new MapScannerProgressUpdate(
                MapScannerStage.ModelingTerrain, 70, "正在诊断水域刷鱼点、可穿过花田、5cm 物理碰撞与铺路..."));

            var diagnostics = IslandTerrainDiagnostics.Analyze(fused);

            onProgress?.Invoke(new MapScannerProgressUpdate(
                MapScannerStage.Exporting, 85, "正在渲染生态诊断图并导出 PetitMaker v3 JSON..."));

            string diagImgPath = Path.Combine(outputDir, "cache_diagnostics_map.png");
            string terrainPreviewPath = Path.Combine(outputDir, "cache_terrain_preview.png");
            string diagJsonPath = Path.Combine(outputDir, "cache_diagnostics_report.json");
            string pmSavePath = Path.Combine(outputDir, "cache_petitmaker_save.json");

            using var diagMat = IslandTerrainDiagnostics.RenderDiagnosticsMap(fused, diagnostics, scale: 6);
            if (!Cv2.ImWrite(diagImgPath, diagMat))
                throw new IOException($"无法保存生态诊断图: {diagImgPath}");

            using var terrainPreviewMat = MapTerrainModeler.RenderModelPreview(fused.Model, scale: 6, chunkSize: MapChunkGridDetector.ChunkSize);
            if (!Cv2.ImWrite(terrainPreviewPath, terrainPreviewMat))
                throw new IOException($"无法保存地形预览图: {terrainPreviewPath}");

            string pmJson = PetitMakerCacheExporter.ExportJson(fused, diagnostics, includeFootprintsAndBuildings, indented: false);
            File.WriteAllText(pmSavePath, pmJson);

            string? savedCustomPath = null;
            if (!string.IsNullOrWhiteSpace(customJsonOutputPath))
            {
                string? customDir = Path.GetDirectoryName(customJsonOutputPath);
                if (!string.IsNullOrEmpty(customDir)) Directory.CreateDirectory(customDir);
                File.WriteAllText(customJsonOutputPath, pmJson);
                savedCustomPath = customJsonOutputPath;
            }

            File.WriteAllText(diagJsonPath, JsonConvert.SerializeObject(diagnostics, Formatting.Indented));

            onProgress?.Invoke(new MapScannerProgressUpdate(
                MapScannerStage.Completed, 100,
                $"缓存诊断完成：{diagnostics.MapKeyPrefix} · 有效刷鱼水域 {diagnostics.ValidFishingBodies}/{diagnostics.TotalWaterBodies} · 捕虫阵 {diagnostics.BugHabitat.PlantArrayCells} 格",
                PreviewMat: diagMat));

            logger?.LogInformation(
                "Standalone cache export completed: Map={Map}, UID={Uid}, UBLK={Ublk}, Ponds={Valid}/{Total}, FishCells={Fish}, Flowers={Flowers}, Colliders={Col}, Roads={Roads}, Buildings={Bldg}",
                diagnostics.MapKeyPrefix, diagnostics.Uid, diagnostics.HasUblkTerrain, diagnostics.ValidFishingBodies, diagnostics.TotalWaterBodies,
                diagnostics.TotalFishingSpawnCells, diagnostics.BugHabitat.PlantArrayCells, diagnostics.PhysicalColliderCells, diagnostics.RoadCells, diagnostics.Buildings.Count);

            return new CacheExportReport(
                Diagnostics: diagnostics,
                OutputDirectory: outputDir,
                DiagnosticsImagePath: diagImgPath,
                DiagnosticsJsonPath: diagJsonPath,
                TerrainPreviewPath: terrainPreviewPath,
                PetitMakerSavePath: pmSavePath,
                CustomSavedJsonPath: savedCustomPath);
        }, cancellationToken);
    }

    private GameCacheFusionResult? TryBuildGameCacheFusion(
        int cellPx,
        Action<MapScannerProgressUpdate>? onProgress,
        int tileCount,
        List<string> notes)
    {
        if (!_options.UseGameCacheTerrainFusion)
            return null;

        try
        {
            string snapRoot = !string.IsNullOrWhiteSpace(_options.CacheSnapshotDirectory)
                ? _options.CacheSnapshotDirectory
                : Path.Combine(AppPathResolver.InstallRoot, "data", "map_scanner", "cache_snapshot");

            onProgress?.Invoke(new MapScannerProgressUpdate(
                MapScannerStage.ModelingTerrain, 90,
                "正在只读拷贝本地 BTID/NVDB 游戏地形缓存并融合重建...",
                CapturedTiles: tileCount));

            var snapshot = GameCacheSnapshotService.SyncReadOnlySnapshot(
                snapRoot, _options.GameExecutablePath, key: null, _logger);
            var layers = BtidNvdbParser.ReadLayers(snapshot, snapshot.MapKey);
            byte[] nvdbBytes = File.ReadAllBytes(snapshot.NavmeshPath);
            var s0Polys = BtidNvdbParser.ParseNvdb(nvdbBytes, surface: 0, key: snapshot.MapKey);
            var grid = BtidNvdbParser.InferGrid(layers.Values.SelectMany(cells => cells), s0Polys);
            var masks = BtidNvdbParser.BuildMasks(layers, grid);
            var ublk = UblkTerrainParser.TryParseFile(snapshot.UblkCachePath, grid);
            var nav = BtidNvdbParser.RasterizeSurfaces(nvdbBytes, grid, snapshot.MapKey, s0Polys);
            var fused = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, masks, cellPx: cellPx, grid: grid, ublk: ublk);

            notes.Add($"game_cache_fusion={(ublk is not null ? "ublk_btid_nvdb" : "btid_nvdb")}(map={snapshot.MapKey.Prefix}, uid={fused.Uid}, grid={grid.Width}x{grid.Height}, beach={fused.BeachCells}, water={fused.InlandWaterCells}, fishing={fused.FishingCells}, roads={fused.RoadCells}, colliders={fused.PhysicalColliderCells}, flowers={fused.PassableFlowerCells})");
            _logger?.LogInformation(
                "Game cache fusion succeeded: Map={Map}, UID={Uid}, Grid={W}x{H}, UBLK={Ublk}, beach={Beach}, water={Water}, fishing={Fishing}, roads={Roads}, colliders={Col}, flowers={Flw}",
                snapshot.MapKey.Prefix, fused.Uid, grid.Width, grid.Height, ublk is not null, fused.BeachCells, fused.InlandWaterCells, fused.FishingCells, fused.RoadCells, fused.PhysicalColliderCells, fused.PassableFlowerCells);
            return fused;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[MapScanner] BTID/NVDB 缓存融合失败，已回退为纯视觉地形建模");
            notes.Add($"game_cache_fusion_fallback={ex.Message}");
            onProgress?.Invoke(new MapScannerProgressUpdate(
                MapScannerStage.ModelingTerrain, 91,
                $"本地地形缓存融合跳过（{ex.Message}），已自动回退纯视觉建模",
                CapturedTiles: tileCount));
            return null;
        }
    }

    private static void DisposeRows(Dictionary<int, List<Mat>> rows)
    {
        foreach (var list in rows.Values)
            foreach (var mat in list)
                mat.Dispose();
        rows.Clear();
    }
}
