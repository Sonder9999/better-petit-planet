using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.AutoFishing;
using OpenCvSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace BetterPetitPlanet.GameTask.Common;

public readonly record struct CollectiblePopupSlotResult(
    int SlotIndex,
    bool HasPopup,
    double DarkRatio,
    int BrightTextPixels1080p,
    Rect TextRect);

public readonly record struct CollectiblePopupResult(
    bool HasPopup,
    double DarkRatio,
    int BrightTextPixels1080p,
    Rect TextRect,
    IReadOnlyList<CollectiblePopupSlotResult>? Slots = null);

/// <summary>
/// Left-side collectible acquisition popup detector supporting stacked multi-row toasts (ported from lab SDD #07).
/// </summary>
public static class CollectiblePopupDetector
{
    public static readonly FishingNormalizedRect[] SlotRois =
    [
        new(0.015, 0.535, 0.190, 0.605),
        new(0.015, 0.605, 0.190, 0.675),
    ];

    /// <summary>Union ROI covering all stacked collectible popup rows.</summary>
    public static readonly FishingNormalizedRect PopupRoi = new(0.015, 0.535, 0.190, 0.675);
    private static readonly Size AnalysisSize = new(336, 75);
    private const int TextBandTop = 24;

    public static CollectiblePopupResult Detect(Mat frame)
    {
        if (frame is null || frame.Empty())
            return default;

        var slots = new List<CollectiblePopupSlotResult>(SlotRois.Length);
        double maxDarkRatio = 0.0;
        int totalInk = 0;
        Rect primaryRect = default;

        for (int i = 0; i < SlotRois.Length; i++)
        {
            var slot = DetectSlot(frame, i, SlotRois[i]);
            slots.Add(slot);
            if (slot.DarkRatio > maxDarkRatio)
                maxDarkRatio = slot.DarkRatio;
            if (slot.HasPopup)
            {
                totalInk += slot.BrightTextPixels1080p;
                if (primaryRect.Width <= 0)
                    primaryRect = slot.TextRect;
            }
        }

        return new CollectiblePopupResult(
            primaryRect.Width > 0,
            Math.Round(maxDarkRatio, 3),
            totalInk,
            primaryRect,
            slots);
    }

    private static CollectiblePopupSlotResult DetectSlot(Mat frame, int slotIndex, FishingNormalizedRect slotRoi)
    {
        var roiPx = slotRoi.ToPixelRect(frame.Width, frame.Height);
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
            return new CollectiblePopupSlotResult(slotIndex, false, Math.Round(darkRatio, 3), bestInk, default);

        var textRoi = new FishingNormalizedRect(
            Math.Clamp((textBox.X - 3) / (double)AnalysisSize.Width, 0.0, 1.0),
            Math.Clamp((TextBandTop + textBox.Y - 3) / (double)AnalysisSize.Height, 0.0, 1.0),
            Math.Clamp((textBox.Right + 3) / (double)AnalysisSize.Width, 0.0, 1.0),
            Math.Clamp((TextBandTop + textBox.Bottom + 3) / (double)AnalysisSize.Height, 0.0, 1.0));
        var crop = textRoi.ToPixelRect(roi.Width, roi.Height);
        return new CollectiblePopupSlotResult(
            slotIndex,
            true,
            Math.Round(darkRatio, 3),
            bestInk,
            new Rect(roi.X + crop.X, roi.Y + crop.Y, crop.Width, crop.Height));
    }
}

public interface ICollectibleTextRecognizer
{
    bool IsAvailable { get; }
    Task<string?> RecognizeAsync(Mat textImage, CancellationToken cancellationToken = default);
}

/// <summary>
/// Windows.Media.Ocr recognizer tuned for small 1080p collectible popup labels (ported from lab SDD #07).
/// </summary>
public sealed class WindowsOcrTextRecognizer : ICollectibleTextRecognizer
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
        text.Any(char.IsLetter) && text.All(c =>
            char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) ||
            c is '·' or '•' or '.' or '。' or '-' or '—' or '（' or '）' or '(' or ')');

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

