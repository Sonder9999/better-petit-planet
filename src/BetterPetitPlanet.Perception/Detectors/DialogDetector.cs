using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;
using static BetterPetitPlanet.Perception.VisionPixels;

namespace BetterPetitPlanet.Perception;

internal sealed class DialogDetector(OCRLanguageData languages, IOCREngine ocr)
{
    private static readonly AnchoredRect Marker = At1080p(928, 1034, 992, 1080, AnchorMode.Center16x9);
    private static readonly AnchoredRect Text = At1080p(630, 810, 1290, 1014, AnchorMode.Center16x9);
    private sealed record RecognizedPage(PerceptionProfile Profile, OCRLanguageData.Language Language,
        CaptureFrame Text, DialogObservation Page);
    private RecognizedPage? _lastPage;

    public Func<Signal<DialogObservation>>? Prepare(DetectorFrame frame, SceneObservation scene)
    {
        if (scene.State == SceneState.BlockingNotice)
        {
            var panel = frame.Read(scene.NoticeBounds);
            var settings = frame.Profile;
            return panel is null ? null : () => ReadNotice(panel, settings);
        }
        if (scene.State != SceneState.DialogueOrNewSpecies || scene.HasTopHUD)
            return static () => Signal<DialogObservation>.Available(default);

        var profile = frame.Profile;
        var template = profile.Templates?.Get("dialog/Advance");
        if (template is null)
            return null;
        var marker = frame.Read(Marker, new PixelSize(64, 46));
        var text = frame.Read(Text, new PixelSize(660, 204));
        var clientSize = frame.ClientSize;
        return marker is not null && text is not null ? () => Detect(marker, text, clientSize, template, profile) : null;
    }

    // Diagnostic only. No page id or advance target, even for a recognized notice.
    private Signal<DialogObservation> ReadNotice(CaptureFrame panel, PerceptionProfile profile)
    {
        using var gray = Convert(panel, ColorConversionCodes.BGRA2GRAY);
        bool dark = Cv2.Mean(gray).Val0 < 128;
        var language = languages.ForLocale(profile.Locale);
        var kind = DialogKind.Unknown;
        foreach (var bounds in FindTextLines(panel, profile.Thresholds, dark).Take(4))
        {
            string? line = ocr.Recognize(panel, profile.Locale, profile.DeviceId, bounds);
            if (line is null) break;
            string text = OCRLanguageData.NormalizeText(line).ToLowerInvariant();
            if (!language.ReconnectKeywords.IsDefaultOrEmpty &&
                language.ReconnectKeywords.Any(kw => text.Contains(kw, StringComparison.Ordinal)))
                kind = DialogKind.Reconnect;
            else if (!language.DailyRefreshKeywords.IsDefaultOrEmpty &&
                language.DailyRefreshKeywords.Any(kw => text.Contains(kw, StringComparison.Ordinal)))
                kind = DialogKind.DailyRefresh;
            if (kind != DialogKind.Unknown) break;
        }
        return Signal<DialogObservation>.Available(new(kind, 0, default));
    }

    private Signal<DialogObservation> Detect(CaptureFrame marker, CaptureFrame text, PixelSize clientSize,
        GrayTemplate template, PerceptionProfile profile)
    {
        var language = languages.ForLocale(profile.Locale);
        var headers = language.PostCatchHeaders;
        if (headers.Count == 0)
            return Signal<DialogObservation>.Unavailable;

        using var grayMarker = Convert(marker, ColorConversionCodes.BGRA2GRAY);
        if (Match(grayMarker, template) < profile.Thresholds.Number("dialog.advanceMatch", 0.81))
            return Signal<DialogObservation>.Available(default);

        // CPU OCR may outlive the source frame. Recheck the marker on every frame and
        // reuse only a positive reading of the exact same panel pixels and profile.
        if (_lastPage is { } last && last.Profile == profile && ReferenceEquals(last.Language, language) &&
            last.Text.Info.Generation == text.Info.Generation && last.Text.SourceROI == text.SourceROI &&
            last.Text.Info.ClientScreenRect == text.Info.ClientScreenRect && last.Text.BGRAPixels.SequenceEqual(text.BGRAPixels))
            return Signal<DialogObservation>.Available(last.Page);

        var lines = FindTextLines(text, profile.Thresholds);
        if (lines.Count is < 2 or > 4)
            return Signal<DialogObservation>.Available(default);

        string? header = ocr.Recognize(text, profile.Locale, profile.DeviceId, lines[0]);
        if (header is null)
            return Signal<DialogObservation>.Unavailable;
        string normalized = OCRLanguageData.NormalizeText(header);
        bool announcement = headers.Contains(normalized);
        // Follow-up flavour text has no announcement header. It cannot authorize a
        // click on its own. Only report centred text with the same advance marker.
        if (!announcement && (normalized.Length == 0 || lines.Count != 2 ||
            lines.Any(line => Math.Abs(line.Left + line.Right - text.Width) > text.Width * 0.10)))
            return Signal<DialogObservation>.Available(default);

        var page = new StringBuilder(normalized);
        for (int index = 1; index < lines.Count; index++)
        {
            string? line = ocr.Recognize(text, profile.Locale, profile.DeviceId, lines[index]);
            if (line is null)
                return Signal<DialogObservation>.Unavailable;
            string body = OCRLanguageData.NormalizeText(line);
            if (body.Length == 0)
                return Signal<DialogObservation>.Available(default);
            page.Append('\n').Append(body);
        }

        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(page.ToString())));
        var bounds = text.SourceROI;
        var kind = announcement ? DialogKind.PostCatchAnnouncement : DialogKind.ContinuationCandidate;
        var result = new DialogObservation(kind, id == 0 ? 1 : id,
            ToClientPoint(bounds.X + bounds.Width / 2.0, bounds.Y + bounds.Height / 2.0, clientSize));
        _lastPage = new(profile, language, text, result);
        return Signal<DialogObservation>.Available(result);
    }

    private static List<PixelRect> FindTextLines(CaptureFrame text, VisionThresholds thresholds, bool dark = false)
    {
        using var gray = Convert(text, ColorConversionCodes.BGRA2GRAY);
        using var ink = new Mat();
        using var horizontal = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Threshold(gray, ink, dark ? 140 : thresholds.Number("dialog.inkValue", 190, 0, 255), 255,
            dark ? ThresholdTypes.Binary : ThresholdTypes.BinaryInv);
        Cv2.MorphologyEx(ink, ink, MorphTypes.Close, horizontal);
        var lines = new List<PixelRect>();
        int start = -1;
        for (int y = 0; y <= ink.Height; y++)
        {
            if (y < ink.Height)
            {
                using var row = ink.Row(y);
                if (Cv2.CountNonZero(row) >= 8)
                {
                    if (start < 0)
                        start = y;
                    continue;
                }
            }
            if (start >= 0 && y - start is >= 10 and <= 54)
            {
                using var band = new Mat(ink, new Rect(0, start, ink.Width, y - start));
                var bounds = Cv2.BoundingRect(band);
                if (bounds.Width is >= 28 && bounds.Width < text.Width - 20)
                {
                    var crop = new PixelRect(bounds.X - 5, start - 4, bounds.Width + 10, y - start + 8);
                    lines.Add(PixelRect.Intersect(crop, new PixelRect(0, 0, text.Width, text.Height)));
                }
            }
            start = -1;
        }
        return lines;
    }
}
