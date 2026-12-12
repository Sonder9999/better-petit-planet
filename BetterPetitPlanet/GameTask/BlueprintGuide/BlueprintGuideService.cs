using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.BlueprintGuide;

public sealed record LiveCacheLoadResult(
    BlueprintGrid LiveGrid,
    GameCacheFusionResult Fused,
    IslandDiagnosticsReport Diagnostics,
    DateTime SyncedAt);

public interface IBlueprintGuideService : IDisposable
{
    bool IsWatching { get; }
    string? WatchedUid { get; }
    MapKey? WatchedMapKey { get; }
    string OutputDirectoryPath { get; }
    LiveCacheLoadResult? LatestLiveCache { get; }

    event EventHandler<LiveCacheLoadResult>? LiveCacheUpdated;
    event EventHandler<string>? WatcherError;

    IReadOnlyList<DiscoveredCacheSet> DiscoverCacheSets(string? customRootOverride = null);
    Task<LiveCacheLoadResult> LoadLiveCacheAsync(
        string? customRootOverride = null,
        string? uidFilter = null,
        MapKey? mapKeyFilter = null,
        CancellationToken cancellationToken = default);

    void StartWatching(DiscoveredCacheSet target);
    void StopWatching();
    Task<string> ExportPetitMakerJsonAsync(
        string outputPath,
        bool includeFootprints,
        CancellationToken cancellationToken = default);
    void RequestStop(long deadlineMs);
}

/// <summary>
/// Read-only live game cache reader, debounced FileSystemWatcher (500ms) for Navmesh &amp; BTID saves,
/// and PetitMaker v3 JSON exporter for the Blueprint Guide module.
/// </summary>
public sealed class BlueprintGuideService : IBlueprintGuideService
{
    private const int DebounceMs = 500;
    private const int ReadRetryAttempts = 3;
    private const int ReadRetryDelayMs = 180;

    private readonly IConfigService _configService;
    private readonly ILogger<BlueprintGuideService> _logger;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly object _watcherLock = new();

    private FileSystemWatcher? _navWatcher;
    private FileSystemWatcher? _btidWatcher;
    private Timer? _debounceTimer;
    private DiscoveredCacheSet? _watchedTarget;
    private volatile bool _isWatching;
    private int _closing;

    public bool IsWatching => _isWatching;
    public string? WatchedUid => _watchedTarget?.Uid;
    public MapKey? WatchedMapKey => _watchedTarget?.MapKey;
    public string OutputDirectoryPath { get; }
    public LiveCacheLoadResult? LatestLiveCache { get; private set; }

    public event EventHandler<LiveCacheLoadResult>? LiveCacheUpdated;
    public event EventHandler<string>? WatcherError;

    public BlueprintGuideService(IConfigService configService, ILogger<BlueprintGuideService> logger)
    {
        _configService = configService;
        _logger = logger;
        OutputDirectoryPath = Path.Combine(AppContext.BaseDirectory, "data", "blueprint_guide");
    }

    /// <summary>
    /// Returns true only when UBLK is at least as fresh as live Navmesh and BTID files
    /// (within a 5-second tolerance). In-game terrain edits update Navmesh/BTID immediately
    /// while SceneUgcCache (UBLK) may remain hours stale and must never overwrite live terrain.
    /// </summary>
    public static bool ShouldUseUblk(DateTime? navmeshUtc, DateTime? latestBtidUtc, DateTime? ublkUtc)
    {
        if (ublkUtc is null)
            return false;

        DateTime? latestLiveUtc = navmeshUtc;
        if (latestBtidUtc is not null && (latestLiveUtc is null || latestBtidUtc.Value > latestLiveUtc.Value))
            latestLiveUtc = latestBtidUtc;

        if (latestLiveUtc is null)
            return true;

        return ublkUtc.Value >= latestLiveUtc.Value - TimeSpan.FromSeconds(5);
    }