public sealed class CollectibleOcrCorrectionMap
{
    public static readonly CollectibleOcrCorrectionMap Empty = new(
        new Dictionary<char, char>(),
        new Dictionary<string, string>(StringComparer.Ordinal));

    public IReadOnlyDictionary<char, char> CharReplacements { get; }
    public IReadOnlyDictionary<string, string> ExactReplacements { get; }

    public CollectibleOcrCorrectionMap(
        IReadOnlyDictionary<char, char> charReplacements,
        IReadOnlyDictionary<string, string> exactReplacements)
    {
        CharReplacements = charReplacements;
        ExactReplacements = exactReplacements;
    }

    public string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        Span<char> buffer = raw.Length <= 128 ? stackalloc char[raw.Length] : new char[raw.Length];
        int length = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (char.IsWhiteSpace(ch))
                continue;
            if (CharReplacements.TryGetValue(ch, out char mapped))
                ch = mapped;
            buffer[length++] = ch;
        }

        if (length == 0)
            return string.Empty;

        string normalized = new string(buffer[..length]);
        return ExactReplacements.TryGetValue(normalized, out string? exact) ? exact : normalized;
    }

    public static CollectibleOcrCorrectionMap LoadFromFiles(params string?[] filePaths)
    {
        var chars = new Dictionary<char, char>();
        var exacts = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (string? path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                continue;

            try
            {
                using var stream = File.OpenRead(path);
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;

                if (root.TryGetProperty("charReplacements", out var charElem) && charElem.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in charElem.EnumerateObject())
                    {
                        string? val = prop.Value.GetString();
                        if (prop.Name.Length == 1 && val is { Length: 1 })
                            chars[prop.Name[0]] = val[0];
                    }
                }

                if (root.TryGetProperty("exactReplacements", out var exactElem) && exactElem.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in exactElem.EnumerateObject())
                    {
                        string? val = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(prop.Name) && !string.IsNullOrWhiteSpace(val))
                            exacts[prop.Name.Trim()] = val.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Failed to load collectible OCR corrections from {0}: {1}", path, ex.Message);
            }
        }

        return chars.Count == 0 && exacts.Count == 0
            ? Empty
            : new CollectibleOcrCorrectionMap(chars, exacts);
    }
}

/// <summary>
/// Loads collectible OCR typo mappings from Assets/Common/collectible_ocr_corrections.json
/// with optional user override at config/collectible_ocr_corrections.json and mtime hot-reload.
/// </summary>
public static class CollectibleOcrNormalizer
{
    public const string FileName = "collectible_ocr_corrections.json";
    private static readonly object CacheGate = new();
    private static CollectibleOcrCorrectionMap _cachedMap = CollectibleOcrCorrectionMap.Empty;
    private static string? _cachedAssetPath;
    private static string? _cachedUserPath;
    private static DateTime _cachedAssetMtimeUtc;
    private static DateTime _cachedUserMtimeUtc;
    private static bool _initialized;

    public static CollectibleOcrCorrectionMap GetCurrentMap()
    {
        string? assetDir = AppPathResolver.FindDirectory(Path.Combine("Assets", "Common"), includeProjectSubdir: true);
        string? assetPath = assetDir is not null ? Path.Combine(assetDir, FileName) : null;
        string? configDir = AppPathResolver.FindDirectory("config");
        string? userPath = configDir is not null ? Path.Combine(configDir, FileName) : null;

        DateTime assetMtime = assetPath is not null && File.Exists(assetPath)
            ? File.GetLastWriteTimeUtc(assetPath)
            : DateTime.MinValue;
        DateTime userMtime = userPath is not null && File.Exists(userPath)
            ? File.GetLastWriteTimeUtc(userPath)
            : DateTime.MinValue;

        lock (CacheGate)
        {
            if (!_initialized ||
                !string.Equals(_cachedAssetPath, assetPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_cachedUserPath, userPath, StringComparison.OrdinalIgnoreCase) ||
                _cachedAssetMtimeUtc != assetMtime ||
                _cachedUserMtimeUtc != userMtime)
            {
                _cachedMap = CollectibleOcrCorrectionMap.LoadFromFiles(assetPath, userPath);
                _cachedAssetPath = assetPath;
                _cachedUserPath = userPath;
                _cachedAssetMtimeUtc = assetMtime;
                _cachedUserMtimeUtc = userMtime;
                _initialized = true;
            }

            return _cachedMap;
        }
    }

