using BetterPetitPlanet.Core.Config;
using System;
using System.Collections.Generic;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Localization;

public enum NameplateState
{
    NotFound,
    OffScreen,
    InView
}

public sealed record CnNameplateDetection(
    NameplateState State,
    Uv LabelCenter,
    Uv Anchor,
    UvRect LabelBox,
    double Confidence,
    bool IsTemplateRecovery,
    double? OrangeQuadrantDeg = null,
    Uv? OffScreenDirection = null,
    string? RecognizedText = null)
{
    internal int CandidateCount { get; init; }
}

public sealed class CnNameplateDetector
{
    private const double MaxLabelWidth = 0.140;
    private const double MaxLabelHeight = 0.036;

    // Phase 0.1 / 0.2 normalized search areas and anchor offset (47/1080 H = 62.667 px at 1440p).
    // Span X=0.005..0.995 so coastal nameplates near the far-left/far-right edges (e.g. X=0.00..0.06 above the
    // zoom slider) are not clipped off; HudExclusions already masks the top-left title and left zoom slider.
    public static readonly UvRect MinZoomSearchRoi = new(0.005, 0.08, 0.995, 0.78);
    public static readonly UvRect MaxZoomSearchRoi = new(0.005, 0.06, 0.995, 0.76);
    public const double AnchorOffsetYPerHeight = 47.0 / 1080.0;
    public const double KnownTemplateMinScore = 0.85;

    private static readonly UvRect[] HudExclusions =
    [
        new(0.000, 0.000, 0.245, 0.095),
        new(0.720, 0.000, 1.000, 0.095),
        new(0.020, 0.250, 0.058, 0.650),
        new(0.045, 0.693, 0.372, 0.782),
        new(0.000, 0.785, 1.000, 1.000)
    ];

    private readonly Func<Mat, string?>? _ocr;
    private readonly NameplateColor _color;
    private readonly NameplateProfile _profile;

    public CnNameplateDetector(Func<Mat, string?>? ocr = null, NameplateColor color = NameplateColor.White)
    {
        _ocr = ocr;
        _color = color;
        _profile = NameplateProfile.For(color);
    }

    public static Uv AnchorFromLabelCenter(Uv labelCenter) =>
        new(labelCenter.X, labelCenter.Y + AnchorOffsetYPerHeight);

    public CnNameplateDetection Detect(
        Mat frameBgr,
        bool isMaxZoom,
        Mat? knownPlateTemplate = null,
        string? expectedName = null,
        UvRect? overrideSearchRoi = null)
    {
        if (frameBgr is null || frameBgr.Empty())
            return NotFound();

        int w = frameBgr.Width;
        int h = frameBgr.Height;
        var primaryRoi = overrideSearchRoi ?? (isMaxZoom ? MaxZoomSearchRoi : MinZoomSearchRoi);

        // 1. Known template recovery (>= 0.85) — flagged IsTemplateRecovery=true to prevent self-training.
        if (knownPlateTemplate is { } tpl && !tpl.Empty())
        {
            if (TryMatchKnownTemplate(frameBgr, primaryRoi, tpl, out var recoveredBox, out double score) &&
                _profile.Count(frameBgr, recoveredBox) >= 35 * Math.Pow(h / 1080.0, 2))
                return ClassifyMatchedBox(frameBgr, recoveredBox, score, isTemplateRecovery: true, expectedName, candidateCount: 0);
        }

        // Distinctive fills require a unique outlined label.
        if (_profile.Distinctive && FrameRoiMath.TryPixelRect(w, h, primaryRoi, out var roi))
        {
            var match = MapPlayerLocator.Locate(frameBgr, nameplateColor: _color,
                allowNameplateOnlyFallback: true, allowGlobalOrangeFallback: false);
            if (match.Primary is { NameplateBBox: { } plate } player && (plate & roi) == plate && !IntersectsHud(plate, w, h))
            {
                if (SelectBestCandidate(frameBgr, [plate], expectedName, out var text) == null) return NotFound();
                var det = BuildInViewDetection(frameBgr, plate, player.Confidence, false, text)
                    with { CandidateCount = match.CandidatePlateCount };
                if (player.WhiteArrow is { } arrow)
                    return det with { State = NameplateState.OffScreen, Anchor = det.LabelCenter,
                        OrangeQuadrantDeg = null, OffScreenDirection = new Uv(arrow.DirectionVec.X, arrow.DirectionVec.Y) };
                return det;
            }
        }

        // 2. Independent cream-white nameplate search.
        using var validMask = BuildValidMask(w, h);
        var candidates = _profile.Distinctive ? [] : FindCreamNameplateCandidates(frameBgr, validMask, primaryRoi);

        if (candidates.Count > 0)
        {
            var chosen = SelectBestCandidate(frameBgr, candidates, expectedName, out string? ocrText);
            if (chosen is { } box)
                return ClassifyMatchedBox(frameBgr, box, 0.86, isTemplateRecovery: false, ocrText, candidates.Count);
        }

        // 3. Off-screen white pointer near map edges (guides panning only; never treated as in-view position).
        if (TryFindOffScreenWhiteIndicator(frameBgr, validMask, out var indicatorCenter, out var dir))
        {
            var box = new UvRect(
                Math.Clamp(indicatorCenter.X - 0.02, 0, 1),
                Math.Clamp(indicatorCenter.Y - 0.015, 0, 1),
                Math.Clamp(indicatorCenter.X + 0.02, 0, 1),
                Math.Clamp(indicatorCenter.Y + 0.015, 0, 1));
            return new CnNameplateDetection(NameplateState.OffScreen, indicatorCenter, indicatorCenter, box, 0.72, false, null, dir)
                { CandidateCount = candidates.Count };
        }

        return NotFound() with { CandidateCount = candidates.Count };
    }

