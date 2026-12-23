using System.Collections.Immutable;
using System.Text.Json;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Primitives;

public enum RescueText { Unknown, Nearby, Entrance, Cooling, Arriving, Success }

public sealed record RescueDialogObservation(
    RescueText Text,
    bool HasConfirmOption,
    bool HasCancelOption,
    bool OptionConflict,
    double Confidence,
    string? BodyText = null,
    string? ConfirmOptionText = null,
    string? CancelOptionText = null);

public sealed record RescueDialogRules(
    ImmutableArray<string> Arriving,
    ImmutableArray<string> Success,
    ImmutableArray<string> ConfirmNearby,
    ImmutableArray<string> ConfirmEntrance,
    ImmutableArray<string> Cancel,
    ImmutableArray<string> BodyNearby,
    ImmutableArray<string> BodyNearbySecondary,
    ImmutableArray<string> BodyEntranceAll,
    ImmutableArray<string> BodyCoolingAll)
{
    internal static RescueDialogRules DefaultZh { get; } = new(
        Arriving: ["正在赶来救援"],
        Success: ["成功抵达安全地点"],
        ConfirmNearby: ["呼叫救援"],
        ConfirmEntrance: ["返回入口"],
        Cancel: ["取消"],
        BodyNearby: ["被困住了"],
        BodyNearbySecondary: ["呼叫络米星联的救援吗", "络米星联的救援吗", "救援吗"],
        BodyEntranceAll: ["无法直接呼叫救援", "返回此处入口"],
        BodyCoolingAll: ["救援响应中", "请稍后"]);
}

