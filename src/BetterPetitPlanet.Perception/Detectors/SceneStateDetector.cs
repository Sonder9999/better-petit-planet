using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelSize = System.Drawing.Size;
using static BetterPetitPlanet.Perception.VisionPixels;

namespace BetterPetitPlanet.Perception;

public readonly record struct SceneEvidence(
    ToolWheelState WheelState,
    bool TopLeftHudVisible,
    int TopRightHudCount,
    bool InventoryEntryHudVisible,
    bool DialogueCreamDetected,
    bool DialogueContourDetected,
    double DialogueBoxRatio,
    bool MapCloseVisible,
    bool IsWorldMap,
    bool HasMapGrid,
    bool ChatPanelVisible,
    bool ChatInputVisible,
    bool InventoryPanelVisible,
    bool InventoryCloseVisible,
    bool CenterPanelVisible,
    bool SettingsVisible,
    bool HasRequiredTemplates = true);

public static class SceneStateDetector
{
    private static readonly AnchoredRect TopLeft = At1080p(45, 12, 91, 92, AnchorMode.TopLeft);
    private static readonly AnchoredRect[] TopRight =
    [
        At1080p(1497, 12, 1539, 70, AnchorMode.TopRight),
        At1080p(1589, 10, 1640, 77, AnchorMode.TopRight),
        At1080p(1696, 8, 1747, 75, AnchorMode.TopRight),
        At1080p(1801, 8, 1854, 75, AnchorMode.TopRight)
    ];
    private static readonly AnchoredRect InventoryEntryBadge = At1080p(1485, 8, 1865, 92, AnchorMode.TopRight);
    private static readonly AnchoredRect Chat = At1080p(0, 540, 800, 1080, AnchorMode.BottomLeft);
    private static readonly AnchoredRect Inventory = At1080p(1260, 0, 1920, 1080, AnchorMode.TopRight);
    private static readonly AnchoredRect MapClose = At1080p(1760, 0, 1920, 116, AnchorMode.TopRight);
    private static readonly AnchoredRect Centered = At1080p(0, 0, 1920, 1080, AnchorMode.Center16x9);
    private static readonly AnchoredRect DialoguePanel = At1080p(440, 670, 1480, 1080, AnchorMode.Center16x9);
    private static readonly AnchoredRect Dialogue = At1080p(600, 820, 1320, 1015, AnchorMode.Center16x9);

    public static readonly AnchoredRect GridToggle = new(.078, .032, .057, .048, AnchorMode.TopRight);
    private static readonly AnchoredRect MapTabs = new(.045, .695, .330, .080, AnchorMode.Stretch);
    private static readonly AnchoredRect Dock = new(.20, .89, .60, .08, AnchorMode.Stretch);

