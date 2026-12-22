using BetterPetitPlanet.Core.Config;
using OpenCvSharp;

namespace BetterPetitPlanet.Perception;

public enum NameplateState
{
    NotFound,
    OffScreen,
    InView
}

public readonly record struct NormalizedBounds(double Left, double Top, double Right, double Bottom);

public sealed record PlayerNameplateDetection(
    NameplateState State,
    ClientPoint LabelCenter,
    ClientPoint Anchor,
    NormalizedBounds LabelBox,
    double Confidence,
    bool IsTemplateRecovery,
    double? OrangeQuadrantDeg = null,
    ClientPoint? OffScreenDirection = null,
    string? RecognizedText = null)
{
    public int CandidateCount { get; init; }
}

/// <summary>
/// Resolution-independent M-map player nameplate detector with sunlit-snow bright-blob stripping,
/// dark-outlined cream arrow fallback, optional OCR disambiguation, and White/Blue nameplate support.
/// </summary>
public sealed partial class PlayerNameplateDetector
{
    private const double MaxLabelWidth = 0.140;
    private const double MaxLabelHeight = 0.036;

    // Span X=0.005..0.995 so coastal nameplates near far edges above the zoom slider are not clipped.
    public static readonly NormalizedBounds MinZoomSearchROI = new(0.005, 0.08, 0.995, 0.78);
    public static readonly NormalizedBounds MaxZoomSearchROI = new(0.005, 0.06, 0.995, 0.76);
    public const double AnchorOffsetYPerHeight = 47.0 / 1080.0;
    public const double KnownTemplateMinScore = 0.85;

    private static readonly NormalizedBounds[] HUDExclusions =
    [
        new(0.000, 0.000, 0.245, 0.095),
        new(0.720, 0.000, 1.000, 0.095),
        new(0.020, 0.250, 0.058, 0.650),
        new(0.045, 0.693, 0.372, 0.782),
        new(0.000, 0.785, 1.000, 1.000)
    ];

    private readonly Func<Mat, string?>? _ocr;
    private readonly NameplateProfile _profile;
    private readonly VisionThresholds _thresholds;

    public PlayerNameplateDetector(
        Func<Mat, string?>? ocr = null,
        NameplateColor color = NameplateColor.White,
        VisionThresholds? thresholds = null)
    {
        _ocr = ocr;
        _profile = NameplateProfile.For(color);
        _thresholds = thresholds ?? VisionThresholds.Empty;
    }

    public static ClientPoint AnchorFromLabelCenter(ClientPoint labelCenter) =>
        new(labelCenter.X, labelCenter.Y + AnchorOffsetYPerHeight);

    public PlayerNameplateDetection Detect(
        Mat frameBGR,
        bool isMaxZoom,
        Mat? knownPlateTemplate = null,
        string? expectedName = null,
        NormalizedBounds? overrideSearchROI = null)
    {
        if (frameBGR is null || frameBGR.Empty())
            return NotFound();

        int w = frameBGR.Width;
        int h = frameBGR.Height;
        var primaryROI = overrideSearchROI ?? (isMaxZoom ? MaxZoomSearchROI : MinZoomSearchROI);

        // 1. Known template recovery (>= 0.85) — flagged IsTemplateRecovery=true to prevent self-training.
        if (knownPlateTemplate is { } tpl && !tpl.Empty())
        {
            if (TryMatchKnownTemplate(frameBGR, primaryROI, tpl, out var recoveredBox, out double score) &&
                _profile.Count(frameBGR, recoveredBox) >= 35 * Math.Pow(h / 1080.0, 2))
            {
                return ClassifyMatchedBox(frameBGR, recoveredBox, score, isTemplateRecovery: true, expectedName, candidateCount: 0);
            }
        }

        // 2. Profile-based nameplate search (works for both White/cream and Blue nameplates).
        using var validMask = BuildValidMask(w, h);
        var candidates = FindNameplateCandidates(frameBGR, validMask, primaryROI);

        if (candidates.Count > 0)
        {
            var chosen = SelectBestCandidate(frameBGR, candidates, expectedName, out string? ocrText);
            if (chosen is { } box)
                return ClassifyMatchedBox(frameBGR, box, 0.86, isTemplateRecovery: false, ocrText, candidates.Count);
        }

        // 3. Off-screen white pointer near map edges (guides panning only; never treated as in-view position).
        if (TryFindOffScreenWhiteIndicator(frameBGR, validMask, out var indicatorCenter, out var dir))
        {
            var box = new NormalizedBounds(
                Math.Clamp(indicatorCenter.X - 0.02, 0, 1),
                Math.Clamp(indicatorCenter.Y - 0.015, 0, 1),
                Math.Clamp(indicatorCenter.X + 0.02, 0, 1),
                Math.Clamp(indicatorCenter.Y + 0.015, 0, 1));
            return new PlayerNameplateDetection(NameplateState.OffScreen, indicatorCenter, indicatorCenter, box, 0.72, false, null, dir)
            {
                CandidateCount = candidates.Count
            };
        }

        return NotFound() with { CandidateCount = candidates.Count };
    }

