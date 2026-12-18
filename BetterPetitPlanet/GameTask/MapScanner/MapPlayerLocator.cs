using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

public enum MapPlayerLocateState
{
    NotFound,
    OffScreen,
    InView
}

public sealed record MapOrangeArrowInfo(
    Rect BBox,
    Point2d Centroid,
    Point2d Tip,
    Point2d FacingVec,
    double FacingAngleDeg,
    int Area,
    double BaseLen,
    double HeightLen,
    double Solidity,
    double MeanH,
    double MeanS,
    double MeanV,
    double MeanLabA,
    double EdgeSharpness,
    bool IsBlurred,
    double Confidence);

public sealed record MapWhiteArrowInfo(
    Rect BBox,
    Point2d Centroid,
    Point2d DirectionVec,
    double DirectionAngleDeg,
    string CardinalDirection,
    int Area,
    double Solidity,
    double StrokeRatio,
    double Confidence);

public sealed class MapPlayerDetection
{
    public MapPlayerLocateState State { get; init; }
    public Point2d PlayerPos { get; init; }
    public Rect? NameplateBBox { get; init; }
    public string? NameText { get; set; }
    public int BlueNameplatePixels { get; init; }
    public MapOrangeArrowInfo? OrangeArrow { get; init; }
    public MapWhiteArrowInfo? WhiteArrow { get; init; }
    public double Confidence { get; init; }
    public string Source { get; init; } = "nameplate_anchor";
    public bool IsNearViewportEdge { get; init; }
}

public sealed record MapPlayerLocateFrameResult(
    MapPlayerLocateState State,
    MapPlayerDetection? Primary,
    IReadOnlyList<MapPlayerDetection> AllDetections,
    int CandidatePlateCount,
    double CvTimeMs,
    double OcrTimeMs,
    int FrameWidth,
    int FrameHeight);

/// <summary>
/// Fast, resolution-independent player locator for Petit Planet's M world map.
/// Combines cream-white and blue outlined nameplate anchoring, vignette-invariant
/// chrominance orange-arrow localization (with blurred-edge fallback), 2D off-screen white-arrow
/// direction estimation, and fast crop-only DirectML OCR verification.
/// </summary>
public static class MapPlayerLocator
{
    private const double RefHeight = 1080.0;

    // Fixed M-map HUD exclusion regions (normalized 0..1)
    private static readonly NormalizedRect[] HudExcludeRects =
    [
        new(0.000, 0.000, 0.245, 0.095), // Top-left island title
        new(0.720, 0.000, 1.000, 0.095), // Top-right load toggle & close X
        new(0.000, 0.250, 0.065, 0.680), // Left zoom slider
        new(0.030, 0.675, 0.390, 0.790), // Bottom-left tabs (友邻/设施/房屋)
        new(0.000, 0.785, 1.000, 1.000), // Bottom villager avatar dock & UID
    ];

    private readonly record struct StrokeBlob(int X, int Y, int W, int H, int Area, double StrokeRatio);