    public IReadOnlyList<DiscoveredCacheSet> DiscoverCacheSets(string? customRootOverride = null)
    {
        string? gameExe = _configService.Config.General.GameExecutablePath;
        return GameCacheSnapshotService.DiscoverCacheSets(customRootOverride, gameExe);
    }

    public async Task<LiveCacheLoadResult> LoadLiveCacheAsync(
        string? customRootOverride = null,
        string? uidFilter = null,
        MapKey? mapKeyFilter = null,
        CancellationToken cancellationToken = default)
    {
        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                string snapDir = Path.Combine(OutputDirectoryPath, "cache_snapshot");
                string? gameExe = _configService.Config.General.GameExecutablePath;

                Exception? lastError = null;
                for (int attempt = 1; attempt <= ReadRetryAttempts; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var snapshot = GameCacheSnapshotService.SyncReadOnlySnapshot(
                            snapDir,
                            gameExecutablePath: gameExe,
                            key: mapKeyFilter,
                            logger: _logger,
                            customRootOverride: customRootOverride,
                            uidFilter: uidFilter);

                        var grid = new WorldGrid();
                        var layers = BtidNvdbParser.LoadBtidMasks(snapshot, snapshot.MapKey, grid);
                        byte[] nvBytes = GameCacheSnapshotService.ReadAllBytesShared(snapshot.NavmeshPath);

                        UblkTerrainData? ublk = null;
                        DateTime? navUtc = snapshot.NavmeshLastWriteUtc ?? File.GetLastWriteTimeUtc(snapshot.NavmeshPath);
                        DateTime? btidUtc = snapshot.LatestBtidLastWriteUtc;
                        DateTime? ublkUtc = snapshot.UblkLastWriteUtc
                            ?? (!string.IsNullOrWhiteSpace(snapshot.UblkCachePath) && File.Exists(snapshot.UblkCachePath)
                                ? File.GetLastWriteTimeUtc(snapshot.UblkCachePath)
                                : null);

                        if (!string.IsNullOrWhiteSpace(snapshot.UblkCachePath) && File.Exists(snapshot.UblkCachePath))
                        {
                            if (ShouldUseUblk(navUtc, btidUtc, ublkUtc))
                            {
                                try
                                {
                                    byte[] ublkBytes = GameCacheSnapshotService.ReadAllBytesShared(snapshot.UblkCachePath);
                                    ublk = UblkTerrainParser.Parse(ublkBytes, grid);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "[BlueprintGuide] UBLK parse failed, falling back to NVDB+BTID");
                                }
                            }
                            else
                            {
                                _logger.LogInformation(
                                    "[BlueprintGuide] Skipping stale UBLK ({UblkUtc:O}) in favor of live NVDB/BTID (nav={NavUtc:O}, btid={BtidUtc:O})",
                                    ublkUtc, navUtc, btidUtc);
                            }
                        }

                        // When UBLK is absent/stale, align live NVDB + BTID directly onto PetitMaker's
                        // vertex lattice (+0.5 cell shift for NVDB, 2x2 corner vertex expansion for BTID water).
                        bool useVertexLattice = ublk is null;
                        var nav = BtidNvdbParser.RasterizeDualSurfaceNavmesh(
                            nvBytes, grid, snapshot.MapKey, vertexAligned: useVertexLattice);

                        var fused = GameCacheTerrainFuser.FuseToTerrainModel(
                            snapshot, nav, layers, grid: grid, ublk: ublk,
                            alignBtidWaterToVertexLattice: useVertexLattice);
                        var report = IslandTerrainDiagnostics.Analyze(fused);
                        var liveGrid = PetitMakerBlueprintParser.FromLiveCache(fused, report, preferHexiaFrame: true);

                        var result = new LiveCacheLoadResult(liveGrid, fused, report, DateTime.Now);
                        LatestLiveCache = result;
                        return result;
                    }
                    catch (IOException ex) when (attempt < ReadRetryAttempts)
                    {
                        lastError = ex;
                        await Task.Delay(ReadRetryDelayMs, cancellationToken).ConfigureAwait(false);
                    }
                }

                throw lastError ?? new IOException("无法读取游戏本地缓存文件。");
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    public void StartWatching(DiscoveredCacheSet target)
    {
        if (Volatile.Read(ref _closing) != 0) return;

        lock (_watcherLock)
        {
            StopWatchingLocked();
            _watchedTarget = target;

            if (Directory.Exists(target.NavmeshDir))
            {
                _navWatcher = CreateWatcher(target.NavmeshDir, $"navmesh_{target.MapKey.Prefix}_*.nav");
            }
            if (Directory.Exists(target.BtidDir))
            {
                _btidWatcher = CreateWatcher(target.BtidDir, $"{target.MapKey.Prefix}_*.bin");
            }

            _debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
            _isWatching = _navWatcher is not null || _btidWatcher is not null;
            _logger.LogInformation(
                "[BlueprintGuide] Started live cache watcher for UID {Uid} ({MapKey})",
                target.Uid, target.MapKey.Prefix);
        }
    }

    public void StopWatching()
    {
        lock (_watcherLock)
        {
            StopWatchingLocked();
        }
    }

    public async Task<string> ExportPetitMakerJsonAsync(
        string outputPath,
        bool includeFootprints,
        CancellationToken cancellationToken = default)
    {
        var live = LatestLiveCache;
        if (live is null)
            throw new InvalidOperationException("请先读取本地缓存后再导出 PetitMaker JSON。");

        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string json = PetitMakerCacheExporter.ExportJson(
                live.Fused,
                live.Diagnostics,
                includeFootprintsAndBuildings: includeFootprints,
                indented: false);
            File.WriteAllText(outputPath, json, new UTF8Encoding(false));
        }, cancellationToken).ConfigureAwait(false);

        return outputPath;
    }

    public void RequestStop(long deadlineMs)
    {
        Interlocked.Exchange(ref _closing, 1);
        StopWatching();
    }

    public void Dispose()
    {
        StopWatching();
        _reloadLock.Dispose();
    }

    private FileSystemWatcher CreateWatcher(string directory, string filter)
    {
        var watcher = new FileSystemWatcher(directory, filter)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true,
        };
        watcher.Changed += OnFileEvent;
        watcher.Created += OnFileEvent;
        watcher.Renamed += OnFileEvent;
        watcher.Error += (_, e) =>
        {
            _logger.LogWarning(e.GetException(), "[BlueprintGuide] FileSystemWatcher error on {Dir}", directory);
        };
        return watcher;
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _closing) != 0) return;
        lock (_watcherLock)
        {
            _debounceTimer?.Change(DebounceMs, Timeout.Infinite);
        }
    }

    private async void OnDebounceElapsed(object? state)
    {
        if (Volatile.Read(ref _closing) != 0) return;
        DiscoveredCacheSet? target;
        lock (_watcherLock)
        {
            target = _watchedTarget;
        }
        if (target is null) return;

        try
        {
            var result = await LoadLiveCacheAsync(
                customRootOverride: target.RootPath,
                uidFilter: target.Uid,
                mapKeyFilter: target.MapKey).ConfigureAwait(false);
            LiveCacheUpdated?.Invoke(this, result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[BlueprintGuide] Debounced live cache reload failed");
            WatcherError?.Invoke(this, ex.Message);
        }
    }

    private void StopWatchingLocked()
    {
        _isWatching = false;
        _watchedTarget = null;
        if (_debounceTimer is not null)
        {
            try { _debounceTimer.Dispose(); } catch { }
            _debounceTimer = null;
        }
        if (_navWatcher is not null)
        {
            try
            {
                _navWatcher.EnableRaisingEvents = false;
                _navWatcher.Dispose();
            }
            catch { }
            _navWatcher = null;
        }
        if (_btidWatcher is not null)
        {
            try
            {
                _btidWatcher.EnableRaisingEvents = false;
                _btidWatcher.Dispose();
            }
            catch { }
            _btidWatcher = null;
        }
    }
}
