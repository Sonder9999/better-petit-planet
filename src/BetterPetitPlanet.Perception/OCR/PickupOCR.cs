using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;
using static BetterPetitPlanet.Perception.VisionPixels;

namespace BetterPetitPlanet.Perception;

public sealed class PickupOCR(AppPathResolver paths, VisionOverrides overrides, IOCREngine recognizer, DirectMLDetEngine detector)
{
    private static readonly AnchoredRect Prompt = At1080p(1238, 610, 1555, 713, AnchorMode.Center16x9);
    private static readonly PixelSize PromptSize = new(317, 103);
    private static readonly AnchoredRect NameSearch = new(.20, .25, .55, .50, AnchorMode.Center16x9);
    private static readonly AnchoredRect NameAnchor = At1080p(960, 594, 961, 595, AnchorMode.Center16x9);
    private static readonly ushort DefaultInteract = new GameKeyBindings().Interact;
    private readonly PickupLanguageRules _rules = new(paths);
    private readonly Lazy<GrayTemplate?> _defaultGlyph = new(() =>
        new VisionTemplateCatalog(paths).LoadTemplate("common", "pickup/InteractDefault"));

    public VisionThresholds Thresholds => overrides.Current;

    public static CaptureFrame? ReadPromptRegion(CaptureFrameRef frame)
    {
        var bounds = CoordinateMapper.ToClientPixels(Prompt, frame.Info.ClientScreenRect.Size);
        return bounds.IsEmpty ? null : frame.CaptureROI(bounds, PromptSize);
    }

    public CaptureFrame? ReadVisiblePrompt(CaptureFrameRef frame, GameKeyBindings keys)
    {
        if (keys.Interact == 0 || ReadPromptRegion(frame) is not { } image)
            return null;

        var thresholds = overrides.Current;
        using var gray = Convert(image, ColorConversionCodes.BGRA2GRAY);
        if (keys.Interact == DefaultInteract && _defaultGlyph.Value is { } template)
        {
            using var glyphArea = new Mat(gray, new Rect(0, 0, (int)(gray.Width * .45), gray.Height));
            double score = Match(glyphArea, template);
            if (score >= thresholds.Number("pickup.glyphMatch", .60) ||
                (score >= thresholds.Number("pickup.glyphBorderline", .50) && WhitePixels(glyphArea, thresholds) >= 30))
                return image;
            return null;
        }

        using var text = new Mat(gray, new Rect(gray.Width / 10, 0, gray.Width * 8 / 10, gray.Height));
        Cv2.MeanStdDev(text, out _, out Scalar deviation);
        return deviation.Val0 >= thresholds.Number("pickup.textContrast", 20, 0, 255) &&
            WhitePixels(text, thresholds) >= thresholds.Number("pickup.textWhitePixels", 40, 0, 1_000) ? image : null;
    }

    public (IReadOnlyList<string> Whitelist, IReadOnlyList<string> Blacklist) GetDefaultKeywords(string locale)
    {
        var rules = _rules.ForLocale(locale);
        return (rules.Whitelist, rules.Blacklist);
    }

    public bool IsAllowedPrompt(CaptureFrame image, string locale, int deviceId,
        IReadOnlyList<string>? customWhitelist = null, IReadOnlyList<string>? customBlacklist = null)
    {
        var rules = _rules.ForLocale(locale);
        bool hasAnyWhitelist = customWhitelist is null
            ? !rules.Whitelist.IsDefaultOrEmpty
            : customWhitelist.Any(word => !string.IsNullOrWhiteSpace(word));
        if (!hasAnyWhitelist)
            return false;

        string? text = recognizer.Recognize(image, locale, deviceId, TextBounds(image));
        if (string.IsNullOrWhiteSpace(text))
            text = recognizer.Recognize(image, locale, deviceId);
        return rules.AllowsPickup(text, customWhitelist, customBlacklist);
    }

    public static bool IsIdenticalPrompt(CaptureFrame source, CaptureFrame current) =>
        source.Generation == current.Generation && source.SourceROI == current.SourceROI &&
        source.Width == current.Width && source.Height == current.Height &&
        source.BGRAPixels.SequenceEqual(current.BGRAPixels);

    public CaptureFrame? ReadNameRegion(CaptureFrameRef frame)
    {
        var bounds = CoordinateMapper.ToClientPixels(NameSearch, frame.Info.ClientScreenRect.Size);
        if (bounds.IsEmpty)
            return null;
        double scale = Math.Min(1, 640.0 / bounds.Width);
        return frame.CaptureROI(bounds, new PixelSize((int)Math.Round(bounds.Width * scale),
            Math.Max(1, (int)Math.Round(bounds.Height * scale))));
    }

    public async Task<string?> RecognizeNameAsync(CaptureFrame image, string locale, int deviceId, CancellationToken stop)
    {
        var detection = await detector.DetectLatestAsync(image, locale, deviceId, stop).ConfigureAwait(false);
        if (detection.Status != SignalStatus.Valid || detection.Frame != image.Info)
            return null;

        var bounds = FindNameBounds(image, detection.ClientBounds);
        stop.ThrowIfCancellationRequested();
        return bounds is { } crop ? _rules.ForLocale(locale).ItemName(recognizer.Recognize(image, locale, deviceId, crop)) : null;
    }

    internal static PixelRect? FindNameBounds(CaptureFrame image, IEnumerable<PixelRect> candidates)
    {
        var client = image.ClientScreenRect.Size;
        var excluded = CoordinateMapper.ToClientPixels(Prompt, client);
        var anchor = CoordinateMapper.ToClientPixels(NameAnchor, client).Location;
        double bestDistance = double.PositiveInfinity;
        PixelRect? closest = null;
        foreach (var candidate in candidates)
        {
            var box = PixelRect.Intersect(candidate, image.SourceROI);
            if (box.Width <= 0 || box.Height <= 0)
                continue;
            int centerX = box.X + box.Width / 2;
            int centerY = box.Y + box.Height / 2;
            if (excluded.Contains(centerX, centerY))
                continue;
            double dx = centerX - anchor.X;
            double dy = centerY - anchor.Y;
            double distance = dx * dx + dy * dy;
            if (distance < bestDistance)
            {
                closest = box;
                bestDistance = distance;
            }
        }
        if (closest is not { } name)
            return null;

        var source = image.SourceROI;
        double scaleX = image.Width / (double)source.Width;
        double scaleY = image.Height / (double)source.Height;
        return PixelRect.FromLTRB((int)Math.Floor((name.Left - source.Left) * scaleX),
            (int)Math.Floor((name.Top - source.Top) * scaleY), (int)Math.Ceiling((name.Right - source.Left) * scaleX),
            (int)Math.Ceiling((name.Bottom - source.Top) * scaleY));
    }

    private static PixelRect TextBounds(CaptureFrame image) =>
        new(image.Width / 10, 0, image.Width - image.Width / 10, image.Height);

    private static int WhitePixels(Mat gray, VisionThresholds thresholds)
    {
        using var white = new Mat();
        Cv2.Threshold(gray, white, thresholds.Number("pickup.whiteValue", 180, 0, 255), 255, ThresholdTypes.Binary);
        return Cv2.CountNonZero(white);
    }
}
