using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public enum GameToolKind
{
    Unknown = 0,
    Hand = 1,
    Axe = 2,
    FishingRod = 3,
    WateringCan = 4,
    BugNet = 5,
    BeachClamp = 6,
    Pickaxe = 7,
    Shovel = 8,
    Empty = 9
}

public sealed record ToolWheelSlotObservation(
    int SlotIndex,
    int CenterX,
    int CenterY,
    double CreamRatio,
    double HighlightRatio,
    GameToolKind MatchedTool,
    double MatchScore);

public sealed record ToolWheelStateSnapshot(
    bool IsWheelOpen,
    int VisibleSlotCount,
    int HighlightedSlotIndex,
    IReadOnlyList<ToolWheelSlotObservation> Slots);

public sealed record HudToolObservation(
    bool TabBadgeVisible,
    GameToolKind EquippedTool,
    double Confidence,
    double SilhouetteDensity);

/// <summary>
/// Resolution-independent (720p-normalized) vision analyzer for Petit Planet's 9-slot Tab tool wheel
/// and bottom-right equipped tool HUD. Extracts white silhouettes and dark glyphs resilient to sunlit snow,
/// grass, and night backgrounds.
/// </summary>
public sealed class ToolWheelVision
{
    public const int SlotCount = 9;
    public const double ReferenceHeight = 720.0;
    private static readonly Size NormalizedGlyphSize = new(48, 48);

    private readonly Dictionary<GameToolKind, Mat> _referenceGlyphs = new();

    public void RegisterReferenceGlyph(GameToolKind tool, Mat binaryMask)
    {
        if (tool == GameToolKind.Unknown || binaryMask is null || binaryMask.Empty())
            return;

        using var gray = binaryMask.Channels() > 1
            ? binaryMask.CvtColor(ColorConversionCodes.BGR2GRAY)
            : binaryMask.Clone();

        var resized = new Mat();
        Cv2.Resize(gray, resized, NormalizedGlyphSize, 0, 0, InterpolationFlags.Area);
        Cv2.Threshold(resized, resized, 127, 255, ThresholdTypes.Binary);

        if (_referenceGlyphs.TryGetValue(tool, out var prev))
            prev.Dispose();
        _referenceGlyphs[tool] = resized;
    }

    /// <summary>
    /// Computes the 9-slot circular wheel slot center in pixel coordinates for any resolution.
    /// Slot 0 is at 12 o'clock (-90 deg), stepping 40 deg clockwise.
    /// </summary>
    public static (int X, int Y) ComputeSlotCenter(int frameWidth, int frameHeight, int slotIndex)
    {
        int idx = ((slotIndex % SlotCount) + SlotCount) % SlotCount;
        double angleRad = (-90.0 + idx * (360.0 / SlotCount)) * Math.PI / 180.0;
        double radius = frameHeight * 0.252;
        int x = (int)Math.Round(frameWidth * 0.5 + radius * Math.Cos(angleRad));
        int y = (int)Math.Round(frameHeight * 0.5 + radius * Math.Sin(angleRad));
        return (Math.Clamp(x, 0, Math.Max(0, frameWidth - 1)), Math.Clamp(y, 0, Math.Max(0, frameHeight - 1)));
    }

    /// <summary>
    /// Computes the bottom-right HUD equipped-tool icon ROI using 720p-normalized bottom-right anchoring.
    /// Keeps exact aspect-invariant offset even on ultrawide monitors.
    /// </summary>
    public static Rect ComputeHudIconRoi(int frameWidth, int frameHeight)
    {
        double scale = Math.Max(0.25, frameHeight / ReferenceHeight);
        // Anchored to bottom-right: at 1280x720, icon box is ~(1193, 543, 52x56).
        int roiW = Math.Max(16, (int)Math.Round(52 * scale));
        int roiH = Math.Max(16, (int)Math.Round(56 * scale));
        int rightMargin = (int)Math.Round(35 * scale);
        int bottomMargin = (int)Math.Round(121 * scale);

        int x = Math.Clamp(frameWidth - rightMargin - roiW, 0, Math.Max(0, frameWidth - roiW));
        int y = Math.Clamp(frameHeight - bottomMargin - roiH, 0, Math.Max(0, frameHeight - roiH));
        return new Rect(x, y, Math.Min(roiW, frameWidth - x), Math.Min(roiH, frameHeight - y));
    }

