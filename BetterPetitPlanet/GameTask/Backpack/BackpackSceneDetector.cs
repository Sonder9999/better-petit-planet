using System;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.AutoFishing;
using BetterPetitPlanet.GameTask.MapScanner;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Backpack;

public enum BackpackSceneState
{
    Unknown,
    WorldPlayable,
    Inventory,
    WorldMap,
    MenuOrConfig,
    DialogueOrNewSpecies,
    ToolWheelOpen
}

public readonly record struct BackpackSceneObservation(
    BackpackSceneState State,
    bool HasTopHud,
    bool InventoryPanelVisible,
    bool InventoryCloseVisible,
    bool MapCloseVisible,
    bool IsWorldMap,
    bool DialogueContourDetected,
    bool CenterPanelVisible,
    bool ToolWheelOpen,
    double InventoryCloseScore,
    double MapCloseScore);

/// <summary>
/// Joint visual scene detector dedicated to guarded backpack entry and continuous in-scan verification.
/// Combines right-side inventory close template, flat panel / six tab glyphs, world HUD, map controls,
/// dialogue contour, and tool-wheel markers without relying on single-frame OCR.
/// </summary>
public static class BackpackSceneDetector
{
    private enum AnchorMode { Stretch, Center16x9, TopLeft, TopRight, BottomLeft }
    private readonly record struct AnchoredRect(double X, double Y, double Width, double Height, AnchorMode Mode);

    private static AnchoredRect At1080p(int left, int top, int right, int bottom, AnchorMode mode)
    {
        double x = mode == AnchorMode.TopRight ? (1920 - right) / 1920.0 : left / 1920.0;
        return new(x, top / 1080.0, (right - left) / 1920.0, (bottom - top) / 1080.0, mode);
    }

    private static readonly AnchoredRect TopLeft = At1080p(45, 12, 91, 92, AnchorMode.TopLeft);
    private static readonly AnchoredRect[] TopRight =
    [
        At1080p(1497, 12, 1539, 70, AnchorMode.TopRight),
        At1080p(1589, 10, 1640, 77, AnchorMode.TopRight),
        At1080p(1696, 8, 1747, 75, AnchorMode.TopRight),
        At1080p(1801, 8, 1854, 75, AnchorMode.TopRight)
    ];
    private static readonly AnchoredRect Chat = At1080p(0, 540, 800, 1080, AnchorMode.BottomLeft);
    private static readonly AnchoredRect Inventory = At1080p(1260, 0, 1920, 1080, AnchorMode.TopRight);
    private static readonly AnchoredRect MapClose = At1080p(1760, 0, 1920, 116, AnchorMode.TopRight);
    private static readonly AnchoredRect Centered = At1080p(0, 0, 1920, 1080, AnchorMode.Center16x9);
    private static readonly AnchoredRect DialoguePanel = At1080p(440, 670, 1480, 1080, AnchorMode.Center16x9);
    private static readonly AnchoredRect Dialogue = At1080p(600, 820, 1320, 1015, AnchorMode.Center16x9);

    private static readonly Lazy<Mat?> InventoryCloseTemplate = new(() => LoadGrayTemplate("Common/Templates/scene/InventoryClose.png"));
    private static readonly Lazy<Mat?> MapCloseTemplate = new(() => LoadGrayTemplate("Common/Templates/scene/MapClose.png"));

    public static bool HasTemplates => InventoryCloseTemplate.Value is { } inv && !inv.Empty() &&
        MapCloseTemplate.Value is { } map && !map.Empty();

