using System;
using BetterPetitPlanet.GameTask.AutoPick.Ocr;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner;

/// <summary>
/// Inspects Petit Planet M-map UI state (open/closed, region-load grid toggle, coarse terrain ratios)
/// and detects viewport motion stall during serpentine scanning.
/// </summary>
public static class MapUiInspector
{
    private static readonly Scalar GoldLo = new(9, 85, 150);
    private static readonly Scalar GoldHi = new(42, 255, 255);

    private static readonly NormalizedRect WorldTopLeftHud = new(45.0 / 1920.0, 12.0 / 1080.0, 91.0 / 1920.0, 92.0 / 1080.0);
    private static readonly NormalizedRect[] WorldTopRightHud =
    [
        new(1497.0 / 1920.0, 12.0 / 1080.0, 1539.0 / 1920.0, 70.0 / 1080.0),
        new(1589.0 / 1920.0, 10.0 / 1080.0, 1640.0 / 1920.0, 77.0 / 1080.0),
        new(1696.0 / 1920.0, 8.0 / 1080.0, 1747.0 / 1920.0, 75.0 / 1080.0),
        new(1801.0 / 1920.0, 8.0 / 1080.0, 1854.0 / 1920.0, 75.0 / 1080.0),
    ];

    public static Rect ToPixelRect(int width, int height, NormalizedRect roi)
    {
        int x1 = Math.Clamp((int)Math.Round(roi.X1 * width), 0, Math.Max(0, width - 1));
        int y1 = Math.Clamp((int)Math.Round(roi.Y1 * height), 0, Math.Max(0, height - 1));
        int x2 = Math.Clamp((int)Math.Round(roi.X2 * width), x1 + 1, width);
        int y2 = Math.Clamp((int)Math.Round(roi.Y2 * height), y1 + 1, height);
        return new Rect(x1, y1, x2 - x1, y2 - y1);
    }

    public static Mat CropSafeMap(Mat frame, MapUiConfig uiConfig)
    {
        var rect = ToPixelRect(frame.Cols, frame.Rows, uiConfig.SafeMapCrop);
        return new Mat(frame, rect).Clone();
    }

    // Retain the southern shore beside the tabs. Exclude the whole tab band from motion estimates.
    internal static Rect MotionArea(Size size) =>
        new(0, 0, size.Width, Math.Max(1, (int)Math.Floor(size.Height * ((0.680 - 0.096) / 0.696))));

    internal static Mat TileValidity(Size size)
    {
        int right = Math.Clamp((int)Math.Ceiling(size.Width * ((0.384 - 0.08) / 0.88)), 0, size.Width);
        int top = Math.Clamp((int)Math.Floor(size.Height * ((0.684 - 0.096) / 0.696)), 0, size.Height);
        var mask = new Mat(size, MatType.CV_8UC1, Scalar.All(255));
        if (right > 0 && top < size.Height)
            Cv2.Rectangle(mask, new Rect(0, top, right, size.Height - top), Scalar.All(0), -1);
        return mask;
    }

    public static bool IsStalled(Mat prevCrop, Mat currCrop, double stallMadThreshold)
    {
        if (prevCrop.Empty() || currCrop.Empty() || prevCrop.Size() != currCrop.Size())
            return false;

        var smallSize = new Size(Math.Max(1, prevCrop.Cols / 8), Math.Max(1, prevCrop.Rows / 8));
        var area = MotionArea(prevCrop.Size());
        using var prevArea = new Mat(prevCrop, area);
        using var currArea = new Mat(currCrop, area);
        using var prevSmall = new Mat();
        using var currSmall = new Mat();
        using var delta = new Mat();

        Cv2.Resize(prevArea, prevSmall, smallSize, 0, 0, InterpolationFlags.Area);
        Cv2.Resize(currArea, currSmall, smallSize, 0, 0, InterpolationFlags.Area);
        Cv2.Absdiff(prevSmall, currSmall, delta);

        // Compute overall mean across all channels and 75th percentile of all byte elements.
        // Using P75 instead of P90 keeps stall detection immune to sparse moving snow/rain/ocean particles.
        var meanScalar = Cv2.Mean(delta);
        int channels = delta.Channels();
        double mean = 0;
        for (int c = 0; c < channels; c++) mean += meanScalar[c];
        mean /= Math.Max(1, channels);
        if (mean > stallMadThreshold + 1.0) return false;

        int totalBytes = delta.Rows * delta.Cols * channels;
        var histogram = new int[256];
        using var cont = delta.IsContinuous() ? delta : delta.Clone();
        unsafe
        {
            byte* ptr = cont.DataPointer;
            for (int i = 0; i < totalBytes; i++) histogram[ptr[i]]++;
        }

        double targetRank = 0.75 * (totalBytes - 1);
        int lowerIdx = (int)Math.Floor(targetRank);
        int upperIdx = (int)Math.Ceiling(targetRank);
        double frac = targetRank - lowerIdx;

        int cumulative = 0;
        int lowerVal = 0;
        int upperVal = 0;
        bool foundLower = false;
        for (int v = 0; v < 256; v++)
        {
            cumulative += histogram[v];
            if (!foundLower && cumulative > lowerIdx)
            {
                lowerVal = v;
                foundLower = true;
            }
            if (cumulative > upperIdx)
            {
                upperVal = v;
                break;
            }
        }

        double p75 = lowerVal + frac * (upperVal - lowerVal);
        return p75 <= stallMadThreshold;
    }

