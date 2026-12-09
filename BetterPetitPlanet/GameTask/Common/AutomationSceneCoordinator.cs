using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Coordinates automation scenes (AutoFishing, Beachcombing, BugCatching, AutoTree, AutoFlower,
/// TreeFlowerFarm):
/// 1. Multiple scenes can stay enabled/running simultaneously (e.g., AutoFishing + Beachcombing + BugCatching).
/// 2. Enforces global trigger mutual exclusion via a TTL lease so only one scene can actively trigger
///    actions (cast/reel/click/tool-switch/eat) at any moment.
/// 3. Links scene lifecycle with GameTaskManager capture sessions (auto-starts capture on scene start,
///    stops all running scenes when capture stops).
/// </summary>
public sealed class AutomationSceneCoordinator : IDisposable
{
    private const long ExclusiveCaptureMaxHoldMs = 120_000;

    private readonly GameTaskManager _taskManager;
    private readonly ILogger<AutomationSceneCoordinator>? _logger;
    private readonly ConcurrentDictionary<string, IBetaModuleService> _scenes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _transitionLock = new(1, 1);
    private readonly object _leaseLock = new();

    private string? _activeTriggerOwner;
    private long _leaseExpiresAtTickMs;
    private int _exclusiveCaptureActive;
    private long _exclusiveCaptureHeldSinceMs;
    private string? _exclusiveCaptureOwner;
    private int _stoppingAllFromCapture;
    private int _disposed;

    public AutomationSceneCoordinator(
        GameTaskManager taskManager,
        ILogger<AutomationSceneCoordinator>? logger = null)
    {
        _taskManager = taskManager;
        _logger = logger;
        _taskManager.StateChanged += OnCaptureStateChanged;
    }

    public string? ActiveTriggerSceneId
    {
        get
        {
            lock (_leaseLock)
            {
                if (_activeTriggerOwner is null) return null;
                if (Environment.TickCount64 >= _leaseExpiresAtTickMs)
                {
                    _activeTriggerOwner = null;
                    _leaseExpiresAtTickMs = 0;
                    return null;
                }
                return _activeTriggerOwner;
            }
        }
    }

    /// <summary>
    /// High-priority exclusive-capture gate (absorbed from PR #18):
    /// true while a latency-critical scene (e.g., AutoFishing Hooking/Reeling) requires
    /// exclusive GDI capture and CPU budget, with a 120s safety fallback.
    /// </summary>
    public bool IsExclusiveCaptureActive
    {
        get
        {
            if (Volatile.Read(ref _exclusiveCaptureActive) == 0)
                return false;

            long since = Volatile.Read(ref _exclusiveCaptureHeldSinceMs);
            if (since > 0 && Environment.TickCount64 - since > ExclusiveCaptureMaxHoldMs)
            {
                ClearExclusiveCapture();
                return false;
            }

            return true;
        }
    }

    public long ExclusiveCaptureHeldMs
    {
        get
        {
            long since = Volatile.Read(ref _exclusiveCaptureHeldSinceMs);
            return IsExclusiveCaptureActive ? Math.Max(0, Environment.TickCount64 - since) : 0;
        }
    }

    public string? ExclusiveCaptureOwner => IsExclusiveCaptureActive ? Volatile.Read(ref _exclusiveCaptureOwner) : null;

    public bool IsYieldRequiredForExclusiveCapture(string sceneId)
    {
        if (!IsExclusiveCaptureActive) return false;
        string? owner = Volatile.Read(ref _exclusiveCaptureOwner);
        return owner is null || !string.Equals(owner, sceneId, StringComparison.OrdinalIgnoreCase);
    }

    public void SetExclusiveCapture(string sceneId, bool active)
    {
        if (string.IsNullOrWhiteSpace(sceneId)) return;
        if (active)
        {
            Volatile.Write(ref _exclusiveCaptureOwner, sceneId);
            if (Interlocked.Exchange(ref _exclusiveCaptureActive, 1) == 0)
            {
                Volatile.Write(ref _exclusiveCaptureHeldSinceMs, Environment.TickCount64);
                _logger?.LogDebug("[SceneCoordinator] 独占采集闸门已开启 ({SceneId})", sceneId);
            }
            return;
        }

        string? currentOwner = Volatile.Read(ref _exclusiveCaptureOwner);
        if (currentOwner is null || string.Equals(currentOwner, sceneId, StringComparison.OrdinalIgnoreCase))
        {
            ClearExclusiveCapture();
        }
    }

    private void ClearExclusiveCapture()
    {
        Volatile.Write(ref _exclusiveCaptureOwner, null);
        if (Interlocked.Exchange(ref _exclusiveCaptureActive, 0) != 0)
        {
            _logger?.LogDebug("[SceneCoordinator] 独占采集闸门已释放");
        }
    }

    public void RegisterScene(string sceneId, IBetaModuleService service)
    {
        if (string.IsNullOrWhiteSpace(sceneId) || service is null) return;
        _scenes[sceneId] = service;
    }

    public bool IsBlockedByOtherTrigger(string sceneId)
    {
        if (string.IsNullOrWhiteSpace(sceneId)) return false;
        var active = ActiveTriggerSceneId;
        return active is not null && !string.Equals(active, sceneId, StringComparison.OrdinalIgnoreCase);
    }

    public bool TryAcquireTriggerLease(string sceneId, long ttlMs = 1000)
    {
        if (string.IsNullOrWhiteSpace(sceneId) || Volatile.Read(ref _disposed) != 0)
            return false;

        long now = Environment.TickCount64;
        long clampedTtl = Math.Clamp(ttlMs, 100, 15_000);

        lock (_leaseLock)
        {
            if (_activeTriggerOwner is not null && now >= _leaseExpiresAtTickMs)
            {
                _activeTriggerOwner = null;
                _leaseExpiresAtTickMs = 0;
            }

            if (_activeTriggerOwner is null ||
                string.Equals(_activeTriggerOwner, sceneId, StringComparison.OrdinalIgnoreCase))
            {
                bool changed = !string.Equals(_activeTriggerOwner, sceneId, StringComparison.OrdinalIgnoreCase);
                _activeTriggerOwner = sceneId;
                _leaseExpiresAtTickMs = now + clampedTtl;
                if (changed)
                {
                    _logger?.LogDebug("[SceneCoordinator] 触发互斥锁已授予 {SceneId} (ttl={Ttl}ms)", sceneId, clampedTtl);
                }
                return true;
            }

            return false;
        }
    }

    public void ReleaseTriggerLease(string sceneId)
    {
        if (string.IsNullOrWhiteSpace(sceneId)) return;
        lock (_leaseLock)
        {
            if (string.Equals(_activeTriggerOwner, sceneId, StringComparison.OrdinalIgnoreCase))
            {
                _activeTriggerOwner = null;
                _leaseExpiresAtTickMs = 0;
                _logger?.LogDebug("[SceneCoordinator] 触发互斥锁已释放 ({SceneId})", sceneId);
            }
        }
    }

    public async Task<(bool Ok, string ErrorMessage)> PrepareSceneStartAsync(
        string sceneId,
        IBetaModuleService startingService,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "协调器已释放，无法启动。");

        RegisterScene(sceneId, startingService);

        await _transitionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Ensure capture is active (auto-start capture if currently stopped).
            // Other scenes remain running concurrently; mutual exclusion is enforced at trigger time.
            if (!_taskManager.AcquireSession(sceneId))
            {
                _logger?.LogWarning("[SceneCoordinator] 启动 {SceneId} 失败：截图器未能启动（未检测到游戏窗口）", sceneId);
                return (false, "未检测到游戏窗口，无法自动开启截图器，请先启动游戏或手动开启截图器。");
            }

            return (true, string.Empty);
        }
        finally
        {
            _transitionLock.Release();
        }
    }

    public void NotifySceneStopped(string sceneId)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        SetExclusiveCapture(sceneId, false);
        ReleaseTriggerLease(sceneId);
        _taskManager.ReleaseSession(sceneId);
    }

    private void OnCaptureStateChanged(bool isRunning)
    {
        if (isRunning || Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _stoppingAllFromCapture, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var kv in _scenes)
                {
                    if (!kv.Value.IsRunning) continue;
                    _logger?.LogInformation("[SceneCoordinator] 截图器已停止，联动停止下游场景 {SceneId}", kv.Key);
                    try
                    {
                        await kv.Value.StopAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "[SceneCoordinator] 联动停止场景 {SceneId} 失败", kv.Key);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _stoppingAllFromCapture, 0);
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _taskManager.StateChanged -= OnCaptureStateChanged;
        _transitionLock.Dispose();
    }
}
