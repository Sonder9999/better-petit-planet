using System.Diagnostics;
using System.Drawing;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Capture;

public sealed class CaptureHub : ICaptureHub
{
    private static readonly object InstanceGate = new();
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PreviewInterval = TimeSpan.FromMilliseconds(100);
    private static CaptureHub? _instance;

    private readonly object _gate = new();
    private readonly object _previewGate = new();
    private readonly IGameWindowMonitor _windowMonitor;
    private readonly IConfigService _configService;
    private readonly Func<GameWindowSnapshot, CaptureBackendKind, bool, CaptureTimeline, CaptureBackend> _createBackend;
    private readonly CaptureTimeline _timeline;
    private readonly ITimer _timer;
    private readonly Dictionary<string, int> _consumers = new(StringComparer.Ordinal);
    private readonly Queue<CaptureState> _notifications = new();
    private CaptureState _state = new(CaptureStatus.Idle);
    private CaptureBackend? _backend;
    private CaptureTarget? _target;
    private BackendChoice _choice;
    private long? _waitingSince;
    private long? _retrySince;
    private CaptureReason _fallbackReason;
    private Preview? _preview;
    private int _refreshing;
    private bool _notifying;
    private bool _disposed;

    public static CaptureHub GetOrCreate(IGameWindowMonitor windowMonitor, IConfigService configService, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(windowMonitor);
        ArgumentNullException.ThrowIfNull(configService);
        lock (InstanceGate)
        {
            var hub = _instance ??= new CaptureHub(windowMonitor, configService, CreateBackend, clock ?? TimeProvider.System);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref hub._disposed), hub);
            if (!ReferenceEquals(hub._windowMonitor, windowMonitor) || !ReferenceEquals(hub._configService, configService) ||
                (clock is not null && !ReferenceEquals(hub._timeline.Clock, clock)))
            {
                throw new InvalidOperationException("The shared capture hub already has different services.");
            }
            return hub;
        }
    }

    internal CaptureHub(IGameWindowMonitor windowMonitor, IConfigService configService,
        Func<GameWindowSnapshot, CaptureBackendKind, bool, CaptureTimeline, CaptureBackend> createBackend, TimeProvider clock)
    {
        _windowMonitor = windowMonitor;
        _configService = configService;
        _createBackend = createBackend;
        _timeline = new CaptureTimeline(clock);
        _timer = clock.CreateTimer(OnRefresh, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public CaptureState State => Volatile.Read(ref _state);
    public long CurrentFrameSeq => _timeline.Sequence;
    public long CurrentGeneration => _timeline.Generation;
    public event EventHandler<CaptureState>? StateChanged;

    public void AcquireSession(string consumerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            bool start = _consumers.Count == 0;
            _consumers[consumerId] = checked(_consumers.GetValueOrDefault(consumerId) + 1);
            if (start)
            {
                SetState(new CaptureState(CaptureStatus.WaitingForWindow));
                _timer.Change(TimeSpan.Zero, RefreshInterval);
            }
        }
    }

    public void ReleaseSession(string consumerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerId);
        lock (_gate)
        {
            if (!_consumers.TryGetValue(consumerId, out int references))
            {
                return;
            }
            if (references > 1)
            {
                _consumers[consumerId] = references - 1;
                return;
            }

            _consumers.Remove(consumerId);
            if (_consumers.Count == 0)
            {
                Stop();
            }
        }
    }

    public CaptureFrameRef? TryAcquireLatestFrame(long afterFrameSeq)
    {
        if (_timeline.Sequence <= afterFrameSeq || !Monitor.TryEnter(_gate))
            return null;

        try
        {
            return _backend?.TryAcquireLatestFrame(afterFrameSeq);
        }
        finally { Monitor.Exit(_gate); }
    }

    public CaptureFrame? CaptureROI(Rectangle pixelROI)
    {
        using var frame = TryAcquireLatestFrame(0);
        return frame?.CaptureROI(pixelROI);
    }

    public CaptureFrame? CaptureROI(NormalizedRect normROI)
    {
        using var frame = TryAcquireLatestFrame(0);
        return frame?.CaptureROI(normROI);
    }

    public CaptureFrame? CaptureROI(AnchoredRect anchoredROI)
    {
        using var frame = TryAcquireLatestFrame(0);
        return frame?.CaptureROI(anchoredROI);
    }

    public CaptureFrame? CaptureFullFrame()
    {
        using var frame = TryAcquireLatestFrame(0);
        return frame?.CaptureFullFrame();
    }

    public CaptureFrame? CapturePreview(int maxWidth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWidth);
        lock (_previewGate)
        {
            using var frame = TryAcquireLatestFrame(0);
            if (frame is null)
            {
                return null;
            }

            var clientSize = frame.Info.ClientScreenRect.Size;
            int width = Math.Min(maxWidth, clientSize.Width);
            if (Volatile.Read(ref _preview) is { } preview && preview.Frame.Width == width &&
                preview.Frame.Generation == frame.Info.Generation && !_timeline.IsExpired(preview.Frame.CapturedTimestamp) &&
                (preview.Frame.FrameSeq == frame.Info.FrameSeq || _timeline.Clock.GetElapsedTime(preview.Created) < PreviewInterval))
            {
                return frame.Info.Generation == CurrentGeneration ? preview.Frame : null;
            }

            var scaled = frame.CapturePreview(maxWidth);
            lock (_gate)
            {
                if (scaled is null || scaled.Generation != CurrentGeneration || _timeline.IsExpired(scaled.CapturedTimestamp))
                {
                    return null;
                }
                Volatile.Write(ref _preview, new Preview(scaled, _timeline.Clock.GetTimestamp()));
                return scaled;
            }
        }
    }

    private void OnRefresh(object? _)
    {
        if (Interlocked.Exchange(ref _refreshing, 1) != 0)
        {
            return;
        }

        try
        {
            lock (_gate)
            {
                if (_disposed || _consumers.Count == 0)
                {
                    return;
                }
                try
                {
                    RefreshSession();
                }
                catch (Exception ex)
                {
                    Trace.TraceError("Capture hub refresh failed: {0}", ex);
                    var kind = _state.Backend;
                    RetryBackend(new CaptureReason(CaptureReasonCode.HubRefreshFailed, kind), kind);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    private void RefreshSession()
    {
        var window = _windowMonitor.GetSnapshot();
        if (!window.CanCapture || window.ProcessId == 0)
        {
            _target = null;
            CloseBackend();
            _retrySince = null;
            SetState(new CaptureState(window.IsMinimized ? CaptureStatus.Minimized : CaptureStatus.WaitingForWindow));
            return;
        }

        var general = _configService.Config.General;
        var target = new CaptureTarget(window.Handle, window.ProcessId, general.CaptureMode,
            general.CaptureMode == CaptureMode.WGC && general.EnableHDRToSDR);
        if (_target != target)
        {
            CloseBackend();
            _target = target;
            _retrySince = null;
            _fallbackReason = default;
            _choice = target.Mode == CaptureMode.PrintWindow ? BackendChoice.PrintWindow :
                target.UseHDR ? BackendChoice.WGCHDR : BackendChoice.WGC;
        }

        var clock = _timeline.Clock;
        if (_retrySince is { } retry && clock.GetElapsedTime(retry) < RetryInterval)
        {
            return;
        }
        _retrySince = null;

        while (true)
        {
            var kind = _choice == BackendChoice.PrintWindow ? CaptureBackendKind.PrintWindow : CaptureBackendKind.WGC;
            bool starting = _backend is null;
            try
            {
                _backend ??= _createBackend(window, kind, _choice == BackendChoice.WGCHDR, _timeline);
                _backend.Refresh(window);
            }
            catch (Exception ex)
            {
                var reason = starting ? CaptureReasonCode.BackendStartFailed : CaptureReasonCode.BackendRefreshFailed;
                Trace.TraceWarning("Capture backend {0} failed ({1}): {2}", kind, reason, ex);
                if (HandleBackendFault(new CaptureReason(reason, kind,
                    HDRConversion: kind == CaptureBackendKind.WGC ? _choice == BackendChoice.WGCHDR : null), kind))
                {
                    continue;
                }
                return;
            }

            var status = _backend.GetStatus();
            if (status.Fault.Code != CaptureReasonCode.None)
            {
                if (HandleBackendFault(status.Fault, kind))
                {
                    continue;
                }
                return;
            }
            if (status.HasFrame)
            {
                _waitingSince = null;
                SetState(new CaptureState(CaptureStatus.Capturing, kind, _fallbackReason));
                return;
            }
            if (status.PublicationExpired)
            {
                // WGC can stop delivering while the compositor has nothing new to present.
                SetState(new CaptureState(CaptureStatus.Unavailable, kind,
                    new CaptureReason(CaptureReasonCode.PublicationExpired, kind, CaptureTimeline.MaxFrameAge)));
                return;
            }

            _waitingSince ??= clock.GetTimestamp();
            if (clock.GetElapsedTime(_waitingSince.Value) >= FirstFrameTimeout)
            {
                var timeoutReason = new CaptureReason(status.HasPublished ? CaptureReasonCode.FrameUnavailable :
                    CaptureReasonCode.FirstFrameTimeout, kind, FirstFrameTimeout,
                    kind == CaptureBackendKind.WGC ? _choice == BackendChoice.WGCHDR : null);
                if (kind == CaptureBackendKind.WGC && !status.HasPublished)
                {
                    Downgrade(timeoutReason);
                    continue;
                }
                SetState(new CaptureState(CaptureStatus.Unavailable, kind, timeoutReason));
                return;
            }

            SetState(new CaptureState(CaptureStatus.Starting, kind, _fallbackReason));
            return;
        }
    }

    private static CaptureBackend CreateBackend(GameWindowSnapshot window, CaptureBackendKind kind, bool hdr, CaptureTimeline timeline)
    {
        // The HWND may have been closed or recycled since the monitor produced its snapshot.
        if (WindowIdentity.GetProcessId(window.Handle) != window.ProcessId)
            throw new InvalidOperationException("Capture.TargetClosed");
        return kind == CaptureBackendKind.WGC
            ? new WGCCaptureBackend(window, hdr, timeline)
            : new PrintWindowCaptureBackend(window, timeline);
    }

    private bool HandleBackendFault(CaptureReason reason, CaptureBackendKind kind)
    {
        if (kind == CaptureBackendKind.WGC)
        {
            Downgrade(reason);
            return true;
        }

        RetryBackend(reason, kind);
        return false;
    }

    private void RetryBackend(CaptureReason reason, CaptureBackendKind? kind)
    {
        CloseBackend();
        _retrySince = _timeline.Clock.GetTimestamp();
        SetState(new CaptureState(CaptureStatus.Unavailable, kind, reason));
    }

    private void Downgrade(CaptureReason reason)
    {
        _choice = _choice == BackendChoice.WGCHDR ? BackendChoice.WGC : BackendChoice.PrintWindow;
        _fallbackReason = reason;
        Trace.TraceWarning("Capture switched to {0} ({1}).", _choice, reason.Code);
        CloseBackend();
    }

    private void CloseBackend()
    {
        var backend = _backend;
        _backend = null;
        _waitingSince = null;
        Volatile.Write(ref _preview, null);
        try
        {
            backend?.Dispose();
        }
        catch (Exception ex)
        {
            Trace.TraceError("Capture backend disposal failed: {0}", ex);
        }
    }

    private void SetState(CaptureState state)
    {
        if (_state == state)
        {
            return;
        }

        Volatile.Write(ref _state, state);
        if (StateChanged is null)
        {
            return;
        }

        _notifications.Enqueue(state);
        if (!_notifying)
        {
            _notifying = ThreadPool.UnsafeQueueUserWorkItem(
                static hub => hub.DeliverStateChanges(), this, preferLocal: false);
        }
    }

    private void DeliverStateChanges()
    {
        while (true)
        {
            CaptureState state;
            lock (_gate)
            {
                if (!_notifications.TryDequeue(out state!))
                {
                    _notifying = false;
                    return;
                }
            }

            foreach (EventHandler<CaptureState> handler in StateChanged?.GetInvocationList() ?? [])
            {
                try
                {
                    handler(this, state);
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning("Capture state subscriber failed: {0}", ex);
                }
            }
        }
    }

    private void Stop()
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _target = null;
        _retrySince = null;
        CloseBackend();
        SetState(new CaptureState(CaptureStatus.Idle));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            _consumers.Clear();
            Stop();
            _timer.Dispose();
        }
    }

    private enum BackendChoice { WGCHDR, WGC, PrintWindow }
    private readonly record struct CaptureTarget(nint Handle, uint ProcessId, CaptureMode Mode, bool UseHDR);
    private sealed record Preview(CaptureFrame Frame, long Created);
}
