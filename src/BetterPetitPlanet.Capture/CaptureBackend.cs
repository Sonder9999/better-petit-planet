using System.Diagnostics;
using System.Drawing;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.Capture;

internal sealed class CaptureTimeline(TimeProvider clock)
{
    // The host can apply shorter age limits when deciding whether to send input.
    public static readonly TimeSpan MaxFrameAge = TimeSpan.FromMilliseconds(500);
    private long _sequence;
    private long _generation;

    public TimeProvider Clock { get; } = clock;
    public long Sequence => Interlocked.Read(ref _sequence);
    public long Generation => Interlocked.Read(ref _generation);
    public void MarkPublished(long sequence) => Interlocked.Exchange(ref _sequence, sequence);
    public void Fence() => Interlocked.Increment(ref _generation);
    public bool IsExpired(long timestamp) => Clock.GetElapsedTime(timestamp) >= MaxFrameAge;
}

internal readonly record struct BackendStatus(bool HasFrame, bool HasPublished, bool PublicationExpired, CaptureReason Fault);

internal abstract class CaptureBackend : IDisposable
{
    internal const int SlotCount = 3;
    private readonly FrameSlot[] _slots = [new(), new(), new()];
    private readonly CaptureTimeline _timeline;
    private readonly WindowIdentity _window;
    private readonly CaptureBackendKind _kind;
    private readonly bool _convertHDR;
    private FrameSlot? _latest;
    private WindowGeometry? _geometry;
    private CaptureReason _fault;
    private bool _hasPublished;
    private bool _publicationExpired;

    protected CaptureBackend(GameWindowSnapshot window, CaptureBackendKind kind, CaptureTimeline timeline, bool convertHDR = false)
    {
        _window = new WindowIdentity(window.Handle, window.ProcessId);
        _kind = kind;
        _timeline = timeline;
        _convertHDR = convertHDR;
        _geometry = GetGeometry(window);
        _timeline.Fence();
    }

    internal object Gate { get; } = new();
    protected nint Window => _window.Handle;
    protected TimeProvider Clock => _timeline.Clock;
    protected bool IsStopped => IsDisposed || _fault.Code != CaptureReasonCode.None;
    private bool IsDisposed { get; set; }
    public long CurrentGeneration => _timeline.Generation;

    public BackendStatus GetStatus()
    {
        lock (Gate)
        {
            ExpirePublication();
            return new BackendStatus(_latest is not null, _hasPublished, _publicationExpired, _fault);
        }
    }

    public virtual void Refresh(GameWindowSnapshot window)
    {
        lock (Gate)
        {
            if (!IsStopped)
            {
                ObserveGeometry(window.Handle == Window && window.ProcessId == _window.ProcessId ? GetGeometry(window) : null);
                ExpirePublication();
            }
        }
    }

    public CaptureFrameRef? TryAcquireLatestFrame(long afterFrameSeq)
    {
        if (!Monitor.TryEnter(Gate))
            return null;

        try
        {
            return _latest is { } latest && CanRead(latest) && latest.Info.FrameSeq > afterFrameSeq
                ? new PinnedCaptureFrame(this, latest) : null;
        }
        finally { Monitor.Exit(Gate); }
    }

    // Producers hold Gate when selecting and publishing a slot.
    protected FrameSlot? GetWritableSlot(bool allowLatest = true)
    {
        ExpirePublication();
        foreach (var slot in _slots)
        {
            if (slot.Pins == 0 && slot != _latest)
            {
                slot.ClearReadbacks();
                return slot;
            }
        }
        if (!allowLatest || _latest is not { Pins: 0 } latest)
            return null;
        latest.ClearReadbacks();
        return latest;
    }

    protected CaptureTime GetCaptureTime() => new(Clock.GetTimestamp(), Clock.GetUtcNow());

    protected void Publish(FrameSlot slot, WindowGeometry geometry, CaptureTime captured)
    {
        if (_timeline.IsExpired(captured.Timestamp))
        {
            // A synchronous writer may have reused the unpinned latest slot.
            if (slot == _latest)
            {
                Fence();
                _publicationExpired = true;
            }
            return;
        }

        ObserveGeometry(geometry);
        ExpirePublication();
        if (_latest is { Pins: 0 } previous)
        {
            previous.ClearReadbacks();
        }

        // Only the current backend publishes. A replacement starts after this writer has been fenced.
        long sequence = checked(_timeline.Sequence + 1);
        slot.Info = new CaptureFrameInfo(sequence, CurrentGeneration, captured.Timestamp,
            Window, _window.ProcessId, geometry.ClientScreenRect, geometry.DPIScale, _kind, captured.Utc);
        slot.PublishedTimestamp = Clock.GetTimestamp();
        slot.ClearReadbacks();
        _latest = slot;
        _hasPublished = true;
        _publicationExpired = false;
        _timeline.MarkPublished(sequence);
    }