    /// <summary>
    /// Computes the bottom-right Tab badge ROI anchored to bottom-right at 720p scale.
    /// </summary>
    public static Rect ComputeTabBadgeRoi(int frameWidth, int frameHeight)
    {
        double scale = Math.Max(0.25, frameHeight / ReferenceHeight);
        int roiW = Math.Max(16, (int)Math.Round(42 * scale));
        int roiH = Math.Max(10, (int)Math.Round(20 * scale));
        int rightMargin = (int)Math.Round(40 * scale);
        int bottomMargin = (int)Math.Round(101 * scale);

        int x = Math.Clamp(frameWidth - rightMargin - roiW, 0, Math.Max(0, frameWidth - roiW));
        int y = Math.Clamp(frameHeight - bottomMargin - roiH, 0, Math.Max(0, frameHeight - roiH));
        return new Rect(x, y, Math.Min(roiW, frameWidth - x), Math.Min(roiH, frameHeight - y));
    }

    /// <summary>
    /// Extracts crisp white silhouette mask (e.g., HUD white tool icon over dark circular badge).
    /// </summary>
    public static Mat ExtractWhiteSilhouette(Mat patchBgr)
    {
        using var resized = new Mat();
        Cv2.Resize(patchBgr, resized, NormalizedGlyphSize, 0, 0, InterpolationFlags.Area);
        using var hsv = new Mat();
        Cv2.CvtColor(resized, hsv, ColorConversionCodes.BGR2HSV);

        var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 200), new Scalar(180, 60, 255), mask);
        return mask;
    }

    /// <summary>
    /// Extracts dark brown/charcoal tool glyph inside a cream or yellow Tab wheel slot.
    /// </summary>
    public static Mat ExtractDarkGlyph(Mat patchBgr)
    {
        using var resized = new Mat();
        Cv2.Resize(patchBgr, resized, NormalizedGlyphSize, 0, 0, InterpolationFlags.Area);
        using var hsv = new Mat();
        Cv2.CvtColor(resized, hsv, ColorConversionCodes.BGR2HSV);

        var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 10, 12), new Scalar(55, 255, 165), mask);
        return mask;
    }

    /// <summary>
    /// Analyzes a BGR frame to detect whether the 9-slot Tab tool wheel is open,
    /// which slot is highlighted (yellow active state), and matches registered glyphs.
    /// </summary>
    public ToolWheelStateSnapshot DetectWheelState(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty())
            return new ToolWheelStateSnapshot(false, 0, -1, Array.Empty<ToolWheelSlotObservation>());

        int w = frameBgr.Width;
        int h = frameBgr.Height;
        int halfPatch = Math.Max(14, (int)Math.Round(h * 0.036));
        var observations = new List<ToolWheelSlotObservation>(SlotCount);

        int visibleSlots = 0;
        int highlightedIdx = -1;
        double bestHighlight = 0.0;

        using var hsv = new Mat();
        using var creamMask = new Mat();
        using var yellowMask = new Mat();

        for (int i = 0; i < SlotCount; i++)
        {
            var (cx, cy) = ComputeSlotCenter(w, h, i);
            int x0 = Math.Clamp(cx - halfPatch, 0, Math.Max(0, w - 1));
            int y0 = Math.Clamp(cy - halfPatch, 0, Math.Max(0, h - 1));
            int rw = Math.Clamp(cx + halfPatch - x0, 1, w - x0);
            int rh = Math.Clamp(cy + halfPatch - y0, 1, h - y0);

            using var patch = new Mat(frameBgr, new Rect(x0, y0, rw, rh));
            double area = Math.Max(1.0, rw * rh);

            Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(12, 8, 195), new Scalar(44, 85, 255), creamMask);
            Cv2.InRange(hsv, new Scalar(18, 115, 195), new Scalar(38, 255, 255), yellowMask);

            double creamRatio = Cv2.CountNonZero(creamMask) / area;
            double yellowRatio = Cv2.CountNonZero(yellowMask) / area;

            if (creamRatio >= 0.30 || yellowRatio >= 0.30)
                visibleSlots++;

            if (yellowRatio >= 0.30 && yellowRatio > bestHighlight)
            {
                bestHighlight = yellowRatio;
                highlightedIdx = i;
            }

            var (matchedTool, score) = MatchGlyphInternal(patch, isDarkGlyph: true);
            observations.Add(new ToolWheelSlotObservation(
                i, cx, cy, creamRatio, yellowRatio, matchedTool, score));
        }

        bool isOpen = visibleSlots >= 6 || (visibleSlots >= 4 && highlightedIdx >= 0);
        return new ToolWheelStateSnapshot(isOpen, visibleSlots, isOpen ? highlightedIdx : -1, observations);
    }

    /// <summary>
    /// Inspects the bottom-right HUD equipped tool icon using white-silhouette extraction.
    /// </summary>
    public HudToolObservation InspectHudTool(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty())
            return new HudToolObservation(false, GameToolKind.Unknown, 0.0, 0.0);

        var tabRect = ComputeTabBadgeRoi(frameBgr.Width, frameBgr.Height);
        using var tabPatch = new Mat(frameBgr, tabRect);
        using var tabWhite = ExtractWhiteSilhouette(tabPatch);
        double tabWhiteRatio = Cv2.CountNonZero(tabWhite) / Math.Max(1.0, tabWhite.Rows * tabWhite.Cols);
        bool tabVisible = tabWhiteRatio is >= 0.06 and <= 0.85;

        var iconRect = ComputeHudIconRoi(frameBgr.Width, frameBgr.Height);
        using var iconPatch = new Mat(frameBgr, iconRect);
        using var silhouette = ExtractWhiteSilhouette(iconPatch);
        double density = Cv2.CountNonZero(silhouette) / Math.Max(1.0, silhouette.Rows * silhouette.Cols);

        var (matched, score) = MatchMaskAgainstReferences(silhouette);
        return new HudToolObservation(tabVisible, matched, score, density);
    }

    private (GameToolKind Tool, double Score) MatchGlyphInternal(Mat patchBgr, bool isDarkGlyph)
    {
        if (_referenceGlyphs.Count == 0)
            return (GameToolKind.Unknown, 0.0);

        using var mask = isDarkGlyph ? ExtractDarkGlyph(patchBgr) : ExtractWhiteSilhouette(patchBgr);
        return MatchMaskAgainstReferences(mask);
    }

    private (GameToolKind Tool, double Score) MatchMaskAgainstReferences(Mat queryMask)
    {
        if (_referenceGlyphs.Count == 0)
            return (GameToolKind.Unknown, 0.0);

        GameToolKind bestTool = GameToolKind.Unknown;
        double bestScore = 0.0;
        double secondScore = 0.0;

        foreach (var (tool, refMask) in _referenceGlyphs)
        {
            double score = ComputeBinaryIoU(queryMask, refMask);
            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                bestTool = tool;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }

        if (bestScore < 0.42 || (bestScore - secondScore) < 0.06)
            return (GameToolKind.Unknown, bestScore);

        return (bestTool, bestScore);
    }

    public static double ComputeBinaryIoU(Mat a, Mat b)
    {
        if (a.Size() != b.Size() || a.Empty() || b.Empty())
            return 0.0;

        using var inter = new Mat();
        using var union = new Mat();
        Cv2.BitwiseAnd(a, b, inter);
        Cv2.BitwiseOr(a, b, union);

        int unionCount = Cv2.CountNonZero(union);
        if (unionCount == 0)
            return 0.0;

        return Cv2.CountNonZero(inter) / (double)unionCount;
    }

    public void Dispose()
    {
        foreach (var mat in _referenceGlyphs.Values)
            mat.Dispose();
        _referenceGlyphs.Clear();
    }
}
