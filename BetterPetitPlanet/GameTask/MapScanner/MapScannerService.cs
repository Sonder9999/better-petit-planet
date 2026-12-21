using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

/// <summary>
/// Singleton application service coordinating live M-map scanning, offline capture re-stitching,
/// configuration persistence, UI progress snapshots, and cooperative shutdown.
/// </summary>
public sealed class MapScannerService : IMapScannerService
{
    private const int MaxUiLogEntries = 40;
    private const int MaxPreviewWidth = 960;

    private readonly IConfigService _configService;
    private readonly GameProcessDetector _processDetector;
    private readonly IOcrEngine _ocrEngine;
    private readonly ILogger<MapScannerService> _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _logLock = new();
    private readonly Queue<string> _recentLogs = [];

    private CancellationTokenSource? _runCts;
    private Task _completion = Task.CompletedTask;
    private int _closing;
    private volatile bool _isRunning;
    private string _statusText = "就绪 · 可点击「开始全岛扫描」或「离线重拼目录」";
    private MapScannerSnapshot _snapshot;

    public BetaModuleDescriptor Descriptor { get; } = new(
        "map-scanner",
        "地图扫描",
        "Beta · 玩法与地图",
        "2K 已验证",
        "BetterPetitPlanet.GameTask.MapScanner",
        true);

