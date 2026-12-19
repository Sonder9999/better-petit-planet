using BetterPetitPlanet.Capture;
using OpenCvSharp;

namespace BetterPetitPlanet.Perception;

public readonly record struct HoldProgressSnapshot(double YellowRatio, double DarkPillRatio, double RightEdgeYellowRatio)
{
    public double PillPresenceRatio => Math.Min(1, YellowRatio + DarkPillRatio);
}

public static class AutoPickHoldProgressAnalyzer
{
    // The caller supplies the same centered 16:9 prompt ROI as pickup OCR, even after the glyph disappears.
    public static HoldProgressSnapshot Evaluate(CaptureFrame prompt, VisionThresholds thresholds)
    {
        if (prompt.Width < 20 || prompt.Height < 10)
            return default;

        int left = (int)(prompt.Width * thresholds.Number("pickup.hold.left", .22, 0, .45));
        int right = (int)(prompt.Width * thresholds.Number("pickup.hold.right", .96, .55, 1));
        int margin = (int)(prompt.Height * thresholds.Number("pickup.hold.margin", .18, 0, .4));
        using var HSV = VisionPixels.Convert(prompt, ColorConversionCodes.BGR2HSV);
        using var inner = new Mat(HSV, new Rect(left, margin, right - left, prompt.Height - 2 * margin));
        var yellow = thresholds.Color("pickup.hold.yellow", new(17, 130, 170), new(28, 235, 240));
        var dark = thresholds.Color("pickup.hold.dark", new(0, 0, 35), new(180, 85, 75));
        using var fill = new Mat();
        using var background = new Mat();
        Cv2.InRange(inner, yellow.Lower, yellow.Upper, fill);
        Cv2.InRange(inner, dark.Lower, dark.Upper, background);
        int edge = (int)(inner.Width * thresholds.Number("pickup.hold.edgeStart", .82, .5, .99));
        using var slice = new Mat(fill, new Rect(edge, 0, inner.Width - edge, inner.Height));
        return new(Ratio(fill), Ratio(background), Ratio(slice));
    }

    private static double Ratio(Mat mask) => Cv2.CountNonZero(mask) / (double)(mask.Width * mask.Height);
}