    public static MapPlayerLocateFrameResult Locate(
        Mat frameBgr,
        string? targetName = null,
        IOcrEngine? ocrEngine = null,
        bool applyHudMask = true,
        double? scaleOverride = null,
        bool requireBlueLocalNameplate = false,
        bool allowNameplateOnlyFallback = false,
        bool allowGlobalOrangeFallback = true,
        byte[]? knownPlate = null)
    {
        if (frameBgr is null || frameBgr.Empty())
            return new MapPlayerLocateFrameResult(MapPlayerLocateState.NotFound, null, Array.Empty<MapPlayerDetection>(), 0, 0, 0, 0, 0);

        var swCv = Stopwatch.StartNew();
        int h = frameBgr.Rows;
        int w = frameBgr.Cols;
        double scale = scaleOverride ?? (h / RefHeight);

        using var validMask = BuildValidMask(h, w, applyHudMask);
        var (plates, creamMask, strokeBlobs) = DetectNameplateCandidates(frameBgr, validMask, scale);
        int candidatePlateCount = plates.Count; // Template recovery is not independent evidence for learning.

        var detections = new List<MapPlayerDetection>();
        var usedOrangeCenters = new List<Point2d>();

        try
        {
            // Background can merge with glyphs during a pan. Recover the label only,
            // then use the normal arrow and identity checks on the current frame.
            if (plates.Count == 0 && knownPlate is not null)
            {
                using var template = Cv2.ImDecode(knownPlate, ImreadModes.Grayscale);
                if (template.Width <= w && template.Height <= h && !template.Empty())
                {
                    using var gray = new Mat();
                    using var scores = new Mat();
                    Cv2.CvtColor(frameBgr, gray, ColorConversionCodes.BGR2GRAY);
                    Cv2.MatchTemplate(gray, template, scores, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point point);
                    var box = new Rect(point, template.Size());
                    using var valid = new Mat(validMask, box);
                    if (score >= .85 && Cv2.CountNonZero(valid) == box.Width * box.Height) plates.Add(box);
                }
            }
            foreach (var plate in plates)
            {
                int bluePixels = CountBlueNameplatePixels(frameBgr, plate);
                var center = new Point2d(plate.X + plate.Width * .5, plate.Y + plate.Height * .5 + 47 * scale);
                var orange = FindLocalOrangeArrow(frameBgr, plate, scale, applyHudMask, excludeAvatarCore: allowNameplateOnlyFallback);
                // At the lower HUD boundary, hair or a clipped body can pass the relaxed orange mask.
                // A real direction marker orbits the avatar instead of occupying its centre.
                if (allowNameplateOnlyFallback && orange is not null &&
                    double.Hypot(orange.Centroid.X - center.X, orange.Centroid.Y - center.Y) < 12 * scale)
                    orange = null;
                var white = FindLocalWhiteArrow(plate, creamMask, strokeBlobs, scale);

                // When a nameplate sits in the M-map viewport edge band and carries a crisp off-screen white triangle,
                // never let warm brown roofs/stairs/chimneys underneath the edge nameplate spoof an InView orange arrow.
                bool plateInEdgeBand = plate.Y < h * 0.24 || plate.Y + plate.Height > h * 0.62 ||
                                       plate.X < w * 0.18 || plate.X + plate.Width > w * 0.82;
                bool preferOffScreen = white is not null && plateInEdgeBand &&
                    (orange is null || orange.IsBlurred || orange.Confidence < 0.82);

                if (orange is not null && !preferOffScreen)
                {
                    // The arrow orbits the avatar when facing changes. A complete blue label
                    // provides a stable center; keep its anchor bias in registration uncertainty.
                    var playerPos = allowNameplateOnlyFallback || bluePixels >= 35 * scale * scale
                        ? center
                        : EstimatePlayerCenter(plate, orange, scale);
                    bool nearEdge = IsNearEdge(playerPos, w, h) || orange.IsBlurred;
                    double conf = Math.Min(1.0, 0.55 + 0.45 * orange.Confidence);
                    detections.Add(new MapPlayerDetection
                    {
                        State = MapPlayerLocateState.InView,
                        PlayerPos = playerPos,
                        NameplateBBox = plate,
                        BlueNameplatePixels = bluePixels,
                        OrangeArrow = orange,
                        Confidence = conf,
                        Source = orange.IsBlurred ? "nameplate_blur_edge" : "nameplate_anchor",
                        IsNearViewportEdge = nearEdge
                    });
                    usedOrangeCenters.Add(orange.Centroid);
                    continue;
                }

                if (white is not null)
                {
                    double conf = Math.Min(1.0, 0.50 + 0.50 * white.Confidence);
                    detections.Add(new MapPlayerDetection
                    {
                        State = MapPlayerLocateState.OffScreen,
                        PlayerPos = new Point2d(plate.X + plate.Width * 0.5, plate.Y + plate.Height * 0.5),
                        NameplateBBox = plate,
                        BlueNameplatePixels = bluePixels,
                        WhiteArrow = white,
                        Confidence = conf,
                        Source = "nameplate_anchor",
                        IsNearViewportEdge = true
                    });
                    continue;
                }

                // Opt-in fallback for runtime navigation: when the player's orange arrow is temporarily hidden
                // behind a dark cliff wall, tree canopy, or house overhang, the crisp nameplate still yields (X, Y)
                // position so navigation does not crash mid-climb or mid-detour.
                // Require banner-like nameplate aspect/width so square plaza tiles never spoof a nameplate.
                if (allowNameplateOnlyFallback && plate.Width >= 42.0 * scale && plate.Width >= plate.Height * 1.6)
                {
                    // Use the same physical anchor on both sides of an occlusion.
                    if (center.Y >= h) continue;
                    var fallbackPos = center;
                    detections.Add(new MapPlayerDetection
                    {
                        State = MapPlayerLocateState.InView,
                        PlayerPos = fallbackPos,
                        NameplateBBox = plate,
                        BlueNameplatePixels = bluePixels,
                        OrangeArrow = null,
                        Confidence = 0.45,
                        Source = "nameplate_arrow_occluded",
                        IsNearViewportEdge = IsNearEdge(fallbackPos, w, h)
                    });
                }
            }

            // A white off-screen indicator takes precedence over unpaired orange roofs.
            if (allowGlobalOrangeFallback && applyHudMask && detections.Count == 0 &&
                !requireBlueLocalNameplate && string.IsNullOrWhiteSpace(targetName))
            {
                var globalArrows = FindGlobalOrangeArrows(frameBgr, validMask, scale);
                double minSep = 28.0 * scale;
                foreach (var ga in globalArrows)
                {
                    if (usedOrangeCenters.Any(u => double.Hypot(ga.Centroid.X - u.X, ga.Centroid.Y - u.Y) < minSep))
                        continue;

                    double rOrbit = 0.56 * ga.BaseLen;
                    var pos = new Point2d(
                        ga.Centroid.X - rOrbit * ga.FacingVec.X,
                        ga.Centroid.Y - rOrbit * ga.FacingVec.Y);
                    detections.Add(new MapPlayerDetection
                    {
                        State = MapPlayerLocateState.InView,
                        PlayerPos = pos,
                        NameplateBBox = null,
                        OrangeArrow = ga,
                        Confidence = Math.Round(ga.Confidence * 0.85, 3),
                        Source = "global_orange_fallback",
                        IsNearViewportEdge = IsNearEdge(pos, w, h)
                    });
                }
            }
        }
        finally
        {
            creamMask.Dispose();
        }

        swCv.Stop();
        var swOcr = Stopwatch.StartNew();

        // Stage 4: Fast crop-only OCR on the 1-2 detected candidate nameplates
        if (ocrEngine is { IsAvailable: true })
        {
            foreach (var det in detections)
            {
                if (det.NameplateBBox is { } plate)
                {
                    det.NameText = ReadNameplateCrop(frameBgr, plate, scale, ocrEngine);
                }
            }

            // Reject terrain/plaza-tile false positives (e.g. OCR="口"/"一"/"导") on weak/arrowless detections
            // so MapPlayerNavigationController pans to uncover a real player hidden behind bottom-left HUD!
            detections.RemoveAll(det =>
                (det.Source == "nameplate_arrow_occluded" && CountReadableNameChars(det.NameText) < 2) ||
                (det.Source == "nameplate_blur_edge" && CountReadableNameChars(det.NameText) < 2 &&
                 (det.OrangeArrow is null || det.OrangeArrow.Confidence < 0.72)));
        }

        swOcr.Stop();

        var primary = SelectPrimary(detections, targetName, scale, requireBlueLocalNameplate);
        var state = primary?.State ?? MapPlayerLocateState.NotFound;

        return new MapPlayerLocateFrameResult(
            state,
            primary,
            detections,
            candidatePlateCount,
            swCv.Elapsed.TotalMilliseconds,
            swOcr.Elapsed.TotalMilliseconds,
            w,
            h);
    }

    public static IReadOnlyList<VisionOverlayBox> BuildOverlayBoxes(MapPlayerLocateFrameResult result)
    {
        if (result.FrameWidth <= 0 || result.FrameHeight <= 0 || result.AllDetections.Count == 0)
            return Array.Empty<VisionOverlayBox>();

        double fw = result.FrameWidth;
        double fh = result.FrameHeight;
        var boxes = new List<VisionOverlayBox>();

        for (int i = 0; i < result.AllDetections.Count; i++)
        {
            var det = result.AllDetections[i];
            bool isPrimary = ReferenceEquals(det, result.Primary);
            string nameTag = string.IsNullOrWhiteSpace(det.NameText) ? "" : $"{det.NameText} ";

            if (det.NameplateBBox is { } nb)
            {
                string color = det.State == MapPlayerLocateState.InView
                    ? (isPrimary ? "#38E58C" : "#9AE6B4")
                    : (isPrimary ? "#38BDF8" : "#93C5FD");
                string label = det.State == MapPlayerLocateState.InView
                    ? $"{nameTag}角色({det.PlayerPos.X:F0},{det.PlayerPos.Y:F0})"
                    : $"{nameTag}视野外→{det.WhiteArrow?.CardinalDirection}";
                boxes.Add(ToBox($"map-player-plate-{i}", label, nb, fw, fh, color));
            }

            if (det.OrangeArrow is { } oa)
            {
                string blurTag = oa.IsBlurred ? " 模糊" : "";
                string label = $"橙箭头 {oa.FacingAngleDeg:+0;-0}°{blurTag}";
                boxes.Add(ToBox($"map-player-orange-{i}", label, oa.BBox, fw, fh, "#FF8C24"));

                // Draw small center marker box around estimated 3D player position
                int r = Math.Max(6, (int)Math.Round(10.0 * fh / RefHeight));
                var centerRect = new Rect(
                    Math.Clamp((int)Math.Round(det.PlayerPos.X) - r, 0, Math.Max(0, result.FrameWidth - 2)),
                    Math.Clamp((int)Math.Round(det.PlayerPos.Y) - r, 0, Math.Max(0, result.FrameHeight - 2)),
                    r * 2,
                    r * 2);
                boxes.Add(ToBox($"map-player-center-{i}", $"中心({det.PlayerPos.X:F0},{det.PlayerPos.Y:F0})", centerRect, fw, fh, "#22D3EE", isDashed: true));
            }

            if (det.WhiteArrow is { } wa)
            {
                boxes.Add(ToBox($"map-player-white-{i}", $"白箭头 {wa.CardinalDirection}", wa.BBox, fw, fh, "#FACC15"));
            }
        }

        return boxes;
    }

