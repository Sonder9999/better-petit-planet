using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Navigation.Runtime;

/// <summary>
/// Implements INavFrameSource strictly over BetterPetitPlanet.Capture (ICaptureHub + CaptureFrameRef).
/// Zero duplicate capture engines or BitBlt/CopyFromScreen fallbacks.
/// </summary>
public sealed class NavigationCaptureAdapter(
    ICaptureHub capture,
    IGameWindowMonitor windows,
    TimeProvider? clock = null) : INavFrameSource
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _lastSeq;

    public async ValueTask<CapturedNavFrame?> CaptureAsync(CancellationToken ct)
    {
        long startTs = _clock.GetTimestamp();
        long startMs = Environment.TickCount64;
        var deadline = TimeSpan.FromMilliseconds(1500);
        bool allowStale = false;

        while (_clock.GetElapsedTime(startTs) < deadline)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = capture.TryAcquireLatestFrame(allowStale ? 0 : _lastSeq);
            if (frame is not null)
            {
                var full = frame.CaptureFullFrame();
                if (full is not null)
                {
                    if (SceneStateDetector.HasBlockingNotice(frame))
                        throw new InvalidOperationException("NavigationBlockedByNotice");
                    _lastSeq = Math.Max(_lastSeq, frame.Info.FrameSeq);
                    var bgr = CapturedPixels.ToBGR(full);
                    var rect = frame.Info.ClientScreenRect;
                    int dpi = (int)Math.Max(96, Math.Round((frame.Info.DPIScale > 0 ? frame.Info.DPIScale : 1.0) * 96.0));
                    var vp = new NormalizedViewport(rect.X, rect.Y, bgr.Width, bgr.Height, dpi, frame.Info.Generation);
                    long endMs = Environment.TickCount64;
                    return new CapturedNavFrame(bgr, vp, startMs, endMs, $"f{frame.Info.FrameSeq}");
                }
            }

            if (_clock.GetElapsedTime(startTs) >= TimeSpan.FromMilliseconds(45))
                allowStale = true;

            var snap = windows.GetSnapshot();
            if (snap.Handle == 0)
                return null;

            await Task.Delay(TimeSpan.FromMilliseconds(15), _clock, ct).ConfigureAwait(false);
        }

        return null;
    }
}