    public static SceneObservation Classify(in SceneEvidence evidence)
    {
        bool hasTopHUD = evidence.TopLeftHudVisible && evidence.TopRightHudCount >= 3;
        if (!evidence.HasRequiredTemplates)
        {
            return new(SceneState.Unknown, hasTopHUD, evidence.DialogueBoxRatio)
            {
                HasInventoryEntry = false,
                TopRightHudCount = evidence.TopRightHudCount
            };
        }

        // A confirmed world-map close marker + map controls always takes precedence over a bright snow/sand wheel false positive.
        if (evidence.MapCloseVisible && !hasTopHUD && evidence.TopRightHudCount < 4 && !evidence.DialogueContourDetected &&
            evidence.IsWorldMap)
        {
            return new(SceneState.WorldMap, false, evidence.DialogueBoxRatio)
            {
                HasMapGrid = evidence.HasMapGrid,
                HasInventoryEntry = false,
                TopRightHudCount = evidence.TopRightHudCount
            };
        }

        bool chatMenu = evidence.ChatPanelVisible && evidence.ChatInputVisible;
        bool isInventory = evidence.InventoryPanelVisible && evidence.InventoryCloseVisible &&
            !evidence.IsWorldMap && !chatMenu && !evidence.SettingsVisible && !evidence.DialogueContourDetected;
        bool settingsOrModal = !isInventory && evidence.CenterPanelVisible && (!hasTopHUD || evidence.SettingsVisible);
        bool genericMenu = (!isInventory && evidence.MapCloseVisible) || chatMenu || settingsOrModal;

        bool ambiguous = evidence.ChatPanelVisible ||
            (!hasTopHUD && (evidence.InventoryPanelVisible || evidence.DialogueCreamDetected)) ||
            evidence.CenterPanelVisible;
        bool hasInventoryEntry = hasTopHUD && evidence.InventoryEntryHudVisible &&
            !isInventory && !evidence.MapCloseVisible && !evidence.CenterPanelVisible;

        // A confirmed inventory close marker always takes precedence over a bright-snow wheel false positive.
        SceneState state = (evidence.WheelState, isInventory, genericMenu, evidence.DialogueContourDetected, ambiguous, hasTopHUD, hasInventoryEntry) switch
        {
            (_, true, false, false, _, _, _) => SceneState.Inventory,
            (ToolWheelState.Open, false, false, false, _, _, _) => SceneState.ToolWheelOpen,
            (ToolWheelState.Closed or ToolWheelState.Unknown, false, true, false, _, _, _) => SceneState.MenuOrConfig,
            (ToolWheelState.Closed, false, false, true, _, false, _) => SceneState.DialogueOrNewSpecies,
            (ToolWheelState.Closed, false, false, false, false, true, true) => SceneState.WorldPlayable,
            _ => SceneState.Unknown
        };

        return new(state, hasTopHUD, evidence.DialogueBoxRatio)
        {
            HasInventoryEntry = state == SceneState.WorldPlayable && hasInventoryEntry,
            TopRightHudCount = evidence.TopRightHudCount
        };
    }

    public static bool HasWorldHUD(Mat frameBGR, VisionThresholds? thresholds = null)
    {
        if (frameBGR is null || frameBGR.Empty()) return false;
        var active = thresholds ?? VisionThresholds.Empty;
        var size = new PixelSize(frameBGR.Width, frameBGR.Height);
        if (GoldRatioMat(frameBGR, size, TopLeft, active) < active.Number("scene.topLeftGold", 0.18))
            return false;
        double rightMin = active.Number("scene.topRightGold", 0.12);
        int hits = 0;
        foreach (var roi in TopRight)
        {
            if (GoldRatioMat(frameBGR, size, roi, active) >= rightMin)
                hits++;
        }
        return hits >= 3;
    }

    private static double GoldRatioMat(Mat frameBGR, PixelSize size, AnchoredRect region, VisionThresholds thresholds)
    {
        var rect = CoordinateMapper.ToClientPixels(region, size);
        if (rect.Width < 2 || rect.Height < 2) return 0;
        using var crop = new Mat(frameBGR, new Rect(rect.X, rect.Y, rect.Width, rect.Height));
        using var hsv = new Mat();
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Mask(hsv, mask, thresholds, "scene.hudGold", new(14, 110, 120), new(36, 255, 255));
        return Ratio(mask);
    }

