using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelSize = System.Drawing.Size;
using static BetterPetitPlanet.Perception.VisionPixels;

namespace BetterPetitPlanet.Perception;

internal static class StaminaWarningDetector
{
    private static readonly AnchoredRect Toast = At1080p(710, 238, 1210, 308, AnchorMode.Center16x9);
    private static readonly AnchoredRect NoFood = At1080p(728, 252, 894, 302, AnchorMode.Center16x9);
    private static readonly AnchoredRect Zero = At1080p(1507, 832, 1579, 891, AnchorMode.BottomRight);

    public static Signal<StaminaWarningObservation> Detect(DetectorFrame frame)
    {
        var toast = frame.Read(Toast, new PixelSize(250, 35));
        var zero = frame.Read(Zero);
        if (toast is null || zero is null)
            return Signal<StaminaWarningObservation>.Unavailable;

        var tuning = frame.Thresholds;
        using var toastHSV = HSV(toast);
        using var mask = new Mat();
        Mask(toastHSV, mask, tuning, "stamina.darkToast", new(0, 0, 15), new(180, 75, 85));
        bool hasDarkToast = Ratio(mask) >= tuning.Number("stamina.toastRatio", 0.42);
        var template = frame.Profile.Templates?.Get("stamina/NoFood");
        bool available = template is not null && template.Width <= 166 && template.Height <= 50;
        double score = 0;
        if (hasDarkToast && available)
        {
            var sample = frame.Read(NoFood, new PixelSize(166, 50));
            available = sample is not null;
            if (sample is not null)
            {
                using var gray = Convert(sample, ColorConversionCodes.BGRA2GRAY);
                Cv2.Threshold(gray, gray, tuning.Number("stamina.toastInk", 175, 0, 255), 255, ThresholdTypes.Binary);
                score = Match(gray, template);
            }
        }

        using var zeroHSV = HSV(zero);
        using var otherRed = new Mat();
        Mask(zeroHSV, mask, tuning, "stamina.redLow", new(0, 140, 130), new(14, 255, 255));
        Mask(zeroHSV, otherRed, tuning, "stamina.redHigh", new(168, 140, 130), new(180, 255, 255));
        Cv2.BitwiseOr(mask, otherRed, mask);
        int pixels = (int)Math.Round(Cv2.CountNonZero(mask) / frame.AreaScale);
        bool depleted = pixels >= tuning.Number("stamina.zeroPixels", 45, 0, 2_000) && HasZeroGlyph(mask, frame.LengthScale);
        return Signal<StaminaWarningObservation>.Available(new(depleted,
            available && hasDarkToast && score >= tuning.Number("stamina.noFoodMatch", 0.72),
            hasDarkToast, pixels, score, available));
    }

    private static bool HasZeroGlyph(Mat mask, double lengthScale)
    {
        Cv2.FindContours(mask, out Point[][] contours, out HierarchyIndex[] hierarchy,
            RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
        for (int i = 0; i < contours.Length; i++)
        {
            int parent = hierarchy[i].Parent;
            if (parent < 0)
                continue;
            var glyph = Cv2.BoundingRect(contours[parent]);
            var hole = Cv2.BoundingRect(contours[i]);
            if (glyph.Height / lengthScale is >= 19 and <= 32 &&
                glyph.Width / (double)glyph.Height is >= 0.53 and <= 0.86 &&
                hole.Height >= 0.58 * glyph.Height && hole.Width >= 0.37 * glyph.Width &&
                Math.Abs(hole.Y + hole.Height / 2.0 - (glyph.Y + glyph.Height / 2.0)) <= 0.14 * glyph.Height)
                return true;
        }
        return false;
    }
}

internal static class SprintDetector
{
    private static readonly AnchoredRect Sprint = At1080p(1795, 967, 1882, 1053, AnchorMode.BottomRight);

    public static Signal<SprintObservation> Detect(DetectorFrame frame)
    {
        if (frame.Read(Sprint) is not { } sample)
            return Signal<SprintObservation>.Unavailable;

        using var hsv = HSV(sample);
        using var mask = new Mat();
        Mask(hsv, mask, frame.Thresholds, "sprint.yellow", new(18, 95, 175), new(38, 255, 255));
        int pixels = (int)Math.Round(Cv2.CountNonZero(mask) / frame.AreaScale);
        return Signal<SprintObservation>.Available(new(
            pixels >= frame.Thresholds.Number("sprint.minPixels", 220, 0, 10_000) &&
            pixels <= frame.Thresholds.Number("sprint.maxPixels", 3500, 0, 10_000), pixels));
    }
}

internal static class JumpPromptDetector
{
    private static readonly AnchoredRect Jump = At1080p(1767, 632, 1899, 750, AnchorMode.BottomRight);
    private static readonly AnchoredRect Runner = At1080p(1813, 675, 1855, 709, AnchorMode.BottomRight);
    private static readonly AnchoredRect Stroke = At1080p(1815, 754, 1854, 759, AnchorMode.BottomRight);
    private static readonly AnchoredRect Interior = At1080p(1820, 744, 1849, 752, AnchorMode.BottomRight);

    public static Signal<JumpPromptObservation> Detect(DetectorFrame frame)
    {
        var tuning = frame.Thresholds;
        double? yellow = Count(frame, Jump, "jump.yellow", new(18, 135, 155), new(38, 255, 255));
        if (yellow is null)
            return Signal<JumpPromptObservation>.Unavailable;
        int pixels = (int)Math.Round(yellow.Value);
        if (pixels < tuning.Number("jump.minPixels", 5200, 0, 20_000) ||
            pixels > tuning.Number("jump.maxPixels", 13800, 0, 20_000))
            return Signal<JumpPromptObservation>.Available(new(false, pixels));

        double? runner = Count(frame, Runner, "jump.cream", new(13, 4, 187), new(45, 122, 255));
        double? stroke = Count(frame, Stroke, "jump.cream", new(13, 4, 187), new(45, 122, 255));
        double? interior = Count(frame, Interior, "jump.interior", new(8, 25, 20), new(44, 240, 125));
        return runner is null || stroke is null || interior is null
            ? Signal<JumpPromptObservation>.Unavailable
            : Signal<JumpPromptObservation>.Available(new(
                runner >= tuning.Number("jump.runnerPixels", 420, 0, 2000) &&
                stroke >= tuning.Number("jump.strokePixels", 92, 0, 300) &&
                interior >= tuning.Number("jump.interiorPixels", 130, 0, 300), pixels));
    }

    private static double? Count(DetectorFrame frame, AnchoredRect roi, string key, Scalar lower, Scalar upper)
    {
        if (frame.Read(roi) is not { } sample)
            return null;
        using var hsv = HSV(sample);
        using var mask = new Mat();
        Mask(hsv, mask, frame.Thresholds, key, lower, upper);
        return Cv2.CountNonZero(mask) / frame.AreaScale;
    }
}