    public static string Normalize(string? raw) => GetCurrentMap().Normalize(raw);
}

/// <summary>
/// Non-blocking asynchronous collectible OCR tracker with double-read confirmation,
/// per-instance counting lock, and Slot 1 -> Slot 0 shift-up promotion handover.
/// </summary>
public sealed class CollectibleTracker
{
    private sealed class SlotState
    {
        public bool IsCounted;
        public string? CountedName;
        public long? LastSeen;
        public long? LastRead;
        public bool AbsenceObserved;
        public long Appearance;
        public bool Recognizing;
        public string? Candidate;
        public int? LastTextX;
        public int? LastTextY;

        public void Reset()
        {
            IsCounted = false;
            CountedName = null;
            LastSeen = null;
            LastRead = null;
            AbsenceObserved = false;
            Appearance++;
            Candidate = null;
            LastTextX = null;
            LastTextY = null;
        }
    }

    private const int RecognitionIntervalMs = 150;
    private const int PopupGapMs = 150;
    private const int MaxSettledDeltaX = 6;
    private const int MaxSettledDeltaY = 4;
    private readonly ICollectibleTextRecognizer _recognizer;
    private readonly CollectibleOcrCorrectionMap? _customCorrections;
    private readonly object _gate = new();
    private readonly List<CollectibleEntry> _entries = [];
    private readonly HashSet<string> _uniqueNames = new(StringComparer.Ordinal);
    private readonly Dictionary<int, SlotState> _slotStates = new();
    private readonly List<Task> _inFlightTasks = [];
    private bool _hadBothSlotsVisible;
    private string _lastRecognizedName = "";

    public CollectibleTracker(
        ICollectibleTextRecognizer? recognizer = null,
        int cooldownMs = 900,
        CollectibleOcrCorrectionMap? correctionMap = null)
    {
        _recognizer = recognizer ?? new WindowsOcrTextRecognizer();
        _customCorrections = correctionMap;
        _ = cooldownMs; // Retained for signature compatibility; dedup is now handled per popup instance + shift handover.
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

    public IReadOnlyList<CollectibleEntry> Entries
    {
        get { lock (_gate) return _entries.ToArray(); }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _entries.Clear();
            _uniqueNames.Clear();
            foreach (var state in _slotStates.Values)
                state.Reset();
            _hadBothSlotsVisible = false;
            _lastRecognizedName = "";
        }
    }

    public Task WaitForPendingRecognitionsAsync()
    {
        Task[] snapshot;
        lock (_gate)
            snapshot = _inFlightTasks.ToArray();
        return snapshot.Length == 0 ? Task.CompletedTask : Task.WhenAll(snapshot);
    }

    /// <summary>
    /// Dispatches background OCR for every settled collectible popup row. Never blocks the caller's frame loop.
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

        if (popup.Slots is { Count: > 0 } slots)
        {
            HandleSlotPromotion(slots, nowMs);
            for (int i = 0; i < slots.Count; i++)
                ObserveSlotNonBlocking(frame, slots[i], nowMs, ct, onCollected);
            return;
        }

