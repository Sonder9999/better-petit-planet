using System.Diagnostics;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.VisionLab;

public sealed record VisionReviewSnapshot(CaptureFrameInfo Frame, string RawPath, string OverlayPath);

public sealed class VisionLabSnapshots(AppPathResolver paths)
{
    /// <summary>Saves the raw and annotated images from the same preview publication.</summary>
    public async Task<VisionReviewSnapshot> SaveAsync(VisionLabTelemetry preview, CancellationToken cancellationToken = default)
    {
        var frame = preview.Preview.Info;
        if (frame != preview.Perception.Frame)
            throw new ArgumentException("VisionSnapshotFrameMismatch", nameof(preview));

        var images = await Task.Run(() => VisionReviewImages.Encode(preview.Preview, preview.Boxes), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N");
        string leaf = FormattableString.Invariant($"{frame.CapturedAtUtc.UtcDateTime:yyyyMMddTHHmmssfff}Z-{frame.FrameSeq}-{id}");
        string directory = paths.DataPath(Path.Combine("snapshots", leaf));
        string staging = paths.DataPath(Path.Combine("snapshots", ".pending-" + id));
        const string raw = "raw.png";
        const string overlay = "overlay.png";
        Directory.CreateDirectory(staging);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(staging, raw), images.Raw, cancellationToken).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(staging, overlay), images.Overlay, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, directory);
            return new(frame, Path.Combine(directory, raw), Path.Combine(directory, overlay));
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try
                {
                    File.Delete(Path.Combine(staging, raw));
                    File.Delete(Path.Combine(staging, overlay));
                    Directory.Delete(staging);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning("VisionSnapshotCleanupFailed FrameSeq={0} ErrorType={1}", frame.FrameSeq, error.GetType().Name);
                }
            }
        }
    }
}
