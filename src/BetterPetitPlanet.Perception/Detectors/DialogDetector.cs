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

    public Func<Signal<DialogObservation>>? Prepare(DetectorFrame frame, SceneObservation scene)
    {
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

    private Signal<DialogObservation> Detect(CaptureFrame marker, CaptureFrame text, PixelSize clientSize,
        GrayTemplate template, PerceptionProfile profile)
    {
        var headers = languages.ForLocale(profile.Locale).PostCatchHeaders;
        if (headers.Count == 0)
            return Signal<DialogObservation>.Unavailable;

        using var grayMarker = Convert(marker, ColorConversionCodes.BGRA2GRAY);
        if (Match(grayMarker, template) < profile.Thresholds.Number("dialog.advanceMatch", 0.85))
            return Signal<DialogObservation>.Available(default);

        var lines = FindTextLines(text, profile.Thresholds);
        if (lines.Count is < 2 or > 4)
            return Signal<DialogObservation>.Available(default);

        string? header = ocr.Recognize(text, profile.Locale, profile.DeviceId, lines[0]);
        if (header is null)
            return Signal<DialogObservation>.Unavailable;
        string normalized = OCRLanguageData.NormalizeText(header);
        if (!headers.Contains(normalized))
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
        return Signal<DialogObservation>.Available(new(DialogKind.PostCatchAnnouncement, id == 0 ? 1 : id,
            ToClientPoint(bounds.X + bounds.Width / 2.0, bounds.Y + bounds.Height / 2.0, clientSize)));
    }

    private static List<PixelRect> FindTextLines(CaptureFrame text, VisionThresholds thresholds)
    {
        using var gray = Convert(text, ColorConversionCodes.BGRA2GRAY);
        using var ink = new Mat();
        using var horizontal = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Threshold(gray, ink, thresholds.Number("dialog.inkValue", 190, 0, 255), 255, ThresholdTypes.BinaryInv);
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
