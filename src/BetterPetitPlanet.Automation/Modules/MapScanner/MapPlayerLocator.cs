using BetterPetitPlanet.Core.Config;
using System.Diagnostics;
using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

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
    double CVTimeMs,
    double OCRTimeMs,
    int FrameWidth,
    int FrameHeight);

/// <summary>
/// Fast, resolution-independent player locator for Petit Planet's M world map.
/// Combines 2D UI cream-white + dark-brown-stroke nameplate anchoring, vignette-invariant
/// chrominance orange-arrow localization (with blurred-edge fallback), 2D off-screen white-arrow
/// direction estimation, and optional crop-only name verification.
/// </summary>
public static partial class MapPlayerLocator
{
    private const double RefHeight = 1080.0;

    // Fixed M-map HUD exclusion regions (normalized 0..1)
    private static readonly AnchoredRect[] HUDExcludeRects =
    [
        new(0, 0, .245, .095, AnchorMode.TopLeft),
        new(0, 0, .28, .095, AnchorMode.TopRight),
        new(0, .25, .065, .43, AnchorMode.TopLeft),
        new(.03, .21, .36, .115, AnchorMode.BottomLeft),
        new(0, .785, 1, .215, AnchorMode.Stretch)
    ];

    public static MapPlayerLocateFrameResult Locate(
        Mat frameBGR,
        string? targetName = null,
        Func<Rect, string?>? readName = null,
        bool applyHUDMask = true,
        VisionThresholds? thresholds = null, NameplateColor color = NameplateColor.White)
    {
        if (frameBGR is null || !SceneStateDetector.InspectMap(frameBGR, thresholds ?? VisionThresholds.Empty).IsMap)
            return new MapPlayerLocateFrameResult(MapPlayerLocateState.NotFound, null, Array.Empty<MapPlayerDetection>(), 0, 0, 0, 0, 0);

        var swCV = Stopwatch.StartNew();
        int h = frameBGR.Rows;
        int w = frameBGR.Cols;
        double scale = h / RefHeight;
        thresholds ??= VisionThresholds.Empty;

        using var validMask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        if (applyHUDMask)
        {
            foreach (var region in HUDExcludeRects)
            {
                var box = CoordinateMapper.ToClientPixels(region, new(w, h));
                if (!box.IsEmpty)
                    Cv2.Rectangle(validMask, new Rect(box.X, box.Y, box.Width, box.Height), Scalar.All(0), -1);
            }
        }
        int margin = (int)Math.Ceiling(.005 * w);
        Cv2.Rectangle(validMask, new Rect(0, 0, margin, h), Scalar.All(0), -1);
        Cv2.Rectangle(validMask, new Rect(w - margin, 0, margin, h), Scalar.All(0), -1);
        var plates = DetectNameplateCandidates(frameBGR, validMask, scale, thresholds, NameplateProfile.For(color));

        var detections = new List<MapPlayerDetection>();
        foreach (var plate in plates)
        {
            var orange = FindLocalOrangeArrow(frameBGR, validMask, plate, scale, thresholds);
            if (orange is not null)
            {
                var playerPos = EstimatePlayerCenter(plate, orange, scale);
                bool nearEdge = IsNearEdge(playerPos, w, h) || orange.IsBlurred;
                double conf = Math.Min(1.0, 0.55 + 0.45 * orange.Confidence);
                detections.Add(new MapPlayerDetection
                {
                    State = MapPlayerLocateState.InView,
                    PlayerPos = playerPos,
                    NameplateBBox = plate,
                    OrangeArrow = orange,
                    Confidence = conf,
                    Source = orange.IsBlurred ? "nameplate_blur_edge" : "nameplate_anchor",
                    IsNearViewportEdge = nearEdge
                });
                continue;
            }

            var white = FindLocalWhiteArrow(frameBGR, validMask, plate, scale, thresholds);
            if (white is not null)
            {
                double conf = Math.Min(1.0, 0.50 + 0.50 * white.Confidence);
                detections.Add(new MapPlayerDetection
                {
                    State = MapPlayerLocateState.OffScreen,
                    PlayerPos = new Point2d(plate.X + plate.Width * 0.5, plate.Y + plate.Height * 0.5),
                    NameplateBBox = plate,
                    WhiteArrow = white,
                    Confidence = conf,
                    Source = "nameplate_anchor",
                    IsNearViewportEdge = true
                });
            }
        }

        // Fall back to strictly shaped global arrows when there is no in-view nameplate.
        bool hasInView = detections.Any(d => d.State == MapPlayerLocateState.InView);
        if (!hasInView)
        {
            var globalArrows = FindGlobalOrangeArrows(frameBGR, validMask, scale, thresholds);
            foreach (var ga in globalArrows)
            {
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

        swCV.Stop();
        var swOCR = Stopwatch.StartNew();

        if (readName is not null)
        {
            foreach (var detection in detections)
                if (detection.NameplateBBox is { } bounds)
                    detection.NameText = readName(bounds);
        }

        swOCR.Stop();

        var primary = SelectPrimary(detections, targetName);
        var state = primary?.State ?? MapPlayerLocateState.NotFound;

        return new MapPlayerLocateFrameResult(
            state,
            primary,
            detections,
            plates.Count,
            swCV.Elapsed.TotalMilliseconds,
            swOCR.Elapsed.TotalMilliseconds,
            w,
            h);
    }

    private static MapPlayerDetection? SelectPrimary(List<MapPlayerDetection> detections, string? targetName)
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

            return null;
        }

        return detections
            .OrderByDescending(d => d.State == MapPlayerLocateState.InView)
            .ThenByDescending(d => d.Source == "nameplate_anchor")
            .ThenByDescending(d => d.Confidence)
            .First();
    }

    // Normalized Levenshtein distance keeps each OCR character aligned to at most one target character.
    private static double NameSimilarity(string target, string observed)
    {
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
