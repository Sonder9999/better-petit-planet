using System;
using BetterPetitPlanet.GameTask.Navigation.V2.Input;
using BetterPetitPlanet.GameTask.MapScanner;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Localization;

public enum MapZoomEndpoint
{
    Unknown,
    Min,
    Mid,
    Max
}

public sealed record MapZoomReading(double? Fraction, MapZoomEndpoint Endpoint, bool BottomBarDetected);

public sealed class MapZoomReader
{
    // Phase 0.1 normalized ROIs.
    public static readonly UvRect SliderRoi = new(0.020, 0.335, 0.055, 0.585);
    public static readonly UvRect MapBottomBarRoi = new(0.060, 0.706, 0.346, 0.769);
    public static readonly Uv MapCenterScrollPoint = new(0.500, 0.500);
    public static readonly Uv LoadGridTogglePoint = new(0.892, 0.056);

    public const double MinZoomMaxFraction = 0.05;
    public const double MaxZoomMinFraction = 0.95;
    // Calibrated against CN Phase 0.1/0.2 M-map slider endpoints (0.3514 max, 0.5201 min).
    public const double TrackTopNormY = 0.3514;
    public const double TrackBottomNormY = 0.5202;
    public const double BottomBarTemplateThreshold = 0.75;

    private readonly Mat? _bottomBarTemplate;

    public MapZoomReader(Mat? bottomBarTemplate = null)
    {
        _bottomBarTemplate = bottomBarTemplate;
    }

    /// <summary>
    /// Reads the left yellow zoom slider top edge as a normalized fraction:
    /// 0.0 = minimum zoom (bottom), 1.0 = maximum zoom (top), null = slider not detected.
    /// </summary>
    public static double? EstimateZoomFraction(Mat mapFrameBgr)
    {
        if (mapFrameBgr is null || mapFrameBgr.Empty()) return null;
        if (!FrameRoiMath.TryPixelRect(mapFrameBgr.Width, mapFrameBgr.Height, SliderRoi, out var roi))
            return null;

        using var sub = new Mat(mapFrameBgr, roi);
        using var hsv = new Mat();
        Cv2.CvtColor(sub, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        // Retain hue/saturation identity across day/night dimmed map chrome.
        Cv2.InRange(hsv, new Scalar(15, 90, 75), new Scalar(34, 255, 255), mask);

        int topRow = -1;
        int minFlatRun = Math.Max(4, (int)Math.Round(mapFrameBgr.Width * 0.012));
        for (int r = 0; r < sub.Rows && topRow < 0; r++)
        {
            int runStart = 0;
            for (int c = 1; c <= sub.Cols; c++)
            {
                if (c < sub.Cols && IsSimilarChrome(sub.At<Vec3b>(r, c), sub.At<Vec3b>(r, runStart)))
                    continue;
                if (runStart > 0 && c < sub.Cols && c - runStart >= minFlatRun && mask.At<byte>(r, runStart) != 0)
                {
                    // Verify majority of pixels in the run are inside the yellow mask.
                    int yellowCount = 0;
                    for (int k = runStart; k < c; k++)
                        if (mask.At<byte>(r, k) != 0) yellowCount++;
                    if (yellowCount >= minFlatRun)
                    {
                        topRow = r;
                        break;
                    }
                }
                runStart = c;
            }
        }

        if (topRow < 0) return null;
        double ny = (roi.Y + topRow) / (double)mapFrameBgr.Height;
        return Math.Clamp((TrackBottomNormY - ny) / (TrackBottomNormY - TrackTopNormY), 0.0, 1.0);
    }

    public MapZoomReading Read(Mat frameBgr)
    {
        double? fraction = EstimateZoomFraction(frameBgr);
        bool bottomBar = DetectBottomBar(frameBgr, fraction.HasValue);
        if (!fraction.HasValue)
            return new MapZoomReading(null, MapZoomEndpoint.Unknown, bottomBar);

        var endpoint = Classify(fraction.Value);
        return new MapZoomReading(fraction, endpoint, bottomBar);
    }

    public static MapZoomEndpoint Classify(double fraction)
    {
        if (!double.IsFinite(fraction)) return MapZoomEndpoint.Unknown;
        if (fraction <= MinZoomMaxFraction) return MapZoomEndpoint.Min;
        if (fraction >= MaxZoomMinFraction) return MapZoomEndpoint.Max;
        return MapZoomEndpoint.Mid;
    }

    public static bool IsTwoFrameMinConfirmed(double? f1, double? f2) =>
        f1 is <= MinZoomMaxFraction && f2 is <= MinZoomMaxFraction;

    public static bool IsTwoFrameMaxConfirmed(double? f1, double? f2) =>
        f1 is >= MaxZoomMinFraction && f2 is >= MaxZoomMinFraction;

    public bool IsMapOpen(Mat frameBgr)
    {
        if (frameBgr is null || frameBgr.Empty()) return false;
        using var hsv = new Mat();
        Cv2.CvtColor(frameBgr, hsv, ColorConversionCodes.BGR2HSV);
        var controls = MapUiInspector.InspectMapControls(frameBgr, hsv);
        if (controls.WorldHud) return false;
        if (controls.IsMap) return true;
        var reading = Read(frameBgr);
        return reading.Fraction.HasValue && reading.BottomBarDetected;
    }

    private bool DetectBottomBar(Mat frameBgr, bool hasSlider)
    {
        if (frameBgr is null || frameBgr.Empty()) return false;
        if (_bottomBarTemplate is not null && !_bottomBarTemplate.Empty())
            return FrameRoiMath.MatchExactRoi(frameBgr, MapBottomBarRoi, _bottomBarTemplate) >= BottomBarTemplateThreshold;

        // Without an explicit template, require slider + low-saturation cream/light tab bar contrast in MapBottomBarRoi.
        if (!hasSlider || !FrameRoiMath.TryPixelRect(frameBgr.Width, frameBgr.Height, MapBottomBarRoi, out var rect))
            return false;
        using var sub = new Mat(frameBgr, rect);
        using var hsv = new Mat();
        Cv2.CvtColor(sub, hsv, ColorConversionCodes.BGR2HSV);
        using var lightMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 140), new Scalar(180, 95, 255), lightMask);
        double ratio = Cv2.CountNonZero(lightMask) / (double)(rect.Width * rect.Height);
        return ratio >= 0.035;
    }

    private static bool IsSimilarChrome(Vec3b a, Vec3b b) =>
        Math.Abs(a.Item0 - b.Item0) <= 2 && Math.Abs(a.Item1 - b.Item1) <= 2 && Math.Abs(a.Item2 - b.Item2) <= 2;
}