    public static MapUiState InspectMapUi(Mat frame, MapUiConfig uiConfig)
    {
        if (frame.Empty())
            return new MapUiState(false, false, 0, 0, 0, 0, 0, 0);

        using var fullHsv = new Mat();
        Cv2.CvtColor(frame, fullHsv, ColorConversionCodes.BGR2HSV);

        var (isMapScreen, regionLoadEnabled, toggleYellowRatio, hasWorldTopHud) = InspectMapControls(frame, fullHsv, uiConfig);

        var safeRect = ToPixelRect(frame.Cols, frame.Rows, uiConfig.SafeMapCrop);
        using var safeHsv = new Mat(fullHsv, safeRect);

        double oceanRatio = MaskRatio(safeHsv, new Scalar(88, 55, 35), new Scalar(128, 255, 255));
        double grassRatio = MaskRatio(safeHsv, new Scalar(38, 50, 45), new Scalar(86, 255, 255));
        double sandRatio = MaskRatio(safeHsv, new Scalar(10, 25, 140), new Scalar(28, 150, 255));
        double plazaRatio = MaskRatio(safeHsv, new Scalar(0, 0, 145), new Scalar(179, 35, 255));
        double cliffRatio = MaskRatio(safeHsv, new Scalar(6, 45, 30), new Scalar(26, 255, 135));

        return new MapUiState(
            isMapScreen,
            regionLoadEnabled,
            Math.Round(toggleYellowRatio, 4),
            Math.Round(oceanRatio, 4),
            Math.Round(grassRatio, 4),
            Math.Round(sandRatio, 4),
            Math.Round(plazaRatio, 4),
            Math.Round(cliffRatio, 4)) { HasWorldHud = hasWorldTopHud };
    }

    private static readonly MapUiConfig DefaultControls = new();

    internal static (bool IsMap, bool HasGrid, double ToggleRatio, bool WorldHud) InspectMapControls(
        Mat frame, Mat hsv, MapUiConfig? config = null)
    {
        var uiConfig = config ?? DefaultControls;
        var toggleRect = ToPixelRect(frame.Cols, frame.Rows, uiConfig.RegionLoadToggleRoi);
        using var toggleHsv = new Mat(hsv, toggleRect);
        using var toggleMask = new Mat();
        Cv2.InRange(toggleHsv, new Scalar(15, 100, 150), new Scalar(35, 255, 255), toggleMask);
        double toggleYellowRatio = Cv2.CountNonZero(toggleMask) / (double)Math.Max(1, toggleMask.Rows * toggleMask.Cols);
        bool regionLoadEnabled = toggleYellowRatio >= uiConfig.RegionLoadYellowThreshold;

        // Reject 3D WorldPlayable frames: gold top-left + >=3 gold top-right HUD icons
        double tlGold = MaskRatio(hsv, ToPixelRect(frame.Cols, frame.Rows, WorldTopLeftHud), GoldLo, GoldHi);
        int trHits = 0;
        foreach (var roi in WorldTopRightHud)
        {
            if (MaskRatio(hsv, ToPixelRect(frame.Cols, frame.Rows, roi), GoldLo, GoldHi) >= 0.12)
                trHits++;
        }
        bool hasWorldTopHud = (tlGold >= 0.12 && trHits >= 3) || trHits >= 4;

        // Bottom neighbor dock on map screen has a uniform dark gray band around ny=[0.89, 0.97],
        // and the bottom-left map tab bar ("友邻 / 设施 / 房屋") always displays one bright gold-yellow active pill.
        // Requiring either the active map tab pill or the yellow region-load toggle prevents nighttime gray stone floors
        // in the 3D world from ever triggering a false-positive IsMapScreen.
        double mapTabYellowRatio = MaskRatio(
            hsv,
            ToPixelRect(frame.Cols, frame.Rows, uiConfig.MapTabBarRoi),
            new Scalar(14, 95, 165),
            new Scalar(38, 255, 255));
        bool hasMapTabPill = mapTabYellowRatio >= 0.12;

        var dockRect = ToPixelRect(frame.Cols, frame.Rows, new NormalizedRect(0.20, 0.89, 0.80, 0.97));
        using var dockRoi = new Mat(frame, dockRect);
        Cv2.MeanStdDev(dockRoi, out var dockMeanVec, out var dockStdVec);
        // Compute overall scalar mean and std across all 3 channels (matches numpy mean/std on BGR array)
        double dockMean = (dockMeanVec.Val0 + dockMeanVec.Val1 + dockMeanVec.Val2) / 3.0;
        double varTotal = 0;
        for (int c = 0; c < 3; c++)
        {
            double diff = dockMeanVec[c] - dockMean;
            varTotal += dockStdVec[c] * dockStdVec[c] + diff * diff;
        }
        double dockStd = Math.Sqrt(varTotal / 3.0);

        bool isMapScreen = !hasWorldTopHud &&
            (regionLoadEnabled || (hasMapTabPill && dockStd < 60.0 && dockMean >= 45.0 && dockMean <= 115.0));

        return (isMapScreen, regionLoadEnabled, toggleYellowRatio, hasWorldTopHud);
    }

