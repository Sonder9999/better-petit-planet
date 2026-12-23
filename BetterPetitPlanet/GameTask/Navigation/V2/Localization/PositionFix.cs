using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Localization;

public enum LocalizationFailure
{
    None,
    MapUiUnsupported,
    MapOpenFailed,
    ZoomUnconfirmed,
    NameplateNotFound,
    CenteringBudgetExceeded,
    ProjectionMissing,
    WeakTexture,
    AmbiguousLayer,
    OutOfBounds,
    HudNotRestored,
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

public sealed class CapturedFrame(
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

public interface ICaptureFrameSource
{
    ValueTask<CapturedFrame?> CaptureAsync(CancellationToken ct);
}

public interface IPositionFixProvider
{
    Task<PositionFix> LocateAsync(INavGridProvider grid, FixReason reason, GridPoint? prior, CancellationToken ct);
}

public enum RescueIntent
{
    NorthOnly,
    ReturnToEntrance,
    Inspect,
    Any,
    ChainToEntrance
}

public enum RescueText
{
    Nearby,
    Entrance,
    Cooling,
    Unknown
}

public sealed record RescueResult(
    RescueText Text,
    bool Confirmed,
    bool HudReady,
    bool PositionInvalidated,
    Anchor? ExpectedAnchor,
    long? ReadyAtMs,
    string EvidenceId);

public interface IUnstuckService
{
    Task<RescueResult> UnstuckAsync(RescueIntent intent, CancellationToken ct);
}

internal static class FrameRoiMath
{
    public static bool TryPixelRect(int width, int height, UvRect roi, out Rect rect)
    {
        rect = default;
        if (width <= 0 || height <= 0 ||
            !double.IsFinite(roi.Left) || !double.IsFinite(roi.Top) ||
            !double.IsFinite(roi.Right) || !double.IsFinite(roi.Bottom) ||
            roi.Left >= roi.Right || roi.Top >= roi.Bottom)
            return false;

        int left = Math.Clamp((int)Math.Floor(Math.Clamp(roi.Left, 0, 1) * width), 0, width - 1);
        int top = Math.Clamp((int)Math.Floor(Math.Clamp(roi.Top, 0, 1) * height), 0, height - 1);
        int right = Math.Clamp((int)Math.Ceiling(Math.Clamp(roi.Right, 0, 1) * width), left + 1, width);
        int bottom = Math.Clamp((int)Math.Ceiling(Math.Clamp(roi.Bottom, 0, 1) * height), top + 1, height);
        if (right <= left || bottom <= top) return false;
        rect = new Rect(left, top, right - left, bottom - top);
        return true;
    }

    public static Mat ToGray(Mat source)
    {
        if (source.Channels() == 1) return source.Clone();
        var gray = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    public static double MatchGrayRoi(Mat frame, UvRect searchRoi, Mat templateGray, out Uv matchedCenter) =>
        MatchGrayRoi(frame, searchRoi, templateGray, out matchedCenter, out _);

    public static double MatchGrayRoi(Mat frame, UvRect searchRoi, Mat templateGray, out Uv matchedCenter, out UvRect matchedRect)
    {
        matchedCenter = default;
        matchedRect = default;
        if (frame.Empty() || templateGray.Empty()) return -1;
        if (!TryPixelRect(frame.Width, frame.Height, searchRoi, out var searchRect)) return -1;

        using var crop = new Mat(frame, searchRect);
        using var searchGray = ToGray(crop);
        Mat tpl = templateGray;
        bool disposeTpl = false;
        if (tpl.Channels() != 1)
        {
            tpl = ToGray(templateGray);
            disposeTpl = true;
        }
        try
        {
            if (tpl.Width > searchGray.Width || tpl.Height > searchGray.Height)
            {
                using var resized = new Mat();
                Cv2.Resize(tpl, resized, new Size(Math.Min(tpl.Width, searchGray.Width), Math.Min(tpl.Height, searchGray.Height)), 0, 0, InterpolationFlags.Area);
                return MatchPrepared(searchGray, resized, searchRect, frame.Width, frame.Height, out matchedCenter, out matchedRect);
            }
            return MatchPrepared(searchGray, tpl, searchRect, frame.Width, frame.Height, out matchedCenter, out matchedRect);
        }
        finally
        {
            if (disposeTpl) tpl.Dispose();
        }
    }

    public static double MatchExactRoi(Mat frame, UvRect roi, Mat templateGray)
    {
        if (frame.Empty() || templateGray.Empty()) return -1;
        if (!TryPixelRect(frame.Width, frame.Height, roi, out var rect)) return -1;
        using var crop = new Mat(frame, rect);
        using var gray = ToGray(crop);
        using var tplGray = templateGray.Channels() == 1 ? templateGray.Clone() : ToGray(templateGray);
        using var scaled = tplGray.Size() == gray.Size() ? tplGray.Clone() : new Mat();
        if (tplGray.Size() != gray.Size())
            Cv2.Resize(tplGray, scaled, gray.Size(), 0, 0, InterpolationFlags.Area);
        using var result = new Mat();
        Cv2.MatchTemplate(gray, scaled, result, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(result, out _, out double maxVal);
        return double.IsFinite(maxVal) ? maxVal : -1;
    }

    private static double MatchPrepared(Mat searchGray, Mat tplGray, Rect searchRect, int frameW, int frameH, out Uv center, out UvRect rect)
    {
        center = default;
        rect = default;
        if (tplGray.Width <= 0 || tplGray.Height <= 0 || tplGray.Width > searchGray.Width || tplGray.Height > searchGray.Height)
            return -1;
        using var scores = new Mat();
        Cv2.MatchTemplate(searchGray, tplGray, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double maxVal, out _, out Point loc);
        if (!double.IsFinite(maxVal)) return -1;
        double left = searchRect.X + loc.X;
        double top = searchRect.Y + loc.Y;
        double cx = left + tplGray.Width * 0.5;
        double cy = top + tplGray.Height * 0.5;
        center = new Uv(cx / frameW, cy / frameH);
        rect = new UvRect(left / frameW, top / frameH, (left + tplGray.Width) / frameW, (top + tplGray.Height) / frameH);
        return maxVal;
    }
}