    internal static Signal<SceneObservation> Detect(DetectorFrame frame, ToolWheelObservation wheel)
    {
        var thresholds = frame.Thresholds;
        double? left = GoldRatio(frame, TopLeft);
        var right = TopRight.Select(roi => GoldRatio(frame, roi)).ToArray();
        var dialog = frame.Read(Dialogue, new PixelSize(360, 98));
        var chat = frame.Read(Chat, new PixelSize(200, 135));
        var inventory = frame.Read(Inventory, new PixelSize(165, 270));
        var mapClose = frame.Read(MapClose, new PixelSize(40, 29));
        if (left is null || right.Any(ratio => ratio is null) || dialog is null || mapClose is null ||
            chat is null || inventory is null)
        {
            return Signal<SceneObservation>.Unavailable;
        }

        double topRightThreshold = thresholds.Number("scene.topRightGold", 0.12);
        bool topLeftHud = left >= thresholds.Number("scene.topLeftGold", 0.18);
        int topRightHudCount = right.Count(ratio => ratio >= topRightThreshold);
        bool hasHUD = topLeftHud && topRightHudCount >= 3;
        // A modal can leave both the world HUD and map controls intact behind it.
        var preview = frame.Read(Centered, NoticePreview);
        if (preview is null)
            return Signal<SceneObservation>.Unavailable;
        if (FindNotice(preview) is { } bounds)
            return Signal<SceneObservation>.Available(new(SceneState.BlockingNotice, hasHUD, 0)
            {
                HasInventoryEntry = false, TopRightHudCount = topRightHudCount, NoticeBounds = bounds
            });
        bool inventoryEntryHud = topRightHudCount >= 3 && right[0] >= topRightThreshold;
        var inventoryEntryTemplate = frame.Profile.Templates?.Get("scene/InventoryEntry");
        if (inventoryEntryHud && inventoryEntryTemplate is not null)
        {
            var entryPatch = frame.Read(InventoryEntryBadge, new PixelSize(190, 42));
            if (entryPatch is null)
                return Signal<SceneObservation>.Unavailable;
            if (CanMatch(entryPatch, inventoryEntryTemplate))
                inventoryEntryHud = HasAffordance(frame, entryPatch, inventoryEntryTemplate, "scene.inventoryEntryMatch", 0.78);
        }

        using var hsv = HSV(dialog);
        using var cream = new Mat();
        Mask(hsv, cream, thresholds, "scene.dialogueCream", new(14, 9, 200), new(37, 65, 255));
        double ratio = Ratio(cream);
        var templates = frame.Profile.Templates;
        var mapMarker = templates?.Get("scene/MapClose");
        var inventoryMarker = templates?.Get("scene/InventoryClose");
        // These markers are shipped for every locale. The other panel probes also use geometry and color.
        if (!CanMatch(mapClose, mapMarker) || !CanMatch(inventory, inventoryMarker))
        {
            return Signal<SceneObservation>.Available(Classify(new SceneEvidence(
                wheel.State, topLeftHud, topRightHudCount, inventoryEntryHud, false, false, ratio,
                false, false, false, false, false, false, false, false, false, HasRequiredTemplates: false)));
        }

        double minimumDialogue = thresholds.Number("scene.dialogueMinRatio", 0.78);
        bool dialogueCream = ratio >= minimumDialogue;
        bool dialogue = false;
        if (dialogueCream && ratio < thresholds.Number("scene.dialogueMaxRatio", 0.995))
        {
            var panel = frame.Read(DialoguePanel, new PixelSize(260, 102));
            if (panel is null)
                return Signal<SceneObservation>.Unavailable;
            dialogue = HasDialogueContour(panel, thresholds);
        }

        bool chatPanel = HasPanel(chat, thresholds, local: true, includeLight: !hasHUD);
        bool inventoryPanel = HasPanel(inventory, thresholds, local: true, includeLight: !hasHUD) ||
            (!hasHUD && HasInventoryTabs(inventory));
        bool closeVisible = HasAffordance(frame, mapClose, mapMarker, "scene.mapCloseMatch", 0.78);
        bool wheelOpen = !hasHUD && wheel.State == ToolWheelState.Open;
        bool isMap = false;
        bool hasMapGrid = false;
        if (closeVisible && !hasHUD && !dialogue &&
            !HasWorldHUD(left.Value, right.Count(value => value >= .12)))
        {
            var grid = frame.Read(GridToggle);
            var bar = frame.Read(Dock, new PixelSize(288, 22));
            var tabs = frame.Read(MapTabs, new PixelSize(317, 44));
            if (grid is null || bar is null || tabs is null)
                return Signal<SceneObservation>.Unavailable;
            using var toggle = Convert(grid, ColorConversionCodes.BGRA2BGR);
            using var dock = Convert(bar, ColorConversionCodes.BGRA2BGR);
            using var pills = Convert(tabs, ColorConversionCodes.BGRA2BGR);
            (isMap, hasMapGrid) = InspectMapControls(toggle, dock, pills, thresholds);
            if (isMap)
            {
                return Signal<SceneObservation>.Available(Classify(new SceneEvidence(
                    wheel.State, topLeftHud, topRightHudCount, inventoryEntryHud, dialogueCream, dialogue, ratio,
                    closeVisible, isMap, hasMapGrid, chatPanel, false, inventoryPanel, false, false, false)));
            }
        }

        bool chatInput = chatPanel && HasAffordance(frame, chat, templates?.Get("scene/ChatInput"));
        bool inventoryClose = inventoryPanel && HasAffordance(frame, inventory, inventoryMarker);
        bool localMenu = (!inventoryClose && closeVisible) || chatInput || inventoryClose;

        // Classify broad menus after the cheap local probes. When top world HUD is intact,
        // reject light-cream sunlit snow as an ambiguous light panel.
        bool ambiguous = chatPanel || (!hasHUD && (inventoryPanel || dialogueCream));
        bool centerPanel = false;
        bool settingsVisible = false;
        if (!hasHUD || (!wheelOpen && !dialogue && !localMenu && ambiguous))
        {
            var center = frame.Read(Centered, new PixelSize(480, 270));
            if (center is null)
                return Signal<SceneObservation>.Unavailable;
            centerPanel = HasPanel(center, thresholds, local: false, excludeDialogue: dialogue, includeLight: !hasHUD);
            if (centerPanel)
                settingsVisible = HasAffordance(frame, center, templates?.Get("scene/Settings"));
        }

        // Opening the Tab tool wheel hides the top-right world HUD icons (F1..E); when top world HUD
        // is intact, suppress bright-snow tool-wheel false positives.
        var effectiveWheelState = hasHUD && wheel.State == ToolWheelState.Open ? ToolWheelState.Closed : wheel.State;
        var evidence = new SceneEvidence(
            effectiveWheelState, topLeftHud, topRightHudCount, inventoryEntryHud, dialogueCream, dialogue, ratio,
            closeVisible, isMap, hasMapGrid, chatPanel, chatInput, inventoryPanel, inventoryClose,
            centerPanel, settingsVisible);
        return Signal<SceneObservation>.Available(Classify(evidence));
    }

