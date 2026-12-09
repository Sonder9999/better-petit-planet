using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.GameTask.Music.Overlay;
using BetterPetitPlanet.View.Windows;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Live minimap and layered navigation service backed by MapScanner outputs (flat stitched map + TerrainModel / BTID-NVDB),
/// PoseEstimator2D, WeightedNavigationGrid, TspRoutePlanner, and native WPF MinimapOverlayWindow.
/// </summary>
public sealed class LiveMinimapNavigationService : IMinimapNavigationService, IDisposable
{
    private readonly IConfigService _configService;
    private readonly IMapScannerService _mapScannerService;
    private readonly GameWindowTracker _windowTracker;
    private readonly ILogger<LiveMinimapNavigationService> _logger;
    private readonly BeaconNavigationService _beaconNavService;
    private readonly MapReturnToCoastService _mapReturnService;
    private readonly object _stateLock = new();
    private readonly object _autoNavLock = new();
    private CancellationTokenSource? _autoNavCts;
    private bool _isAutoNavRunning;
    private string _autoNavStatusText = "待命";
    private readonly HashSet<string> _excludedPoiIds = new(StringComparer.OrdinalIgnoreCase);

    private WeightedNavigationGrid? _grid;
    private PoseEstimator2D? _poseEstimator;
    private MetricField _metricField = new(0.05, 0.05);
    private MotionCalibrationProfile _calibration = new();
    private List<IslandPoi> _pois = [];
    private IReadOnlyList<NavWaypoint> _activePath = Array.Empty<NavWaypoint>();
    private string? _mapImagePath;
    private int _mapWidthPx;
    private int _mapHeightPx;
    private string _loadedMapName = "未加载（等待地图扫描输出）";
    private long _revision;

    private DispatcherTimer? _overlayTimer;
    private MinimapOverlayWindow? _overlayWindow;
    private bool _isEditMode;
    private bool _isRunning;
    private bool _disposed;
    private string _statusText = "就绪 · 可加载最新全岛地图并开启悬浮小地图";
    private MinimapRenderSnapshot _snapshot;

    public BetaModuleDescriptor Descriptor { get; } = new(
        "minimap-nav",
        "小地图与分层寻路",
        "Beta · 玩法与地图",
        "已接入 · 导航底座",
        "BetterPetitPlanet.GameTask.Navigation",
        true);

    public bool IsRunning => _isRunning;
    public bool IsAutoNavRunning => _isAutoNavRunning;
    public string AutoNavStatusText => Volatile.Read(ref _autoNavStatusText);
    public string StatusText => Volatile.Read(ref _statusText);
    public string LoadedMapName => Volatile.Read(ref _loadedMapName);
    public Task Completion => Task.CompletedTask;

    public WeightedNavigationGrid? ActiveGrid { get { lock (_stateLock) return _grid; } }
    public PoseEstimator2D? ActivePoseEstimator { get { lock (_stateLock) return _poseEstimator; } }
    public MotionCalibrationProfile CalibrationProfile { get { lock (_stateLock) return _calibration.Clone(); } }
    public MinimapRenderSnapshot CurrentSnapshot { get { lock (_stateLock) return _snapshot; } }

    public int FishingSpotsCount { get { lock (_stateLock) return _pois.Count(p => p.Kind == "fishing"); } }
    public int BeachZonesCount { get { lock (_stateLock) return _pois.Count(p => p.Kind == "beach"); } }
    public int TreesAndOresCount { get { lock (_stateLock) return _pois.Count(p => p.Kind is "tree" or "ore"); } }
    public int FarmAndFlowerTilesCount { get { lock (_stateLock) return _pois.Count(p => p.Kind is "farm" or "flower"); } }

    public string PoseSummaryText
    {
        get
        {
            lock (_stateLock)
            {
                var p = _poseEstimator?.GetSnapshot();
                if (p is null) return "未定位 · 仅显示底图";
                string yawStr = p.YawKnown ? $"{p.YawDeg:F0}°" : "未知";
                return $"({p.X:F0}, {p.Y:F0}) · 朝向 {yawStr} · 置信度 {p.Confidence:P0} · {p.Source}";
            }
        }
    }