    private static VisionOverlayBox ToBox(string id, string label, Rect rect, double fw, double fh, string colorHex, bool isDashed = false)
    {
        double left = Math.Clamp(rect.X / fw, 0.0, 0.99);
        double top = Math.Clamp(rect.Y / fh, 0.0, 0.99);
        double width = Math.Clamp(rect.Width / fw, 0.005, 1.0 - left);
        double height = Math.Clamp(rect.Height / fh, 0.005, 1.0 - top);
        return new VisionOverlayBox(id, label, left, top, width, height, colorHex, isDashed);
    }

    private static Mat BuildValidMask(int h, int w, bool applyHudMask)
    {
        var mask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        if (!applyHudMask) return mask;

        foreach (var r in HudExcludeRects)
        {
            var rect = MapUiInspector.ToPixelRect(w, h, r);
            mask.Rectangle(rect, Scalar.All(0), -1);
        }
        return mask;
    }

    /// <summary>Regions that cannot provide static landmarks for viewport registration.</summary>
    public static IReadOnlyList<Rect> GetViewportExclusions(MapPlayerLocateFrameResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        int w = result.FrameWidth, h = result.FrameHeight;
        var exclusions = HudExcludeRects.Select(r => MapUiInspector.ToPixelRect(w, h, r)).ToList();
        var bounds = new Rect(0, 0, w, h);
        int margin = Math.Max(1, (int)Math.Round(12 * h / RefHeight));
        foreach (var player in result.AllDetections)
        {
            if (player.NameplateBBox is { } nameplate)
                exclusions.Add(Expand(nameplate));
            if (player.OrangeArrow is { } arrow)
                exclusions.Add(Expand(arrow.BBox));
            if (player.WhiteArrow is { } offscreen)
                exclusions.Add(Expand(offscreen.BBox));
        }
        return exclusions;

        Rect Expand(Rect r) => new Rect(r.X - margin, r.Y - margin,
            r.Width + 2 * margin, r.Height + 2 * margin).Intersect(bounds);
    }