    protected void InvalidateFrame()
    {
        if (_latest is not null)
        {
            Fence();
        }
    }

    protected void SetFault(CaptureReasonCode code, Exception? error = null, TimeSpan? timeout = null)
    {
        if (!IsStopped)
        {
            Fence();
            _fault = new CaptureReason(code, _kind, timeout, _kind == CaptureBackendKind.WGC ? _convertHDR : null);
            Trace.TraceWarning("Capture backend {0} failed ({1}). {2}", _kind, code, error);
        }
    }

    internal bool CanRead(FrameSlot slot)
    {
        if (IsStopped)
        {
            return false;
        }
        try
        {
            if (!TryObserveGeometry(out _))
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            SetFault(CaptureReasonCode.BackendRefreshFailed, ex);
            return false;
        }

        ExpirePublication();
        return slot.Info.Generation == CurrentGeneration && !_timeline.IsExpired(slot.Info.CapturedTimestamp);
    }

    internal CaptureFrame? Read(FrameSlot slot, Rectangle roi, Size? outputSize)
    {
        if (roi.IsEmpty || !CanRead(slot))
        {
            return null;
        }

        var readbackSize = outputSize is { } size && SupportsScaledReadback(size) ? size : roi.Size;
        bool isFullFrame = roi.Location.IsEmpty && roi.Size == slot.Info.ClientScreenRect.Size && readbackSize == roi.Size;
        if (isFullFrame && slot.FullFrame is { } cached)
        {
            return cached;
        }

        try
        {
            var frame = new CaptureFrame(slot.Info, roi, readbackSize, ReadPixels(slot, roi, readbackSize));
            if (!CanRead(slot))
            {
                return null;
            }
            if (isFullFrame)
            {
                slot.FullFrame = frame;
            }
            return frame;
        }
        catch (Exception ex)
        {
            SetFault(CaptureReasonCode.ReadbackFailed, ex);
            return null;
        }
    }

    protected bool TryObserveGeometry(out WindowGeometry geometry)
    {
        bool available = TryGetGeometry(out geometry) && !geometry.IsMinimized &&
            geometry.ClientScreenRect.Width > 0 && geometry.ClientScreenRect.Height > 0;
        ObserveGeometry(available ? geometry : null);
        return available;
    }

    protected virtual bool TryGetGeometry(out WindowGeometry geometry)
    {
        geometry = default;
        return WindowIdentity.GetProcessId(Window) == _window.ProcessId && WindowGeometry.TryRead(Window, out geometry);
    }

    private static WindowGeometry? GetGeometry(GameWindowSnapshot window) => window.CanCapture
        ? new WindowGeometry(window.ClientScreenRect, window.DPIScale, window.IsMinimized) : null;

    private void ObserveGeometry(WindowGeometry? geometry)
    {
        if (_geometry != geometry)
        {
            _geometry = geometry;
            Fence();
        }
    }

    private void ExpirePublication()
    {
        if (_latest is { } latest && (_timeline.IsExpired(latest.PublishedTimestamp) ||
            _timeline.IsExpired(latest.Info.CapturedTimestamp)))
        {
            Fence();
            _publicationExpired = true;
        }
    }

    private void Fence()
    {
        foreach (var slot in _slots)
            slot.ClearReadbacks();
        _latest = null;
        _publicationExpired = false;
        _timeline.Fence();
    }

    protected virtual bool SupportsScaledReadback(Size outputSize) => false;

    protected abstract byte[] ReadPixels(FrameSlot slot, Rectangle roi, Size readbackSize);

    public void Dispose()
    {
        lock (Gate)
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            Fence();
            foreach (var slot in _slots)
            {
                slot.Surface?.Dispose();
                slot.Surface = null;
            }
        }

        // Finishing a WinRT session can wait for its callbacks, which also enter Gate.
        DisposeResources();
    }

    protected abstract void DisposeResources();

    protected readonly record struct CaptureTime(long Timestamp, DateTimeOffset Utc);

    internal sealed class FrameSlot
    {
        private int _pins;

        public IDisposable? Surface { get; set; }
        public CaptureFrameInfo Info { get; set; }
        public long PublishedTimestamp { get; set; }
        public CaptureFrame? FullFrame { get; set; }
        // Readback entries are accessed only under CaptureBackend.Gate.
        public Dictionary<(Rectangle ROI, Size OutputSize), Lazy<CaptureFrame>> ScaledReadbacks { get; } = [];

        public void ClearReadbacks()
        {
            FullFrame = null;
            ScaledReadbacks.Clear();
        }

        public int Pins => Volatile.Read(ref _pins);
        public void AddPin() => Interlocked.Increment(ref _pins);
        public void RemovePin() => Interlocked.Decrement(ref _pins);
    }
}