    public static BackpackSceneObservation Detect(Mat bgr)
    {
        if (bgr is null || bgr.Empty() || bgr.Width < 160 || bgr.Height < 90)
            return new(BackpackSceneState.Unknown, false, false, false, false, false, false, false, false, 0, 0);

        double leftGold = GoldRatio(bgr, TopLeft);
        int rightHudCount = TopRight.Count(roi => GoldRatio(bgr, roi) >= 0.12);
        bool hasTopHud = leftGold >= 0.18 && rightHudCount >= 3;
        bool rawWheel = !hasTopHud && IsToolWheelOpen(bgr);

        using var dialog = ReadResized(bgr, Dialogue, new Size(360, 98));
        using var chat = ReadResized(bgr, Chat, new Size(200, 135));
        using var inventory = ReadResized(bgr, Inventory, new Size(165, 270));
        using var mapClose = ReadResized(bgr, MapClose, new Size(40, 29));

        using var dialogHsv = new Mat();
        Cv2.CvtColor(dialog, dialogHsv, ColorConversionCodes.BGR2HSV);
        using var dialogCreamMask = new Mat();
        Cv2.InRange(dialogHsv, new Scalar(14, 9, 200), new Scalar(37, 65, 255), dialogCreamMask);
        double dialogRatio = Ratio(dialogCreamMask);

        bool dialogueCream = dialogRatio >= 0.78;
        bool dialogueContour = false;
        if (dialogueCream && dialogRatio < 0.995)
        {
            using var panel = ReadResized(bgr, DialoguePanel, new Size(260, 102));
            dialogueContour = HasDialogueContour(panel);
        }

        bool chatPanel = HasPanel(chat, local: true, includeLight: !hasTopHud);
        bool inventoryPanel = HasPanel(inventory, local: true) || (!hasTopHud && HasInventoryTabs(inventory));

        double mapCloseScore = MatchTemplate(mapClose, MapCloseTemplate.Value);
        bool mapCloseVisible = mapCloseScore >= 0.78;

        bool isMap = false;
        if (mapCloseVisible && !hasTopHud && !dialogueContour && !rawWheel && !(rightHudCount >= 4 || (leftGold >= 0.12 && rightHudCount >= 3)))
        {
            using var fullHsv = new Mat();
            Cv2.CvtColor(bgr, fullHsv, ColorConversionCodes.BGR2HSV);
            isMap = MapUiInspector.InspectMapControls(bgr, fullHsv).IsMap;
            if (isMap)
            {
                return new(BackpackSceneState.WorldMap, false, inventoryPanel, false, true, true, false, false, false, 0, mapCloseScore);
            }
        }

        double inventoryCloseScore = MatchTemplate(inventory, InventoryCloseTemplate.Value);
        bool inventoryCloseVisible = inventoryPanel && inventoryCloseScore >= 0.85;
        bool localMenu = (!inventoryCloseVisible && mapCloseVisible) || inventoryCloseVisible;
        bool ambiguous = chatPanel || (!hasTopHud && (inventoryPanel || dialogueCream));

        bool centerPanel = false;
        if (!hasTopHud || (!rawWheel && !dialogueContour && !localMenu && ambiguous))
        {
            using var center = ReadResized(bgr, Centered, new Size(480, 270));
            centerPanel = HasPanel(center, local: false, excludeDialogue: dialogueContour);
        }

        // Inventory is strictly panel + independent close marker, rejecting world map and dialogues.
        // Sunlit snow on the left half of the 3D world behind an open backpack can match IsToolWheelOpen's
        // cream color heuristic, so a confirmed Inventory close marker always takes precedence over wheelOpen.
        bool isInventory = inventoryPanel && inventoryCloseVisible && !isMap && !dialogueContour;
        bool wheelOpen = rawWheel && !isInventory;
        bool settingsOrModal = !isInventory && centerPanel && !hasTopHud;
        bool genericMenu = (!isInventory && mapCloseVisible) || settingsOrModal;

        BackpackSceneState state = (wheelOpen, isInventory, genericMenu, dialogueContour, ambiguous, hasTopHud) switch
        {
            (true, false, false, false, _, _) => BackpackSceneState.ToolWheelOpen,
            (false, true, false, false, _, _) => BackpackSceneState.Inventory,
            (false, false, true, false, _, _) => BackpackSceneState.MenuOrConfig,
            (false, false, false, true, _, false) => BackpackSceneState.DialogueOrNewSpecies,
            (false, false, false, false, false, true) => BackpackSceneState.WorldPlayable,
            _ => BackpackSceneState.Unknown
        };

        return new(state, hasTopHud, inventoryPanel, inventoryCloseVisible, mapCloseVisible, isMap,
            dialogueContour, centerPanel, wheelOpen, inventoryCloseScore, mapCloseScore);
    }

    private static Mat? LoadGrayTemplate(string relativeAssetPath)
    {
        try
        {
            string path = AppPathResolver.AssetFilePath(relativeAssetPath);
            if (!File.Exists(path)) return null;
            var mat = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
            return mat.Empty() ? null : mat;
        }
        catch
        {
            return null;
        }
    }