    public static Mat? ExtractTemplateForCaching(Mat frameBgr, CnNameplateDetection detection)
    {
        // Guard against self-training: never learn a new template from template-recovered or non-InView detections.
        if (detection.State != NameplateState.InView || detection.IsTemplateRecovery)
            return null;
        if (!FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, detection.LabelBox, out var rect))
            return null;
        using var crop = new Mat(frameBgr, rect);
        return FrameRoiMath.ToGray(crop);
    }

    private static bool TryMatchKnownTemplate(Mat frameBgr, UvRect searchRoi, Mat template, out Rect matchedBox, out double bestScore)
    {
        matchedBox = default;
        bestScore = -1;
        if (!FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, searchRoi, out var roiRect))
            return false;
        if (template.Width > roiRect.Width || template.Height > roiRect.Height)
            return false;

        using var sub = new Mat(frameBgr, roiRect);
        using var gray = FrameRoiMath.ToGray(sub);
        using var tplGray = template.Channels() == 1 ? template.Clone() : FrameRoiMath.ToGray(template);
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, tplGray, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double maxVal, out _, out Point loc);
        bestScore = double.IsFinite(maxVal) ? maxVal : -1;
        if (bestScore < KnownTemplateMinScore) return false;

        matchedBox = new Rect(roiRect.X + loc.X, roiRect.Y + loc.Y, tplGray.Width, tplGray.Height);
        return !IntersectsHud(matchedBox, frameBgr.Width, frameBgr.Height);
    }

    private List<Rect> FindCreamNameplateCandidates(Mat frameBgr, Mat validMask, UvRect searchRoi)
    {
        var results = new List<Rect>();
        if (!FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, searchRoi, out var roi))
            return results;

        int w = frameBgr.Width;
        int h = frameBgr.Height;
        using var crop = new Mat(frameBgr, roi);
        using var mask = _profile.Mask(crop);
        using var roiValid = new Mat(validMask, roi);
        Cv2.BitwiseAnd(mask, roiValid, mask);

        // Always strip oversized bright background blobs (snow, bright sand, plaza slabs) before grouping:
        // a real nameplate is separated from bright terrain by its dark outline, so stripping oversized
        // components reveals the outlined nameplate even when small stray bright blobs exist elsewhere.
        Cv2.FindContours(mask, out Point[][] components, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        bool removed = false;
        foreach (var component in components)
        {
            var bounds = Cv2.BoundingRect(component);
            if (bounds.Width <= w * MaxLabelWidth && bounds.Height <= h * MaxLabelHeight)
                continue;
            Cv2.FloodFill(mask, component[0], Scalar.All(0), out _, Scalar.All(0), Scalar.All(0), FloodFillFlags.Link8);
            removed = true;
        }

        var raw = new List<Rect>();
        CollectGlyphGroups(mask, roi, w, h, raw);
        if (raw.Count == 0 && !removed)
            return results;

        using var gray = new Mat();
        Cv2.CvtColor(frameBgr, gray, ColorConversionCodes.BGR2GRAY);
        foreach (var box in raw)
        {
            if (HasDarkTextOutline(frameBgr, gray, box))
                results.Add(box);
        }
        return results;
    }

    private bool HasDarkTextOutline(Mat frameBgr, Mat frameGray, Rect box)
    {
        int w = frameBgr.Width;
        int h = frameBgr.Height;
        int pad = Math.Max(2, (int)Math.Round(h * 0.003));
        var padded = new Rect(
            Math.Max(0, box.X - pad),
            Math.Max(0, box.Y - pad),
            Math.Min(w - Math.Max(0, box.X - pad), box.Width + 2 * pad),
            Math.Min(h - Math.Max(0, box.Y - pad), box.Height + 2 * pad));
        if (padded.Width <= 4 || padded.Height <= 4) return false;

        using var subBgr = new Mat(frameBgr, padded);
        using var cm = _profile.Mask(subBgr);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
        using var dil = new Mat();
        Cv2.Dilate(cm, dil, kernel);
        using var ring = new Mat();
        Cv2.Subtract(dil, cm, ring);
        int ringPx = Cv2.CountNonZero(ring);
        if (ringPx < 10) return false;

        using var gPad = new Mat(frameGray, padded);
        Cv2.MinMaxLoc(gPad, out double gMin, out _);
        if (gMin > 120) return false;

        using var dark = new Mat();
        Cv2.InRange(gPad, Scalar.All(0), Scalar.All(155), dark);
        using var darkRing = new Mat();
        Cv2.BitwiseAnd(ring, dark, darkRing);
        double darkRatio = Cv2.CountNonZero(darkRing) / (double)ringPx;
        return darkRatio >= 0.34;
    }

    private static void CollectGlyphGroups(Mat mask, Rect roi, int w, int h, List<Rect> results)
    {
        int kw = Math.Max(5, (int)Math.Round(w * 0.008));
        int kh = Math.Max(3, (int)Math.Round(h * 0.003));
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kw, kh));
        using var grouped = new Mat();
        Cv2.MorphologyEx(mask, grouped, MorphTypes.Close, kernel);

        Cv2.FindContours(grouped, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double minW = w * 0.022;
        double maxW = w * MaxLabelWidth;
        double minH = h * 0.009;
        double maxH = h * MaxLabelHeight;

        foreach (var c in contours)
        {
            var r = Cv2.BoundingRect(c);
            if (r.Width < minW || r.Width > maxW || r.Height < minH || r.Height > maxH)
                continue;
            if (r.Width < r.Height * 1.5)
                continue;
            using var subMask = new Mat(mask, r);
            double fill = Cv2.CountNonZero(subMask) / (double)(r.Width * r.Height);
            // Text strokes occupy a moderate fraction; solid cream paving tiles fill >0.75.
            if (fill < 0.08 || fill > 0.68)
                continue;

            var fullBox = new Rect(roi.X + r.X, roi.Y + r.Y, r.Width, r.Height);
            if (!IntersectsHud(fullBox, w, h))
                results.Add(fullBox);
        }
    }

    private Rect? SelectBestCandidate(Mat frameBgr, List<Rect> candidates, string? expectedName, out string? recognizedText)
    {
        recognizedText = null;
        if (_ocr is not null && !string.IsNullOrWhiteSpace(expectedName))
        {
            string target = expectedName.Trim();
            foreach (var box in candidates)
            {
                using var crop = new Mat(frameBgr, box);
                string? text = _ocr(crop)?.Trim();
                if (!string.IsNullOrEmpty(text) && text.Contains(target, StringComparison.OrdinalIgnoreCase))
                {
                    recognizedText = text;
                    return box;
                }
            }
            return null;
        }

        // Prefer candidates with a nearby local orange direction marker below the label and valid OCR text;
        // otherwise prefer closest to center.
        Rect? best = null;
        string? bestText = null;
        double bestScore = double.NegativeInfinity;
        double cx = frameBgr.Width * 0.5;
        double cy = frameBgr.Height * 0.43;

        foreach (var box in candidates)
        {
            var labelCenter = new Uv((box.X + box.Width * 0.5) / frameBgr.Width, (box.Y + box.Height * 0.5) / frameBgr.Height);
            var anchor = AnchorFromLabelCenter(labelCenter);
            bool hasOrange = TryEstimateOrangeQuadrant(frameBgr, anchor, out _);
            double dist = double.Hypot(box.X + box.Width * 0.5 - cx, box.Y + box.Height * 0.5 - cy) / Math.Max(1, frameBgr.Width);

            string? ocrText = null;
            double ocrBonus = 0.0;
            if (_ocr is not null && (candidates.Count > 1 || !hasOrange))
            {
                int pad = Math.Max(2, (int)Math.Round(frameBgr.Height * 0.003));
                var padded = new Rect(
                    Math.Max(0, box.X - pad),
                    Math.Max(0, box.Y - pad),
                    Math.Min(frameBgr.Width - Math.Max(0, box.X - pad), box.Width + 2 * pad),
                    Math.Min(frameBgr.Height - Math.Max(0, box.Y - pad), box.Height + 2 * pad));
                using var crop = new Mat(frameBgr, padded);
                ocrText = _ocr(crop)?.Trim();
                int letterCount = 0;
                if (!string.IsNullOrEmpty(ocrText))
                {
                    foreach (char ch in ocrText)
                        if (char.IsLetter(ch)) letterCount++;
                }
                if (letterCount >= 2) ocrBonus = 2.0;
                else if (letterCount == 0 && !hasOrange) ocrBonus = -1.5;
            }

            double score = (hasOrange ? 1.5 : 0.0) + ocrBonus - dist;
            if (score > bestScore)
            {
                bestScore = score;
                best = box;
                bestText = ocrText;
            }
        }
        recognizedText = bestText;
        return best;
    }

    private static CnNameplateDetection ClassifyMatchedBox(
        Mat frameBgr,
        Rect box,
        double confidence,
        bool isTemplateRecovery,
        string? recognizedText,
        int candidateCount)
    {
        var det = BuildInViewDetection(frameBgr, box, confidence, isTemplateRecovery, recognizedText)
            with { CandidateCount = candidateCount };
        // Off-screen edge indicators pair full text with a compact cream triangle (no local orange player cone).
        if (!det.OrangeQuadrantDeg.HasValue && TryFindAdjacentOffScreenDirection(frameBgr, box, out var offDir))
        {
            return new CnNameplateDetection(
                NameplateState.OffScreen,
                det.LabelCenter,
                det.LabelCenter,
                det.LabelBox,
                0.78,
                false,
                null,
                offDir,
                recognizedText)
            {
                CandidateCount = candidateCount
            };
        }
        return det;
    }

    private static bool TryFindAdjacentOffScreenDirection(Mat frameBgr, Rect box, out Uv dir)
    {
        dir = default;
        int w = frameBgr.Width;
        int h = frameBgr.Height;
        int cx = box.X + box.Width / 2;
        Span<(int Dx, int Dy, Rect Probe)> probes =
        [
            (0, -1, new Rect(cx - (int)(w * 0.017), box.Y - (int)(h * 0.030), (int)(w * 0.034), (int)(h * 0.027))),
            (0, 1, new Rect(cx - (int)(w * 0.017), box.Bottom + (int)(h * 0.003), (int)(w * 0.034), (int)(h * 0.027))),
            (-1, 0, new Rect(box.X - (int)(w * 0.025), box.Y - (int)(h * 0.005), (int)(w * 0.022), box.Height + (int)(h * 0.010))),
            (1, 0, new Rect(box.Right + (int)(w * 0.003), box.Y - (int)(h * 0.005), (int)(w * 0.022), box.Height + (int)(h * 0.010)))
        ];

        foreach (var (dx, dy, raw) in probes)
        {
            // An off-screen directional arrow can only appear when the nameplate itself is pinned near the
            // corresponding screen edge; never mistake the player's own avatar below an in-view nameplate
            // in the middle of the map for a bottom off-screen indicator.
            if (dy < 0 && box.Y / (double)h > 0.28) continue;
            if (dy > 0 && box.Bottom / (double)h < 0.58) continue;
            if (dx < 0 && box.X / (double)w > 0.24) continue;
            if (dx > 0 && box.Right / (double)w < 0.76) continue;

            var probe = raw & new Rect(0, 0, w, h);
            if (probe.Width <= 6 || probe.Height <= 6) continue;
            using var sub = new Mat(frameBgr, probe);
            using var mask = CreateLowChromaCreamMask(sub, new Scalar(205, 215, 218));
            Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var c in contours)
            {
                double area = Cv2.ContourArea(c);
                var r = Cv2.BoundingRect(c);
                double fill = area / Math.Max(1.0, r.Width * r.Height);
                if (area >= w * h * 0.000018 && area <= w * h * 0.00025 &&
                    r.Width <= w * 0.014 && r.Height <= h * 0.018 && fill is >= 0.42 and <= 0.85)
                {
                    dir = new Uv(dx, dy);
                    return true;
                }
            }

            // On bright snow/sand backgrounds, the entire probe matches the cream mask, so External contours
            // merge the triangle into the white background. Detect the standalone dark-outlined triangle directly:
            // compact dark ring not touching the probe border, enclosing a bright low-chroma cream core.
            if (HasDarkOutlinedCreamArrow(sub, mask, w, h))
            {
                dir = new Uv(dx, dy);
                return true;
            }
        }
        return false;
    }

    private static bool HasDarkOutlinedCreamArrow(Mat subBgr, Mat creamMask, int frameW, int frameH)
    {
        using var gray = new Mat();
        Cv2.CvtColor(subBgr, gray, ColorConversionCodes.BGR2GRAY);
        int len = gray.Rows * gray.Cols;
        if (len < 36) return false;

        // Use 80th percentile brightness as local background so snow (~250) and dim terrain (~120) both segment cleanly.
        var vals = new byte[len];
        gray.GetArray(out vals);
        Array.Sort(vals);
        byte bg80 = vals[(int)(len * 0.80)];
        int darkThr = Math.Clamp(bg80 - 45, 90, 175);

        using var darkMask = new Mat();
        Cv2.InRange(gray, Scalar.All(0), Scalar.All(darkThr), darkMask);
        Cv2.FindContours(darkMask, out Point[][] darkContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        double minW = frameW * 0.0045;
        double maxW = frameW * 0.014;
        double minH = frameH * 0.0055;
        double maxH = frameH * 0.018;
        double minArea = frameW * frameH * 0.000020;
        double maxArea = frameW * frameH * 0.00024;

        foreach (var c in darkContours)
        {
            var r = Cv2.BoundingRect(c);
            // Reject terrain edges/shadows extending beyond the probe box.
            if (r.X <= 0 || r.Y <= 0 || r.Right >= subBgr.Width || r.Bottom >= subBgr.Height)
                continue;
            if (r.Width < minW || r.Width > maxW || r.Height < minH || r.Height > maxH)
                continue;
            double aspect = Math.Max(r.Width / (double)r.Height, r.Height / (double)r.Width);
            if (aspect > 2.2)
                continue;

            double area = Cv2.ContourArea(c);
            double fill = area / Math.Max(1.0, r.Width * r.Height);
            if (area < minArea || area > maxArea || fill < 0.40 || fill > 0.88)
                continue;

            // Verify bright low-chroma cream interior strictly enclosed by the dark outline
            // (never sampling corners of the bounding box that fall outside a triangle into surrounding snow).
            using var filled = Mat.Zeros(subBgr.Height, subBgr.Width, MatType.CV_8UC1).ToMat();
            Cv2.DrawContours(filled, [c], 0, Scalar.All(255), thickness: -1);
            using var interior = new Mat();
            Cv2.Subtract(filled, darkMask, interior);
            int interiorPx = Cv2.CountNonZero(interior);
            if (interiorPx < 3)
                continue;

            using var interiorCream = new Mat();
            Cv2.BitwiseAnd(interior, creamMask, interiorCream);
            int creamPx = Cv2.CountNonZero(interiorCream);
            double creamRatio = creamPx / (double)interiorPx;

            Cv2.MinMaxLoc(gray, out _, out double innerMax, out _, out _, mask: interior);
            using var outerGray = new Mat(gray, r);
            Cv2.MinMaxLoc(outerGray, out double outerMin, out _);
            if (innerMax >= 205 && innerMax - outerMin >= 55 && creamPx >= 3 && creamRatio >= 0.45)
                return true;
        }
        return false;
    }

    private static Mat CreateLowChromaCreamMask(Mat bgr, Scalar minBgr)
    {
        var mask = new Mat();
        Cv2.InRange(bgr, minBgr, new Scalar(255, 255, 255), mask);
        using var hsv = new Mat();
        using var lowChroma = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, Scalar.All(0), new Scalar(180, 35, 255), lowChroma);
        Cv2.BitwiseAnd(mask, lowChroma, mask);
        return mask;
    }

    private static CnNameplateDetection BuildInViewDetection(
        Mat frameBgr,
        Rect box,
        double confidence,
        bool isTemplateRecovery,
        string? recognizedText)
    {
        int w = frameBgr.Width;
        int h = frameBgr.Height;
        var labelCenter = new Uv((box.X + box.Width * 0.5) / w, (box.Y + box.Height * 0.5) / h);
        var anchor = AnchorFromLabelCenter(labelCenter);
        var uvBox = new UvRect(box.X / (double)w, box.Y / (double)h, (box.X + box.Width) / (double)w, (box.Y + box.Height) / (double)h);
        double? quadrant = TryEstimateOrangeQuadrant(frameBgr, anchor, out double deg) ? deg : null;
        return new CnNameplateDetection(NameplateState.InView, labelCenter, anchor, uvBox, confidence, isTemplateRecovery, quadrant, null, recognizedText);
    }

    /// <summary>
    /// Reads the local orange arrow around the anchor strictly as a body quadrant hint.
    /// Never used for position; returns false when occluded (e.g. north-facing behind label).
    /// </summary>
    private static bool TryEstimateOrangeQuadrant(Mat frameBgr, Uv anchor, out double quadrantDeg)
    {
        quadrantDeg = 0;
        var search = new UvRect(
            Math.Clamp(anchor.X - 0.035, 0, 1),
            Math.Clamp(anchor.Y - 0.055, 0, 1),
            Math.Clamp(anchor.X + 0.035, 0, 1),
            Math.Clamp(anchor.Y + 0.055, 0, 1));
        if (!FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, search, out var roi))
            return false;

        using var crop = new Mat(frameBgr, roi);
        using var hsv = new Mat();
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(8, 185, 220), new Scalar(23, 255, 255), mask);

        int count = Cv2.CountNonZero(mask);
        int minArea = Math.Max(8, (int)Math.Round(frameBgr.Width * frameBgr.Height * 0.000012));
        if (count < minArea) return false;

        var m = Cv2.Moments(mask, binaryImage: true);
        if (m.M00 <= 0) return false;
        double ox = (roi.X + m.M10 / m.M00) / frameBgr.Width;
        double oy = (roi.Y + m.M01 / m.M00) / frameBgr.Height;
        double dx = ox - anchor.X;
        double dy = oy - anchor.Y;
        if (double.Hypot(dx, dy) < 0.003) return false;

        double deg = Math.Atan2(dx, -dy) * (180.0 / Math.PI);
        if (deg < 0) deg += 360.0;
        // Snap to coarse 45-degree sector since north-facing arrows are partially occluded by text.
        quadrantDeg = Math.Round(deg / 45.0) * 45.0 % 360.0;
        return true;
    }

    private static bool TryFindOffScreenWhiteIndicator(Mat frameBgr, Mat validMask, out Uv center, out Uv dir)
    {
        center = default;
        dir = default;
        int w = frameBgr.Width;
        int h = frameBgr.Height;
        using var mask = CreateLowChromaCreamMask(frameBgr, new Scalar(205, 215, 218));
        Cv2.BitwiseAnd(mask, validMask, mask);

        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double minArea = w * h * 0.000018;
        double maxArea = w * h * 0.00045;

        foreach (var c in contours)
        {
            double area = Cv2.ContourArea(c);
            if (area < minArea || area > maxArea) continue;
            var r = Cv2.BoundingRect(c);
            if (r.Width > w * 0.018 || r.Height > h * 0.022) continue;
            double fill = area / Math.Max(1.0, r.Width * r.Height);
            if (fill < 0.44 || fill > 0.85) continue;

            double nx = (r.X + r.Width * 0.5) / w;
            double ny = (r.Y + r.Height * 0.5) / h;
            bool nearEdge = nx < 0.14 || nx > 0.86 || ny < 0.14 || ny > 0.72;
            if (!nearEdge) continue;

            var approx = Cv2.ApproxPolyDP(c, 0.08 * Cv2.ArcLength(c, true), true);
            if (approx.Length is >= 3 and <= 6)
            {
                center = new Uv(nx, ny);
                double vx = nx - 0.5;
                double vy = ny - 0.43;
                double len = Math.Max(1e-6, double.Hypot(vx, vy));
                dir = new Uv(vx / len, vy / len);
                return true;
            }
        }
        return false;
    }

    private static Mat BuildValidMask(int w, int h)
    {
        var mask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        foreach (var ex in HudExclusions)
            if (FrameRoiMath.TryPixelRect(w, h, ex, out var rect))
                Cv2.Rectangle(mask, rect, Scalar.All(0), -1);
        return mask;
    }

    private static bool IntersectsHud(Rect box, int w, int h)
    {
        foreach (var ex in HudExclusions)
            if (FrameRoiMath.TryPixelRect(w, h, ex, out var hud) && (box & hud).Width > 0 && (box & hud).Height > 0)
                return true;
        return false;
    }

    private static CnNameplateDetection NotFound() =>
        new(NameplateState.NotFound, default, default, default, 0, false);
}
