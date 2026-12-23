using System;
using System.IO;
using System.Text.Json;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Localization;

public sealed record RescueDialogTemplates : IDisposable
{
    public Mat? HudTemplate { get; init; }
    public Mat? TabKeyTemplate { get; init; }
    public Mat? PhoneBarTemplate { get; init; }
    public Mat? UnstuckIconTemplate { get; init; }
    public Mat? NearbyBodyTemplate { get; init; }
    public Mat? EntranceBodyTemplate { get; init; }
    public Mat? CoolingBodyTemplate { get; init; }
    public Mat? ConfirmNearbyOptionTemplate { get; init; }
    public Mat? ConfirmEntranceOptionTemplate { get; init; }
    public Mat? CancelOptionTemplate { get; init; }
    public Mat? ArrivingBodyTemplate { get; init; }
    public Mat? SuccessBodyTemplate { get; init; }
    public int ReferenceWidth { get; init; } = 2560;
    public int ReferenceHeight { get; init; } = 1440;

    public static string? ResolveAssetDirectory(string? preferredDir = null)
    {
        if (HasManifestOrTemplates(preferredDir))
            return Path.GetFullPath(preferredDir!);

        string baseDir = AppContext.BaseDirectory;
        string[] directCandidates =
        [
            Path.Combine(baseDir, "Assets", "NavigationV2"),
            Path.Combine(baseDir, "data", "navigation", "templates")
        ];
        foreach (string c in directCandidates)
            if (HasManifestOrTemplates(c)) return Path.GetFullPath(c);

        string? cursor = baseDir;
        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cursor); depth++)
        {
            string p1 = Path.Combine(cursor, "Assets", "NavigationV2");
            if (HasManifestOrTemplates(p1)) return Path.GetFullPath(p1);
            string p2 = Path.Combine(cursor, "BetterPetitPlanet", "Assets", "NavigationV2");
            if (HasManifestOrTemplates(p2)) return Path.GetFullPath(p2);
            cursor = Directory.GetParent(cursor)?.FullName;
        }
        return null;
    }

    public static RescueDialogTemplates? LoadFromAssetDirectory(string? preferredDir = null)
    {
        string? dir = ResolveAssetDirectory(preferredDir);
        if (string.IsNullOrEmpty(dir)) return null;

        int refW = 2560, refH = 1440;
        string hudFile = "hud_shortcuts.png";
        string phoneFile = "phone_footer.png";
        string unstuckFile = "unstuck_icon.png";

        string manifestPath = Path.Combine(dir, "templates_manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("referenceWidth", out var rw) && rw.GetInt32() > 0) refW = rw.GetInt32();
                if (root.TryGetProperty("referenceHeight", out var rh) && rh.GetInt32() > 0) refH = rh.GetInt32();
                if (root.TryGetProperty("templates", out var tpls))
                {
                    if (tpls.TryGetProperty("hud_shortcuts", out var h) && h.TryGetProperty("file", out var hf) && hf.GetString() is { Length: > 0 } hs) hudFile = hs;
                    if (tpls.TryGetProperty("phone_footer", out var p) && p.TryGetProperty("file", out var pf) && pf.GetString() is { Length: > 0 } ps) phoneFile = ps;
                    if (tpls.TryGetProperty("unstuck_icon", out var u) && u.TryGetProperty("file", out var uf) && uf.GetString() is { Length: > 0 } us) unstuckFile = us;
                }
            }
            catch { }
        }

        Mat? LoadGray(string name)
        {
            string full = Path.Combine(dir, name);
            if (!File.Exists(full)) return null;
            var img = Cv2.ImRead(full, ImreadModes.Grayscale);
            if (img.Empty()) { img.Dispose(); return null; }
            return img;
        }

        var hud = LoadGray(hudFile);
        var phone = LoadGray(phoneFile);
        var unstuck = LoadGray(unstuckFile);
        if (hud is null && phone is null && unstuck is null) return null;

        var tabKey = LoadOptionalTabKey(dir);

        return new RescueDialogTemplates
        {
            HudTemplate = hud,
            TabKeyTemplate = tabKey,
            PhoneBarTemplate = phone,
            UnstuckIconTemplate = unstuck,
            ReferenceWidth = refW,
            ReferenceHeight = refH
        };
    }

    private static bool HasManifestOrTemplates(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) &&
        Directory.Exists(dir) &&
        (File.Exists(Path.Combine(dir, "templates_manifest.json")) ||
         File.Exists(Path.Combine(dir, "hud_shortcuts.png")));

    private static Mat? LoadOptionalTabKey(string navAssetDir)
    {
        string[] candidates =
        [
            Path.GetFullPath(Path.Combine(navAssetDir, "..", "AutoFishing", "Templates", "tools", "TabKey.png")),
            Path.Combine(AppContext.BaseDirectory, "Assets", "AutoFishing", "Templates", "tools", "TabKey.png")
        ];
        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                var img = Cv2.ImRead(c, ImreadModes.Grayscale);
                if (!img.Empty()) return img;
                img.Dispose();
            }
        }
        string? cursor = AppContext.BaseDirectory;
        for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cursor); depth++)
        {
            foreach (string rel in new[] { Path.Combine("Assets", "AutoFishing", "Templates", "tools", "TabKey.png"), Path.Combine("BetterPetitPlanet", "Assets", "AutoFishing", "Templates", "tools", "TabKey.png") })
            {
                string full = Path.Combine(cursor, rel);
                if (File.Exists(full))
                {
                    var img = Cv2.ImRead(full, ImreadModes.Grayscale);
                    if (!img.Empty()) return img;
                    img.Dispose();
                }
            }
            cursor = Directory.GetParent(cursor)?.FullName;
        }
        return null;
    }

    public void Dispose()
    {
        HudTemplate?.Dispose();
        TabKeyTemplate?.Dispose();
        PhoneBarTemplate?.Dispose();
        UnstuckIconTemplate?.Dispose();
        NearbyBodyTemplate?.Dispose();
        EntranceBodyTemplate?.Dispose();
        CoolingBodyTemplate?.Dispose();
        ConfirmNearbyOptionTemplate?.Dispose();
        ConfirmEntranceOptionTemplate?.Dispose();
        CancelOptionTemplate?.Dispose();
        ArrivingBodyTemplate?.Dispose();
        SuccessBodyTemplate?.Dispose();
    }
}