public sealed class RescueDialogReader(AppPathResolver paths, IOCREngine ocr, IConfigService config)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // All regions use client fractions. Templates were captured at 2560 x 1440.
    private const int TemplateWidth = 2560;
    private const int TemplateHeight = 1440;
    internal const double PhoneThreshold = 0.84;
    internal const double ResampledPhoneThreshold = 0.78;
    internal const double UnstuckIconThreshold = 0.82;
    internal const double ResampledUnstuckIconThreshold = 0.76;

    private static readonly NormalizedRect PhoneSearch = new(.050, .760, .400, .180);
    // Cover the full scrollable phone app grid above the footer so layout/scroll shifts never clip the icon.
    private static readonly NormalizedRect IconFallbackSearch = new(.060, .160, .380, .675);
    private static readonly NormalizedRect Body = new(.330, .815, .340, .046);
    private static readonly NormalizedRect Confirm = new(.691, .508, .061, .031);
    private static readonly NormalizedRect Cancel = new(.692, .586, .030, .031);

    internal static readonly ClientPoint DefaultPhoneScrollPoint = new(.260, .570);
    internal static readonly ClientPoint DefaultPhoneParkPoint = new(.450, .570);
    internal static readonly ClientPoint AdvancePoint = new(.500, .836);
    internal static readonly ClientPoint ConfirmPoint = new(.722, .523);
    internal static readonly ClientPoint CancelPoint = new(.707, .603);

    private readonly AppDataCache<RescueDialogRules> _ruleCache = new();
    private readonly Lazy<byte[]> _phone = new(() => File.ReadAllBytes(paths.AssetPath("Templates/common/Rescue/phone_footer.png")));
    private readonly Lazy<byte[]> _icon = new(() => File.ReadAllBytes(paths.AssetPath("Templates/common/Rescue/unstuck_icon.png")));

    internal bool Prepare()
    {
        var settings = config.Config;
        return ocr.Prepare(settings.GetActiveClientProfile().ClientLocale ?? "common", settings.General.DirectMLDeviceId);
    }

    internal bool PhoneVisible(CaptureFrameRef frame) => TryFindPhoneBar(frame, out _, out _);

    internal bool TryFindPhoneBar(CaptureFrameRef frame, out NormalizedRect barRect, out double score)
    {
        double threshold = IsReferenceResolution(frame.Info.ClientScreenRect.Size)
            ? PhoneThreshold
            : ResampledPhoneThreshold;
        return Match(frame, PhoneSearch, _phone.Value, threshold, out _, out barRect, out score);
    }

    internal ClientPoint GetPhoneScrollPoint(NormalizedRect? phoneBar)
    {
        if (phoneBar is { Width: > 0.05, Height: > 0.01 } bar)
        {
            double cx = Math.Clamp(bar.X + bar.Width * 0.5, 0.05, 0.95);
            double cy = Math.Clamp(bar.Y - bar.Height * 4.2, 0.35, 0.72);
            return new(cx, cy);
        }
        return DefaultPhoneScrollPoint;
    }

    internal ClientPoint GetPhoneParkPoint(NormalizedRect? phoneBar)
    {
        if (phoneBar is { Width: > 0.05, Height: > 0.01 } bar)
        {
            double px = Math.Clamp(bar.X + bar.Width + bar.Width * 0.35, 0.42, 0.72);
            double py = Math.Clamp(bar.Y - bar.Height * 4.2, 0.35, 0.72);
            return new(px, py);
        }
        return DefaultPhoneParkPoint;
    }

    internal bool TryFindIcon(CaptureFrameRef frame, out ClientPoint center) =>
        TryFindIcon(frame, out center, out _, null);

    internal bool TryFindIcon(CaptureFrameRef frame, out ClientPoint center, out double score, NormalizedRect? knownPhoneBar = null)
    {
        NormalizedRect? barRect = knownPhoneBar;
        if (barRect is null && TryFindPhoneBar(frame, out var detectedBar, out _))
            barRect = detectedBar;

        var searchRoi = ResolveUnstuckSearchROI(barRect);
        double threshold = IsReferenceResolution(frame.Info.ClientScreenRect.Size)
            ? UnstuckIconThreshold
            : ResampledUnstuckIconThreshold;
        return Match(frame, searchRoi, _icon.Value, threshold, out center, out _, out score);
    }

    internal static NormalizedRect ResolveUnstuckSearchROI(NormalizedRect? phoneBar)
    {
        if (phoneBar is { Width: > 0.05, Height: > 0.01 } bar)
        {
            double left = Math.Max(0.0, bar.X - bar.Width * 0.15);
            double right = Math.Min(1.0, bar.X + bar.Width + bar.Width * 0.15);
            double bottom = Math.Min(1.0, bar.Y + bar.Height * 0.15);
            double top = Math.Max(0.12, bar.Y - bar.Height * 11.5);
            if (right > left && bottom > top)
                return new NormalizedRect(left, top, right - left, bottom - top);
        }
        return IconFallbackSearch;
    }

    private static bool IsReferenceResolution(System.Drawing.Size size) =>
        size.Width == TemplateWidth && size.Height == TemplateHeight;

    private static bool Match(
        CaptureFrameRef frame,
        NormalizedRect region,
        byte[] bytes,
        double threshold,
        out ClientPoint center,
        out NormalizedRect matchedRect,
        out double bestScore)
    {
        center = default;
        matchedRect = default;
        bestScore = -1;
        var size = frame.Info.ClientScreenRect.Size;
        if (size.Width <= 0 || size.Height <= 0) return false;
        var area = region.ToPixels(size);
        if (area.Width <= 0 || area.Height <= 0) return false;
        var image = frame.CaptureROI(area);
        if (image?.Info != frame.Info) return false;
        using var bgr = CapturedPixels.ToBGR(image);
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var template = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
        if (template.Empty()) return false;

        if (IsReferenceResolution(size))
        {
            bestScore = MatchPrepared(gray, template, area, size, out center, out matchedRect);
            return bestScore >= threshold;
        }

        double sx = size.Width / (double)TemplateWidth;
        double sy = size.Height / (double)TemplateHeight;
        double scaleMin = Math.Min(sx, sy);
        double scaleMax = Math.Max(sx, sy);

        using (var primary = ResampleUniform(template, scaleMin))
        {
            bestScore = MatchPrepared(gray, primary, area, size, out center, out matchedRect);
        }

        // On non-16:9 windows (e.g. 16:10 2559x1599), game UI scales uniformly along one axis.
        // Try the alternate uniform axis scale and keep the better match without distorting aspect ratio.
        if (Math.Abs(scaleMax - scaleMin) > 0.01)
        {
            using var alt = ResampleUniform(template, scaleMax);
            double altScore = MatchPrepared(gray, alt, area, size, out var altCenter, out var altRect);
            if (altScore > bestScore)
            {
                bestScore = altScore;
                center = altCenter;
                matchedRect = altRect;
            }
        }

        return bestScore >= threshold;
    }

    private static Mat ResampleUniform(Mat template, double scale)
    {
        int targetW = Math.Max(2, (int)Math.Round(template.Width * scale));
        int targetH = Math.Max(2, (int)Math.Round(template.Height * scale));
        var interp = scale < 1.0 ? InterpolationFlags.Area : InterpolationFlags.Linear;
        var resized = new Mat();
        Cv2.Resize(template, resized, new Size(targetW, targetH), 0, 0, interp);
        return resized;
    }

    private static double MatchPrepared(
        Mat searchGray,
        Mat templateGray,
        System.Drawing.Rectangle area,
        System.Drawing.Size clientSize,
        out ClientPoint center,
        out NormalizedRect matchedRect)
    {
        center = default;
        matchedRect = default;
        if (templateGray.Width <= 0 || templateGray.Height <= 0 ||
            templateGray.Width > searchGray.Width || templateGray.Height > searchGray.Height)
            return -1;

        using var scores = new Mat();
        Cv2.MatchTemplate(searchGray, templateGray, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point peak);
        if (!double.IsFinite(score))
            return -1;

        double left = area.X + peak.X;
        double top = area.Y + peak.Y;
        center = new((left + templateGray.Width * 0.5) / clientSize.Width,
            (top + templateGray.Height * 0.5) / clientSize.Height);
        matchedRect = new(left / clientSize.Width, top / clientSize.Height,
            templateGray.Width / (double)clientSize.Width, templateGray.Height / (double)clientSize.Height);
        return score;
    }

    // OCR can outlive a frame on the CPU fallback. Reuse a line only when the
    // current frame has exactly the same pixels, within a single rescue pass.
    internal sealed class LineCache
    {
        private readonly Dictionary<NormalizedRect, (CaptureFrame Image, string Text)> _lines = [];

        public void Clear() => _lines.Clear();

        public string? Read(NormalizedRect area, CaptureFrame image, Func<string?> recognize)
        {
            if (_lines.TryGetValue(area, out var last) && last.Image.SourceROI == image.SourceROI &&
                last.Image.BGRAPixels.SequenceEqual(image.BGRAPixels))
                return last.Text;
            var text = recognize();
            if (!string.IsNullOrWhiteSpace(text)) _lines[area] = (image, text);
            return text;
        }
    }

    internal RescueDialogObservation Read(CaptureFrameRef frame, bool options, LineCache cache)
    {
        var settings = config.Config;
        string locale = settings.GetActiveClientProfile().ClientLocale ?? "common";
        var rules = _ruleCache.Get(locale, paths.GetDataSnapshot(), LoadRules);

        string? ReadLine(NormalizedRect area)
        {
            var image = frame.CaptureROI(area);
            return image?.Info != frame.Info ? null : cache.Read(area, image, () => ocr.Recognize(image,
                locale, settings.General.DirectMLDeviceId));
        }

        var text = NormalizeText(ReadLine(Body));
        if (ContainsAny(text, rules.Arriving)) return new(RescueText.Arriving, false, false, false, 1);
        if (ContainsAny(text, rules.Success)) return new(RescueText.Success, false, false, false, 1);
        return ClassifyText(text, options ? ReadLine(Confirm) : null, options ? ReadLine(Cancel) : null, rules);
    }

    public static RescueDialogObservation ClassifyText(
        string? bodyText,
        string? confirmOptionText = null,
        string? cancelOptionText = null,
        RescueDialogRules? rules = null)
    {
        rules ??= RescueDialogRules.DefaultZh;
        string body = NormalizeText(bodyText);
        string confirm = NormalizeText(confirmOptionText);
        string cancel = NormalizeText(cancelOptionText);

        bool confirmNearby = ContainsAny(confirm, rules.ConfirmNearby);
        bool confirmEntrance = ContainsAny(confirm, rules.ConfirmEntrance);
        bool hasCancel = ContainsAny(cancel, rules.Cancel);
        bool hasConfirm = confirmNearby || confirmEntrance;

        // Require full sentences so mid-typewriter truncated strings stay Unknown.
        bool bodyNearby = ContainsAny(body, rules.BodyNearby) && ContainsAny(body, rules.BodyNearbySecondary);
        bool bodyEntrance = ContainsAll(body, rules.BodyEntranceAll);
        bool bodyCooling = ContainsAll(body, rules.BodyCoolingAll);

        int matchCount = (bodyNearby ? 1 : 0) + (bodyEntrance ? 1 : 0) + (bodyCooling ? 1 : 0);
        if (matchCount != 1)
            return new RescueDialogObservation(RescueText.Unknown, hasConfirm, hasCancel, matchCount > 1, 0, body, confirm, cancel);

        if (bodyCooling)
        {
            // Cooling prompt never exposes confirm/cancel choices.
            if (hasConfirm || hasCancel)
                return new RescueDialogObservation(RescueText.Unknown, hasConfirm, hasCancel, true, 0, body, confirm, cancel);
            return new RescueDialogObservation(RescueText.Cooling, false, false, false, 1.0, body, confirm, cancel);
        }

        if (bodyNearby)
        {
            if (confirmEntrance)
                return new RescueDialogObservation(RescueText.Unknown, true, hasCancel, true, 0, body, confirm, cancel);
            return new RescueDialogObservation(RescueText.Nearby, confirmNearby, hasCancel, false, 1.0, body, confirm, cancel);
        }

        if (confirmNearby)
            return new RescueDialogObservation(RescueText.Unknown, true, hasCancel, true, 0, body, confirm, cancel);
        return new RescueDialogObservation(RescueText.Entrance, confirmEntrance, hasCancel, false, 1.0, body, confirm, cancel);
    }

    private static RescueDialogRules LoadRules(AppDataSnapshot snapshot, string locale)
    {
        foreach (string candidate in LocaleFallbacks(locale))
        {
            string file = snapshot.DataPath(Path.Combine("ocr", candidate, "rescue-dialog.json"));
            if (!File.Exists(file)) continue;
            try
            {
                var data = JsonSerializer.Deserialize<RescueRuleData>(File.ReadAllText(file), JsonOptions);
                if (data is null) continue;
                return new RescueDialogRules(
                    Arriving: NormalizeArray(data.Arriving, RescueDialogRules.DefaultZh.Arriving),
                    Success: NormalizeArray(data.Success, RescueDialogRules.DefaultZh.Success),
                    ConfirmNearby: NormalizeArray(data.ConfirmNearby, RescueDialogRules.DefaultZh.ConfirmNearby),
                    ConfirmEntrance: NormalizeArray(data.ConfirmEntrance, RescueDialogRules.DefaultZh.ConfirmEntrance),
                    Cancel: NormalizeArray(data.Cancel, RescueDialogRules.DefaultZh.Cancel),
                    BodyNearby: NormalizeArray(data.BodyNearby, RescueDialogRules.DefaultZh.BodyNearby),
                    BodyNearbySecondary: NormalizeArray(data.BodyNearbySecondary, RescueDialogRules.DefaultZh.BodyNearbySecondary),
                    BodyEntranceAll: NormalizeArray(data.BodyEntranceAll, RescueDialogRules.DefaultZh.BodyEntranceAll),
                    BodyCoolingAll: NormalizeArray(data.BodyCoolingAll, RescueDialogRules.DefaultZh.BodyCoolingAll));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Trace.TraceWarning("RescueDialogRulesLoadFailed Locale={0} ErrorType={1}", candidate, ex.GetType().Name);
            }
        }
        return RescueDialogRules.DefaultZh;
    }

    private static IEnumerable<string> LocaleFallbacks(string locale)
    {
        if (!string.IsNullOrWhiteSpace(locale))
        {
            yield return locale;
            int dash = locale.LastIndexOf('-');
            while (dash > 0)
            {
                locale = locale[..dash];
                yield return locale;
                dash = locale.LastIndexOf('-');
            }
        }
        yield return "common";
    }

    private static ImmutableArray<string> NormalizeArray(string[]? values, ImmutableArray<string> fallback)
    {
        if (values is not { Length: > 0 }) return fallback;
        var list = values.Select(NormalizeText).Where(v => v.Length > 0).ToImmutableArray();
        return list.IsEmpty ? fallback : list;
    }

    private static bool ContainsAny(string text, ImmutableArray<string> needles) =>
        !string.IsNullOrEmpty(text) && !needles.IsDefaultOrEmpty &&
        needles.Any(needle => text.Contains(needle, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsAll(string text, ImmutableArray<string> needles) =>
        !string.IsNullOrEmpty(text) && !needles.IsDefaultOrEmpty &&
        needles.All(needle => text.Contains(needle, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeText(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : text.Replace(" ", string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);

    private sealed record RescueRuleData(
        string[]? Arriving,
        string[]? Success,
        string[]? ConfirmNearby,
        string[]? ConfirmEntrance,
        string[]? Cancel,
        string[]? BodyNearby,
        string[]? BodyNearbySecondary,
        string[]? BodyEntranceAll,
        string[]? BodyCoolingAll);
}