    public static (bool IsConfirmedMap, string Evidence) VerifyMapScreenWithOcr(
        Mat frame,
        MapUiConfig uiConfig,
        IOcrEngine? ocrEngine)
    {
        var visualState = InspectMapUi(frame, uiConfig);
        if (frame.Empty())
            return (false, "空帧");
        // OCR on foliage or world task labels can hallucinate a map tab word.
        // Positive 3D-world HUD evidence must win over such a crop-only match.
        if (visualState.HasWorldHud)
            return (false, "检测到世界 HUD，拒绝地图 OCR 假阳性");

        if (ocrEngine is { IsAvailable: true })
        {
            var labelRect = ToPixelRect(frame.Cols, frame.Rows, uiConfig.RegionLoadLabelRoi);
            using (var labelRoi = new Mat(frame, labelRect))
            {
                string labelText = (ocrEngine.Recognize(labelRoi) ?? string.Empty).Trim();
                if (labelText.Contains("区域", StringComparison.Ordinal) ||
                    labelText.Contains("负荷", StringComparison.Ordinal) ||
                    labelText.Contains("显示", StringComparison.Ordinal))
                {
                    return (true, $"OCR 定位成功（{labelText}）");
                }
            }

            var tabRect = ToPixelRect(frame.Cols, frame.Rows, uiConfig.MapTabBarRoi);
            using (var tabRoi = new Mat(frame, tabRect))
            {
                string tabText = (ocrEngine.Recognize(tabRoi) ?? string.Empty).Trim();
                if (tabText.Contains("友邻", StringComparison.Ordinal) ||
                    tabText.Contains("设施", StringComparison.Ordinal) ||
                    tabText.Contains("房屋", StringComparison.Ordinal))
                {
                    return (true, $"OCR 定位成功（{tabText}）");
                }
            }

            // If OCR is available and saw neither "区域负荷显示" nor "友邻/设施/房屋",
            // only accept if visual state strongly confirms region-load toggle is already ON.
            if (visualState.RegionLoadEnabled && visualState.IsMapScreen)
                return (true, "视觉确认大地图（区域负荷开关已开启）");

            return (false, "OCR 未检测到「区域负荷显示」或「友邻/设施/房屋」");
        }

        return visualState.IsMapScreen
            ? (true, "视觉确认大地图界面（OCR 未启用，已降级视觉判定）")
            : (false, "视觉未检测到星球大地图界面");
    }

    private static double MaskRatio(Mat hsv, Rect roi, Scalar lo, Scalar hi)
    {
        using var sub = new Mat(hsv, roi);
        return MaskRatio(sub, lo, hi);
    }

    private static double MaskRatio(Mat hsv, Scalar lo, Scalar hi)
    {
        using var mask = new Mat();
        Cv2.InRange(hsv, lo, hi, mask);
        return Cv2.CountNonZero(mask) / (double)Math.Max(1, mask.Rows * mask.Cols);
    }
}
