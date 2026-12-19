using System.Collections.Concurrent;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;

namespace BetterPetitPlanet.Perception;

internal sealed record PerceptionProfile(string Locale, int DeviceId, VisionThresholds Thresholds)
{
    public VisionTemplateSet? Templates { get; init; }
}

internal sealed class FrameROICache
{
    private readonly ConcurrentDictionary<(PixelRect ROI, PixelSize? Size), Lazy<CaptureFrame?>> _reads = new();

    public CaptureFrame? Read(CaptureFrameRef frame, PixelRect roi, PixelSize? size) =>
        _reads.GetOrAdd((roi, size), key => new(() => key.Size is { } scaled
            ? frame.CaptureROI(key.ROI, scaled)
            : frame.CaptureROI(key.ROI))).Value;
}

internal sealed class DetectorFrame(CaptureFrameRef capture, PerceptionProfile profile, FrameROICache reads) : IDisposable
{
    private CaptureFrameRef? _capture = capture;
    public CaptureFrameInfo Info { get; } = capture.Info;
    public PerceptionProfile Profile { get; } = profile;
    public VisionThresholds Thresholds => Profile.Thresholds;
    public PixelSize ClientSize => Info.ClientScreenRect.Size;
    public double LengthScale => ClientSize.Height / 1080.0;
    public double AreaScale => LengthScale * LengthScale;

    public CaptureFrame? Read(AnchoredRect region, PixelSize? size = null) =>
        Read(CoordinateMapper.ToClientPixels(region, ClientSize), size);

    public CaptureFrame? Read(PixelRect region, PixelSize? size = null)
    {
        if (_capture is not { } frame || region.IsEmpty)
            return null;
        return reads.Read(frame, region, size);
    }

    public void Dispose() => Interlocked.Exchange(ref _capture, null)?.Dispose();
}

internal static class VisionPixels
{
    public static AnchoredRect At1080p(int left, int top, int right, int bottom, AnchorMode anchor)
    {
        int x = anchor is AnchorMode.TopRight or AnchorMode.BottomRight ? 1920 - right : left;
        int y = anchor is AnchorMode.BottomLeft or AnchorMode.BottomRight ? 1080 - bottom : top;
        return new(x / 1920.0, y / 1080.0, (right - left) / 1920.0, (bottom - top) / 1080.0, anchor);
    }

    public static unsafe Mat Convert(CaptureFrame frame, ColorConversionCodes conversion)
    {
        var mat = new Mat();
        try
        {
            fixed (byte* pixels = frame.BGRAPixels)
            {
                using var source = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pixels, frame.Stride);
                Cv2.CvtColor(source, mat, conversion);
            }
            return mat;
        }
        catch
        {
            mat.Dispose();
            throw;
        }
    }

    public static Mat HSV(CaptureFrame frame)
    {
        var bgr = Convert(frame, ColorConversionCodes.BGRA2BGR);
        try
        {
            Cv2.CvtColor(bgr, bgr, ColorConversionCodes.BGR2HSV);
            return bgr;
        }
        catch
        {
            bgr.Dispose();
            throw;
        }
    }

    public static void Mask(Mat hsv, Mat output, VisionThresholds thresholds, string key, Scalar lower, Scalar upper)
    {
        var range = thresholds.Color(key, lower, upper);
        Cv2.InRange(hsv, range.Lower, range.Upper, output);
    }

    public static double Match(Mat image, GrayTemplate? template)
    {
        if (template is null)
            return 0;
        using var pixels = template.Open();
        return Match(image, pixels);
    }

    public static double Match(Mat image, Mat template)
    {
        if (image.Width < template.Width || image.Height < template.Height)
            return 0;
        using var scores = new Mat();
        Cv2.MatchTemplate(image, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double maximum);
        return double.IsFinite(maximum) ? Math.Max(0, maximum) : 0;
    }

    public static double Ratio(Mat mask) => Cv2.CountNonZero(mask) / (double)(mask.Width * mask.Height);

    public static ClientPoint ToClientPoint(double x, double y, PixelSize client) =>
        new(x / Math.Max(1, client.Width - 1), y / Math.Max(1, client.Height - 1));

    public static PixelRect ToClientBounds(CaptureFrame sample, Rect bounds)
    {
        var source = sample.SourceROI;
        double scaleX = source.Width / (double)sample.Width;
        double scaleY = source.Height / (double)sample.Height;
        return PixelRect.FromLTRB(source.X + (int)Math.Floor(bounds.X * scaleX), source.Y + (int)Math.Floor(bounds.Y * scaleY),
            source.X + (int)Math.Ceiling(bounds.Right * scaleX), source.Y + (int)Math.Ceiling(bounds.Bottom * scaleY));
    }
}
