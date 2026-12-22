using BetterPetitPlanet.Core.Config;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Navigation.Contracts;

public interface INavInput : IAsyncDisposable
{
    InputMode Mode { get; set; }
    NormalizedViewport Viewport { get; }
    CameraCalibrationConfig Camera { get; }
    bool HasPendingInputs { get; }
    ValueTask<IAsyncDisposable> PressAsync(KeyMask keys, CancellationToken ct);
    Task HoldAsync(KeyMask keys, TimeSpan duration, CancellationToken ct);
    Task ClickAsync(Uv target, CancellationToken ct);
    Task ScrollAsync(Uv target, int detents, TimeSpan spacing, CancellationToken ct);
    Task<int> MoveRelativeRawAsync(int dxCounts, int dyCounts, CancellationToken ct);
    Task ReleaseAsync();
    bool IsPausedForFocus => false;
    Task WaitForFocusAsync(CancellationToken ct) => Task.CompletedTask;
}

public enum LocalizationFailure
{
    None,
    MapUIUnsupported,
    MapOpenFailed,
    ZoomUnconfirmed,
    NameplateNotFound,
    CenteringBudgetExceeded,
    ProjectionMissing,
    WeakTexture,
    AmbiguousLayer,
    OutOfBounds,
    HUDNotRestored,
    LandmarkUnavailable,
    Cancelled
}

public sealed class LocalizationException(
    LocalizationFailure failure,
    string message,
    string? evidenceId = null) : InvalidOperationException(message)
{
    public LocalizationFailure Failure { get; } = failure;
    public string? EvidenceId { get; } = evidenceId;
}

public sealed class CapturedNavFrame(
    Mat image,
    NormalizedViewport viewport,
    long captureStartMs,
    long captureEndMs,
    string frameId,
    bool ownsImage = true) : IDisposable
{
    private int _disposed;
    public Mat Image { get; } = image ?? throw new ArgumentNullException(nameof(image));
    public NormalizedViewport Viewport { get; } = viewport;
    public long CaptureStartMs { get; } = captureStartMs;
    public long CaptureEndMs { get; } = captureEndMs;
    public string FrameId { get; } = string.IsNullOrWhiteSpace(frameId) ? "frame" : frameId;

    public void Dispose()
    {
        if (ownsImage && Interlocked.Exchange(ref _disposed, 1) == 0)
            Image.Dispose();
    }
}

public interface INavFrameSource
{
    ValueTask<CapturedNavFrame?> CaptureAsync(CancellationToken ct);
}

public interface IPositionFixProvider
{
    Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct);
}