    public static (bool IsMap, bool HasGrid) InspectMap(Mat frame, VisionThresholds thresholds)
    {
        if (frame is null || frame.Empty() || frame.Type() != MatType.CV_8UC3)
            return default;
        var size = new PixelSize(frame.Width, frame.Height);
        Mat Crop(AnchoredRect region)
        {
            var r = CoordinateMapper.ToClientPixels(region, size);
            return new Mat(frame, new Rect(r.X, r.Y, r.Width, r.Height));
        }

        double Gold(AnchoredRect region)
        {
            using var crop = Crop(region);
            return ColorRatio(crop, thresholds, "scene.gold", new(9, 85, 150), new(42, 255, 255));
        }

        if (HasWorldHUD(Gold(TopLeft), TopRight.Count(roi => Gold(roi) >= .12))) return default;
        using var toggle = Crop(GridToggle);
        using var dock = Crop(Dock);
        using var tabs = Crop(MapTabs);
        var controls = InspectMapControls(toggle, dock, tabs, thresholds);
        // Navigation's calibrated HUD probe must also veto a map match.
        return controls.IsMap && HasWorldHUD(frame, thresholds) ? default : controls;
    }

    // Four right-hand icons suffice even if an overlay obscures the left HUD.
    private static bool HasWorldHUD(double left, int right) => right >= 4 || left >= .12 && right >= 3;

    private static double ColorRatio(Mat image, VisionThresholds thresholds, string key, Scalar lower, Scalar upper)
    {
        if (image.Empty()) return 0;
        using var hsv = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
        Mask(hsv, mask, thresholds, key, lower, upper);
        return Ratio(mask);
    }