public sealed record RescueDialogObservation(
    RescueText Text,
    bool HasConfirmOption,
    bool HasCancelOption,
    bool OptionConflict,
    double Confidence,
    string? BodyText = null,
    string? ConfirmOptionText = null,
    string? CancelOptionText = null);

public sealed class RescueDialogReader
{
    // Phase 0.1 normalized ROIs and click points (CN baseline 2560x1440).
    public static readonly UvRect HudRoi = new(0.030, 0.900, 0.136, 0.979);
    public static readonly UvRect PhoneTemplateRoi = new(0.120, 0.826, 0.357, 0.886);
    public static readonly UvRect PhoneSearchRoi = new(0.050, 0.760, 0.450, 0.940);
    public static readonly Uv PhoneListScrollPoint = new(0.260, 0.570);
    public static readonly UvRect UnstuckIconTemplateRoi = new(0.183, 0.645, 0.233, 0.739);
    public static readonly UvRect UnstuckIconSearchRoi = new(0.060, 0.160, 0.440, 0.835);
    public static readonly UvRect DialogTextRoi = new(0.300, 0.800, 0.700, 0.875);
    public static readonly UvRect DialogBackgroundRoi = new(0.320, 0.739, 0.680, 0.930);
    public static readonly Uv AdvanceClickPoint = new(0.500, 0.836);
    public static readonly UvRect ConfirmOptionRoi = new(0.691, 0.508, 0.752, 0.539);
    public static readonly Uv ConfirmClickPoint = new(0.722, 0.523);
    public static readonly UvRect CancelOptionRoi = new(0.692, 0.586, 0.722, 0.617);
    public static readonly Uv CancelClickPoint = new(0.707, 0.603);

    public const double HudThreshold = 0.80;
    public static readonly UvRect TabKeySearchRoi = new(1798.0 / 1920.0, 898.0 / 1080.0, 1856.0 / 1920.0, 925.0 / 1080.0);
    public const double ResampledHudThreshold = 0.62;
    public const double TabKeyHudThreshold = 0.78;
    public const double PhoneThreshold = 0.84;
    public const double ResampledPhoneThreshold = 0.78;
    public const double UnstuckIconThreshold = 0.82;
    public const double ResampledUnstuckIconThreshold = 0.76;
    public const double DialogTemplateThreshold = 0.82;
    public const double DialogTemplateMargin = 0.08;
    public const double OptionTemplateThreshold = 0.80;

    private readonly RescueDialogTemplates? _templates;
    private readonly Func<Mat, string?>? _ocr;

    public RescueDialogReader(RescueDialogTemplates? templates = null, Func<Mat, string?>? ocr = null)
    {
        _templates = templates;
        _ocr = ocr;
    }