    private static double MatchTemplate(Mat bgr, Mat? template)
    {
        if (template is null || template.Empty() || bgr.Width < template.Width || bgr.Height < template.Height)
            return 0;
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double maximum);
        return double.IsFinite(maximum) ? Math.Max(0, maximum) : 0;
    }

    private static bool IsToolWheelOpen(Mat bgr)
    {
        int hImg = bgr.Height;
        int wImg = bgr.Width;
        int patchHalf = Math.Max(12, (int)Math.Round(hImg * 0.028));
        int creamSlots = 0;

        using var hsv = new Mat();
        using var creamMask = new Mat();
        using var yellowMask = new Mat();
        for (int slot = 0; slot < ToolWheelDetector.SlotCount; slot++)
        {
            var (sx, sy) = ToolWheelDetector.SlotCenter(wImg, hImg, slot);
            int x1 = Math.Clamp(sx - patchHalf, 0, wImg - 1);
            int y1 = Math.Clamp(sy - patchHalf, 0, hImg - 1);
            int x2 = Math.Min(wImg, x1 + patchHalf * 2);
            int y2 = Math.Min(hImg, y1 + patchHalf * 2);
            using var patch = new Mat(bgr, new Rect(x1, y1, Math.Max(1, x2 - x1), Math.Max(1, y2 - y1)));
            double area = Math.Max(1, patch.Rows * patch.Cols);
            Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(12, 8, 195), new Scalar(42, 75, 255), creamMask);
            Cv2.InRange(hsv, new Scalar(20, 120, 200), new Scalar(36, 255, 255), yellowMask);
            if (Cv2.CountNonZero(creamMask) / area >= 0.35 || Cv2.CountNonZero(yellowMask) / area >= 0.35)
                creamSlots++;
        }
        return creamSlots >= 7;
    }

    // A full grid of colored icons leaves too little flat cream for HasPanel.
    // The six tab glyphs remain visible with the detail card open. Still require
    // the independent close template in Detect, and reject settings and maps.
    internal static bool HasInventoryTabs(Mat inventoryBgr165x270)
    {
        if (inventoryBgr165x270.Width < 150 || inventoryBgr165x270.Height < 200)
            return false;
        using var gray = new Mat();
        Cv2.CvtColor(inventoryBgr165x270, gray, ColorConversionCodes.BGR2GRAY);
        int hits = 0;
        for (int i = 0; i < 6; i++)
        {
            using var tab = new Mat(gray, new Rect(137, 75 + (int)Math.Round(i * 21.75), 12, 12));
            using var ink = new Mat();
            Cv2.Threshold(tab, ink, 110, 255, ThresholdTypes.BinaryInv);
            if (Ratio(ink) > .15) hits++;
        }
        return hits >= 5;
    }

    private static bool HasDialogueContour(Mat sample)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(sample, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(14, 9, 200), new Scalar(37, 65, 255), mask);
        using var flat = new Mat();
        FindFlatPixels(sample, flat, 13);
        Cv2.BitwiseAnd(mask, flat, mask);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            if (box.Width >= 175 && box.Height is >= 42 and <= 84 && box.Y > 4 && box.Bottom < mask.Height - 1 &&
                box.Left < mask.Width / 2 && box.Right > mask.Width / 2 &&
                Cv2.ContourArea(contour) >= box.Width * box.Height * 0.68)
                return true;
        }
        return false;
    }

    private static bool HasPanel(Mat sample, bool local, bool excludeDialogue = false, bool includeLight = true)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(sample, hsv, ColorConversionCodes.BGR2HSV);
        using var flat = new Mat();
        FindFlatPixels(sample, flat, 20);
        return (includeLight && FindPanel(hsv, flat, local, excludeDialogue, dark: false)) ||
            FindPanel(hsv, flat, local, excludeDialogue, dark: true);
    }

    private static void FindFlatPixels(Mat sample, Mat flat, double maximumGradient)
    {
        using var gray = new Mat();
        Cv2.CvtColor(sample, gray, ColorConversionCodes.BGR2GRAY);
        using var gradient = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(gray, gradient, MorphTypes.Gradient, kernel);
        Cv2.InRange(gradient, Scalar.All(0), Scalar.All(maximumGradient), flat);
    }

    private static bool FindPanel(Mat hsv, Mat flat, bool local, bool excludeDialogue, bool dark)
    {
        using var pixels = new Mat();
        if (dark)
            Cv2.InRange(hsv, new Scalar(0, 0, 28), new Scalar(180, 88, 98), pixels);
        else
            Cv2.InRange(hsv, new Scalar(10, 4, 160), new Scalar(45, 107, 255), pixels);
        Cv2.BitwiseAnd(pixels, flat, pixels);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 9));
        using var joined = new Mat();
        Cv2.MorphologyEx(pixels, joined, MorphTypes.Close, kernel);
        Cv2.FindContours(joined, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            bool tallPanel = box.Width >= 80 && box.Height >= 65 && (!dark || box.Width <= box.Height * 3.2);
            bool toolbar = dark && box.Width >= hsv.Width * 0.75 && box.Height >= 24 && box.Height <= hsv.Height * 0.45;
            int area = box.Width * box.Height;
            if (excludeDialogue && !dark && box.Y >= hsv.Height * 0.62 && box.Height < hsv.Height * 0.38 &&
                box.Left < hsv.Width / 2 && box.Right > hsv.Width / 2)
                continue;
            if ((!tallPanel && !toolbar) || (!local && area >= hsv.Width * hsv.Height * 0.94) ||
                Cv2.ContourArea(contour) < area * (toolbar ? 0.60 : 0.69))
                continue;

            using var shape = new Mat(joined, box);
            using var interior = new Mat(pixels, box);
            if ((!dark || toolbar || HasStraightSides(shape)) && Ratio(interior) >= 0.62)
                return true;
        }
        return false;
    }

    private static bool HasStraightSides(Mat shape)
    {
        const int inset = 5;
        if (shape.Width <= inset * 2 || shape.Height <= inset * 2) return false;
        using var top = shape.Row(inset);
        using var bottom = shape.Row(shape.Height - inset - 1);
        using var left = shape.Col(inset);
        using var right = shape.Col(shape.Width - inset - 1);
        return Ratio(top) >= 0.62 && Ratio(bottom) >= 0.62 && Ratio(left) >= 0.62 && Ratio(right) >= 0.62;
    }

    private static double GoldRatio(Mat bgr, AnchoredRect roi)
    {
        var size = new Size(Math.Max(1, (int)Math.Round(roi.Width * 960)), Math.Max(1, (int)Math.Round(roi.Height * 540)));
        using var sample = ReadResized(bgr, roi, size);
        using var hsv = new Mat();
        Cv2.CvtColor(sample, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(9, 85, 150), new Scalar(42, 255, 255), mask);
        return Ratio(mask);
    }

    private static Mat ReadResized(Mat bgr, AnchoredRect rect, Size targetSize)
    {
        var r = ToClientPixels(rect, bgr.Width, bgr.Height);
        using var crop = new Mat(bgr, r);
        var output = new Mat();
        Cv2.Resize(crop, output, targetSize, interpolation: InterpolationFlags.Area);
        return output;
    }

    private static Rect ToClientPixels(AnchoredRect rect, int clientWidth, int clientHeight)
    {
        const double referenceAspect = 16.0 / 9;
        double width = clientWidth, height = clientHeight, offsetX = 0, offsetY = 0;
        if (rect.Mode == AnchorMode.Center16x9)
        {
            width = Math.Min(clientWidth, clientHeight * referenceAspect);
            height = Math.Min(clientHeight, clientWidth / referenceAspect);
            offsetX = (clientWidth - width) / 2;
            offsetY = (clientHeight - height) / 2;
        }
        else if (rect.Mode is AnchorMode.TopLeft or AnchorMode.TopRight or AnchorMode.BottomLeft)
        {
            width = clientHeight * referenceAspect;
        }

        double leftPixel = offsetX + rect.X * width;
        double rightPixel = offsetX + (rect.X + rect.Width) * width;
        double topPixel = offsetY + rect.Y * height;
        double bottomPixel = offsetY + (rect.Y + rect.Height) * height;
        if (rect.Mode == AnchorMode.TopRight)
            (leftPixel, rightPixel) = (clientWidth - rightPixel, clientWidth - leftPixel);
        if (rect.Mode == AnchorMode.BottomLeft)
            (topPixel, bottomPixel) = (clientHeight - bottomPixel, clientHeight - topPixel);

        int left = (int)Math.Floor(Math.Clamp(leftPixel, 0, Math.Max(0, clientWidth - 1)));
        int top = (int)Math.Floor(Math.Clamp(topPixel, 0, Math.Max(0, clientHeight - 1)));
        int right = (int)Math.Ceiling(Math.Clamp(rightPixel, left + 1, clientWidth));
        int bottom = (int)Math.Ceiling(Math.Clamp(bottomPixel, top + 1, clientHeight));
        return new Rect(left, top, right - left, bottom - top);
    }

    private static double Ratio(Mat mask) => Cv2.CountNonZero(mask) / (double)Math.Max(1, mask.Width * mask.Height);
}
