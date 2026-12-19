using BetterPetitPlanet.Core.Geometry;
using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

internal static class MapUIInspector
{
    internal static readonly AnchoredRect GridToggle = new(.078, .032, .057, .048, AnchorMode.TopRight);
    internal static readonly AnchoredRect ZoomPlus = new(.035, .311, .002, .002, AnchorMode.TopLeft);
    private static readonly AnchoredRect Dock = new(.20, .89, .60, .08, AnchorMode.Stretch);
    private static readonly AnchoredRect SafeMap = new(.08, .096, .88, .696, AnchorMode.Stretch);

    // Retain the southern shore beside the tabs. Exclude the whole tab band from motion estimates.
    internal static Rect MotionArea(Size size) =>
        new(0, 0, size.Width, Math.Max(1, (int)Math.Floor(size.Height * ((.680 - .096) / .696))));

    internal static Mat TileValidity(Size size)
    {
        int right = (int)Math.Ceiling(size.Width * ((.384 - .08) / .88));
        int top = (int)Math.Floor(size.Height * ((.684 - .096) / .696));
        var mask = new Mat(size, MatType.CV_8UC1, Scalar.All(255));
        Cv2.Rectangle(mask, new Rect(0, top, right, size.Height - top), Scalar.All(0), -1);
        return mask;
    }

    public static Mat CropSafeMap(Mat frame)
    {
        using var crop = new Mat(frame, ToRect(frame, SafeMap));
        return crop.Clone();
    }

    public static (bool IsMap, bool HasGrid) Inspect(Mat frame, VisionThresholds thresholds)
    {
        using var toggle = new Mat(frame, ToRect(frame, GridToggle));
        using var hsv = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(toggle, hsv, ColorConversionCodes.BGR2HSV);
        var (lower, upper) = thresholds.Color("map.gridToggle", new(15, 100, 150), new(35, 255, 255));
        Cv2.InRange(hsv, lower, upper, mask);
        bool hasGrid = Cv2.CountNonZero(mask) / (double)mask.Total() >= thresholds.Number("map.gridToggleRatio", .22);
        if (hasGrid)
            return (true, true);

        using var dock = new Mat(frame, ToRect(frame, Dock));
        Cv2.MeanStdDev(dock, out var means, out var spread);
        double mean = (means.Val0 + means.Val1 + means.Val2) / 3;
        double variance = 0;
        for (int channel = 0; channel < 3; channel++)
        {
            double deviation = means[channel] - mean;
            variance += spread[channel] * spread[channel] + deviation * deviation;
        }
        return (mean is >= 45 and <= 110 && variance / 3 < 60 * 60, false);
    }

    public static unsafe bool IsStalled(Mat previous, Mat current, double threshold)
    {
        if (previous.Empty() || previous.Size() != current.Size())
            return false;

        var size = new Size(Math.Max(1, previous.Width / 8), Math.Max(1, previous.Height / 8));
        var area = MotionArea(previous.Size());
        using var a = new Mat(previous, area);
        using var b = new Mat(current, area);
        using var first = new Mat();
        using var second = new Mat();
        using var delta = new Mat();
        Cv2.Resize(a, first, size, interpolation: InterpolationFlags.Area);
        Cv2.Resize(b, second, size, interpolation: InterpolationFlags.Area);
        Cv2.Absdiff(first, second, delta);
        var mean = Cv2.Mean(delta);
        if ((mean.Val0 + mean.Val1 + mean.Val2) / 3 > threshold + 1)
            return false;

        // Sparse animated weather and ocean pixels do not determine the viewport's motion.
        int bytes = delta.Rows * delta.Cols * delta.Channels();
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        for (int row = 0; row < delta.Rows; row++)
        {
            byte* data = (byte*)delta.Ptr(row);
            for (int pixel = 0; pixel < delta.Cols * delta.Channels(); pixel++)
                histogram[data[pixel]]++;
        }
        double rank = .75 * (bytes - 1);
        int lowerRank = (int)Math.Floor(rank), upperRank = (int)Math.Ceiling(rank);
        int lowerValue = -1, cumulative = 0;
        for (int value = 0; value < histogram.Length; value++)
        {
            cumulative += histogram[value];
            if (lowerValue < 0 && cumulative > lowerRank)
                lowerValue = value;
            if (cumulative > upperRank)
                return lowerValue + (rank - lowerRank) * (value - lowerValue) <= threshold;
        }
        return false;
    }

    private static Rect ToRect(Mat frame, AnchoredRect region)
    {
        var bounds = CoordinateMapper.ToClientPixels(region, new(frame.Width, frame.Height));
        return new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }
}