    public static Mat CropGrayTemplate(Mat frameBgr, UvRect roi)
    {
        if (!FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, roi, out var rect))
            throw new ArgumentOutOfRangeException(nameof(roi));
        using var sub = new Mat(frameBgr, rect);
        return FrameRoiMath.ToGray(sub);
    }

    public bool IsHudVisible(Mat frameBgr, out double score)
    {
        score = -1;
        if (_templates?.HudTemplate is { } tpl && !tpl.Empty())
        {
            if (frameBgr.Width == _templates.ReferenceWidth && frameBgr.Height == _templates.ReferenceHeight)
            {
                score = FrameRoiMath.MatchExactRoi(frameBgr, HudRoi, tpl);
                if (score > HudThreshold) return true;
            }
            else
            {
                using var scaled = ResampleForFrame(tpl, frameBgr.Width, frameBgr.Height, _templates.ReferenceWidth, _templates.ReferenceHeight);
                var searchRoi = new UvRect(
                    Math.Max(0, HudRoi.Left - 0.008),
                    Math.Max(0, HudRoi.Top - 0.008),
                    Math.Min(1, HudRoi.Right + 0.008),
                    Math.Min(1, HudRoi.Bottom + 0.008));
                score = FrameRoiMath.MatchGrayRoi(frameBgr, searchRoi, scaled, out _);
                if (score > ResampledHudThreshold) return true;
            }
        }
        if (_templates?.TabKeyTemplate is { } tabTpl && !tabTpl.Empty() && !IsPhoneVisible(frameBgr, out _))
        {
            double tabScore = MatchTabKeyHud(frameBgr, tabTpl);
            score = Math.Max(score, tabScore);
            if (tabScore >= TabKeyHudThreshold) return true;
        }
        return false;
    }

    private static double MatchTabKeyHud(Mat frameBgr, Mat tabTpl)
    {
        if (frameBgr is null || frameBgr.Empty()) return -1;
        if (!FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, TabKeySearchRoi, out var rect))
            return -1;
        using var crop = new Mat(frameBgr, rect);
        using var gray = FrameRoiMath.ToGray(crop);
        using var resized = new Mat();
        Cv2.Resize(gray, resized, new Size(58, 27), 0, 0, InterpolationFlags.Linear);
        if (resized.Width < tabTpl.Width || resized.Height < tabTpl.Height)
            return -1;
        using var res = new Mat();
        Cv2.MatchTemplate(resized, tabTpl, res, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(res, out _, out double maxVal);
        return maxVal;
    }

    public static bool HasCreamDialogueBubble(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty() || frameBgr.Channels() < 3) return false;
        if (!FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, DialogBackgroundRoi, out var rect))
            return false;
        using var roi = new Mat(frameBgr, rect);
        using var mask = new Mat();
        Cv2.InRange(roi, new Scalar(165, 195, 205), new Scalar(245, 255, 255), mask);
        double ratio = (double)Cv2.CountNonZero(mask) / Math.Max(1, mask.Total());
        return ratio >= 0.48;
    }

    public bool HasUnstuckIconTemplate => _templates?.UnstuckIconTemplate is { } tpl && !tpl.Empty();

    public bool IsPhoneVisible(Mat frameBgr, out double score) =>
        TryFindPhoneBar(frameBgr, out _, out score);

    public bool TryFindPhoneBar(Mat frameBgr, out UvRect barRect, out double score)
    {
        barRect = default;
        score = -1;
        if (_templates?.PhoneBarTemplate is not { } tpl || tpl.Empty()) return false;
        score = MatchScaledGrayTemplate(frameBgr, PhoneSearchRoi, tpl, out _, out barRect);
        double threshold = IsReferenceResolution(frameBgr) ? PhoneThreshold : ResampledPhoneThreshold;
        return score >= threshold;
    }

    public Uv GetPhoneScrollPoint(Mat frameBgr)
    {
        if (TryFindPhoneBar(frameBgr, out var barRect, out _))
        {
            double cx = (barRect.Left + barRect.Right) * 0.5;
            double barH = barRect.Bottom - barRect.Top;
            double cy = Math.Clamp(barRect.Top - barH * 4.2, 0.35, 0.72);
            return new Uv(cx, cy);
        }
        return PhoneListScrollPoint;
    }

    public bool TryFindUnstuckIcon(Mat frameBgr, out Uv center, out double score)
    {
        center = default;
        score = -1;
        if (_templates?.UnstuckIconTemplate is not { } tpl || tpl.Empty()) return false;
        UvRect searchRoi = ResolveUnstuckSearchRoi(frameBgr);
        score = MatchScaledGrayTemplate(frameBgr, searchRoi, tpl, out center, out _);
        double threshold = IsReferenceResolution(frameBgr) ? UnstuckIconThreshold : ResampledUnstuckIconThreshold;
        return score > threshold;
    }

    private UvRect ResolveUnstuckSearchRoi(Mat frameBgr)
    {
        if (TryFindPhoneBar(frameBgr, out var barRect, out _))
        {
            double barW = barRect.Right - barRect.Left;
            double barH = barRect.Bottom - barRect.Top;
            if (barW > 0.05 && barH > 0.01)
            {
                double left = Math.Max(0.0, barRect.Left - barW * 0.15);
                double right = Math.Min(1.0, barRect.Right + barW * 0.15);
                double bottom = Math.Min(1.0, barRect.Top + barH * 0.15);
                double top = Math.Max(0.12, barRect.Top - barH * 11.5);
                if (right > left && bottom > top)
                    return new UvRect(left, top, right, bottom);
            }
        }
        return UnstuckIconSearchRoi;
    }

    private bool IsReferenceResolution(Mat frameBgr) =>
        _templates is not null &&
        frameBgr.Width == _templates.ReferenceWidth &&
        frameBgr.Height == _templates.ReferenceHeight;

    private double MatchScaledGrayTemplate(Mat frameBgr, UvRect searchRoi, Mat tpl, out Uv bestCenter, out UvRect bestRect)
    {
        bestCenter = default;
        bestRect = default;
        if (_templates is null || frameBgr is null || frameBgr.Empty() || tpl.Empty()) return -1;

        int refW = _templates.ReferenceWidth;
        int refH = _templates.ReferenceHeight;
        if (refW <= 0 || refH <= 0 || (frameBgr.Width == refW && frameBgr.Height == refH))
            return FrameRoiMath.MatchGrayRoi(frameBgr, searchRoi, tpl, out bestCenter, out bestRect);

        double sx = frameBgr.Width / (double)refW;
        double sy = frameBgr.Height / (double)refH;
        double scaleMin = Math.Min(sx, sy);
        double scaleMax = Math.Max(sx, sy);

        using var scaledPrimary = ResampleUniform(tpl, scaleMin);
        double bestScore = FrameRoiMath.MatchGrayRoi(frameBgr, searchRoi, scaledPrimary, out bestCenter, out bestRect);

        if (Math.Abs(scaleMax - scaleMin) > 0.01)
        {
            using var scaledAlt = ResampleUniform(tpl, scaleMax);
            double altScore = FrameRoiMath.MatchGrayRoi(frameBgr, searchRoi, scaledAlt, out var altCenter, out var altRect);
            if (altScore > bestScore)
            {
                bestScore = altScore;
                bestCenter = altCenter;
                bestRect = altRect;
            }
        }

        return bestScore;
    }

    private static Mat ResampleUniform(Mat tpl, double scale)
    {
        int targetW = Math.Max(2, (int)Math.Round(tpl.Width * scale));
        int targetH = Math.Max(2, (int)Math.Round(tpl.Height * scale));
        var interp = scale < 1.0 ? InterpolationFlags.Area : InterpolationFlags.Linear;
        var resized = new Mat();
        Cv2.Resize(tpl, resized, new Size(targetW, targetH), 0, 0, interp);
        return resized;
    }

    public bool IsArrivingOrSuccessDialogue(Mat frameBgr, out bool isSuccess)
    {
        isSuccess = false;
        if (_ocr != null && FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, DialogTextRoi, out var rect))
        {
            using var sub = new Mat(frameBgr, rect);
            string text = NormalizeText(_ocr(sub));
            if (text.Contains("成功抵达安全地点", StringComparison.Ordinal))
            {
                isSuccess = true;
                return true;
            }
            if (text.Contains("正在赶来救援", StringComparison.Ordinal))
                return true;
        }
        if (_templates?.SuccessBodyTemplate is { } succ && !succ.Empty() &&
            FrameRoiMath.MatchExactRoi(frameBgr, DialogTextRoi, succ) >= DialogTemplateThreshold)
        {
            isSuccess = true;
            return true;
        }
        if (_templates?.ArrivingBodyTemplate is { } arr && !arr.Empty() &&
            FrameRoiMath.MatchExactRoi(frameBgr, DialogTextRoi, arr) >= DialogTemplateThreshold)
            return true;
        return false;
    }

    public RescueDialogObservation Read(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty())
            return new RescueDialogObservation(RescueText.Unknown, false, false, false, 0);

        if (_ocr != null)
        {
            string? body = ReadRoiText(frameBgr, DialogTextRoi);
            string? confirm = ReadRoiText(frameBgr, ConfirmOptionRoi);
            string? cancel = ReadRoiText(frameBgr, CancelOptionRoi);
            var fromText = ClassifyText(body, confirm, cancel);
            if (fromText.Text != RescueText.Unknown || fromText.OptionConflict)
                return fromText;
        }

        return ClassifyByTemplates(frameBgr);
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

    private RescueDialogObservation ClassifyByTemplates(Mat frameBgr)
    {
        if (_templates is null)
            return new RescueDialogObservation(RescueText.Unknown, false, false, false, 0);

        double sNearby = MatchBody(frameBgr, _templates.NearbyBodyTemplate);
        double sEntrance = MatchBody(frameBgr, _templates.EntranceBodyTemplate);
        double sCooling = MatchBody(frameBgr, _templates.CoolingBodyTemplate);

        double optNearby = MatchOption(frameBgr, ConfirmOptionRoi, _templates.ConfirmNearbyOptionTemplate);
        double optEntrance = MatchOption(frameBgr, ConfirmOptionRoi, _templates.ConfirmEntranceOptionTemplate);
        double optCancel = MatchOption(frameBgr, CancelOptionRoi, _templates.CancelOptionTemplate);

        bool hasOptNearby = optNearby >= OptionTemplateThreshold && optNearby >= optEntrance + 0.05;
        bool hasOptEntrance = optEntrance >= OptionTemplateThreshold && optEntrance >= optNearby + 0.05;
        bool hasCancel = optCancel >= OptionTemplateThreshold;

        var candidates = new[]
        {
            (Kind: RescueText.Nearby, Score: sNearby),
            (Kind: RescueText.Entrance, Score: sEntrance),
            (Kind: RescueText.Cooling, Score: sCooling)
        };
        Array.Sort(candidates, (a, b) => b.Score.CompareTo(a.Score));

        var best = candidates[0];
        var second = candidates[1];
        if (best.Score < DialogTemplateThreshold || best.Score - Math.Max(0, second.Score) < DialogTemplateMargin)
            return new RescueDialogObservation(RescueText.Unknown, hasOptNearby || hasOptEntrance, hasCancel, false, Math.Max(0, best.Score));

        if (best.Kind == RescueText.Cooling && (hasOptNearby || hasOptEntrance || hasCancel))
            return new RescueDialogObservation(RescueText.Unknown, true, hasCancel, true, best.Score);
        if (best.Kind == RescueText.Nearby && hasOptEntrance)
            return new RescueDialogObservation(RescueText.Unknown, true, hasCancel, true, best.Score);
        if (best.Kind == RescueText.Entrance && hasOptNearby)
            return new RescueDialogObservation(RescueText.Unknown, true, hasCancel, true, best.Score);

        bool confirmVisible = best.Kind switch
        {
            RescueText.Nearby => hasOptNearby,
            RescueText.Entrance => hasOptEntrance,
            _ => false
        };
        return new RescueDialogObservation(best.Kind, confirmVisible, hasCancel, false, best.Score);
    }

    private string? ReadRoiText(Mat frameBgr, UvRect roi)
    {
        if (_ocr is null || !FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, roi, out var rect))
            return null;
        using var sub = new Mat(frameBgr, rect);
        return _ocr(sub);
    }

    private static double MatchBody(Mat frameBgr, Mat? tpl) =>
        tpl is not null && !tpl.Empty() ? FrameRoiMath.MatchExactRoi(frameBgr, DialogTextRoi, tpl) : -1;

    private static double MatchOption(Mat frameBgr, UvRect roi, Mat? tpl) =>
        tpl is not null && !tpl.Empty() ? FrameRoiMath.MatchExactRoi(frameBgr, roi, tpl) : -1;

    private static Mat ResampleForFrame(Mat tpl, int frameW, int frameH, int refW, int refH)
    {
        if (refW <= 0 || refH <= 0 || (frameW == refW && frameH == refH))
            return tpl.Clone();
        int targetW = Math.Max(2, (int)Math.Round(tpl.Width * (frameW / (double)refW)));
        int targetH = Math.Max(2, (int)Math.Round(tpl.Height * (frameH / (double)refH)));
        var resized = new Mat();
        Cv2.Resize(tpl, resized, new Size(targetW, targetH), 0, 0, InterpolationFlags.Area);
        return resized;
    }

    private static string NormalizeText(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : text.Replace(" ", string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
}