    private static (bool IsMap, bool HasGrid) InspectMapControls(Mat toggle, Mat dock, Mat tabs, VisionThresholds thresholds)
    {
        if (toggle.Empty() || dock.Empty() || tabs.Empty()) return default;
        double yellow = ColorRatio(toggle, thresholds, "map.gridToggle", new(15, 100, 150), new(35, 255, 255));
        if (yellow >= thresholds.Number("map.gridToggleRatio", .22)) return (true, true);
        // A gray dock alone also matches nighttime world terrain. Require the active yellow tab.
        if (ColorRatio(tabs, thresholds, "map.tab", new(14, 95, 165), new(38, 255, 255)) < .12) return default;

        Cv2.MeanStdDev(dock, out var means, out var spread);
        double mean = (means.Val0 + means.Val1 + means.Val2) / 3;
        double variance = 0;
        for (int channel = 0; channel < 3; channel++)
        {
            double deviation = means[channel] - mean;
            variance += spread[channel] * spread[channel] + deviation * deviation;
        }
        return (mean is >= 45 and <= 115 && variance / 3 < 60 * 60, false);
    }

    private static double? GoldRatio(DetectorFrame frame, AnchoredRect roi)
    {
        var sample = frame.Read(roi, new PixelSize(
            Math.Max(1, (int)Math.Round(roi.Width * 960)), Math.Max(1, (int)Math.Round(roi.Height * 540))));
        if (sample is null)
            return null;
        using var hsv = HSV(sample);
        using var mask = new Mat();
        Mask(hsv, mask, frame.Thresholds, "scene.gold", new(9, 85, 150), new(42, 255, 255));
        return Ratio(mask);
    }

    private static bool CanMatch(Capture.CaptureFrame sample, GrayTemplate? template) =>
        template is not null && sample.Width >= template.Width && sample.Height >= template.Height;

    private static bool HasAffordance(DetectorFrame frame, Capture.CaptureFrame sample, GrayTemplate? template,
        string thresholdKey = "scene.affordanceMatch", double defaultThreshold = 0.85)
    {
        if (!CanMatch(sample, template))
            return false;
        using var gray = Convert(sample, ColorConversionCodes.BGRA2GRAY);
        return Match(gray, template) >= frame.Thresholds.Number(thresholdKey, defaultThreshold);
    }

    // A full grid of colored icons leaves too little flat cream for HasPanel.
    // The six tab glyphs remain visible with the detail card open. Still require
    // the independent close template in Detect, and reject settings and maps.
    private static bool HasInventoryTabs(Capture.CaptureFrame inventory)
    {
        using var gray = Convert(inventory, ColorConversionCodes.BGRA2GRAY);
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

    private static bool HasDialogueContour(Capture.CaptureFrame sample, VisionThresholds thresholds)
    {
        using var hsv = HSV(sample);
        using var mask = new Mat();
        Mask(hsv, mask, thresholds, "scene.dialogueCream", new(14, 9, 200), new(37, 65, 255));
        using var flat = new Mat();
        FindFlatPixels(sample, flat, thresholds.Number("scene.dialogueGradient", 13, 0, 255));
        Cv2.BitwiseAnd(mask, flat, mask);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            if (box.Width >= 175 && box.Height is >= 42 and <= 84 && box.Y > 4 &&
                (box.Bottom < mask.Height - 1 || HasSparseBottomEdge(mask, box)) &&
                box.Left < mask.Width / 2 && box.Right > mask.Width / 2 &&
                Cv2.ContourArea(contour) >= box.Width * box.Height * 0.68)
            {
                return true;
            }
        }
        return false;
    }

    // Closing can join a few bright background pixels below the announcement.
    // Reject panels that actually extend across the bottom edge of the crop.
    private static bool HasSparseBottomEdge(Mat mask, Rect box)
    {
        using var edge = new Mat(mask, new Rect(box.X, mask.Height - 2, box.Width, 2));
        return Ratio(edge) < 0.08;
    }

