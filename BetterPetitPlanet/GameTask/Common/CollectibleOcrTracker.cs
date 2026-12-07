using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.AutoFishing;
using OpenCvSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace BetterPetitPlanet.GameTask.Common;

public readonly record struct CollectiblePopupResult(
    bool HasPopup,
    double DarkRatio,
    int BrightTextPixels1080p,
    Rect TextRect);

/// <summary>
/// Left-side collectible acquisition popup detector (ported from lab SDD #07).
/// </summary>
public static class CollectiblePopupDetector
{
    public static readonly FishingNormalizedRect PopupRoi = new(0.015, 0.535, 0.190, 0.605);
    private static readonly Size AnalysisSize = new(336, 75);
    private const int TextBandTop = 24;

    public static CollectiblePopupResult Detect(Mat frame)
    {
        if (frame is null || frame.Empty())
            return default;

        var roiPx = PopupRoi.ToPixelRect(frame.Width, frame.Height);
        var roi = new Rect(roiPx.X, roiPx.Y, roiPx.Width, roiPx.Height);
        using var patch = new Mat(frame, roi);
        using var normalized = new Mat();
        Cv2.Resize(patch, normalized, AnalysisSize);
        using var gray = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(normalized, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Threshold(gray, mask, 145, 255, ThresholdTypes.BinaryInv);
        double darkRatio = Cv2.CountNonZero(mask) / (double)(AnalysisSize.Width * AnalysisSize.Height);

        using var hsv = new Mat();
        Cv2.CvtColor(normalized, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(0, 0, 185), new Scalar(180, 100, 255), mask);
        using var textBand = new Mat(mask, new Rect(0, TextBandTop, AnalysisSize.Width, 34));
        using var joined = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(11, 3));
        Cv2.MorphologyEx(textBand, joined, MorphTypes.Close, kernel);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int components = Cv2.ConnectedComponentsWithStats(joined, labels, stats, centers);

        Rect textBox = default;
        int bestInk = 0;
        for (int i = 1; i < components; i++)
        {
            var box = new Rect(
                stats.At<int>(i, 0),
                stats.At<int>(i, 1),
                stats.At<int>(i, 2),
                stats.At<int>(i, 3));
            if (box.X > 105 || box.Y is < 2 or > 10 || box.Bottom > 33 ||
                box.Width is < 34 or > 245 || box.Height is < 18 or > 29)
                continue;

            using var original = new Mat(textBand, box);
            int ink = Cv2.CountNonZero(original);
            double fill = ink / (double)(box.Width * box.Height);
            if (ink < 285 || ink <= bestInk || fill is < 0.18 or > 0.80)
                continue;

            bestInk = ink;
            textBox = box;
        }

        if (darkRatio < 0.35 || bestInk == 0)
            return new CollectiblePopupResult(false, Math.Round(darkRatio, 3), bestInk, default);

        var textRoi = new FishingNormalizedRect(
            Math.Clamp((textBox.X - 3) / (double)AnalysisSize.Width, 0.0, 1.0),
            Math.Clamp((TextBandTop + textBox.Y - 3) / (double)AnalysisSize.Height, 0.0, 1.0),
            Math.Clamp((textBox.Right + 3) / (double)AnalysisSize.Width, 0.0, 1.0),
            Math.Clamp((TextBandTop + textBox.Bottom + 3) / (double)AnalysisSize.Height, 0.0, 1.0));
        var crop = textRoi.ToPixelRect(roi.Width, roi.Height);
        return new CollectiblePopupResult(
            true,
            Math.Round(darkRatio, 3),
            bestInk,
            new Rect(roi.X + crop.X, roi.Y + crop.Y, crop.Width, crop.Height));
    }
}

/// <summary>
/// Windows.Media.Ocr recognizer tuned for small 1080p collectible popup labels (ported from lab SDD #07).
/// </summary>
public sealed class WindowsOcrTextRecognizer
{
    private readonly Lazy<OcrEngine?> _engine;

    public WindowsOcrTextRecognizer(string languageTag = "zh-Hans")
    {
        _engine = new Lazy<OcrEngine?>(() => CreateEngine(languageTag));
    }

    public bool IsAvailable => _engine.Value is not null;

    public async Task<string?> RecognizeAsync(Mat textImage, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (textImage.Empty() || _engine.Value is not { } engine)
            return null;

        using var gray = new Mat();
        Cv2.CvtColor(textImage, gray, ColorConversionCodes.BGR2GRAY);
        try
        {
            string text = await ReadAsync(engine, gray, 3, 0, cancellationToken).ConfigureAwait(false);
            if (LooksLikeName(text))
                return text;

            text = await ReadAsync(engine, gray, 4, 0, cancellationToken).ConfigureAwait(false);
            if (LooksLikeName(text))
                return text;

            using var contrast = new Mat();
            Cv2.Threshold(gray, contrast, 190, 255, ThresholdTypes.BinaryInv);
            text = await ReadAsync(engine, contrast, 2, 16, cancellationToken).ConfigureAwait(false);
            return LooksLikeName(text) ? text : null;
        }
        catch (Exception ex) when (IsPlatformFailure(ex))
        {
            Trace.TraceWarning("Windows OCR failed: {0}", ex.Message);
            return null;
        }
    }

