using System.Collections.Immutable;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelSize = System.Drawing.Size;
using static BetterPetitPlanet.Perception.VisionPixels;

namespace BetterPetitPlanet.Perception;

internal static class HighlightPinDetector
{
    private static readonly AnchoredRect World = new(0.08, 0.10, 0.83, 0.82, AnchorMode.Stretch);
    private static readonly HighlightPinKind[] Kinds = [HighlightPinKind.FishHook, HighlightPinKind.Bug, HighlightPinKind.BeachCreature];

    public static Func<Signal<HighlightPinObservation>>? Prepare(DetectorFrame frame)
    {
        var region = CoordinateMapper.ToClientPixels(World, frame.ClientSize);
        double downscale = Math.Min(1, 1080.0 / frame.ClientSize.Height);
        var size = new PixelSize(Math.Max(1, (int)Math.Round(region.Width * downscale)),
            Math.Max(1, (int)Math.Round(region.Height * downscale)));
        var sample = frame.Read(region, size);
        var profile = frame.Profile;
        double lengthScale = frame.LengthScale * downscale;
        return sample is not null ? () => Detect(sample, profile, lengthScale) : null;
    }

    private static Signal<HighlightPinObservation> Detect(CaptureFrame sample, PerceptionProfile profile, double lengthScale)
    {
        var tuning = profile.Thresholds;
        var candidates = Kinds.Select(kind => (Kind: kind, Template: profile.Templates?.Get($"highlight_pins/{kind}")))
            .Where(pair => pair.Template is not null).ToArray();
        if (candidates.Length == 0)
            return Signal<HighlightPinObservation>.Unavailable;
        using var bgr = Convert(sample, ColorConversionCodes.BGRA2BGR);
        using var hsv = new Mat();
        using var yellow = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        Mask(hsv, yellow, tuning, "pin.yellow", new(18, 145, 200), new(32, 255, 255));
        Cv2.FindContours(yellow, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var matches = new List<HighlightPinMatch>();
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            double area = Cv2.ContourArea(contour);
            if (!IsTeardrop(contour, box, area, lengthScale))
                continue;

            using var patch = new Mat(bgr, box);
            using var normalized = new Mat();
            Cv2.Resize(patch, normalized, new Size(64, 72));
            Cv2.CvtColor(normalized, normalized, ColorConversionCodes.BGR2HSV);
            using var interior = new Mat(normalized, new Rect(8, 11, 48, 46));
            using var silhouette = new Mat();
            using var bright = new Mat();
            Mask(interior, silhouette, tuning, "pin.silhouette", new(8, 45, 15), new(40, 230, 155));
            Mask(interior, bright, tuning, "pin.brightCenter", new(16, 70, 170), new(41, 255, 255));
            if (Ratio(silhouette) is < 0.09 or > 0.55 || Ratio(bright) < 0.35)
                continue;

            var ranked = candidates.Select(pair => (pair.Kind, Score: Match(silhouette, pair.Template)))
                .OrderByDescending(pair => pair.Score).ToArray();
            var (kind, score) = ranked[0];
            if (score >= tuning.Number("pin.match", 0.72) &&
                score - (ranked.Length > 1 ? ranked[1].Score : 0) >= tuning.Number("pin.margin", 0.10))
            {
                matches.Add(new(kind, score, ToClientBounds(sample, box), (int)Math.Round(area / (lengthScale * lengthScale))));
            }
        }

        return Signal<HighlightPinObservation>.Available(new(matches.OrderByDescending(match => match.Confidence).ToImmutableArray()));
    }

    private static bool IsTeardrop(Point[] contour, Rect box, double area, double scale)
    {
        if (box.Width / scale is < 45 or > 105 || box.Height / scale is < 50 or > 115 ||
            box.Width / (double)box.Height is < 0.72 or > 1.08 ||
            area / (box.Width * (double)box.Height) is < 0.59 or > 0.83)
            return false;

        using var shape = new Mat(box.Height, box.Width, MatType.CV_8UC1, Scalar.All(0));
        Cv2.DrawContours(shape, [contour], 0, Scalar.All(255), -1, LineTypes.Link8, null, int.MaxValue, new Point(-box.X, -box.Y));
        return RowFill(0.20) >= 0.69 && RowFill(0.50) >= 0.82 && RowFill(0.66) >= 0.73 && RowFill(0.90) <= 0.51;

        double RowFill(double fraction)
        {
            using var row = shape.Row((int)Math.Round(fraction * (box.Height - 1)));
            return Ratio(row);
        }
    }
}
