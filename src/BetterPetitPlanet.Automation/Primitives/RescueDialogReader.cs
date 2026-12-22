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

public sealed class RescueDialogReader(AppPathResolver paths, IOCREngine ocr, IConfigService config)
{
    private static readonly NormalizedRect Phone = new(.076, .780, .329, .149);
    private static readonly NormalizedRect Icon = new(.095, .550, .245, .238);
    private static readonly NormalizedRect Body = new(.300, .800, .400, .075);
    private static readonly NormalizedRect Confirm = new(.691, .508, .061, .031);
    private static readonly NormalizedRect Cancel = new(.692, .586, .030, .031);

    internal static readonly ClientPoint AdvancePoint = new(.500, .836);
    internal static readonly ClientPoint ConfirmPoint = new(.722, .523);
    internal static readonly ClientPoint CancelPoint = new(.707, .603);

    private readonly Lazy<byte[]> _phone = new(() => File.ReadAllBytes(paths.AssetPath("Templates/common/Rescue/phone_footer.png")));
    private readonly Lazy<byte[]> _icon = new(() => File.ReadAllBytes(paths.AssetPath("Templates/common/Rescue/unstuck_icon.png")));

    internal bool PhoneVisible(CaptureFrameRef frame) => Match(frame, Phone, _phone.Value, .84, out _);
    internal bool TryFindIcon(CaptureFrameRef frame, out ClientPoint center) =>
        Match(frame, Icon, _icon.Value, .88, out center);

    private static bool Match(CaptureFrameRef frame, NormalizedRect region, byte[] bytes, double threshold, out ClientPoint center)
    {
        center = default;
        var size = frame.Info.ClientScreenRect.Size;
        var area = region.ToPixels(size);
        var image = frame.CaptureROI(area);
        if (image?.Info != frame.Info) return false;
        using var bgr = CapturedPixels.ToBGR(image);
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var template = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
        if (template.Empty()) return false;
        using var scaled = new Mat();
        Cv2.Resize(template, scaled, new Size(Math.Max(2, (int)Math.Round(template.Width * size.Width / 2560d)),
            Math.Max(2, (int)Math.Round(template.Height * size.Height / 1440d))), interpolation: InterpolationFlags.Area);
        if (scaled.Width > gray.Width || scaled.Height > gray.Height) return false;
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, scaled, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point peak);
        center = new((area.X + peak.X + scaled.Width * .5) / size.Width,
            (area.Y + peak.Y + scaled.Height * .5) / size.Height);
        return double.IsFinite(score) && score >= threshold;
    }

    internal RescueDialogObservation Read(CaptureFrameRef frame, bool options)
    {
        var settings = config.Config;
        string? ReadLine(NormalizedRect area)
        {
            var image = frame.CaptureROI(area);
            return image?.Info != frame.Info ? null : ocr.Recognize(image,
                settings.GetActiveClientProfile().ClientLocale ?? "common", settings.General.DirectMLDeviceId);
        }

        var text = NormalizeText(ReadLine(Body));
        if (text.Contains("正在赶来救援")) return new(RescueText.Arriving, false, false, false, 1);
        if (text.Contains("成功抵达安全地点")) return new(RescueText.Success, false, false, false, 1);
        return ClassifyText(text, options ? ReadLine(Confirm) : null, options ? ReadLine(Cancel) : null);
    }

    public static RescueDialogObservation ClassifyText(string? bodyText, string? confirmOptionText = null, string? cancelOptionText = null)
    {
        string body = NormalizeText(bodyText);
        string confirm = NormalizeText(confirmOptionText);
        string cancel = NormalizeText(cancelOptionText);

        bool confirmNearby = confirm.Contains("呼叫救援", StringComparison.Ordinal);
        bool confirmEntrance = confirm.Contains("返回入口", StringComparison.Ordinal);
        bool hasCancel = cancel.Contains("取消", StringComparison.Ordinal);
        bool hasConfirm = confirmNearby || confirmEntrance;

        // Require full sentences so mid-typewriter truncated strings stay Unknown.
        bool bodyNearby = body.Contains("被困住了", StringComparison.Ordinal) &&
                          (body.Contains("呼叫络米星联的救援吗", StringComparison.Ordinal) ||
                           body.Contains("络米星联的救援吗", StringComparison.Ordinal));
        bool bodyEntrance = body.Contains("无法直接呼叫救援", StringComparison.Ordinal) &&
                            body.Contains("返回此处入口", StringComparison.Ordinal);
        bool bodyCooling = body.Contains("救援响应中", StringComparison.Ordinal) &&
                           body.Contains("请稍后", StringComparison.Ordinal);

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

    private static string NormalizeText(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : text.Replace(" ", string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
}