    public bool MinimapOverlayEnabled
    {
        get => _configService.Config.MinimapNavigation.OverlayEnabled;
        set
        {
            _configService.Config.MinimapNavigation.OverlayEnabled = value;
            _configService.Save();
            if (value) _ = StartAsync();
            else _ = StopAsync();
            NotifyStateChanged();
        }
    }

    public bool LayeredAStarEnabled
    {
        get => _configService.Config.MinimapNavigation.LayeredAStarEnabled;
        set
        {
            _configService.Config.MinimapNavigation.LayeredAStarEnabled = value;
            _configService.Save();
            NotifyStateChanged();
        }
    }

    public int MinimapSizePx
    {
        get => Math.Clamp(_configService.Config.MinimapNavigation.SizePx, 140, 720);
        set
        {
            _configService.Config.MinimapNavigation.SizePx = Math.Clamp(value, 140, 720);
            _configService.Save();
            SyncOverlayPresentation();
            NotifyStateChanged();
        }
    }

    public int MinimapOpacityPercent
    {
        get => Math.Clamp(_configService.Config.MinimapNavigation.OpacityPercent, 25, 100);
        set
        {
            _configService.Config.MinimapNavigation.OpacityPercent = Math.Clamp(value, 25, 100);
            _configService.Save();
            SyncOverlayPresentation();
            NotifyStateChanged();
        }
    }

    public bool IsEditMode
    {
        get => _isEditMode;
        set
        {
            _isEditMode = value;
            RebuildSnapshotLocked();
            SyncOverlayPresentation();
            NotifyStateChanged();
        }
    }

    public bool IsOverviewMode
    {
        get => _configService.Config.MinimapNavigation.IsOverviewMode;
        set
        {
            _configService.Config.MinimapNavigation.IsOverviewMode = value;
            _configService.Save();
            RebuildSnapshotLocked();
            SyncOverlayPresentation();
            NotifyStateChanged();
        }
    }

    public bool IsWindowedMode
    {
        get => _configService.Config.MinimapNavigation.IsWindowedMode;
        set
        {
            if (_configService.Config.MinimapNavigation.IsWindowedMode == value) return;
            _configService.Config.MinimapNavigation.IsWindowedMode = value;
            _configService.Save();
            if (_isRunning)
                RecreateOverlayWindow();
            NotifyStateChanged();
        }
    }

    public bool AllowScreenCapture
    {
        get => _configService.Config.MinimapNavigation.AllowScreenCapture;
        set
        {
            _configService.Config.MinimapNavigation.AllowScreenCapture = value;
            _configService.Save();
            SyncOverlayPresentation();
            NotifyStateChanged();
        }
    }

    public event EventHandler? StateChanged;

    public LiveMinimapNavigationService(
        IConfigService configService,
        IMapScannerService mapScannerService,
        GameProcessDetector processDetector,
        ILogger<LiveMinimapNavigationService> logger,
        IOcrEngine? ocrEngine = null)
    {
        _configService = configService;
        _mapScannerService = mapScannerService;
        _windowTracker = new GameWindowTracker(processDetector);
        _logger = logger;
        var navRuntime = new LiveNavigationRuntimeAdapter(processDetector, "AutoNav3D");
        _beaconNavService = new BeaconNavigationService(navRuntime, ocrEngine, logger);
        _mapReturnService = new MapReturnToCoastService(navRuntime, ocrEngine, logger);

        var cfg = _configService.Config.MinimapNavigation;
        foreach (var id in cfg.ExcludedPoiIds)
            _excludedPoiIds.Add(id);

        _calibration = MotionCalibrationService.SanitizeProfile(new MotionCalibrationProfile
        {
            WalkSpeedMps = cfg.WalkSpeedMps,
            SprintBurstSpeedMps = cfg.SprintBurstSpeedMps,
            SprintCruiseSpeedMps = cfg.SprintCruiseSpeedMps,
            SlowWalkSpeedMps = cfg.SlowWalkSpeedMps,
            DegPerPx = cfg.DegPerPx
        });

        _snapshot = new MinimapRenderSnapshot(
            0, null, 0, 0, null, Array.Empty<NavWaypoint>(), Array.Empty<IslandPoi>(), 0, 0, cfg.IsOverviewMode, false, _statusText);
    }