    public bool IsRunning => _isRunning;
    public string StatusText => _statusText;
    public Task Completion => Volatile.Read(ref _completion);
    public string OutputDirectoryPath { get; }
    public string CapturesDirectoryPath { get; }
    public MapScannerSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);

    public event EventHandler? StateChanged;
    public event EventHandler<MapScanReport>? ScanCompleted;

    public MapScannerService(
        IConfigService configService,
        GameProcessDetector processDetector,
        IOcrEngine ocrEngine,
        ILogger<MapScannerService> logger)
    {
        _configService = configService;
        _processDetector = processDetector;
        _ocrEngine = ocrEngine;
        _logger = logger;

        string baseDir = Path.Combine(AppPathResolver.InstallRoot, "data", "map_scanner");
        CapturesDirectoryPath = Path.Combine(baseDir, "captures");
        OutputDirectoryPath = Path.Combine(baseDir, "output");

        _snapshot = CreateIdleSnapshot();
    }

    public string ResolutionPreset
    {
        get => string.IsNullOrWhiteSpace(_configService.Config.MapScanner.ResolutionPreset)
            ? "Auto"
            : _configService.Config.MapScanner.ResolutionPreset;
        set
        {
            string normalized = value is "Auto" or "2K" or "1080p" or "Custom" ? value : "Auto";
            var cfg = _configService.Config.MapScanner;
            cfg.ResolutionPreset = normalized;
            if (normalized == "2K")
            {
                cfg.HorizontalHoldMs = 55;
                cfg.VerticalHoldMs = 50;
                cfg.PostMoveSettleMs = 400;
            }
            else if (normalized == "1080p")
            {
                cfg.HorizontalHoldMs = 160;
                cfg.VerticalHoldMs = 140;
                cfg.PostMoveSettleMs = 420;
            }
            else if (normalized == "Auto")
            {
                var (_, _, suggested) = DetectGameWindowResolution();
                if (suggested == "1080p")
                {
                    cfg.HorizontalHoldMs = 160;
                    cfg.VerticalHoldMs = 140;
                    cfg.PostMoveSettleMs = 420;
                }
                else
                {
                    cfg.HorizontalHoldMs = 55;
                    cfg.VerticalHoldMs = 50;
                    cfg.PostMoveSettleMs = 400;
                }
            }
            _configService.Save();
            RecordLog("Info", $"分辨率预设已切换为 {normalized} (H={cfg.HorizontalHoldMs}ms, V={cfg.VerticalHoldMs}ms)");
        }
    }

    public (int Width, int Height, string SuggestedPreset) DetectGameWindowResolution()
    {
        var hwnd = _processDetector.FindMainWindowHandleCached();
        if (hwnd == IntPtr.Zero) return (0, 0, "2K");
        var rect = _processDetector.GetClientSize(hwnd);
        if (rect.Width <= 0 || rect.Height <= 0) return (0, 0, "2K");
        string suggested = (rect.Width >= 2200 || rect.Height >= 1300) ? "2K" : "1080p";
        return (rect.Width, rect.Height, suggested);
    }

    public int HorizontalHoldMs
    {
        get => _configService.Config.MapScanner.HorizontalHoldMs;
        set
        {
            int clamped = Math.Clamp(value, 40, 500);
            if (_configService.Config.MapScanner.HorizontalHoldMs == clamped) return;
            _configService.Config.MapScanner.HorizontalHoldMs = clamped;
            _configService.Save();
            RecordLog("Info", $"水平步进脉宽已调整为 {clamped} ms");
        }
    }

    public int VerticalHoldMs
    {
        get => _configService.Config.MapScanner.VerticalHoldMs;
        set
        {
            int clamped = Math.Clamp(value, 40, 500);
            if (_configService.Config.MapScanner.VerticalHoldMs == clamped) return;
            _configService.Config.MapScanner.VerticalHoldMs = clamped;
            _configService.Save();
            RecordLog("Info", $"垂直步进脉宽已调整为 {clamped} ms");
        }
    }

    public int PostMoveSettleMs
    {
        get => _configService.Config.MapScanner.PostMoveSettleMs;
        set
        {
            int clamped = Math.Clamp(value, 150, 1500);
            if (_configService.Config.MapScanner.PostMoveSettleMs == clamped) return;
            _configService.Config.MapScanner.PostMoveSettleMs = clamped;
            _configService.Save();
            RecordLog("Info", $"移动稳定等待已调整为 {clamped} ms");
        }
    }

    public int TargetZoomClicks
    {
        get => _configService.Config.MapScanner.TargetZoomClicks;
        set
        {
            int clamped = Math.Clamp(value, 0, 12);
            if (_configService.Config.MapScanner.TargetZoomClicks == clamped) return;
            _configService.Config.MapScanner.TargetZoomClicks = clamped;
            _configService.Save();
            RecordLog("Info", $"最大缩放点击次数已调整为 {clamped}");
        }
    }

    public bool EnableChunkGridRectification
    {
        get => _configService.Config.MapScanner.EnableChunkGridRectification;
        set
        {
            if (_configService.Config.MapScanner.EnableChunkGridRectification == value) return;
            _configService.Config.MapScanner.EnableChunkGridRectification = value;
            _configService.Save();
            string label = IsDevTerrainExportEnabled ? "16×16 区块网格矫正与 PetitMaker 导出" : "16×16 区块正方形矫正";
            RecordLog("Info", $"{label}: {(value ? "已开启" : "已关闭")}");
        }
    }

    public bool IncludeFootprintsInCacheExport
    {
        get => _configService.Config.MapScanner.IncludeFootprintsInCacheExport;
        set
        {
            if (_configService.Config.MapScanner.IncludeFootprintsInCacheExport == value) return;
            _configService.Config.MapScanner.IncludeFootprintsInCacheExport = value;
            _configService.Save();
            RecordLog("Info", $"缓存导出包含建筑占位与占格标注: {(value ? "已开启" : "已关闭")}");
        }
    }

    public bool UseGameCacheDuringScan
    {
        get => _configService.Config.MapScanner.ExposeDevCacheFusion;
        set
        {
            if (_configService.Config.MapScanner.ExposeDevCacheFusion == value) return;
            _configService.Config.MapScanner.ExposeDevCacheFusion = value;
            _configService.Save();
            RecordLog("Info", $"大地图扫描时联动融合本地缓存: {(value ? "已开启" : "已关闭")}");
        }
    }

    public bool IsDevTerrainExportEnabled => IsDevCacheFusionEnabled();

    private bool IsDevCacheFusionEnabled() =>
        _configService.Config.MapScanner.ExposeDevCacheFusion;

    public Task<string> StartAsync(CancellationToken cancellationToken = default) =>
        StartWorkflowAsync(isOfflineStitch: false, capturesDir: null, cancellationToken);

    public Task<string> StitchDirectoryAsync(string capturesDirectory, CancellationToken cancellationToken = default) =>
        StartWorkflowAsync(isOfflineStitch: true, capturesDir: capturesDirectory, cancellationToken);

    public async Task<string> ExportFromGameCacheAsync(
        string? customJsonOutputPath = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "应用正在退出，无法执行缓存诊断。";

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isRunning)
                return "当前已有地图扫描或缓存导出任务在运行中。";

            var cts = new CancellationTokenSource();
            _runCts = cts;
            _isRunning = true;
            _statusText = "正在只读读取本地游戏缓存...";
            RecordLog("Info", "开始独立缓存导出与生态诊断（无需扫描大地图）");

            var sw = Stopwatch.StartNew();
            UpdateSnapshot(_snapshot with
            {
                IsRunning = true,
                Stage = MapScannerStage.ModelingTerrain,
                StatusMessage = _statusText,
                ProgressPercent = 5,
                ElapsedSeconds = 0,
                RecentLogs = GetRecentLogsSnapshot(),
            });

            string snapDir = Path.Combine(AppPathResolver.InstallRoot, "data", "map_scanner", "cache_snapshot");
            string? gameExe = _configService.Config.General.GameExecutablePath;
            bool includeFootprints = _configService.Config.MapScanner.IncludeFootprintsInCacheExport;

            var runTask = Task.Run(async () =>
            {
                try
                {
                    void HandleProgress(MapScannerProgressUpdate update)
                    {
                        byte[]? png = update.PreviewMat is not null ? EncodeThumbnailPng(update.PreviewMat) : _snapshot.LivePreviewPng;
                        _statusText = update.Message;
                        RecordLog("Info", update.Message);
                        UpdateSnapshot(_snapshot with
                        {
                            IsRunning = true,
                            Stage = update.Stage,
                            StatusMessage = update.Message,
                            ProgressPercent = update.ProgressPercent,
                            ElapsedSeconds = sw.Elapsed.TotalSeconds,
                            LivePreviewPng = png,
                            RecentLogs = GetRecentLogsSnapshot(),
                        });
                    }

                    var report = await MapScannerPipeline.ExportFromGameCacheAsync(
                        OutputDirectoryPath,
                        snapDir,
                        gameExecutablePath: gameExe,
                        includeFootprintsAndBuildings: includeFootprints,
                        customJsonOutputPath: customJsonOutputPath,
                        onProgress: HandleProgress,
                        logger: _logger,
                        cancellationToken: cts.Token).ConfigureAwait(false);

                    var d = report.Diagnostics;
                    string savedNote = !string.IsNullOrWhiteSpace(report.CustomSavedJsonPath)
                        ? $" · 已另存 {Path.GetFileName(report.CustomSavedJsonPath)}"
                        : string.Empty;
                    _statusText = d.InvalidFishingBodies > 0
                        ? $"缓存诊断完成 ({d.MapKeyPrefix}) · 正常刷鱼 {d.ValidFishingBodies}/{d.TotalWaterBodies} · 异常 {d.InvalidFishingBodies} 处{savedNote}"
                        : $"缓存诊断完成 ({d.MapKeyPrefix}) · 全部 {d.ValidFishingBodies} 处水域刷鱼正常{savedNote}";
                    RecordLog("Info", _statusText);

                    UpdateSnapshot(_snapshot with
                    {
                        IsRunning = false,
                        Stage = MapScannerStage.Completed,
                        StatusMessage = _statusText,
                        ProgressPercent = 100,
                        ChunkGridSummary = d.IsHexiaAligned ? "Hexia 169×140（13×12 区块对齐）" : "208×192 自定义区块网格",
                        ElapsedSeconds = sw.Elapsed.TotalSeconds,
                        TerrainPreviewPath = report.TerrainPreviewPath,
                        PetitMakerSavePath = report.CustomSavedJsonPath ?? report.PetitMakerSavePath,
                        DiagnosticsPreviewPath = report.DiagnosticsImagePath,
                        DiagnosticsReportPath = report.DiagnosticsJsonPath,
                        DiagnosticsReport = d,
                        RecentLogs = GetRecentLogsSnapshot(),
                    });
                }
                catch (OperationCanceledException)
                {
                    _statusText = "已取消本地缓存诊断";
                    RecordLog("Warn", _statusText);
                    UpdateSnapshot(_snapshot with
                    {
                        IsRunning = false,
                        Stage = MapScannerStage.Cancelled,
                        StatusMessage = _statusText,
                        ElapsedSeconds = sw.Elapsed.TotalSeconds,
                        RecentLogs = GetRecentLogsSnapshot(),
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[MapScanner] 本地缓存导出与诊断失败");
                    _statusText = $"缓存读取失败：{ex.Message}";
                    RecordLog("Error", _statusText);
                    UpdateSnapshot(_snapshot with
                    {
                        IsRunning = false,
                        Stage = MapScannerStage.Failed,
                        StatusMessage = _statusText,
                        ElapsedSeconds = sw.Elapsed.TotalSeconds,
                        RecentLogs = GetRecentLogsSnapshot(),
                    });
                }
                finally
                {
                    _isRunning = false;
                    cts.Dispose();
                }
            }, CancellationToken.None);

            Volatile.Write(ref _completion, runTask);
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task<string> StartWorkflowAsync(bool isOfflineStitch, string? capturesDir, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closing) != 0)
            return "应用正在退出，无法启动地图扫描。";

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isRunning)
                return "地图扫描或拼接任务正在运行中。";

            if (!isOfflineStitch && ResolutionPreset == "Auto")
            {
                var (gw, gh, suggested) = DetectGameWindowResolution();
                if (gw > 0 && gh > 0)
                {
                    var cfg = _configService.Config.MapScanner;
                    if (suggested == "1080p")
                    {
                        cfg.HorizontalHoldMs = 160;
                        cfg.VerticalHoldMs = 140;
                        cfg.PostMoveSettleMs = 420;
                    }
                    else
                    {
                        cfg.HorizontalHoldMs = 55;
                        cfg.VerticalHoldMs = 50;
                        cfg.PostMoveSettleMs = 400;
                    }
                    RecordLog("Info", $"自动检测游戏窗口 {gw}×{gh}，已应用 {suggested} 步进参数 (H={cfg.HorizontalHoldMs}ms, V={cfg.VerticalHoldMs}ms)");
                }
            }

            var options = BuildOptions(_configService.Config.MapScanner);
            var cts = new CancellationTokenSource();
            _runCts = cts;
            _isRunning = true;

            string actionLabel = isOfflineStitch ? "离线重拼" : "全岛实时扫描";
            _statusText = $"正在启动{actionLabel}...";
            RecordLog("Info", $"开始任务: {actionLabel}" + (isOfflineStitch ? $" ({capturesDir})" : " (2K M-地图 S 型采集)"));

            var sw = Stopwatch.StartNew();
            UpdateSnapshot(_snapshot with
            {
                IsRunning = true,
                Stage = isOfflineStitch ? MapScannerStage.Stitching : MapScannerStage.PreparingMap,
                StatusMessage = _statusText,
                ProgressPercent = 0,
                CapturedTiles = 0,
                StitchedTiles = 0,
                CurrentRow = 0,
                CurrentCol = 0,
                MedianResidualPx = 0,
                ElapsedSeconds = 0,
                RecentLogs = GetRecentLogsSnapshot(),
            });

            var runTask = Task.Run(async () =>
            {
                try
                {
                    var window = isOfflineStitch ? null : new LiveMapWindowAdapter(_processDetector);
                    var input = isOfflineStitch ? null : new LiveMapInputAdapter(_processDetector, _logger);
                    var pipeline = new MapScannerPipeline(options, window, input, _logger, _ocrEngine);

                    void HandleProgress(MapScannerProgressUpdate update)
                    {
                        byte[]? png = update.PreviewMat is not null ? EncodeThumbnailPng(update.PreviewMat) : _snapshot.LivePreviewPng;
                        _statusText = update.Message;
                        if (update.Stage is MapScannerStage.PreparingMap or MapScannerStage.SeekingCorner or MapScannerStage.Stitching
                            or MapScannerStage.RectifyingGrid or MapScannerStage.ModelingTerrain or MapScannerStage.Exporting)
                        {
                            RecordLog("Info", update.Message);
                        }
                        UpdateSnapshot(_snapshot with
                        {
                            IsRunning = true,
                            Stage = update.Stage,
                            StatusMessage = update.Message,
                            ProgressPercent = update.ProgressPercent,
                            CapturedTiles = update.CapturedTiles > 0 ? update.CapturedTiles : _snapshot.CapturedTiles,
                            CurrentRow = update.CurrentRow > 0 ? update.CurrentRow : _snapshot.CurrentRow,
                            CurrentCol = update.CurrentCol > 0 ? update.CurrentCol : _snapshot.CurrentCol,
                            ElapsedSeconds = sw.Elapsed.TotalSeconds,
                            LivePreviewPng = png,
                            RecentLogs = GetRecentLogsSnapshot(),
                        });
                    }

                    MapScanReport report = isOfflineStitch
                        ? await pipeline.StitchCapturesAsync(capturesDir!, OutputDirectoryPath, HandleProgress, cts.Token).ConfigureAwait(false)
                        : await pipeline.RunLiveScanAsync(CapturesDirectoryPath, OutputDirectoryPath, HandleProgress, cts.Token).ConfigureAwait(false);

                    string chunkText = report.ChunkGrid is { } g
                        ? $"{g.ChunksX}×{g.ChunksY} 区块 ({g.CellsX}×{g.CellsY} 格)"
                        : "未检测到区块网格";
                    _statusText = $"完成 · 拼接 {report.FramesStitched}/{report.FramesSampled} 张 · 残差 {report.MedianResidualPx:F2} px";
                    RecordLog("Info", $"{actionLabel}完成: {report.CanvasWidth}×{report.CanvasHeight}, 残差 {report.MedianResidualPx:F2} px, {chunkText}");

                    UpdateSnapshot(_snapshot with
                    {
                        IsRunning = false,
                        Stage = MapScannerStage.Completed,
                        StatusMessage = _statusText,
                        ProgressPercent = 100,
                        CapturedTiles = report.FramesSampled,
                        StitchedTiles = report.FramesStitched,
                        MedianResidualPx = report.MedianResidualPx,
                        CanvasWidth = report.CanvasWidth,
                        CanvasHeight = report.CanvasHeight,
                        ChunkGridSummary = chunkText,
                        ElapsedSeconds = sw.Elapsed.TotalSeconds,
                        ActiveCapturesDirectory = report.CapturesDirectory,
                        StitchedImagePath = report.StitchedImagePath,
                        SquareStitchedPath = report.SquareStitchedPath,
                        TerrainPreviewPath = report.TerrainPreviewPath,
                        GridComparisonPath = report.GridComparisonPath,
                        PetitMakerSavePath = report.PetitMakerSavePath,
                        RecentLogs = GetRecentLogsSnapshot(),
                    });
                    NotifyScanCompleted(report);
                }
                catch (OperationCanceledException)
                {
                    _statusText = "已取消地图扫描任务";
                    RecordLog("Warn", "任务已由用户取消");
                    UpdateSnapshot(_snapshot with
                    {
                        IsRunning = false,
                        Stage = MapScannerStage.Cancelled,
                        StatusMessage = _statusText,
                        ElapsedSeconds = sw.Elapsed.TotalSeconds,
                        RecentLogs = GetRecentLogsSnapshot(),
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[MapScanner] 任务执行失败");
                    _statusText = $"失败：{ex.Message}";
                    RecordLog("Error", $"失败: {ex.Message}");
                    UpdateSnapshot(_snapshot with
                    {
                        IsRunning = false,
                        Stage = MapScannerStage.Failed,
                        StatusMessage = _statusText,
                        ElapsedSeconds = sw.Elapsed.TotalSeconds,
                        RecentLogs = GetRecentLogsSnapshot(),
                    });
                }
                finally
                {
                    _isRunning = false;
                    cts.Dispose();
                }
            }, CancellationToken.None);

            Volatile.Write(ref _completion, runTask);
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_isRunning)
                return "当前未在运行地图扫描。";

            try { _runCts?.Cancel(); } catch { }
            _statusText = "正在停止并释放按键...";
            RecordLog("Warn", _statusText);
            UpdateSnapshot(_snapshot with
            {
                StatusMessage = _statusText,
                RecentLogs = GetRecentLogsSnapshot(),
            });
            return _statusText;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void RequestStop(long deadlineMs)
    {
        Interlocked.Exchange(ref _closing, 1);
        try { _runCts?.Cancel(); } catch { }
    }

    private MapScannerOptions BuildOptions(MapScannerConfig cfg) => new()
    {
        OpenMapKey = cfg.OpenMapKey,
        PanUpKey = cfg.PanUpKey,
        PanDownKey = cfg.PanDownKey,
        PanLeftKey = cfg.PanLeftKey,
        PanRightKey = cfg.PanRightKey,
        HorizontalHoldMs = cfg.HorizontalHoldMs,
        VerticalHoldMs = cfg.VerticalHoldMs,
        PostMoveSettleMs = cfg.PostMoveSettleMs,
        CornerSeekHoldMs = cfg.CornerSeekHoldMs,
        CornerSeekMaxSteps = cfg.CornerSeekMaxSteps,
        ClickHoverMs = cfg.ClickHoverMs,
        TargetZoomClicks = cfg.TargetZoomClicks,
        MaxRows = cfg.MaxRows,
        MaxCols = cfg.MaxCols,
        StallMadThreshold = cfg.StallMadThreshold,
        StallConfirmSteps = cfg.StallConfirmSteps,
        PhaseResponseMin = cfg.PhaseResponseMin,
        GridCellPx = cfg.GridCellPx,
        EnableChunkGridRectification = cfg.EnableChunkGridRectification,
        UseGameCacheTerrainFusion = cfg.ExposeDevCacheFusion,
        ExportTerrainAndPetitMaker = cfg.ExposeDevCacheFusion,
        GameExecutablePath = _configService.Config.General.GameExecutablePath,
        CacheSnapshotDirectory = Path.Combine(AppPathResolver.InstallRoot, "data", "map_scanner", "cache_snapshot"),
    };

    private static byte[]? EncodeThumbnailPng(Mat mat)
    {
        try
        {
            if (mat.Empty()) return null;
            if (mat.Cols <= MaxPreviewWidth)
                return mat.ImEncode(".png");

            double scale = MaxPreviewWidth / (double)mat.Cols;
            using var resized = new Mat();
            Cv2.Resize(mat, resized, new Size(MaxPreviewWidth, Math.Max(1, (int)Math.Round(mat.Rows * scale))), 0, 0, InterpolationFlags.Area);
            return resized.ImEncode(".png");
        }
        catch
        {
            return null;
        }
    }

    private MapScannerSnapshot CreateIdleSnapshot()
    {
        bool devExport = IsDevTerrainExportEnabled;
        string stitched = Path.Combine(OutputDirectoryPath, "live_stitched.png");
        string square = Path.Combine(OutputDirectoryPath, "live_stitched_square.png");
        string preview = Path.Combine(OutputDirectoryPath, "cache_terrain_preview.png");
        if (!File.Exists(preview)) preview = Path.Combine(OutputDirectoryPath, "live_terrain_preview.png");
        string comparison = Path.Combine(OutputDirectoryPath, "live_grid_comparison.png");
        string pmSave = Path.Combine(OutputDirectoryPath, "cache_petitmaker_save.json");
        if (!File.Exists(pmSave)) pmSave = Path.Combine(OutputDirectoryPath, "live_petitmaker_save.json");
        string diagImg = Path.Combine(OutputDirectoryPath, "cache_diagnostics_map.png");
        string diagJson = Path.Combine(OutputDirectoryPath, "cache_diagnostics_report.json");

        IslandDiagnosticsReport? cachedDiag = null;
        if (File.Exists(diagJson))
        {
            try
            {
                cachedDiag = JsonConvert.DeserializeObject<IslandDiagnosticsReport>(File.ReadAllText(diagJson));
            }
            catch { }
        }

        return new MapScannerSnapshot(
            IsRunning: false,
            Stage: MapScannerStage.Idle,
            StatusMessage: _statusText,
            ProgressPercent: 0,
            CapturedTiles: 0,
            StitchedTiles: 0,
            CurrentRow: 0,
            CurrentCol: 0,
            MedianResidualPx: 0,
            CanvasWidth: 0,
            CanvasHeight: 0,
            ChunkGridSummary: cachedDiag is not null
                ? (cachedDiag.IsHexiaAligned ? $"Hexia 169×140 ({cachedDiag.MapKeyPrefix})" : $"208×192 ({cachedDiag.MapKeyPrefix})")
                : "尚未运行",
            ElapsedSeconds: 0,
            ActiveCapturesDirectory: Directory.Exists(CapturesDirectoryPath) ? CapturesDirectoryPath : null,
            StitchedImagePath: File.Exists(stitched) ? stitched : null,
            SquareStitchedPath: File.Exists(square) ? square : null,
            TerrainPreviewPath: File.Exists(preview) ? preview : null,
            GridComparisonPath: devExport && File.Exists(comparison) ? comparison : null,
            PetitMakerSavePath: File.Exists(pmSave) ? pmSave : null,
            LivePreviewPng: null,
            RecentLogs: ["日志将同步写入 data/logs/better_petit_planet.log"],
            DiagnosticsPreviewPath: File.Exists(diagImg) ? diagImg : null,
            DiagnosticsReportPath: File.Exists(diagJson) ? diagJson : null,
            DiagnosticsReport: cachedDiag);
    }

    private void RecordLog(string level, string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] [{level}] {message}";
        lock (_logLock)
        {
            _recentLogs.Enqueue(line);
            while (_recentLogs.Count > MaxUiLogEntries) _recentLogs.Dequeue();
        }
    }

    private IReadOnlyList<string> GetRecentLogsSnapshot()
    {
        lock (_logLock)
        {
            var arr = _recentLogs.ToArray();
            Array.Reverse(arr);
            return arr;
        }
    }

    private void UpdateSnapshot(MapScannerSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyScanCompleted(MapScanReport report)
    {
        try
        {
            ScanCompleted?.Invoke(this, report);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MapScanner] 扫描完成事件订阅处理异常");
        }
    }
}