    private static bool HasPanel(Capture.CaptureFrame sample, VisionThresholds thresholds, bool local,
        bool excludeDialogue = false, bool includeLight = true)
    {
        using var hsv = HSV(sample);
        using var flat = new Mat();
        FindFlatPixels(sample, flat, thresholds.Number("scene.panelGradient", 20, 0, 255));
        return (includeLight && FindPanel(hsv, flat, thresholds, local, excludeDialogue, dark: false)) ||
            FindPanel(hsv, flat, thresholds, local, excludeDialogue, dark: true);
    }

    private static void FindFlatPixels(Capture.CaptureFrame sample, Mat flat, double maximumGradient)
    {
        using var gray = Convert(sample, ColorConversionCodes.BGRA2GRAY);
        using var gradient = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(gray, gradient, MorphTypes.Gradient, kernel);
        Cv2.InRange(gradient, Scalar.All(0), Scalar.All(maximumGradient), flat);
    }

    private static bool FindPanel(Mat hsv, Mat flat, VisionThresholds thresholds, bool local, bool excludeDialogue, bool dark)
    {
        using var pixels = new Mat();
        if (dark)
            Mask(hsv, pixels, thresholds, "scene.panelDark", new(0, 0, 28), new(180, 88, 98));
        else
            Mask(hsv, pixels, thresholds, "scene.panelCream", new(10, 4, 160), new(45, 107, 255));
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
            {
                continue;
            }

            using var shape = new Mat(joined, box);
            using var interior = new Mat(pixels, box);
            if ((!dark || toolbar || HasStraightSides(shape)) && Ratio(interior) >= thresholds.Number("scene.panelFill", 0.62))
                return true;
        }
        return false;
    }

    private static readonly PixelSize NoticePreview = new(240, 135);

    public static bool HasBlockingNotice(Capture.CaptureFrameRef frame)
    {
        var roi = CoordinateMapper.ToClientPixels(Centered, frame.Info.ClientScreenRect.Size);
        return frame.CaptureROI(roi, NoticePreview) is { } preview && FindNotice(preview).HasValue;
    }

    private static System.Drawing.Rectangle? FindNotice(Capture.CaptureFrame sample)
    {
        using var gray = Convert(sample, ColorConversionCodes.BGRA2GRAY);
        using var flat = new Mat();
        FindFlatPixels(sample, flat, 12);
        using var joined = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 3));
        Cv2.MorphologyEx(flat, joined, MorphTypes.Open, kernel);
        Cv2.FindContours(joined, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            if (box.Width < gray.Width * .24 || box.Width > gray.Width * .76 ||
                box.Height < gray.Height * .16 || box.Height > gray.Height * .68 ||
                Math.Abs(box.Left + box.Right - gray.Width) > gray.Width * .06 ||
                Math.Abs(box.Top + box.Bottom - gray.Height) > gray.Height * .18 ||
                Cv2.ContourArea(contour) < box.Width * box.Height * .85)
                continue;
            using var shape = new Mat(joined, box);
            using var interior = new Mat(flat, box);
            using var pixels = new Mat(gray, box);
            if (!HasStraightSides(shape) || Ratio(interior) < .65) continue;
            double shade = Cv2.Mean(pixels).Val0;
            if (shade is > 100 and < 175) continue;
            var roi = sample.SourceROI;
            return new System.Drawing.Rectangle(roi.X + box.X * roi.Width / gray.Width,
                roi.Y + box.Y * roi.Height / gray.Height, box.Width * roi.Width / gray.Width,
                box.Height * roi.Height / gray.Height);
        }
        return null;
    }

    private static bool HasStraightSides(Mat shape)
    {
        const int inset = 5;
        using var top = shape.Row(inset);
        using var bottom = shape.Row(shape.Height - inset - 1);
        using var left = shape.Col(inset);
        using var right = shape.Col(shape.Width - inset - 1);
        return Ratio(top) >= 0.62 && Ratio(bottom) >= 0.62 && Ratio(left) >= 0.62 && Ratio(right) >= 0.62;
    }
}