    public async Task<string> StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return "服务已释放";

        if (_grid is null)
            await ReloadLatestMapAsync(cancellationToken).ConfigureAwait(false);

        _isRunning = true;
        _statusText = $"小地图运行中 · {LoadedMapName}";
        StartOverlayOnDispatcher();
        NotifyStateChanged();
        return _statusText;
    }

    public Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        _isRunning = false;
        _statusText = "小地图已关闭";
        StopOverlayOnDispatcher();
        NotifyStateChanged();
        return Task.FromResult(_statusText);
    }

    public void RequestStop(long deadlineMs)
    {
        _isRunning = false;
        StopAutoNavigation();
        StopOverlayOnDispatcher();
    }

    public async Task<BeaconNavigationResult> StartBeaconNavigationAsync(
        BeaconNavigationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return new BeaconNavigationResult(false, "服务已释放", 0, 0, 0);

        CancellationTokenSource linkedCts;
        lock (_autoNavLock)
        {
            if (_isAutoNavRunning)
                return new BeaconNavigationResult(false, "已有自动寻路或返海任务正在运行", 0, 0, 0);
            _autoNavCts?.Dispose();
            _autoNavCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _autoNavCts;
            _isAutoNavRunning = true;
            _autoNavStatusText = "3D 信标寻路启动中...";
        }
        NotifyStateChanged();

        try
        {
            var progress = new Progress<string>(msg =>
            {
                Volatile.Write(ref _autoNavStatusText, msg);
                NotifyStateChanged();
            });
            var result = await _beaconNavService.NavigateToBeaconAsync(options, progress, linkedCts.Token).ConfigureAwait(false);
            Volatile.Write(ref _autoNavStatusText, result.Reason);
            return result;
        }
        finally
        {
            lock (_autoNavLock)
            {
                _isAutoNavRunning = false;
                if (ReferenceEquals(_autoNavCts, linkedCts))
                    _autoNavCts = null;
            }
            linkedCts.Dispose();
            NotifyStateChanged();
        }
    }

    public async Task<MapReturnToCoastResult> StartReturnToCoastAsync(
        MapReturnToCoastOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return new MapReturnToCoastResult(false, "服务已释放", null, null, 0);

        CancellationTokenSource linkedCts;
        lock (_autoNavLock)
        {
            if (_isAutoNavRunning)
                return new MapReturnToCoastResult(false, "已有自动寻路或返海任务正在运行", null, null, 0);
            _autoNavCts?.Dispose();
            _autoNavCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _autoNavCts;
            _isAutoNavRunning = true;
            _autoNavStatusText = "大地图返海启动中...";
        }
        NotifyStateChanged();

        try
        {
            var opt = options ?? new MapReturnToCoastOptions();
            if (opt.DegPerPx <= 1e-4)
                opt.DegPerPx = CalibrationProfile.DegPerPx;

            var progress = new Progress<string>(msg =>
            {
                Volatile.Write(ref _autoNavStatusText, msg);
                NotifyStateChanged();
            });
            var result = await _mapReturnService.ReturnToCoastAsync(opt, progress, linkedCts.Token).ConfigureAwait(false);
            Volatile.Write(ref _autoNavStatusText, result.Reason);
            return result;
        }
        finally
        {
            lock (_autoNavLock)
            {
                _isAutoNavRunning = false;
                if (ReferenceEquals(_autoNavCts, linkedCts))
                    _autoNavCts = null;
            }
            linkedCts.Dispose();
            NotifyStateChanged();
        }
    }

    public void StopAutoNavigation()
    {
        lock (_autoNavLock)
        {
            try
            {
                _autoNavCts?.Cancel();
            }
            catch
            {
                // ignore already disposed CTS
            }
        }
    }

    public const int MaxMapImageEdgePx = MapChunkGridDetector.MaxRectifiedEdgePx;

    public Task<string> ReloadLatestMapAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            try
            {
                string outDir = _mapScannerService.OutputDirectoryPath;
                string? imgPath = FindLatestMapImage(outDir);
                string? terrainJson = FindLatestFile(outDir, "terrain_model.json");

                if (imgPath is null && terrainJson is null)
                {
                    if (TryLoadFromGameCacheCore(out string cacheStatus))
                        return cacheStatus;
                }

                int mapW = 0, mapH = 0;
                double imgScale = 1.0;
                if (imgPath is not null)
                {
                    using var mat = Cv2.ImRead(imgPath, ImreadModes.Color);
                    if (!mat.Empty())
                    {
                        int maxEdge = Math.Max(mat.Width, mat.Height);
                        if (maxEdge > MaxMapImageEdgePx)
                        {
                            imgScale = MaxMapImageEdgePx / (double)maxEdge;
                            int newW = Math.Max(64, (int)Math.Round(mat.Width * imgScale));
                            int newH = Math.Max(64, (int)Math.Round(mat.Height * imgScale));
                            using var resized = new Mat();
                            Cv2.Resize(mat, resized, new OpenCvSharp.Size(newW, newH), 0, 0, InterpolationFlags.Area);
                            string boundedDir = Path.Combine(AppContext.BaseDirectory, "data", "cache_minimap");
                            Directory.CreateDirectory(boundedDir);
                            string boundedPath = Path.Combine(boundedDir, "bounded_map_preview.png");
                            Cv2.ImWrite(boundedPath, resized);
                            imgPath = boundedPath;
                            mapW = newW;
                            mapH = newH;
                            _logger.LogInformation(
                                "[MinimapNav] Oversized map {OldW}x{OldH} downscaled to {NewW}x{NewH} (cap {Cap}px).",
                                mat.Width, mat.Height, newW, newH, MaxMapImageEdgePx);
                        }
                        else
                        {
                            mapW = mat.Width;
                            mapH = mat.Height;
                        }
                    }
                }

                WeightedNavigationGrid? grid = null;
                if (terrainJson is not null)
                    grid = TryLoadGridFromTerrainJson(terrainJson);

                if (grid is null && mapW > 0 && mapH > 0)
                {
                    int cellPx = Math.Max(8, (int)Math.Round(24 * imgScale));
                    int rows = Math.Max(4, mapH / cellPx);
                    int cols = Math.Max(4, mapW / cellPx);
                    var kinds = new TerrainCellKind[rows, cols];
                    var elev = new int[rows, cols];
                    grid = new WeightedNavigationGrid(kinds, elev, cellPx, MetricField.DefaultMetersPerCell, false);
                }

                lock (_stateLock)
                {
                    _mapImagePath = imgPath;
                    _mapWidthPx = mapW;
                    _mapHeightPx = mapH;
                    _grid = grid;

                    if (grid is not null)
                    {
                        _metricField = MetricField.FromUniformCell(grid.CellSizePx, grid.CellSizePx, grid.MetersPerCell);
                        _calibration.MetersPerPixelX = _metricField.MetersPerPixelX;
                        _calibration.MetersPerPixelY = _metricField.MetersPerPixelY;
                        _poseEstimator = new PoseEstimator2D(_metricField, _calibration);
                        _poseEstimator.InitializePose(mapW * 0.5, mapH * 0.5, 0.0, yawKnown: false, source: "map_center_init");
                    }

                    _loadedMapName = imgPath is not null
                        ? $"{Path.GetFileName(imgPath)} ({mapW}×{mapH})"
                        : "未找到扫描底图（请先在地图扫描页生成或使用缓存直出）";

                    _revision++;
                    _statusText = imgPath is not null
                        ? $"已加载底图：{_loadedMapName}" + (terrainJson is not null ? " + 分层地形栅格" : "（纯平回退栅格）")
                        : "未找到地图扫描输出与本地游戏缓存，已使用空白画布";
                    RebuildSnapshotCore();
                }

                SyncOverlaySnapshot();
                NotifyStateChanged();
                return StatusText;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MinimapNav] 加载最新地图失败");
                _statusText = $"加载地图失败：{ex.Message}";
                NotifyStateChanged();
                return _statusText;
            }
        }, cancellationToken);
    }

    public Task<string> LoadFromGameCacheAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (TryLoadFromGameCacheCore(out string status))
                return status;

            _statusText = status;
            NotifyStateChanged();
            return status;
        }, cancellationToken);
    }

    private bool TryLoadFromGameCacheCore(out string statusMessage)
    {
        try
        {
            string snapshotRoot = Path.Combine(AppContext.BaseDirectory, "data", "game_cache_snapshots");
            var key = new MapKey();
            var snapshot = GameCacheSnapshotService.SyncReadOnlySnapshot(
                snapshotRoot,
                gameExecutablePath: null,
                key,
                _logger);

            var worldGrid = new WorldGrid();
            var layers = BtidNvdbParser.LoadBtidMasks(snapshot, key, worldGrid);
            byte[] nvdbBytes = File.ReadAllBytes(snapshot.NavmeshPath);
            var polygons = BtidNvdbParser.ParseNvdb(nvdbBytes, surface: 0, key: key);
            var nav = BtidNvdbParser.RasterizeNavmesh(polygons, worldGrid, samples: 2);

            using var rendered = RenderAndSaveCacheMap(nav, layers, snapshot.Uid, out string pngPath, out int cellPx);
            var fusion = GameCacheTerrainFuser.FuseToTerrainModel(snapshot, nav, layers, cellPx: cellPx);
            var grid = WeightedNavigationGrid.FromTerrainModel(fusion.Model, worldGrid.MetersPerCell, applySoftHazardBuffer: true);

            lock (_stateLock)
            {
                _mapImagePath = pngPath;
                _mapWidthPx = rendered.Width;
                _mapHeightPx = rendered.Height;
                _grid = grid;

                _metricField = MetricField.FromUniformCell(grid.CellSizePx, grid.CellSizePx, grid.MetersPerCell);
                _calibration.MetersPerPixelX = _metricField.MetersPerPixelX;
                _calibration.MetersPerPixelY = _metricField.MetersPerPixelY;
                _poseEstimator = new PoseEstimator2D(_metricField, _calibration);
                _poseEstimator.InitializePose(rendered.Width * 0.5, rendered.Height * 0.5, 0.0, yawKnown: false, source: "game_cache_init");

                _loadedMapName = $"游戏缓存直出 UID {snapshot.Uid} ({rendered.Width}×{rendered.Height})";
                _revision++;
                _statusText = $"已从 BTID/NVDB 缓存直出底图（UID {snapshot.Uid} · {worldGrid.Width}×{worldGrid.Height} 格 · 无需扫图）";
                RebuildSnapshotCore();
                statusMessage = _statusText;
            }

            SyncOverlaySnapshot();
            NotifyStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation("[MinimapNav] BTID/NVDB 缓存直出不可用：{Message}", ex.Message);
            statusMessage = $"缓存直出失败：{ex.Message}";
            return false;
        }
    }

    private static Mat RenderAndSaveCacheMap(
        NavGrid nav,
        IReadOnlyDictionary<string, bool[,]> layers,
        string uid,
        out string pngPath,
        out int effectiveCellPx)
    {
        var (img, cellPx) = GameCacheTerrainFuser.RenderTerrainGridMap(nav, layers, cellPx: 16, maxEdgePx: MaxMapImageEdgePx);
        effectiveCellPx = cellPx;
        string dir = Path.Combine(AppContext.BaseDirectory, "data", "cache_minimap");
        Directory.CreateDirectory(dir);
        pngPath = Path.Combine(dir, $"cache_terrain_{uid}.png");
        Cv2.ImWrite(pngPath, img);
        return img;
    }

    public Task<string> PlanRouteAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            lock (_stateLock)
            {
                if (_grid is null)
                {
                    _statusText = "请先加载地图扫描底图后再规划路径";
                    return _statusText;
                }

                var pose = _poseEstimator?.GetSnapshot();
                var start = pose is not null
                    ? new Point2D(pose.X, pose.Y)
                    : new Point2D(_mapWidthPx * 0.5, _mapHeightPx * 0.5);

                if (_pois.Count == 0)
                {
                    _statusText = "当前地图尚无 POI 点位（可由自动砍树/采集任务注入目标点）";
                    return _statusText;
                }

                var route = TspRoutePlanner.PlanRoute(_grid, start, _pois, allowJump: LayeredAStarEnabled);
                _activePath = route.Segments.SelectMany(s => s.Path.Waypoints).ToList();
                _revision++;
                _statusText = $"TSP 路径规划完成：{route.Segments.Count} 段，总代价 {route.TotalCost:F1}，不可达 {route.UnreachableIds.Count}";
                RebuildSnapshotCore();
            }

            SyncOverlaySnapshot();
            NotifyStateChanged();
            return StatusText;
        }, cancellationToken);
    }

    public Task<string> SaveMinimapScreenshotAsync(CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return Task.FromResult("当前无 UI 线程，无法保存小地图截图。");

        dispatcher.BeginInvoke(() =>
        {
            if (_overlayWindow is null || !_overlayWindow.IsVisible)
            {
                tcs.TrySetResult("请先开启小地图窗口后再截图保存。");
                return;
            }

            string dir = Path.Combine(AppContext.BaseDirectory, "data", "diagnostics", "minimap");
            string file = Path.Combine(dir, $"minimap_{DateTimeOffset.Now:yyyyMMdd_HHmmss_fff}.png");
            bool ok = _overlayWindow.SavePng(file);
            _statusText = ok ? $"小地图截图已保存：{file}" : "小地图截图保存失败";
            NotifyStateChanged();
            tcs.TrySetResult(_statusText);
        });

        return tcs.Task;
    }

    public void TogglePoiExcluded(string poiId)
    {
        lock (_stateLock)
        {
            if (!_excludedPoiIds.Add(poiId))
                _excludedPoiIds.Remove(poiId);

            for (int i = 0; i < _pois.Count; i++)
            {
                if (string.Equals(_pois[i].Id, poiId, StringComparison.OrdinalIgnoreCase))
                    _pois[i] = _pois[i] with { Excluded = _excludedPoiIds.Contains(poiId) };
            }

            _configService.Config.MinimapNavigation.ExcludedPoiIds = _excludedPoiIds.ToList();
            _configService.Save();
            _revision++;
            RebuildSnapshotCore();
        }

        SyncOverlaySnapshot();
        NotifyStateChanged();
    }

    public void ExcludePoisInMapRect(double x1, double y1, double x2, double y2)
    {
        lock (_stateLock)
        {
            bool changed = false;
            for (int i = 0; i < _pois.Count; i++)
            {
                var p = _pois[i];
                if (p.X >= x1 && p.X <= x2 && p.Y >= y1 && p.Y <= y2 && !p.Excluded)
                {
                    _excludedPoiIds.Add(p.Id);
                    _pois[i] = p with { Excluded = true };
                    changed = true;
                }
            }

            if (!changed) return;
            _configService.Config.MinimapNavigation.ExcludedPoiIds = _excludedPoiIds.ToList();
            _configService.Save();
            _revision++;
            RebuildSnapshotCore();
        }

        SyncOverlaySnapshot();
        NotifyStateChanged();
    }

    public void ClearExcludedPois()
    {
        lock (_stateLock)
        {
            _excludedPoiIds.Clear();
            for (int i = 0; i < _pois.Count; i++)
                _pois[i] = _pois[i] with { Excluded = false };
            _configService.Config.MinimapNavigation.ExcludedPoiIds.Clear();
            _configService.Save();
            _revision++;
            RebuildSnapshotCore();
        }

        SyncOverlaySnapshot();
        NotifyStateChanged();
    }

    public void UpdatePoseFromExternal(PlayerPose2D pose)
    {
        lock (_stateLock)
        {
            _poseEstimator ??= new PoseEstimator2D(_metricField, _calibration);
            _poseEstimator.InitializePose(pose.X, pose.Y, pose.YawDeg, pose.YawKnown, pose.Source);
            RebuildSnapshotCore();
        }
        SyncOverlaySnapshot();
    }

    public void UpdateActiveRoute(IReadOnlyList<NavWaypoint> waypoints, IReadOnlyList<IslandPoi>? pois = null)
    {
        lock (_stateLock)
        {
            _activePath = waypoints ?? Array.Empty<NavWaypoint>();
            if (pois is not null)
            {
                _pois = pois.Select(p => p with { Excluded = p.Excluded || _excludedPoiIds.Contains(p.Id) }).ToList();
            }
            _revision++;
            RebuildSnapshotCore();
        }

        SyncOverlaySnapshot();
        NotifyStateChanged();
    }

    private void StartOverlayOnDispatcher()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_isRunning) return;
            EnsureOverlayWindow();

            if (_overlayTimer is null)
            {
                _overlayTimer = new DispatcherTimer(DispatcherPriority.Render)
                {
                    Interval = TimeSpan.FromMilliseconds(90) // ~11 Hz
                };
                _overlayTimer.Tick += OnOverlayTick;
            }
            _overlayTimer.Start();
            SyncOverlaySnapshot();
        });
    }

    private void StopOverlayOnDispatcher()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        dispatcher.BeginInvoke(() =>
        {
            _overlayTimer?.Stop();
            CloseOverlayWindow();
        });
    }

    private void RecreateOverlayWindow()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        dispatcher.BeginInvoke(() =>
        {
            CloseOverlayWindow();
            if (_isRunning && !_disposed)
            {
                EnsureOverlayWindow();
                SyncOverlaySnapshot();
            }
        });
    }

    private void EnsureOverlayWindow()
    {
        if (_overlayWindow is not null) return;

        var cfg = _configService.Config.MinimapNavigation;
        _overlayWindow = new MinimapOverlayWindow(cfg.IsWindowedMode);
        _overlayWindow.PoiClicked += TogglePoiExcluded;
        _overlayWindow.BoxSelectCompleted += ExcludePoisInMapRect;
        _overlayWindow.SizeAdjusted += sz => MinimapSizePx = sz;
        _overlayWindow.WindowMoved += (left, top) =>
        {
            cfg.WindowLeft = left;
            cfg.WindowTop = top;
        };
        _overlayWindow.Closed += (_, _) =>
        {
            _overlayWindow = null;
        };

        if (!double.IsNaN(cfg.WindowLeft) && !double.IsNaN(cfg.WindowTop))
        {
            _overlayWindow.WindowStartupLocation = WindowStartupLocation.Manual;
            _overlayWindow.Left = cfg.WindowLeft;
            _overlayWindow.Top = cfg.WindowTop;
        }
        else
        {
            _overlayWindow.WindowStartupLocation = WindowStartupLocation.Manual;
            _overlayWindow.Left = 24;
            _overlayWindow.Top = 24;
        }

        _overlayWindow.ConfigurePresentation(MinimapSizePx, MinimapOpacityPercent, _isEditMode, AllowScreenCapture);
        _overlayWindow.Show();
    }

    private void CloseOverlayWindow()
    {
        if (_overlayWindow is null) return;
        try { _overlayWindow.Close(); } catch { }
        _overlayWindow = null;
    }

    private void OnOverlayTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isRunning || _overlayWindow is null) return;

        if (!IsWindowedMode && !_isEditMode)
        {
            var game = _windowTracker.Sample();
            bool shouldShow = game.Exists && game.Foreground;
            if (shouldShow && !_overlayWindow.IsVisible)
                _overlayWindow.Show();
            else if (!shouldShow && _overlayWindow.IsVisible)
                _overlayWindow.Hide();
        }
        else if (!_overlayWindow.IsVisible)
        {
            _overlayWindow.Show();
        }

        _overlayWindow.UpdateSnapshot(CurrentSnapshot);
    }

    private void SyncOverlayPresentation()
    {
        var dispatcher = Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(() =>
        {
            _overlayWindow?.ConfigurePresentation(MinimapSizePx, MinimapOpacityPercent, _isEditMode, AllowScreenCapture);
            _overlayWindow?.UpdateSnapshot(CurrentSnapshot);
        });
    }

    private void SyncOverlaySnapshot()
    {
        var dispatcher = Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(() => _overlayWindow?.UpdateSnapshot(CurrentSnapshot));
    }

    private void RebuildSnapshotLocked()
    {
        lock (_stateLock)
            RebuildSnapshotCore();
    }

    private void RebuildSnapshotCore()
    {
        int total = _pois.Count(p => !p.Excluded);
        int completed = _pois.Count(p => !p.Excluded && p.Completed);
        _snapshot = new MinimapRenderSnapshot(
            _revision,
            _mapImagePath,
            _mapWidthPx,
            _mapHeightPx,
            _poseEstimator?.GetSnapshot(),
            _activePath,
            _pois.ToList(),
            completed,
            total,
            IsOverviewMode,
            _isEditMode,
            _statusText);
    }

    private static string? FindLatestMapImage(string outDir)
    {
        if (!Directory.Exists(outDir)) return null;
        string[] candidates =
        [
            "live_stitched_square.png",
            "live_stitched.png",
            "stitched_square.png",
            "stitched.png"
        ];

        foreach (var name in candidates)
        {
            var hit = FindLatestFile(outDir, name);
            if (hit is not null) return hit;
        }

        return Directory.EnumerateFiles(outDir, "*.png", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static string? FindLatestFile(string dir, string fileName)
    {
        if (!Directory.Exists(dir)) return null;
        return Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static WeightedNavigationGrid? TryLoadGridFromTerrainJson(string jsonPath)
    {
        try
        {
            var root = JObject.Parse(File.ReadAllText(jsonPath));
            int rows = root["rows"]?.Value<int>() ?? 0;
            int cols = root["cols"]?.Value<int>() ?? 0;
            int cellPx = root["cell_px"]?.Value<int>() ?? 24;
            if (rows <= 0 || cols <= 0) return null;

            var tGrid = root["terrain_grid"] as JArray;
            var eGrid = root["elevation_grid"] as JArray;
            var cGrid = root["cliff_mask_grid"] as JArray;
            var wGrid = root["walkable_grid"] as JArray;
            if (tGrid is null || eGrid is null || wGrid is null) return null;

            var terrain = new int[rows, cols];
            var elev = new int[rows, cols];
            var cliff = new int[rows, cols];
            var walkable = new int[rows, cols];

            for (int r = 0; r < rows && r < tGrid.Count; r++)
            {
                var tr = (JArray)tGrid[r];
                var er = (JArray)eGrid[r];
                var wr = (JArray)wGrid[r];
                var cr = cGrid is not null && r < cGrid.Count ? (JArray)cGrid[r] : null;
                for (int c = 0; c < cols && c < tr.Count; c++)
                {
                    terrain[r, c] = tr[c].Value<int>();
                    elev[r, c] = er[c].Value<int>();
                    walkable[r, c] = wr[c].Value<int>();
                    cliff[r, c] = cr is not null && c < cr.Count ? cr[c].Value<int>() : 0;
                }
            }

            var model = new TerrainModel(
                cellPx, rows, cols,
                MapTerrainModeler.ClassLegend,
                terrain, elev, cliff, walkable,
                new Dictionary<string, object>());

            return WeightedNavigationGrid.FromTerrainModel(model);
        }
        catch
        {
            return null;
        }
    }

    private void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAutoNavigation();
        StopOverlayOnDispatcher();
    }
}
