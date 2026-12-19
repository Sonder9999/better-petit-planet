using System.Drawing;
using BetterPetitPlanet.Core.Geometry;

namespace BetterPetitPlanet.Capture;

public enum CaptureBackendKind
{
    WGC,
    PrintWindow
}

public enum CaptureStatus
{
    Idle,
    WaitingForWindow,
    Minimized,
    Starting,
    Capturing,
    Unavailable
}

public enum CaptureReasonCode
{
    None,
    FirstFrameTimeout,
    PublicationExpired,
    BackendStartFailed,
    BackendRefreshFailed,
    FrameProcessingFailed,
    ReadbackFailed,
    DeviceLost,
    TargetClosed,
    TargetUnresponsive,
    PrintWindowRequestTimeout,
    HubRefreshFailed,
    FrameUnavailable
}

public readonly record struct CaptureReason(CaptureReasonCode Code, CaptureBackendKind? SourceBackend = null,
    TimeSpan? Timeout = null, bool? HDRConversion = null);

public sealed record CaptureState(CaptureStatus Status, CaptureBackendKind? Backend = null, CaptureReason Reason = default);

public interface ICaptureHub : IDisposable
{
    CaptureState State { get; }

    /// <summary>The last published sequence, which never resets when a session closes or changes backend.</summary>
    long CurrentFrameSeq { get; }

    /// <summary>Changes when previously published frames are fenced.</summary>
    long CurrentGeneration { get; }

    event EventHandler<CaptureState>? StateChanged;

    /// <summary>Each acquisition adds one reference for the named consumer.</summary>
    void AcquireSession(string consumerId);

    void ReleaseSession(string consumerId);
    /// <summary>Releases a session without waiting for native cleanup on the caller's thread.</summary>
    Task ReleaseSessionAsync(string consumerId) => Task.Run(() => ReleaseSession(consumerId));

    /// <summary>Returns null when there is no newer frame or publication is busy.</summary>
    CaptureFrameRef? TryAcquireLatestFrame(long afterFrameSeq);
    CaptureFrame? CaptureROI(Rectangle pixelROI);
    CaptureFrame? CaptureROI(NormalizedRect normROI);
    CaptureFrame? CaptureROI(AnchoredRect anchoredROI);
    CaptureFrame? CaptureFullFrame();
    CaptureFrame? CapturePreview(int maxWidth);

    /// <summary>Reads the preview from the caller's pinned publication so its overlays share the same frame.</summary>
    CaptureFrame? CapturePreview(CaptureFrameRef frame, int maxWidth) => frame.CapturePreview(maxWidth);
}
