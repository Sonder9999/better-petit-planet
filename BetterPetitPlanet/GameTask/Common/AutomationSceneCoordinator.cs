using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Beta;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common;

/// <summary>
/// Coordinates global mutual exclusion across automation scenes (AutoFishing, Beachcombing,
/// BugCatching, AutoTree, AutoFlower, TreeFlowerFarm) and links their lifecycle with
/// GameTaskManager capture sessions.
/// </summary>
public sealed class AutomationSceneCoordinator : IDisposable
{
    private readonly GameTaskManager _taskManager;
    private readonly ILogger<AutomationSceneCoordinator>? _logger;
    private readonly ConcurrentDictionary<string, IBetaModuleService> _scenes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _transitionLock = new(1, 1);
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

    public void RegisterScene(string sceneId, IBetaModuleService service)
    {
        if (string.IsNullOrWhiteSpace(sceneId) || service is null) return;
        _scenes[sceneId] = service;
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
            // 1. Ensure capture is active (auto-start capture if currently stopped).
            if (!_taskManager.AcquireSession(sceneId))
            {
                _logger?.LogWarning("[SceneCoordinator] 启动 {SceneId} 失败：截图器未能启动（未检测到游戏窗口）", sceneId);
                return (false, "未检测到游戏窗口，无法自动开启截图器，请先启动游戏或手动开启截图器。");
            }

            // 2. Enforce global mutual exclusion across registered scenes.
            foreach (var kv in _scenes)
            {
                if (string.Equals(kv.Key, sceneId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ReferenceEquals(kv.Value, startingService) || !kv.Value.IsRunning)
                    continue;

                _logger?.LogInformation("[SceneCoordinator] 切换至 {TargetScene}，自动停止互斥场景 {OtherScene}",
                    sceneId, kv.Key);
                try
                {
                    await kv.Value.StopAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "[SceneCoordinator] 停止互斥场景 {OtherScene} 时发生异常", kv.Key);
                }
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
