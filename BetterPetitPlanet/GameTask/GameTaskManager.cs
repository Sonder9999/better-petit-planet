using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameCapture;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask;

public sealed class GameTaskManager : IDisposable
{
    private readonly ILogger<GameTaskManager>? _logger;
    private readonly IConfigService _configService;
    private readonly GameProcessDetector _processDetector;
    private readonly TaskTriggerDispatcher _dispatcher;
    private readonly HashSet<string> _activeConsumers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _consumerLock = new();
    private CancellationTokenSource? _cts;
    private Task _completion = Task.CompletedTask;
    private volatile bool _isRunning;
    private int _closing;
    public bool IsRunning => _isRunning;
    // Published before capture startup; no business lock is needed at the deadline.
    public Task Completion => Volatile.Read(ref _completion);
    public event Action<bool>? StateChanged;

    public GameTaskManager(IConfigService configService, GameProcessDetector processDetector,
        TaskTriggerDispatcher dispatcher, ILogger<GameTaskManager>? logger = null)
    {
        _configService = configService;
        _processDetector = processDetector;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public bool AcquireSession(string consumerId)
    {
        if (Volatile.Read(ref _closing) != 0) return false;
        lock (_consumerLock)
        {
            if (Volatile.Read(ref _closing) != 0) return false;
            _activeConsumers.Add(consumerId);
            return _isRunning || StartCore(_processDetector.FindMainWindowHandle());
        }
    }

    public void ReleaseSession(string consumerId)
    {
        if (Volatile.Read(ref _closing) != 0) return;
        lock (_consumerLock)
        {
            _activeConsumers.Remove(consumerId);
            if (_activeConsumers.Count == 0) StopInternal();
        }
    }

    public bool IsConsumerActive(string consumerId)
    {
        lock (_consumerLock) return _activeConsumers.Contains(consumerId);
    }

    public bool Start() => StartWithTarget(false);
    public bool StartWithCachedTarget() => StartWithTarget(true);

    private bool StartWithTarget(bool cached)
    {
        if (Volatile.Read(ref _closing) != 0) return false;
        lock (_consumerLock)
        {
            if (Volatile.Read(ref _closing) != 0) return false;
            _activeConsumers.Add("Default");
            if (_isRunning) return true;
            return StartCore(cached ? _processDetector.FindMainWindowHandleCached() : _processDetector.FindMainWindowHandle());
        }
    }

    private bool StartCore(IntPtr hwnd)
    {
        if (Volatile.Read(ref _closing) != 0 || !Completion.IsCompleted || hwnd == IntPtr.Zero) return false;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _completion, finished.Task);
        IGameCapture? capture = null;
        CancellationTokenSource? cancellation = null;
        try
        {
            // A concurrent shutdown may have begun after the initial admission check.
            if (Volatile.Read(ref _closing) != 0) { finished.TrySetResult(); return false; }
            cancellation = new CancellationTokenSource();
            Volatile.Write(ref _cts, cancellation);
            var captureMode = _configService.Config.General.CaptureMode.ToCaptureMode();
            capture = GameCaptureFactory.Create(captureMode);
            var startSettings = BetterPetitPlanet.GameTask.Common.SharedGameCaptureService.BuildStartSettings(
                captureMode,
                BetterPetitPlanet.GameTask.Common.SharedGameCaptureService.Default.AutoFixWin11BitBlt);
            if (Volatile.Read(ref _closing) != 0) cancellation.Cancel();
            if (!cancellation.IsCancellationRequested) capture.Start(hwnd, startSettings);
            if (Volatile.Read(ref _closing) != 0) cancellation.Cancel();
            _isRunning = !cancellation.IsCancellationRequested;
            var ownedCapture = capture;
            var ownedCancellation = cancellation;
            _ = Task.Run(async () =>
            {
                try { await CaptureLoopAsync(hwnd, ownedCapture, ownedCancellation.Token); }
                finally
                {
                    // OCR/callback and capture native calls have returned before resources are freed.
                    try { ownedCapture.Stop(); }
                    catch (Exception ex) { _logger?.LogWarning(ex, "Capture stop failed"); }
                    try { ownedCapture.Dispose(); }
                    catch (Exception ex) { _logger?.LogWarning(ex, "Capture dispose failed"); }
                    Interlocked.CompareExchange(ref _cts, null, ownedCancellation);
                    // RequestStop can concurrently hold a reference to this CTS; leave it alive.
                    _isRunning = false;
                    try { StateChanged?.Invoke(false); }
                    catch (Exception ex) { _logger?.LogWarning(ex, "Capture stopped subscriber failed"); }
                    finished.TrySetResult();
                }
            });
            if (_isRunning)
            {
                try { StateChanged?.Invoke(true); }
                catch (Exception ex) { _logger?.LogWarning(ex, "Capture started subscriber failed"); }
            }
            return _isRunning;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to start GameTaskManager");
            _isRunning = false;
            // Startup owns these resources until the worker is scheduled.
            try { capture?.Stop(); } catch { }
            try { capture?.Dispose(); } catch { }
            finished.TrySetResult();
            return false;
        }
    }

    public void Stop()
    {
        if (Volatile.Read(ref _closing) != 0) return;
        lock (_consumerLock) _activeConsumers.Clear();
        StopInternal();
    }

    private void StopInternal()
    {
        _isRunning = false;
        if (Volatile.Read(ref _cts) is { } cancellation) _ = cancellation.CancelAsync();
    }

    public void RequestStop(long deadlineMs)
    {
        // This atomic barrier precedes any consumer lock or native operation.
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        _dispatcher.RequestStop();
        StopInternal();
    }

    private async Task CaptureLoopAsync(IntPtr hwnd, IGameCapture capture, CancellationToken token)
    {
        GameProcessDetector.EnsureDefaultDesktop();
        while (!token.IsCancellationRequested && _isRunning && Volatile.Read(ref _closing) == 0)
        {
            try
            {
                if (!_processDetector.IsGameRunningCached()) { StopInternal(); break; }
                if (capture.IsCapturing)
                {
                    var clientSize = _processDetector.GetClientSize(hwnd);
                    using var content = new CaptureContent(
                        frameFactory: () => capture.Capture(), roiCaptureFunc: roi => capture.CaptureRoi(roi),
                        hwnd: hwnd, clientRect: clientSize,
                        windowSize: new OpenCvSharp.Size(clientSize.Width, clientSize.Height));
                    if (Volatile.Read(ref _closing) == 0 && !token.IsCancellationRequested && content.IsValid)
                        _dispatcher.Dispatch(content);
                }
                await Task.Delay(40, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error in capture loop cycle");
                try { await Task.Delay(500, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }
    }

    // Dispose only requests completion. It never frees resources still used by OCR/native capture.
    public void Dispose() => RequestStop(Environment.TickCount64 + 2000);
}
