using System.Collections.Immutable;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelSize = System.Drawing.Size;
using static BetterPetitPlanet.Perception.VisionPixels;

namespace BetterPetitPlanet.Perception;

internal static class CollectiblePopupDetector
{
    private static readonly AnchoredRect[] Rows =
    [
        new(0.015, 0.395, 0.175, 0.070, AnchorMode.BottomLeft),
        new(0.015, 0.325, 0.175, 0.070, AnchorMode.BottomLeft)
    ];
    private static readonly PixelSize AnalysisSize = new(336, 75);

    public static Func<Signal<CollectiblePopupObservation>>? Prepare(DetectorFrame frame)
    {
        var samples = new CaptureFrame[Rows.Length];
        for (int row = 0; row < Rows.Length; row++)
        {
            if (frame.Read(Rows[row], AnalysisSize) is not { } sample)
                return null;
            samples[row] = sample;
        }
        var thresholds = frame.Thresholds;
        return () => Detect(samples, thresholds);
    }

    private static Signal<CollectiblePopupObservation> Detect(CaptureFrame[] samples, VisionThresholds thresholds)
    {
        var rows = ImmutableArray.CreateBuilder<CollectiblePopupSlot>(samples.Length);
        for (int row = 0; row < samples.Length; row++)
            rows.Add(DetectRow(row, samples[row], thresholds));
        return Signal<CollectiblePopupObservation>.Available(new(rows.MoveToImmutable()));
    }

    private static CollectiblePopupSlot DetectRow(int row, CaptureFrame sample, VisionThresholds tuning)
    {
        const int textBandTop = 24;
        using var gray = Convert(sample, ColorConversionCodes.BGRA2GRAY);
        using var mask = new Mat();
        Cv2.Threshold(gray, mask, tuning.Number("collectible.darkValue", 145, 0, 255), 255, ThresholdTypes.BinaryInv);
        double darkRatio = Ratio(mask);
        if (darkRatio < tuning.Number("collectible.darkRatio", 0.35))
            return new(row, default, darkRatio, 0);

        using var hsv = HSV(sample);
        Mask(hsv, mask, tuning, "collectible.ink", new(0, 0, 185), new(180, 100, 255));
        using var textBand = new Mat(mask, new Rect(0, textBandTop, AnalysisSize.Width, 34));
        using var joined = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(11, 3));
        Cv2.MorphologyEx(textBand, joined, MorphTypes.Close, kernel);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int components = Cv2.ConnectedComponentsWithStats(joined, labels, stats, centers);
        Rect best = default;
        int bestInk = 0;
        for (int index = 1; index < components; index++)
        {
            var box = new Rect(stats.At<int>(index, 0), stats.At<int>(index, 1), stats.At<int>(index, 2), stats.At<int>(index, 3));
            if (box.X > 105 || box.Y is < 2 or > 10 || box.Bottom > 33 ||
                box.Width is < 34 or > 245 || box.Height is < 18 or > 29)
                continue;
            using var original = new Mat(textBand, box);
            int ink = Cv2.CountNonZero(original);
            if (ink > bestInk && ink >= tuning.Number("collectible.minInk", 285, 0, 5_000) && Ratio(original) is >= 0.18 and <= 0.80)
                (best, bestInk) = (box, ink);
        }

        if (bestInk == 0)
            return new(row, default, darkRatio, 0);
        var padded = new Rect(best.X - 3, textBandTop + best.Y - 3, best.Width + 6, best.Height + 6);
        var bounds = new Rect(0, 0, sample.Width, sample.Height).Intersect(padded);
        return new(row, ToClientBounds(sample, bounds), darkRatio, bestInk);
    }
}