    private static (List<Rect> Plates, Mat CreamMask, List<StrokeBlob> StrokeBlobs) DetectNameplateCandidates(
        Mat frameBgr,
        Mat validMask,
        double scale)
    {
        int h = frameBgr.Rows;
        int w = frameBgr.Cols;

        using var creamBox = new Mat();
        Cv2.InRange(frameBgr, new Scalar(162, 180, 182), new Scalar(238, 248, 250), creamBox);
        Cv2.BitwiseAnd(creamBox, validMask, creamBox);

        Mat[] channels = Cv2.Split(frameBgr);
        using var bCh = channels[0];
        using var gCh = channels[1];
        using var rCh = channels[2];

        using var lum = new Mat();
        Cv2.CvtColor(frameBgr, lum, ColorConversionCodes.BGR2GRAY);

        using var rbSub = new Mat();
        using var gbSub = new Mat();
        using var rgAbs = new Mat();
        Cv2.Subtract(rCh, bCh, rbSub);
        Cv2.Subtract(gCh, bCh, gbSub);
        Cv2.Absdiff(rCh, gCh, rgAbs);

        using var rbOk = new Mat();
        using var gbOk = new Mat();
        using var rgOk = new Mat();
        Cv2.InRange(rbSub, new Scalar(1), new Scalar(46), rbOk);
        Cv2.InRange(gbSub, new Scalar(1), new Scalar(40), gbOk);
        Cv2.Compare(rgAbs, new Scalar(24), rgOk, CmpType.LE);

        var creamMask = new Mat();
        Cv2.BitwiseAnd(creamBox, rbOk, creamMask);
        Cv2.BitwiseAnd(creamMask, gbOk, creamMask);
        Cv2.BitwiseAnd(creamMask, rgOk, creamMask);

        using var darkMask = new Mat();
        Cv2.Compare(lum, new Scalar(172), darkMask, CmpType.LT);

        int reachR = Math.Max(2, (int)Math.Round(5.0 * scale));
        using var kerReach = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * reachR + 1, 2 * reachR + 1));
        using var nearDark = new Mat();
        Cv2.Dilate(darkMask, nearDark, kerReach);

        using var strokedCream = new Mat();
        Cv2.BitwiseAnd(creamMask, nearDark, strokedCream);

        // Local-player labels on early/alternate accounts use saturated sky-blue fill,
        // not the warm cream fill used by other players. Keep the cream-only mask for
        // white off-screen arrows, but admit blue glyphs to the same stroke/shape checks.
        using var blueMask = new Mat();
        Cv2.InRange(frameBgr, new Scalar(170, 90, 20), new Scalar(255, 225, 175), blueMask);
        using var brSub = new Mat();
        using var bgSub = new Mat();
        using var blueDominant = new Mat();
        Cv2.Subtract(bCh, rCh, brSub);
        Cv2.Subtract(bCh, gCh, bgSub);
        Cv2.Compare(brSub, new Scalar(65), blueDominant, CmpType.GE);
        Cv2.BitwiseAnd(blueMask, blueDominant, blueMask);
        Cv2.Compare(bgSub, new Scalar(25), blueDominant, CmpType.GE);
        Cv2.BitwiseAnd(blueMask, blueDominant, blueMask);
        Cv2.BitwiseAnd(blueMask, validMask, blueMask);
        Cv2.BitwiseAnd(blueMask, nearDark, blueMask);
        Cv2.BitwiseOr(strokedCream, blueMask, strokedCream);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int num = Cv2.ConnectedComponentsWithStats(strokedCream, labels, stats, centroids, PixelConnectivity.Connectivity8);

        int minArea = Math.Max(4, (int)Math.Round(8.0 * scale * scale));
        int maxArea = (int)Math.Round(850.0 * scale * scale);
        int maxGw = Math.Max(6, (int)Math.Round(42.0 * scale));
        int maxGh = Math.Max(6, (int)Math.Round(36.0 * scale));

        int ringR = Math.Max(1, (int)Math.Round(2.0 * scale));
        using var kerRing = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * ringR + 1, 2 * ringR + 1));
        using var glyphMask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var strokeBlobs = new List<StrokeBlob>();

        for (int i = 1; i < num; i++)
        {
            int x = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int y = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int bw = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int bh = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);

            if (area < minArea || area > maxArea || bw > maxGw || bh > maxGh)
                continue;

            int pad = ringR + 2;
            int x1 = Math.Max(0, x - pad);
            int y1 = Math.Max(0, y - pad);
            int x2 = Math.Min(w, x + bw + pad);
            int y2 = Math.Min(h, y + bh + pad);
            var subRect = new Rect(x1, y1, x2 - x1, y2 - y1);

            using var subLabels = new Mat(labels, subRect);
            using var subComp = new Mat();
            Cv2.Compare(subLabels, new Scalar(i), subComp, CmpType.EQ);

            using var dilated = new Mat();
            Cv2.Dilate(subComp, dilated, kerRing);
            using var ring = new Mat();
            Cv2.Subtract(dilated, subComp, ring);

            int ringCnt = Cv2.CountNonZero(ring);
            if (ringCnt <= 0)
                continue;

            using var subLum = new Mat(lum, subRect);
            double fillLum = Cv2.Mean(subLum, subComp).Val0;

            double darkRatio = ComputeRingDarkRatio(subLum, ring, fillLum, 172.0, 42.0);
            using var blueSub = new Mat(blueMask, subRect);
            bool blueGlyph = Cv2.Mean(blueSub, subComp).Val0 >= 127;
            // Thin split strokes (e.g. 八) have more antialiased edge pixels in their
            // ring than dense glyphs. Blue's chroma gate already rejects terrain.
            if (darkRatio >= (blueGlyph ? 0.38 : 0.45))
            {
                using var dstSub = new Mat(glyphMask, subRect);
                Cv2.BitwiseOr(dstSub, subComp, dstSub);
                strokeBlobs.Add(new StrokeBlob(x, y, bw, bh, area, darkRatio));
            }
        }

        // Preserve thin blue glyphs too: dropping the first character biases the label center.
        Cv2.BitwiseOr(glyphMask, blueMask, glyphMask);
        // Tight horizontal merge so characters join while an off-screen left/right white arrow stays separate
        int mw = Math.Max(4, (int)Math.Round(8.0 * scale));
        int mh = Math.Max(1, (int)Math.Round(4.0 * scale));
        using var kerMerge = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(mw, mh));
        using var merged = new Mat();
        Cv2.MorphologyEx(glyphMask, merged, MorphTypes.Close, kerMerge);

        using var labels2 = new Mat();
        using var stats2 = new Mat();
        using var cent2 = new Mat();
        int num2 = Cv2.ConnectedComponentsWithStats(merged, labels2, stats2, cent2, PixelConnectivity.Connectivity8);

        int minPw = Math.Max(8, (int)Math.Round(16.0 * scale));
        int maxPw = (int)Math.Round(320.0 * scale);
        int minPh = Math.Max(6, (int)Math.Round(10.0 * scale));
        int maxPh = (int)Math.Round(38.0 * scale);
        int minRawPx = Math.Max(18, (int)Math.Round(65.0 * scale * scale));

        var plates = new List<Rect>();
        for (int i = 1; i < num2; i++)
        {
            int x = stats2.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int y = stats2.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int bw = stats2.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int bh = stats2.At<int>(i, (int)ConnectedComponentsTypes.Height);

            if (bw < minPw || bw > maxPw || bh < minPh || bh > maxPh)
                continue;

            var rect = new Rect(x, y, bw, bh);
            using var subG = new Mat(glyphMask, rect);
            int rawPx = Cv2.CountNonZero(subG);
            if (rawPx < minRawPx)
                continue;

            double fillDensity = rawPx / (double)(bw * bh);
            if (fillDensity < 0.14 || fillDensity > 0.74)
                continue;

            // Reject smooth solid snow/terrain tiles (hTransitions <= 2.0 vs text >= 3.0)
            double hTrans = ComputeHorizontalTransitionsPerRow(subG);
            if (hTrans < 2.6)
                continue;

            plates.Add(rect);
        }

        plates.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        return (plates, creamMask, strokeBlobs);
    }

    private static int CountBlueNameplatePixels(Mat frame, Rect plate)
    {
        using var crop = new Mat(frame, plate);
        using var mask = new Mat();
        Cv2.InRange(crop, new Scalar(170, 90, 20), new Scalar(255, 225, 175), mask);
        var channels = Cv2.Split(crop);
        try
        {
            using var difference = new Mat();
            using var dominant = new Mat();
            Cv2.Subtract(channels[0], channels[2], difference);
            Cv2.Compare(difference, new Scalar(65), dominant, CmpType.GE);
            Cv2.BitwiseAnd(mask, dominant, mask);
            Cv2.Subtract(channels[0], channels[1], difference);
            Cv2.Compare(difference, new Scalar(25), dominant, CmpType.GE);
            Cv2.BitwiseAnd(mask, dominant, mask);
        }
        finally { foreach (var channel in channels) channel.Dispose(); }
        return Cv2.CountNonZero(mask);
    }

    private static unsafe double ComputeRingDarkRatio(Mat subLum, Mat ringMask, double fillLum, double strokeLumMax, double minContrast)
    {
        Mat? lumOwned = subLum.IsContinuous() ? null : subLum.Clone();
        Mat? ringOwned = ringMask.IsContinuous() ? null : ringMask.Clone();
        try
        {
            Mat lumCont = lumOwned ?? subLum;
            Mat ringCont = ringOwned ?? ringMask;
            int total = lumCont.Rows * lumCont.Cols;
            byte* pLum = lumCont.DataPointer;
            byte* pRing = ringCont.DataPointer;

            int ringCount = 0;
            int darkCount = 0;
            double maxAllowed = Math.Min(strokeLumMax, fillLum - minContrast);
            for (int i = 0; i < total; i++)
            {
                if (pRing[i] != 0)
                {
                    ringCount++;
                    if (pLum[i] < maxAllowed)
                        darkCount++;
                }
            }
            return ringCount > 0 ? darkCount / (double)ringCount : 0.0;
        }
        finally
        {
            lumOwned?.Dispose();
            ringOwned?.Dispose();
        }
    }

    private static unsafe double ComputeHorizontalTransitionsPerRow(Mat binaryMask)
    {
        if (binaryMask.Rows <= 0 || binaryMask.Cols <= 1) return 0.0;
        Mat? owned = binaryMask.IsContinuous() ? null : binaryMask.Clone();
        try
        {
            Mat cont = owned ?? binaryMask;
            int rows = cont.Rows;
            int cols = cont.Cols;
            byte* ptr = cont.DataPointer;

            int transitions = 0;
            for (int r = 0; r < rows; r++)
            {
                byte* row = ptr + r * cols;
                bool prev = row[0] != 0;
                for (int c = 1; c < cols; c++)
                {
                    bool cur = row[c] != 0;
                    if (cur != prev)
                    {
                        transitions++;
                        prev = cur;
                    }
                }
            }
            return transitions / (double)rows;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static (Mat Mask, Mat Hsv, Mat Lab) SegmentOrangeMask(Mat roiBgr, int sMin, int vMin, int labAMin, double rgRatioMin, int rbDiffMin)
    {
        var hsv = new Mat();
        var lab = new Mat();
        Cv2.CvtColor(roiBgr, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.CvtColor(roiBgr, lab, ColorConversionCodes.BGR2Lab);

        int rows = roiBgr.Rows;
        int cols = roiBgr.Cols;
        var mask = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));

        Mat? bgrOwned = roiBgr.IsContinuous() ? null : roiBgr.Clone();
        Mat? hsvOwned = hsv.IsContinuous() ? null : hsv.Clone();
        Mat? labOwned = lab.IsContinuous() ? null : lab.Clone();
        try
        {
            Mat bgrCont = bgrOwned ?? roiBgr;
            Mat hsvCont = hsvOwned ?? hsv;
            Mat labCont = labOwned ?? lab;

            unsafe
            {
                byte* pBgr = bgrCont.DataPointer;
                byte* pHsv = hsvCont.DataPointer;
                byte* pLab = labCont.DataPointer;
                byte* pMask = mask.DataPointer;

                int total = rows * cols;
                for (int i = 0; i < total; i++)
                {
                    int idx = i * 3;
                    byte hVal = pHsv[idx];
                    if (hVal > 21 && hVal < 176) continue;
                    byte sVal = pHsv[idx + 1];
                    if (sVal < sMin) continue;
                    byte vVal = pHsv[idx + 2];
                    if (vVal < vMin) continue;
                    byte aVal = pLab[idx + 1];
                    if (aVal < labAMin) continue;

                    byte b = pBgr[idx];
                    byte g = pBgr[idx + 1];
                    byte r = pBgr[idx + 2];
                    if (r - b < rbDiffMin) continue;
                    if (r < g * rgRatioMin) continue;

                    pMask[i] = 255;
                }
            }
        }
        finally
        {
            bgrOwned?.Dispose();
            hsvOwned?.Dispose();
            labOwned?.Dispose();
        }

        return (mask, hsv, lab);
    }

    private static MapOrangeArrowInfo? FindLocalOrangeArrow(
        Mat frameBgr, Rect plate, double scale, bool applyHudMask, bool excludeAvatarCore = false)
    {
        int h = frameBgr.Rows;
        int w = frameBgr.Cols;

        double pcx = plate.X + plate.Width * 0.5;
        double pcy = plate.Y + plate.Height * 0.5;
        int dxRad = Math.Max((int)Math.Round(55.0 * scale), (int)Math.Round(plate.Height * 2.8));
        int dyMin = (int)Math.Round(plate.Height * 0.20);
        int dyMax = Math.Max((int)Math.Round(95.0 * scale), (int)Math.Round(plate.Height * 4.8));

        int x1 = Math.Max(0, (int)Math.Round(pcx) - dxRad);
        int x2 = Math.Min(w, (int)Math.Round(pcx) + dxRad);
        int y1 = Math.Max(0, (int)Math.Round(pcy) + dyMin);
        int y2 = Math.Min(h, (int)Math.Round(pcy) + dyMax);
        // Labels remain useful near the bottom edge, but orange UI triangles
        // in the tab band cannot establish a player heading.
        if (applyHudMask) y2 = Math.Min(y2, (int)Math.Floor(h * 0.684));
        if (x2 - x1 < 8 || y2 - y1 < 8)
            return null;

        var roiRect = new Rect(x1, y1, x2 - x1, y2 - y1);
        using var roi = new Mat(frameBgr, roiRect);
        using var validMask = BuildValidMask(h, w, applyHudMask);
        using var validRoi = new Mat(validMask, roiRect);
        var playerHint = new Point2d(pcx, pcy + 47.0 * scale);
        double minOrbitDist = excludeAvatarCore ? 12.0 * scale : 0.0;

        // Pass 0: High-brightness orange pass separates the luminous arrow (V~245) from adjacent
        // dark-brown pond walls, wooden fences, or cliff rims (V~70-115) before dimmer vignette fallbacks.
        var (brightMask, hsv0, lab0) = SegmentOrangeMask(roi, sMin: 165, vMin: 155, labAMin: 148, rgRatioMin: 1.36, rbDiffMin: 80);
        using (brightMask)
        using (hsv0)
        using (lab0)
        {
            Cv2.BitwiseAnd(brightMask, validRoi, brightMask);
            var brightFound = SearchOrangeInMask(roi, brightMask, hsv0, lab0, x1, y1, scale, playerHint, strict: false, relaxedBlur: false, minOrbitDist: minOrbitDist);
            if (brightFound is not null)
                return brightFound;
        }

        // Pass 1: Standard vignette-invariant orange arrow
        var (omaskRaw, hsv, lab) = SegmentOrangeMask(roi, sMin: 138, vMin: 40, labAMin: 139, rgRatioMin: 1.36, rbDiffMin: 38);
        using (omaskRaw)
        using (hsv)
        using (lab)
        {
            Cv2.BitwiseAnd(omaskRaw, validRoi, omaskRaw);
            var found = SearchOrangeInMask(roi, omaskRaw, hsv, lab, x1, y1, scale, playerHint, strict: false, relaxedBlur: false, minOrbitDist: minOrbitDist);
            if (found is not null)
                return found;

            int kClose = Math.Max(3, ((int)Math.Round(3.0 * scale)) | 1);
            using var ker = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kClose, kClose));
            using var closed = new Mat();
            Cv2.MorphologyEx(omaskRaw, closed, MorphTypes.Close, ker);
            found = SearchOrangeInMask(roi, closed, hsv, lab, x1, y1, scale, playerHint, strict: false, relaxedBlur: false, minOrbitDist: minOrbitDist);
            if (found is not null)
                return found;
        }

        // Pass 2: Extreme-blur edge fallback (handles heavy DOF blur at bottom/right map edges)
        var (blurMask, hsv2, lab2) = SegmentOrangeMask(roi, sMin: 105, vMin: 35, labAMin: 134, rgRatioMin: 1.24, rbDiffMin: 26);
        Cv2.BitwiseAnd(blurMask, validRoi, blurMask);
        using (blurMask)
        using (hsv2)
        using (lab2)
        {
            var blurred = SearchOrangeInMask(roi, blurMask, hsv2, lab2, x1, y1, scale, playerHint, strict: false, relaxedBlur: true, minOrbitDist: minOrbitDist);
            if (blurred is not null)
                return blurred;

            // At low render scale, antialiased orange marker pixels can bridge into the
            // avatar/scene directly above it. Preserve the same chroma and geometry gates,
            // but split one-pixel bridges before the final local-arrow search.
            int kOpen = Math.Max(3, ((int)Math.Round(3.0 * scale)) | 1);
            using var ker = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kOpen, kOpen));
            using var opened = new Mat();
            Cv2.MorphologyEx(blurMask, opened, MorphTypes.Open, ker);
            return SearchOrangeInMask(roi, opened, hsv2, lab2, x1, y1, scale, playerHint, strict: false, relaxedBlur: true, minOrbitDist: minOrbitDist);
        }
    }

    private static MapOrangeArrowInfo? SearchOrangeInMask(
        Mat roiBgr,
        Mat omask,
        Mat hsv,
        Mat lab,
        int ox,
        int oy,
        double scale,
        Point2d? playerHint,
        bool strict,
        bool relaxedBlur,
        double minOrbitDist = 0.0)
    {
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int num = Cv2.ConnectedComponentsWithStats(omask, labels, stats, centroids, PixelConnectivity.Connectivity8);
        if (num <= 1) return null;

        MapOrangeArrowInfo? best = null;
        double bestScore = -1.0;

        for (int i = 1; i < num; i++)
        {
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            double minA = (strict ? 220.0 : (relaxedBlur ? 90.0 : 130.0)) * scale * scale;
            double maxA = (strict ? 1600.0 : 2600.0) * scale * scale;
            if (area < Math.Max(20.0, minA) || area > maxA)
                continue;

            int bx = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int by = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int bw = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int bh = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            var subRect = new Rect(bx, by, bw, bh);

            using var subLabels = new Mat(labels, subRect);
            using var comp = new Mat();
            Cv2.Compare(subLabels, new Scalar(i), comp, CmpType.EQ);

            var info = ExtractOrangeArrow(
                roiBgr, comp, subRect, ox, oy, hsv, lab, scale, playerHint, strict, relaxedBlur);
            if (info is null) continue;

            double score = info.Confidence;
            if (playerHint is { } hint)
            {
                double dist = double.Hypot(info.Centroid.X - hint.X, info.Centroid.Y - hint.Y);
                if (minOrbitDist > 0.0 && dist < minOrbitDist)
                    continue;
                double distScore = Math.Max(0.0, 1.0 - dist / Math.Max(1.0, 65.0 * scale));
                score = 0.65 * info.Confidence + 0.35 * distScore;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = info;
            }
        }

        return best;
    }

    private static List<MapOrangeArrowInfo> FindGlobalOrangeArrows(Mat frameBgr, Mat validMask, double scale)
    {
        var results = new List<MapOrangeArrowInfo>();
        var (omask, hsv, lab) = SegmentOrangeMask(frameBgr, sMin: 170, vMin: 40, labAMin: 146, rgRatioMin: 1.36, rbDiffMin: 38);
        using (omask)
        using (hsv)
        using (lab)
        {
            Cv2.BitwiseAnd(omask, validMask, omask);
            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            int num = Cv2.ConnectedComponentsWithStats(omask, labels, stats, centroids, PixelConnectivity.Connectivity8);

            double minA = Math.Max(20.0, 220.0 * scale * scale);
            double maxA = 1600.0 * scale * scale;

            for (int i = 1; i < num; i++)
            {
                int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                if (area < minA || area > maxA) continue;

                int bx = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
                int by = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
                int bw = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
                int bh = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
                var subRect = new Rect(bx, by, bw, bh);

                using var subLabels = new Mat(labels, subRect);
                using var comp = new Mat();
                Cv2.Compare(subLabels, new Scalar(i), comp, CmpType.EQ);

                var info = ExtractOrangeArrow(
                    frameBgr, comp, subRect, 0, 0, hsv, lab, scale, playerHint: null, strict: true, relaxedBlur: false);
                if (info is not null && info.Confidence >= 0.72)
                    results.Add(info);
            }
        }
        return results;
    }

    private static MapOrangeArrowInfo? ExtractOrangeArrow(
        Mat roiBgr,
        Mat compMask,
        Rect compRectInRoi,
        int ox,
        int oy,
        Mat hsv,
        Mat lab,
        double scale,
        Point2d? playerHint,
        bool strict,
        bool relaxedBlur)
    {
        Cv2.FindContours(compMask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) return null;

        Point[] cnt = contours[0];
        double cntArea = Cv2.ContourArea(cnt);
        for (int k = 1; k < contours.Length; k++)
        {
            double a = Cv2.ContourArea(contours[k]);
            if (a > cntArea) { cntArea = a; cnt = contours[k]; }
        }

        Point[] hull = Cv2.ConvexHull(cnt);
        double hullArea = Cv2.ContourArea(hull);
        if (hullArea <= 1.0) return null;

        double solidity = cntArea / hullArea;
        double minSol = strict ? 0.80 : (relaxedBlur ? 0.65 : 0.70);
        if (solidity < minSol) return null;

        int area = Cv2.CountNonZero(compMask);
        var minRect = Cv2.MinAreaRect(cnt);
        double rectFill = area / Math.Max(1.0, (double)minRect.Size.Width * minRect.Size.Height);
        double maxRectFill = strict ? 0.75 : (relaxedBlur ? 0.88 : 0.82);
        if (rectFill > maxRectFill) return null;

        // Collect foreground pixels in component-local coords for PCA + 3rd-moment skewness
        var xs = new List<double>(area);
        var ys = new List<double>(area);
        Mat? compOwned = compMask.IsContinuous() ? null : compMask.Clone();
        try
        {
            Mat cont = compOwned ?? compMask;
            int rows = cont.Rows;
            int cols = cont.Cols;
            unsafe
            {
                byte* p = cont.DataPointer;
                for (int r = 0; r < rows; r++)
                {
                    byte* row = p + r * cols;
                    for (int c = 0; c < cols; c++)
                    {
                        if (row[c] != 0)
                        {
                            xs.Add(c);
                            ys.Add(r);
                        }
                    }
                }
            }
        }
        finally
        {
            compOwned?.Dispose();
        }

        if (xs.Count < 10) return null;

        double meanX = xs.Average();
        double meanY = ys.Average();
        double sxx = 0, syy = 0, sxy = 0;
        for (int k = 0; k < xs.Count; k++)
        {
            double dx = xs[k] - meanX;
            double dy = ys[k] - meanY;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }
        sxx /= xs.Count;
        syy /= xs.Count;
        sxy /= xs.Count;

        // Analytic 2x2 symmetric eigendecomposition -> minor eigenvector (smallest eigenvalue) is triangle altitude!
        double trace = sxx + syy;
        double disc = Math.Sqrt(Math.Max(0.0, (sxx - syy) * (sxx - syy) + 4.0 * sxy * sxy));
        double lambdaMin = 0.5 * (trace - disc);

        double minVx, minVy;
        if (Math.Abs(sxy) > 1e-9)
        {
            minVx = lambdaMin - syy;
            minVy = sxy;
        }
        else if (sxx <= syy)
        {
            minVx = 1.0;
            minVy = 0.0;
        }
        else
        {
            minVx = 0.0;
            minVy = 1.0;
        }
        double norm = double.Hypot(minVx, minVy);
        if (norm < 1e-9) return null;
        minVx /= norm;
        minVy /= norm;
        double majVx = -minVy;
        double majVy = minVx;

        var projMinor = new double[xs.Count];
        double minP = double.MaxValue, maxP = double.MinValue;
        double minMaj = double.MaxValue, maxMaj = double.MinValue;
        double m3 = 0, m2 = 0;
        for (int k = 0; k < xs.Count; k++)
        {
            double dx = xs[k] - meanX;
            double dy = ys[k] - meanY;
            double pm = dx * minVx + dy * minVy;
            double pj = dx * majVx + dy * majVy;
            projMinor[k] = pm;
            if (pm < minP) minP = pm;
            if (pm > maxP) maxP = pm;
            if (pj < minMaj) minMaj = pj;
            if (pj > maxMaj) maxMaj = pj;
            m2 += pm * pm;
            m3 += pm * pm * pm;
        }

        double baseLen = maxMaj - minMaj;
        double heightLen = maxP - minP;
        if (heightLen < 3.0 || baseLen < 4.0) return null;

        double aspectSep = baseLen / heightLen;
        double minAsp = relaxedBlur ? 1.00 : 1.12;
        if (aspectSep < minAsp || aspectSep > 3.20) return null;

        double skew = m3 / xs.Count;
        double stdMinor = Math.Sqrt(Math.Max(1e-9, m2 / xs.Count));
        double normSkew = Math.Abs(skew) / Math.Max(1e-6, stdMinor * stdMinor * stdMinor);
        if (strict && normSkew < 0.22) return null;

        if (skew < 0.0)
        {
            minVx = -minVx;
            minVy = -minVy;
            for (int k = 0; k < projMinor.Length; k++) projMinor[k] = -projMinor[k];
        }

        double cx = meanX + compRectInRoi.X + ox;
        double cy = meanY + compRectInRoi.Y + oy;

        // Cross-check minor-axis sign against nameplate/player-center hint
        if (playerHint is { } hint)
        {
            double vx = cx - hint.X;
            double vy = cy - hint.Y;
            double vnorm = double.Hypot(vx, vy);
            if (vnorm > 4.0 * scale)
            {
                double dot = (vx * minVx + vy * minVy) / vnorm;
                if (dot < -0.25)
                {
                    minVx = -minVx;
                    minVy = -minVy;
                    for (int k = 0; k < projMinor.Length; k++) projMinor[k] = -projMinor[k];
                }
            }
        }

        // Tip = average of top 5% points along +minor
        var sortedPm = (double[])projMinor.Clone();
        Array.Sort(sortedPm);
        double tipThresh = sortedPm[(int)Math.Clamp(sortedPm.Length * 0.95, 0, sortedPm.Length - 1)];
        double tipSumX = 0, tipSumY = 0;
        int tipCnt = 0;
        for (int k = 0; k < xs.Count; k++)
        {
            if (projMinor[k] >= tipThresh)
            {
                tipSumX += xs[k];
                tipSumY += ys[k];
                tipCnt++;
            }
        }
        double tx = (tipCnt > 0 ? tipSumX / tipCnt : meanX) + compRectInRoi.X + ox;
        double ty = (tipCnt > 0 ? tipSumY / tipCnt : meanY) + compRectInRoi.Y + oy;
        double facingAngle = Math.Atan2(minVy, minVx) * (180.0 / Math.PI);

        using var subHsv = new Mat(hsv, compRectInRoi);
        using var subLab = new Mat(lab, compRectInRoi);
        var meanHsv = Cv2.Mean(subHsv, compMask);
        var meanLab = Cv2.Mean(subLab, compMask);

        if (strict && meanHsv.Val0 > 16.0 && meanHsv.Val0 < 175.0)
            return null;

        // Measure local edge sharpness around arrow to detect heavy DOF blur near map boundary
        double sharpness = MeasureArrowSharpness(roiBgr, compRectInRoi);
        bool isBlurred = relaxedBlur || sharpness < 18.0 || meanHsv.Val2 < 78.0;

        double solScore = Math.Clamp((solidity - 0.65) / 0.30, 0.0, 1.0);
        double satScore = Math.Clamp((meanHsv.Val1 - 125.0) / 85.0, 0.0, 1.0);
        double labScore = Math.Clamp((meanLab.Val1 - 135.0) / 25.0, 0.0, 1.0);
        double conf = 0.40 * solScore + 0.35 * satScore + 0.25 * labScore;
        if (relaxedBlur) conf *= 0.80;

        return new MapOrangeArrowInfo(
            new Rect(compRectInRoi.X + ox, compRectInRoi.Y + oy, compRectInRoi.Width, compRectInRoi.Height),
            new Point2d(cx, cy),
            new Point2d(tx, ty),
            new Point2d(minVx, minVy),
            facingAngle,
            area,
            baseLen,
            heightLen,
            solidity,
            meanHsv.Val0,
            meanHsv.Val1,
            meanHsv.Val2,
            meanLab.Val1,
            sharpness,
            isBlurred,
            conf);
    }

    private static double MeasureArrowSharpness(Mat roiBgr, Rect compRect)
    {
        int pad = 4;
        int x1 = Math.Max(0, compRect.X - pad);
        int y1 = Math.Max(0, compRect.Y - pad);
        int x2 = Math.Min(roiBgr.Cols, compRect.X + compRect.Width + pad);
        int y2 = Math.Min(roiBgr.Rows, compRect.Y + compRect.Height + pad);
        if (x2 - x1 < 6 || y2 - y1 < 6) return 0.0;

        using var patch = new Mat(roiBgr, new Rect(x1, y1, x2 - x1, y2 - y1));
        using var gray = new Mat();
        Cv2.CvtColor(patch, gray, ColorConversionCodes.BGR2GRAY);
        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1, 3);
        using var mag = new Mat();
        Cv2.Magnitude(gx, gy, mag);
        Cv2.MinMaxLoc(mag, out _, out double maxGrad);
        // Mean gradient scaled down (Sobel 3x3 factor ~4); sharp arrows yield >25, heavily blurred <16
        return (Cv2.Mean(mag).Val0 + maxGrad * 0.15) * 0.25;
    }

    private static Point2d EstimatePlayerCenter(Rect plate, MapOrangeArrowInfo orange, double scale)
    {
        double rOrbit = 0.56 * orange.BaseLen;
        double paX = orange.Centroid.X - rOrbit * orange.FacingVec.X;
        double paY = orange.Centroid.Y - rOrbit * orange.FacingVec.Y;

        double ppX = plate.X + plate.Width * 0.5;
        double ppY = plate.Y + plate.Height * 0.5 + 47.0 * scale;

        if (double.Hypot(paX - ppX, paY - ppY) <= 18.0 * scale)
            return new Point2d(0.70 * paX + 0.30 * ppX, 0.70 * paY + 0.30 * ppY);

        return new Point2d(paX, paY);
    }

    private static MapWhiteArrowInfo? FindLocalWhiteArrow(
        Rect plate,
        Mat creamMask,
        List<StrokeBlob> strokeBlobs,
        double scale)
    {
        double hx = Math.Max(14.0, 38.0 * scale);
        double hy = Math.Max(16.0, 42.0 * scale);

        double minA = Math.Max(10.0, 35.0 * scale * scale);
        double maxA = 230.0 * scale * scale;
        double minD = Math.Max(3.0, 5.0 * scale);
        double maxD = 24.0 * scale;

        double pcx = plate.X + plate.Width * 0.5;
        double pcy = plate.Y + plate.Height * 0.5;
        int px2 = plate.X + plate.Width;
        int py2 = plate.Y + plate.Height;

        MapWhiteArrowInfo? best = null;
        double bestScore = -1.0;

        foreach (var b in strokeBlobs)
        {
            if (b.Area < minA || b.Area > maxA) continue;
            if (b.StrokeRatio < 0.55) continue;
            if (Math.Min(b.W, b.H) < minD || Math.Max(b.W, b.H) > maxD) continue;

            double bcx = b.X + b.W * 0.5;
            double bcy = b.Y + b.H * 0.5;

            // Must lie strictly outside the nameplate bounding box
            if (bcx >= plate.X - 1 && bcx <= px2 + 1 && bcy >= plate.Y - 1 && bcy <= py2 + 1)
                continue;

            double gapX = Math.Max(0.0, Math.Max(plate.X - (b.X + b.W), b.X - px2));
            double gapY = Math.Max(0.0, Math.Max(plate.Y - (b.Y + b.H), b.Y - py2));
            if (gapX > hx || gapY > hy) continue;
            if (gapX > 0.65 * hx && gapY > 0.65 * hy) continue;

            double fillRatio = b.Area / Math.Max(1.0, (double)(b.W * b.H));
            if (fillRatio < 0.42 || fillRatio > 0.88) continue;

            using var subMask = new Mat(creamMask, new Rect(b.X, b.Y, b.W, b.H));
            Cv2.FindContours(subMask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            if (contours.Length == 0) continue;

            Point[] cnt = contours.OrderByDescending(c => Cv2.ContourArea(c)).First();
            double hullArea = Cv2.ContourArea(Cv2.ConvexHull(cnt));
            if (hullArea <= 1.0) continue;
            double solidity = Cv2.ContourArea(cnt) / hullArea;
            if (solidity < 0.76) continue;

            double dx = bcx - pcx;
            double dy = bcy - pcy;
            double dist = double.Hypot(dx, dy);
            if (dist < 4.0 * scale) continue;

            double ux = dx / dist;
            double uy = dy / dist;
            double angleDeg = Math.Atan2(uy, ux) * (180.0 / Math.PI);
            string cardinal = AngleToCardinal8(angleDeg);

            double alignBonus = 0.0;
            if (Math.Abs(dx) <= 0.45 * plate.Width + 8.0 * scale && gapY > 0)
                alignBonus = 0.20;
            else if (Math.Abs(dy) <= 0.60 * plate.Height + 6.0 * scale && gapX > 0)
                alignBonus = 0.20;

            double conf = Math.Min(1.0, 0.40 * Math.Min(1.0, solidity) + 0.35 * Math.Min(1.0, b.StrokeRatio) + alignBonus);
            double rankScore = conf - 0.004 * (dist / Math.Max(0.3, scale));
            if (rankScore > bestScore)
            {
                bestScore = rankScore;
                best = new MapWhiteArrowInfo(
                    new Rect(b.X, b.Y, b.W, b.H),
                    new Point2d(bcx, bcy),
                    new Point2d(ux, uy),
                    angleDeg,
                    cardinal,
                    b.Area,
                    solidity,
                    b.StrokeRatio,
                    conf);
            }
        }

        return best;
    }

    private static string? ReadNameplateCrop(Mat frameBgr, Rect plate, double scale, IOcrEngine ocrEngine)
    {
        int padX = Math.Max(5, (int)Math.Round(7.0 * scale));
        int padY = Math.Max(4, (int)Math.Round(5.0 * scale));
        int x1 = Math.Max(0, plate.X - padX);
        int y1 = Math.Max(0, plate.Y - padY);
        int x2 = Math.Min(frameBgr.Cols, plate.X + plate.Width + padX);
        int y2 = Math.Min(frameBgr.Rows, plate.Y + plate.Height + padY);
        if (x2 - x1 < 4 || y2 - y1 < 4) return null;

        using var crop = new Mat(frameBgr, new Rect(x1, y1, x2 - x1, y2 - y1));
        Mat input = crop;
        Mat? resized = null;
        try
        {
            if (crop.Rows < 32)
            {
                double factor = 36.0 / crop.Rows;
                resized = new Mat();
                Cv2.Resize(crop, resized, new Size(), factor, factor, InterpolationFlags.Cubic);
                input = resized;
            }
            string raw = ocrEngine.Recognize(input)?.Trim() ?? string.Empty;
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch
        {
            return null;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    internal static MapPlayerDetection? SelectPrimary(
        List<MapPlayerDetection> detections,
        string? targetName,
        double scale,
        bool requireBlueLocalNameplate)
    {
        if (detections.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(targetName))
        {
            string norm = targetName.Trim();
            var exact = detections
                .Where(d => !string.IsNullOrWhiteSpace(d.NameText) &&
                            (string.Equals(d.NameText!.Trim(), norm, StringComparison.OrdinalIgnoreCase) ||
                             d.NameText.Contains(norm, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(d => d.State == MapPlayerLocateState.InView)
                .ThenByDescending(d => d.Confidence)
                .FirstOrDefault();
            if (exact is not null) return exact;

            MapPlayerDetection? bestFuzzy = null;
            double bestRatio = 0.0;
            foreach (var d in detections)
            {
                if (string.IsNullOrWhiteSpace(d.NameText)) continue;
                double ratio = NameSimilarity(norm, d.NameText.Trim());
                if (ratio >= 0.60 && ratio > bestRatio)
                {
                    bestRatio = ratio;
                    bestFuzzy = d;
                }
            }
            if (bestFuzzy is not null) return bestFuzzy;

            // Off-screen indicators carry the local-player-only white arrow and frequently clip
            // their leading/trailing characters against the left/right viewport edge (e.g. "杏菜" from "八奈見杏菜").
            var clippedOffScreen = detections
                .Where(d => d.State == MapPlayerLocateState.OffScreen &&
                            d.WhiteArrow is not null &&
                            !string.IsNullOrWhiteSpace(d.NameText) &&
                            CountReadableNameChars(d.NameText) >= 2 &&
                            norm.Contains(d.NameText!.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.NameText!.Trim().Length)
                .ThenByDescending(d => d.Confidence)
                .FirstOrDefault();
            if (clippedOffScreen is not null) return clippedOffScreen;

            if (requireBlueLocalNameplate ||
                detections.Any(d => !string.IsNullOrWhiteSpace(d.NameText)) ||
                detections.All(d => d.Source == "global_orange_fallback"))
                return null;
        }

        // On global clients where the local player uses a blue nameplate alongside cream NPC labels,
        // prefer the unique blue label if present; on CN clients all nameplates are cream-white,
        // so preserve standard nameplate-anchor selection unless strict blue-only mode is requested.
        var blueLocal = detections
            .Where(d => d.BlueNameplatePixels >= 35 * scale * scale && d.NameplateBBox is not null)
            .ToArray();
        if (blueLocal.Length == 1)
            return blueLocal[0];
        if (requireBlueLocalNameplate || blueLocal.Length > 1 ||
            (detections.Count > 1 && detections.All(d => d.OrangeArrow is null && d.WhiteArrow is null)))
            return null;

        // The white directional marker belongs to the local player, even with a visible NPC label.
        var edge = detections.Where(d => d.State == MapPlayerLocateState.OffScreen && d.WhiteArrow is not null)
            .OrderByDescending(d => d.Confidence).FirstOrDefault();
        if (edge is not null) return edge;

        return detections
            .OrderByDescending(d => d.State == MapPlayerLocateState.InView)
            .ThenByDescending(d => d.Source == "nameplate_anchor")
            .ThenByDescending(d => d.Confidence)
            .First();
    }

    // Normalized Levenshtein distance keeps each OCR character aligned to at most one target character.
    internal static double NameSimilarity(string target, string observed)
    {
        if (string.IsNullOrEmpty(target) && string.IsNullOrEmpty(observed))
            return 1.0;
        if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(observed))
            return 0.0;

        var costs = Enumerable.Range(0, target.Length + 1).ToArray();
        for (int i = 1; i <= observed.Length; i++)
        {
            int diagonal = costs[0];
            costs[0] = i;
            char current = char.ToUpperInvariant(observed[i - 1]);
            for (int j = 1; j <= target.Length; j++)
            {
                int above = costs[j];
                int substitution = diagonal + (current == char.ToUpperInvariant(target[j - 1]) ? 0 : 1);
                costs[j] = Math.Min(substitution, 1 + Math.Min(above, costs[j - 1]));
                diagonal = above;
            }
        }
        return 1.0 - costs[^1] / (double)Math.Max(target.Length, observed.Length);
    }

    private static int CountReadableNameChars(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int count = 0;
        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch) || (ch >= 0x4E00 && ch <= 0x9FFF))
                count++;
        }
        return count;
    }

    private static bool IsNearEdge(Point2d pos, int w, int h)
    {
        double nx = pos.X / Math.Max(1, w);
        double ny = pos.Y / Math.Max(1, h);
        return nx < 0.22 || nx > 0.78 || ny < 0.20 || ny > 0.60;
    }

    public static string AngleToCardinal8(double angleDeg)
    {
        string[] dirs = ["RIGHT", "DOWN_RIGHT", "DOWN", "DOWN_LEFT", "LEFT", "UP_LEFT", "UP", "UP_RIGHT"];
        double mod = ((angleDeg % 360.0) + 360.0) % 360.0;
        int idx = (int)Math.Round(mod / 45.0) % 8;
        return dirs[idx];
    }
}
