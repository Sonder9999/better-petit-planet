using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelSize = System.Drawing.Size;

namespace BetterPetitPlanet.Perception;

public enum MapZoomEndpoint
{
    Unknown,
    Min,
    Mid,
    Max
}

public sealed record MapZoomReading(double? Fraction, MapZoomEndpoint Endpoint, bool BottomBarDetected);

/// <summary>
/// Reads the M-map left-side yellow zoom slider fill height as a normalized fraction in [0, 1].
/// </summary>
public sealed class MapZoomReader(VisionThresholds? thresholds = null)
{
    public static readonly AnchoredRect SliderROI = new(0.020, 0.335, 0.035, 0.250, AnchorMode.Stretch);
    public static readonly AnchoredRect BottomBarROI = new(0.060, 0.706, 0.286, 0.063, AnchorMode.Stretch);
    public static readonly ClientPoint LoadGridTogglePoint = new(0.281, 0.728);
    public static readonly ClientPoint MapCenterScrollPoint = new(0.50, 0.43);

    public const double MinZoomMaxFraction = 0.05;
    public const double MaxZoomMinFraction = 0.95;
    public const double TrackTopNormY = 0.3514;
    public const double TrackBottomNormY = 0.5202;

    private readonly VisionThresholds _thresholds = thresholds ?? VisionThresholds.Empty;

    public static double? EstimateZoomFraction(Mat mapFrameBGR, VisionThresholds? thresholds = null)
    {
        if (mapFrameBGR is null || mapFrameBGR.Empty() || mapFrameBGR.Width < 160 || mapFrameBGR.Height < 90)
            return null;

        var bounds = CoordinateMapper.ToClientPixels(SliderROI, new PixelSize(mapFrameBGR.Width, mapFrameBGR.Height));
        var roi = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        if (roi.Width < 6 || roi.Height < 10)
            return null;

        var activeThresholds = thresholds ?? VisionThresholds.Empty;
        using var sub = new Mat(mapFrameBGR, roi);
        using var hsv = new Mat();
        Cv2.CvtColor(sub, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        VisionPixels.Mask(hsv, mask, activeThresholds, "map.zoomSliderYellow", new Scalar(15, 90, 75), new Scalar(34, 255, 255));

        int topRow = -1;
        int minFlatRun = Math.Max(4, (int)Math.Round(mapFrameBGR.Width * 0.012));
        for (int r = 0; r < sub.Rows && topRow < 0; r++)
        {
            int runStart = 0;
            for (int c = 1; c <= sub.Cols; c++)
            {
                if (c < sub.Cols && IsSimilarChrome(sub.At<Vec3b>(r, c), sub.At<Vec3b>(r, runStart)))
                    continue;
                if (runStart > 0 && c < sub.Cols && c - runStart >= minFlatRun && mask.At<byte>(r, runStart) != 0)
                {
                    int yellowCount = 0;
                    for (int k = runStart; k < c; k++)
                    {
                        if (mask.At<byte>(r, k) != 0)
                            yellowCount++;
                    }
                    if (yellowCount >= minFlatRun)
                    {
                        topRow = r;
                        break;
                    }
                }
                runStart = c;
            }
        }

        if (topRow < 0)
            return null;
        double ny = (roi.Y + topRow) / (double)mapFrameBGR.Height;
        return Math.Clamp((TrackBottomNormY - ny) / (TrackBottomNormY - TrackTopNormY), 0.0, 1.0);
    }

    public MapZoomReading Read(Mat frameBGR)
    {
        double? fraction = EstimateZoomFraction(frameBGR, _thresholds);
        bool bottomBar = DetectBottomBar(frameBGR, fraction.HasValue);
        if (!fraction.HasValue)
            return new MapZoomReading(null, MapZoomEndpoint.Unknown, bottomBar);
        return new MapZoomReading(fraction, Classify(fraction.Value), bottomBar);
    }

    public static MapZoomEndpoint Classify(double fraction)
    {
        if (!double.IsFinite(fraction)) return MapZoomEndpoint.Unknown;
        if (fraction <= MinZoomMaxFraction) return MapZoomEndpoint.Min;
        if (fraction >= MaxZoomMinFraction) return MapZoomEndpoint.Max;
        return MapZoomEndpoint.Mid;
    }

    public static bool IsTwoFrameMinConfirmed(double? first, double? second) =>
        first is <= MinZoomMaxFraction && second is <= MinZoomMaxFraction;

    public static bool IsTwoFrameMaxConfirmed(double? first, double? second) =>
        first is >= MaxZoomMinFraction && second is >= MaxZoomMinFraction;

    public bool IsMapOpen(Mat frameBGR)
    {
        if (frameBGR is null || frameBGR.Empty())
            return false;
        if (SceneStateDetector.InspectMap(frameBGR, _thresholds).IsMap)
            return true;
        var reading = Read(frameBGR);
        return reading.Fraction.HasValue && reading.BottomBarDetected;
    }

    private bool DetectBottomBar(Mat frameBGR, bool hasSlider)
    {
        if (!hasSlider || frameBGR is null || frameBGR.Empty())
            return false;
        var bounds = CoordinateMapper.ToClientPixels(BottomBarROI, new PixelSize(frameBGR.Width, frameBGR.Height));
        var rect = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        if (rect.Width < 10 || rect.Height < 6)
            return false;
        using var sub = new Mat(frameBGR, rect);
        using var hsv = new Mat();
        Cv2.CvtColor(sub, hsv, ColorConversionCodes.BGR2HSV);
        using var lightMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 140), new Scalar(180, 95, 255), lightMask);
        double ratio = Cv2.CountNonZero(lightMask) / (double)(rect.Width * rect.Height);
        return ratio >= _thresholds.Number("map.zoomBottomBarMinRatio", 0.035, 0, 1);
    }

    private static bool IsSimilarChrome(Vec3b a, Vec3b b) =>
        Math.Abs(a.Item0 - b.Item0) <= 2 && Math.Abs(a.Item1 - b.Item1) <= 2 && Math.Abs(a.Item2 - b.Item2) <= 2;
}