    public static Mat? ExtractTemplateForCaching(Mat frameBGR, PlayerNameplateDetection detection)
    {
        // Guard against self-training: never learn a new template from template-recovered or non-InView detections.
        if (detection.State != NameplateState.InView || detection.IsTemplateRecovery)
            return null;
        if (!TryPixelRect(frameBGR.Width, frameBGR.Height, detection.LabelBox, out var rect))
            return null;
        using var crop = new Mat(frameBGR, rect);
        return ToGray(crop);
    }

    private static bool TryMatchKnownTemplate(Mat frameBGR, NormalizedBounds searchROI, Mat template, out Rect matchedBox, out double bestScore)
    {
        matchedBox = default;
        bestScore = -1;
        if (!TryPixelRect(frameBGR.Width, frameBGR.Height, searchROI, out var roiRect))
            return false;
        if (template.Width > roiRect.Width || template.Height > roiRect.Height)
            return false;

        using var sub = new Mat(frameBGR, roiRect);
        using var gray = ToGray(sub);
        using var tplGray = template.Channels() == 1 ? template.Clone() : ToGray(template);
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, tplGray, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double maxVal, out _, out Point loc);
        bestScore = double.IsFinite(maxVal) ? maxVal : -1;
        if (bestScore < KnownTemplateMinScore) return false;

        matchedBox = new Rect(roiRect.X + loc.X, roiRect.Y + loc.Y, tplGray.Width, tplGray.Height);
        return !IntersectsHUD(matchedBox, frameBGR.Width, frameBGR.Height);
    }

    private List<Rect> FindNameplateCandidates(Mat frameBGR, Mat validMask, NormalizedBounds searchROI)
    {
        var results = new List<Rect>();
        if (!TryPixelRect(frameBGR.Width, frameBGR.Height, searchROI, out var roi))
            return results;

        int w = frameBGR.Width;
        int h = frameBGR.Height;
        using var crop = new Mat(frameBGR, roi);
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
        Cv2.CvtColor(frameBGR, gray, ColorConversionCodes.BGR2GRAY);
        foreach (var box in raw)
        {
            if (HasDarkTextOutline(frameBGR, gray, box))
                results.Add(box);
        }
        return results;
    }

    private bool HasDarkTextOutline(Mat frameBGR, Mat frameGray, Rect box)
    {
        int w = frameBGR.Width;
        int h = frameBGR.Height;
        int pad = Math.Max(2, (int)Math.Round(h * 0.003));
        var padded = new Rect(
            Math.Max(0, box.X - pad),
            Math.Max(0, box.Y - pad),
            Math.Min(w - Math.Max(0, box.X - pad), box.Width + 2 * pad),
            Math.Min(h - Math.Max(0, box.Y - pad), box.Height + 2 * pad));
        if (padded.Width <= 4 || padded.Height <= 4) return false;

        using var subBGR = new Mat(frameBGR, padded);
        using var cm = _profile.Mask(subBGR);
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
        double minDarkRatio = _thresholds.Number("nameplate.minOutlineDarkRatio", 0.34, 0.1, 0.9);
        return darkRatio >= minDarkRatio;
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
            if (!IntersectsHUD(fullBox, w, h))
                results.Add(fullBox);
        }
    }

    private Rect? SelectBestCandidate(Mat frameBGR, List<Rect> candidates, string? expectedName, out string? recognizedText)
    {
        recognizedText = null;
        if (_ocr is not null && !string.IsNullOrWhiteSpace(expectedName))
        {
            string target = expectedName.Trim();
            foreach (var box in candidates)
            {
                using var crop = new Mat(frameBGR, box);
                string? text = _ocr(crop)?.Trim();
                if (!string.IsNullOrEmpty(text) && text.Contains(target, StringComparison.OrdinalIgnoreCase))
                {
                    recognizedText = text;
                    return box;
                }
            }
            return null;
        }

        Rect? best = null;
        string? bestText = null;
        double bestScore = double.NegativeInfinity;
        double cx = frameBGR.Width * 0.5;
        double cy = frameBGR.Height * 0.43;

        foreach (var box in candidates)
        {
            var labelCenter = new ClientPoint((box.X + box.Width * 0.5) / frameBGR.Width, (box.Y + box.Height * 0.5) / frameBGR.Height);
            var anchor = AnchorFromLabelCenter(labelCenter);
            bool hasOrange = TryEstimateOrangeQuadrant(frameBGR, anchor, out _);
            double dist = double.Hypot(box.X + box.Width * 0.5 - cx, box.Y + box.Height * 0.5 - cy) / Math.Max(1, frameBGR.Width);

            string? ocrText = null;
            double ocrBonus = 0.0;
            if (_ocr is not null && (candidates.Count > 1 || !hasOrange))
            {
                int pad = Math.Max(2, (int)Math.Round(frameBGR.Height * 0.003));
                var padded = new Rect(
                    Math.Max(0, box.X - pad),
                    Math.Max(0, box.Y - pad),
                    Math.Min(frameBGR.Width - Math.Max(0, box.X - pad), box.Width + 2 * pad),
                    Math.Min(frameBGR.Height - Math.Max(0, box.Y - pad), box.Height + 2 * pad));
                using var crop = new Mat(frameBGR, padded);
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

    private static PlayerNameplateDetection NotFound() =>
        new(NameplateState.NotFound, default, default, default, 0, false);
}