        ObserveSlotNonBlocking(
            frame,
            new CollectiblePopupSlotResult(0, popup.HasPopup, popup.DarkRatio, popup.BrightTextPixels1080p, popup.TextRect),
            nowMs,
            ct,
            onCollected);
    }

    private void HandleSlotPromotion(IReadOnlyList<CollectiblePopupSlotResult> slots, long nowMs)
    {
        bool has0 = false;
        bool has1 = false;
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i].SlotIndex == 0)
                has0 = slots[i].HasPopup;
            else if (slots[i].SlotIndex == 1)
                has1 = slots[i].HasPopup;
        }

        lock (_gate)
        {
            if (!has0 && !has1)
            {
                // Both rows cleared together (e.g. long-press F batch exit): next row-0 toast is a new item.
                _hadBothSlotsVisible = false;
                return;
            }

            if (has0 && has1)
            {
                _hadBothSlotsVisible = true;
                return;
            }

            if (_hadBothSlotsVisible && has0 && !has1)
            {
                // Row 0 expired while row 1 was still active: row 1 promoted upward into row 0.
                var slot0 = GetOrCreateSlotStateLocked(0);
                var slot1 = GetOrCreateSlotStateLocked(1);

                slot0.IsCounted = slot1.IsCounted;
                slot0.CountedName = slot1.CountedName;
                slot0.Candidate = slot1.Candidate;
                slot0.LastRead = null;
                slot0.LastTextX = null;
                slot0.LastTextY = null;
                slot0.AbsenceObserved = false;
                slot0.LastSeen = nowMs;
                slot0.Appearance++;

                slot1.Reset();
                _hadBothSlotsVisible = false;
            }
        }
    }

    private SlotState GetOrCreateSlotStateLocked(int slotIndex)
    {
        if (!_slotStates.TryGetValue(slotIndex, out var state))
        {
            state = new SlotState();
            _slotStates[slotIndex] = state;
        }
        return state;
    }

    private void ObserveSlotNonBlocking(
        Mat frame,
        CollectiblePopupSlotResult slot,
        long nowMs,
        CancellationToken ct,
        Action<CollectibleEntry>? onCollected)
    {
        long appearance;
        Mat crop;
        SlotState state;

        lock (_gate)
        {
            state = GetOrCreateSlotStateLocked(slot.SlotIndex);

            if (!slot.HasPopup)
            {
                state.AbsenceObserved = true;
                state.LastTextX = null;
                state.LastTextY = null;
                return;
            }

            if (state.LastSeen is null || (state.AbsenceObserved && nowMs - state.LastSeen > PopupGapMs))
            {
                state.Appearance++;
                state.IsCounted = false;
                state.CountedName = null;
                state.LastRead = null;
                state.Candidate = null;
                state.LastTextX = null;
                state.LastTextY = null;
            }
            state.LastSeen = nowMs;
            state.AbsenceObserved = false;

            bool isMoving =
                (state.LastTextX is int prevX && Math.Abs(slot.TextRect.X - prevX) > MaxSettledDeltaX) ||
                (state.LastTextY is int prevY && Math.Abs(slot.TextRect.Y - prevY) > MaxSettledDeltaY);
            state.LastTextX = slot.TextRect.X;
            state.LastTextY = slot.TextRect.Y;

            var slotRoi = slot.SlotIndex >= 0 && slot.SlotIndex < CollectiblePopupDetector.SlotRois.Length
                ? CollectiblePopupDetector.SlotRois[slot.SlotIndex]
                : CollectiblePopupDetector.PopupRoi;
            int left = slotRoi.ToPixelRect(frame.Width, frame.Height).X;
            if (state.IsCounted || isMoving || state.Recognizing ||
                (state.LastRead is long lastRead && nowMs - lastRead < RecognitionIntervalMs) ||
                slot.TextRect.Width <= 0 || slot.TextRect.Height <= 0 || slot.TextRect.X <= left)
                return;

            using var textView = new Mat(frame, slot.TextRect);
            crop = textView.Clone();
            state.LastRead = nowMs;
            state.Recognizing = true;
            appearance = state.Appearance;
        }

        Task? task = null;
        task = Task.Run(async () =>
        {
            using (crop)
            {
                try
                {
                    string? raw = await _recognizer.RecognizeAsync(crop, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                        return;

                    string name = _customCorrections is not null
                        ? _customCorrections.Normalize(raw)
                        : CollectibleOcrNormalizer.Normalize(raw);
                    CollectibleEntry? confirmed = null;
                    lock (_gate)
                    {
                        if (appearance != state.Appearance || state.IsCounted)
                            return;
                        if (!name.Any(char.IsLetter) || state.Candidate != name)
                        {
                            state.Candidate = name;
                            return;
                        }

                        state.IsCounted = true;
                        state.CountedName = name;
                        confirmed = new CollectibleEntry(name, nowMs);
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
                    {
                        state.Recognizing = false;
                        if (task is not null)
                            _inFlightTasks.Remove(task);
                    }
                }
            }
        }, CancellationToken.None);

        lock (_gate)
            _inFlightTasks.Add(task);
    }
}
