using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.GameTask.Common;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.Navigation.V2.Localization;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

/// <summary>
/// Live capture adapter implementing ICaptureFrameSource over SharedGameCaptureService + GameProcessDetector.
/// Ensures SharedGameCaptureService is started for headless --nav-live runs, briefly retries cold-start
/// WGC frames, and provides a DPI-aware foreground physical client-area fallback without stealing focus.
/// </summary>
public sealed class LiveCaptureFrameSource : ICaptureFrameSource
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private readonly GameProcessDetector _detector;
    private readonly SharedGameCaptureService _capture;
    private readonly Func<long> _clockMs;
    private readonly Func<NormalizedViewport, nint, Mat?> _screenFallbackCapture;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly object _viewportLock = new();
    private long _frameCounter;
    private long _viewportRevision;
    private (int X, int Y, int W, int H, int Dpi) _lastMetrics;

    public long LastFrameCapturedAtMs { get; private set; }

    public LiveCaptureFrameSource(
        GameProcessDetector detector,
        SharedGameCaptureService? capture = null,
        Func<long>? clockMs = null,
        Func<NormalizedViewport, nint, Mat?>? screenFallbackCapture = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _capture = capture ?? SharedGameCaptureService.Default;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _screenFallbackCapture = screenFallbackCapture ?? CaptureForegroundClientFallback;
        _delayAsync = delayAsync ?? ((d, ct) => d <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(d, ct));
    }

    public bool EnsureCaptureReady(out NormalizedViewport viewport, out nint hwnd)
    {
        if (!TryGetCurrentViewport(out viewport, out hwnd))
            return false;
        _capture.EnsureStarted(hwnd);
        return true;
    }

    public bool TryGetCurrentViewport(out NormalizedViewport viewport, out nint hwnd)
    {
        viewport = default;
        hwnd = _detector.FindMainWindowHandleCached();
        if (hwnd == IntPtr.Zero)
            hwnd = _detector.FindMainWindowHandle();
        if (hwnd == IntPtr.Zero) return false;

        if (!User32.GetClientRect(new HWND(hwnd), out var clientRect)) return false;
        int width = clientRect.right - clientRect.left;
        int height = clientRect.bottom - clientRect.top;
        if (width <= 0 || height <= 0) return false;

        var origin = new POINT(0, 0);
        if (!User32.ClientToScreen(new HWND(hwnd), ref origin)) return false;

        int dpi = 96;
        try
        {
            uint d = GetDpiForWindow(hwnd);
            if (d > 0) dpi = (int)d;
        }
        catch
        {
            dpi = 96;
        }

        lock (_viewportLock)
        {
            var metrics = (origin.X, origin.Y, width, height, dpi);
            if (metrics != _lastMetrics)
            {
                _lastMetrics = metrics;
                _viewportRevision++;
            }
            viewport = new NormalizedViewport(origin.X, origin.Y, width, height, dpi, _viewportRevision);
            return viewport.IsValid;
        }
    }

    public async ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long startMs = _clockMs();
        if (!TryGetCurrentViewport(out var viewport, out nint hwnd))
            return null;

        _capture.EnsureStarted(hwnd);

        Mat? bgr = null;
        // Retry briefly when WGC just cold-started in headless CLI mode and its first callback is in flight.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var gameFrame = _capture.CaptureGameFrame(hwnd, allowFallback: true);
            if (gameFrame is not null && !gameFrame.Frame.Empty())
            {
                bgr = ConvertToBgr(gameFrame.Frame);
                break;
            }
            if (attempt < 4)
                await _delayAsync(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
        }

        if (bgr is null || bgr.Empty())
        {
            bgr?.Dispose();
            bgr = _screenFallbackCapture(viewport, hwnd);
        }

        if (bgr is null || bgr.Empty())
        {
            bgr?.Dispose();
            return null;
        }

        long endMs = Math.Max(startMs, _clockMs());
        LastFrameCapturedAtMs = endMs;
        long seq = Interlocked.Increment(ref _frameCounter);

        var frameViewport = bgr.Width == viewport.Width && bgr.Height == viewport.Height
            ? viewport
            : viewport with { Width = bgr.Width, Height = bgr.Height };

        return new CapturedFrame(bgr, frameViewport, startMs, endMs, $"live-{seq}", ownsImage: true);
    }

    private static Mat ConvertToBgr(Mat source)
    {
        if (source.Channels() == 4)
        {
            var bgr = new Mat();
            Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
            return bgr;
        }
        if (source.Channels() == 3)
            return source.Clone();
        var fromGray = new Mat();
        Cv2.CvtColor(source, fromGray, ColorConversionCodes.GRAY2BGR);
        return fromGray;
    }

    private static Mat? CaptureForegroundClientFallback(NormalizedViewport vp, nint hwnd)
    {
        if (!vp.IsValid || hwnd == IntPtr.Zero) return null;
        var win = new HWND(hwnd);
        if (User32.IsIconic(win) || User32.GetForegroundWindow() != win) return null;

        try
        {
            using var bmp = new Bitmap(vp.Width, vp.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
                g.CopyFromScreen(vp.ScreenX, vp.ScreenY, 0, 0, new System.Drawing.Size(vp.Width, vp.Height), CopyPixelOperation.SourceCopy);

            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                using var wrapped = Mat.FromPixelData(bmp.Height, bmp.Width, MatType.CV_8UC3, data.Scan0, data.Stride);
                return wrapped.Clone();
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
        catch
        {
            return null;
        }
    }
}
