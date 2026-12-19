using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Process;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

internal sealed class MapCaptureAdapter(ICaptureHub hub, GameWindowSnapshot window, long generation, TimeProvider clock)
{
    private long _lastRead;

    public Mat? TryRead(long minimumTimestamp) => TryReadCore(minimumTimestamp, SceneGuard.NormalMaxAge, requireNewerSeq: true);

    private Mat? TryReadCore(long minimumTimestamp, TimeSpan maxAge, bool requireNewerSeq)
    {
        if (hub.CurrentGeneration != generation)
            throw new InvalidOperationException("MapCaptureGenerationChanged");
        using var frame = hub.TryAcquireLatestFrame(requireNewerSeq ? _lastRead : 0);
        if (frame is null)
            return null;
        var info = frame.Info;
        if (requireNewerSeq)
            _lastRead = info.FrameSeq;
        if (info.Generation != generation || info.WindowHandle != window.Handle || info.ProcessId != window.ProcessId ||
            info.ClientScreenRect != window.ClientScreenRect || info.DPIScale != window.DPIScale)
            throw new InvalidOperationException("MapCaptureTargetChanged");
        if (info.CapturedTimestamp < minimumTimestamp ||
            clock.GetElapsedTime(info.CapturedTimestamp) > maxAge)
            return null;

        var image = frame.CaptureFullFrame();
        if (image?.Info != info || hub.CurrentGeneration != generation)
            return null;
        _lastRead = Math.Max(_lastRead, info.FrameSeq);
        return CapturedPixels.ToBGR(image);
    }

    public async Task<Mat> ReadSettledAsync(CancellationToken stop)
    {
        long start = clock.GetTimestamp();
        while (clock.GetElapsedTime(start) < TimeSpan.FromSeconds(2))
        {
            stop.ThrowIfCancellationRequested();
            if (TryRead(start) is { } frame)
                return frame;
            // On a completely static map screen, WGC may not emit a brand-new compositor frame within 100ms.
            // After giving the game 450ms to publish a new frame, fall back to the latest valid frame of this generation.
            if (clock.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(450) &&
                TryReadCore(0, TimeSpan.FromSeconds(3), requireNewerSeq: false) is { } staticFrame)
                return staticFrame;
            await Task.Delay(TimeSpan.FromMilliseconds(15), clock, stop).ConfigureAwait(false);
        }
        throw new TimeoutException("MapCaptureFrameUnavailable");
    }
}