    private static bool LooksLikeName(string text) =>
        text.Any(char.IsLetter) && text.All(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c));

    private static async Task<string> ReadAsync(OcrEngine engine, Mat gray, double magnification, int border,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var enlarged = new Mat();
        double scale = Math.Min(magnification,
            (OcrEngine.MaxImageDimension - 2.0 * border) / Math.Max(gray.Width, gray.Height));
        Cv2.Resize(gray, enlarged, new Size(), scale, scale, InterpolationFlags.Cubic);
        using var padded = new Mat();
        if (border > 0)
            Cv2.CopyMakeBorder(enlarged, padded, border, border, border, border, BorderTypes.Constant, Scalar.All(255));

        Mat prepared = border > 0 ? padded : enlarged;
        byte[] pixels = new byte[prepared.Rows * prepared.Cols];
        Marshal.Copy(prepared.Data, pixels, 0, pixels.Length);
        using var writer = new DataWriter();
        writer.WriteBytes(pixels);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            writer.DetachBuffer(),
            BitmapPixelFormat.Gray8,
            prepared.Cols,
            prepared.Rows);
        var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
        return result.Text;
    }

    private static OcrEngine? CreateEngine(string languageTag)
    {
        try
        {
            return OcrEngine.TryCreateFromLanguage(new Language(languageTag));
        }
        catch (Exception ex) when (IsPlatformFailure(ex))
        {
            Trace.TraceWarning("Windows OCR is unavailable: {0}", ex.Message);
            return null;
        }
    }

    private static bool IsPlatformFailure(Exception ex) => ex is
        COMException or PlatformNotSupportedException or TypeLoadException or DllNotFoundException or
        FileNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException;
}

public sealed record CollectibleEntry(string Name, long ObservedAtMs);

/// <summary>
/// Non-blocking asynchronous collectible OCR tracker with double-read confirmation and cooldown dedup.
/// </summary>
public sealed class CollectibleTracker
{
    private const int RecognitionIntervalMs = 150;
    private const int PopupGapMs = 300;
    private readonly WindowsOcrTextRecognizer _recognizer;
    private readonly int _cooldownMs;
    private readonly object _gate = new();
    private readonly List<CollectibleEntry> _entries = [];
    private readonly Dictionary<string, long> _lastCounted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _countedThisAppearance = new(StringComparer.Ordinal);
    private readonly HashSet<string> _uniqueNames = new(StringComparer.Ordinal);
    private long? _lastSeen;
    private long? _lastRead;
    private bool _absenceObserved;
    private long _appearance;
    private bool _recognizing;
    private string? _candidate;
    private string _lastRecognizedName = "";

    public CollectibleTracker(WindowsOcrTextRecognizer? recognizer = null, int cooldownMs = 900)
    {
        _recognizer = recognizer ?? new WindowsOcrTextRecognizer();
        _cooldownMs = Math.Max(0, cooldownMs);
    }

    public bool IsOcrAvailable => _recognizer.IsAvailable;

    public int TotalCount
    {
        get { lock (_gate) return _entries.Count; }
    }

    public int UniqueCount
    {
        get { lock (_gate) return _uniqueNames.Count; }
    }

    public string LastRecognizedName
    {
        get { lock (_gate) return _lastRecognizedName; }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _entries.Clear();
            _lastCounted.Clear();
            _countedThisAppearance.Clear();
            _uniqueNames.Clear();
            _lastSeen = null;
            _lastRead = null;
            _absenceObserved = false;
            _appearance++;
            _candidate = null;
            _lastRecognizedName = "";
        }
    }

    /// <summary>
    /// Dispatches background OCR when a settled collectible popup is present. Never blocks the caller's frame loop.
    /// </summary>
    public void ObserveNonBlocking(
        Mat frame,
        CollectiblePopupResult popup,
        long nowMs,
        CancellationToken ct,
        Action<CollectibleEntry>? onCollected = null)
    {
        if (ct.IsCancellationRequested || frame is null || frame.Empty())
            return;

        long appearance;
        Mat crop;
        lock (_gate)
        {
            if (!popup.HasPopup)
            {
                _absenceObserved = true;
                return;
            }

            if (_lastSeen is null || (_absenceObserved && nowMs - _lastSeen > PopupGapMs))
            {
                _appearance++;
                _lastRead = null;
                _candidate = null;
                _countedThisAppearance.Clear();
            }
            _lastSeen = nowMs;
            _absenceObserved = false;

            int left = CollectiblePopupDetector.PopupRoi.ToPixelRect(frame.Width, frame.Height).X;
            if (_recognizing || (_lastRead is long lastRead && nowMs - lastRead < RecognitionIntervalMs) ||
                popup.TextRect.Width <= 0 || popup.TextRect.Height <= 0 || popup.TextRect.X <= left)
                return;

            using var textView = new Mat(frame, popup.TextRect);
            crop = textView.Clone();
            _lastRead = nowMs;
            _recognizing = true;
            appearance = _appearance;
        }

        _ = Task.Run(async () =>
        {
            using (crop)
            {
                try
                {
                    string? raw = await _recognizer.RecognizeAsync(crop, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                        return;

                    string name = string.Concat((raw ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));
                    CollectibleEntry? confirmed = null;
                    lock (_gate)
                    {
                        if (appearance != _appearance)
                            return;
                        if (!name.Any(char.IsLetter) || _candidate != name)
                        {
                            _candidate = name;
                            return;
                        }
                        if (!_countedThisAppearance.Add(name) ||
                            (_lastCounted.TryGetValue(name, out long last) && nowMs - last < _cooldownMs))
                            return;

                        confirmed = new CollectibleEntry(name, nowMs);
                        _lastCounted[name] = nowMs;
                        _entries.Add(confirmed);
                        _uniqueNames.Add(name);
                        _lastRecognizedName = name;
                    }

                    if (confirmed is not null)
                        onCollected?.Invoke(confirmed);
                }
                catch
                {
                    // ignore cancelled or transient OCR failure
                }
                finally
                {
                    lock (_gate)
                        _recognizing = false;
                }
            }
        }, CancellationToken.None);
    }
}
