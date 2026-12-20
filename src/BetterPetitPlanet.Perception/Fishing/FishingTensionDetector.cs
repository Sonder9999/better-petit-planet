using BetterPetitPlanet.Capture;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;

namespace BetterPetitPlanet.Perception.Fishing;

internal sealed partial class FishingTensionDetector : IDisposable
{
    private readonly Mat _hsv = new();
    private readonly Mat _red = new(), _bright = new(), _ridge = new(), _small = new();
    private readonly Mat _low = new(), _high = new(), _dilated = new();
    private readonly Mat _component = new(), _core = new();
    private readonly Mat _ellipse3x3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
    private Mat? _vertical, _horizontal;
    private int _kernelLength;
    private const int Stations = 96;

    private readonly record struct Candidate(LineSegmentGeometry Line, TensionLevel Color, int Support,
        double RedMinusGreen, double GreenMinusBlue);

    // Gate both search and narrow-band tracking with the wheel from the same capture.
    public static bool HasReelIcon(Signal<FishingButtonObservation> button) =>
        button is { IsValid: true, Value.HasReelIcon: true };

    // All sampling and fitting use crop-local coordinates. Publish only client coordinates.
    public TensionResult Detect(CaptureFrame sample, VisionThresholds thresholds,
        LineSegmentGeometry? prediction, TensionLevel previousLevel, PixelRect locked, bool trackMotion)
    {
        using var bgr = VisionPixels.Convert(sample, ColorConversionCodes.BGRA2BGR);
        double scale = FishingRegions.LengthScale(sample.Info.ClientScreenRect.Size);
        var roi = sample.SourceROI;
        var candidate = prediction is null ? null : Track(bgr, Offset(prediction, -roi.X, -roi.Y), scale, thresholds);
        var path = candidate.HasValue ? LineDetectionPath.Track : LineDetectionPath.Search;
        candidate ??= Search(bgr, scale, thresholds);
        var raw = candidate?.Color ?? TensionLevel.None;
        var level = raw;
        var line = candidate is { } ridge ? Offset(ridge.Line, roi.X, roi.Y) : null;
        if (candidate is { } hit &&
            ((previousLevel == TensionLevel.YellowCaution &&
              hit.RedMinusGreen >= thresholds.Number("fishing.line.amberRedDelta", 85, 0, 255)) ||
             (previousLevel == TensionLevel.RedDanger &&
              hit.RedMinusGreen >= thresholds.Number("fishing.line.pinkRedDelta", 40, 0, 255) &&
              hit.GreenMinusBlue < thresholds.Number("fishing.line.pinkGreenDelta", 0, -255, 255))))
            level = TensionLevel.RedDanger;

        int redPx = 0;
        if (level != TensionLevel.RedDanger)
        {
            double min = thresholds.Number("fishing.line.redPixels", 120, 1, 10000);
            var strict = StrictRed(bgr, roi, locked, scale, thresholds, min);
            redPx = strict.Sum1080;
            if (redPx >= min && strict.BestSeg is not null)
            {
                line = strict.BestSeg;
                level = TensionLevel.RedDanger;
                path = LineDetectionPath.StrictRed;
            }
        }

        LineSegmentGeometry? motion = null;
        if (trackMotion && path != LineDetectionPath.StrictRed && candidate is { } verified &&
            FindEndpoints(bgr, verified.Line, scale, thresholds) is { } endpoints)
            motion = Offset(endpoints, roi.X, roi.Y);

        // Only strict red measures mask area. Ridge support is a separate unit.
        return new(level, redPx, 0, 0, line, MotionLine: motion, RawLevel: raw,
            SupportStations: path == LineDetectionPath.StrictRed ? 0 : candidate?.Support ?? 0,
            DetectionPath: path, Failure: line is null ? LineDetectionFailure.NoVerifiedLine : LineDetectionFailure.None);
    }

    private static LineSegmentGeometry Offset(LineSegmentGeometry line, int x, int y) =>
        line with { X1 = line.X1 + x, X2 = line.X2 + x, Y1 = line.Y1 + y, Y2 = line.Y2 + y };

    // Hough and band fitting return a visible core, not necessarily the physical endpoints.
    // Extend both ways from its middle. Refuse clipped, broken or rod-sized observations.
    private static unsafe LineSegmentGeometry? FindEndpoints(Mat bgr, LineSegmentGeometry line, double scale, VisionThresholds thresholds)
    {
        if (line.Length1080p < thresholds.Number("fishing.line.motionCoreLength", 350, 1, 1920) ||
            line.ContinuityRatio < thresholds.Number("fishing.line.motionContinuity", 0.85, 0, 1) ||
            line.Y2 - line.Y1 < thresholds.Number("fishing.line.motionCoreHeight", 70, 1, 255) * scale)
            return null;

        double length = line.Length1080p * scale;
        double ux = (line.X2 - line.X1) / length, uy = (line.Y2 - line.Y1) / length;
        int width = bgr.Width, height = bgr.Height;
        byte* data = bgr.DataPointer;
        long step = bgr.Step();
        int radius = Math.Max(2, (int)Math.Round(thresholds.Number("fishing.line.endpointRadius", 4, 1, 20) * scale));
        int side = Math.Max(radius + 1, (int)Math.Round(thresholds.Number("fishing.line.endpointSide", 10, 1, 60) * scale));
        double minRed = thresholds.Number("fishing.line.minRed", 185, 1, 255);
        double contrast = thresholds.Number("fishing.line.minContrast", 18, 1, 255);
        int maxMisses = (int)thresholds.Number("fishing.line.endpointMisses", 3, 1, 10);
        int margin = side + radius + 1;
        if (!Extend(-1, out var rod) || !Extend(1, out var fish)) return null;
        double dx = fish.X - rod.X, dy = fish.Y - rod.Y;
        double span = Math.Sqrt(dx * dx + dy * dy) / scale;
        if (span < thresholds.Number("fishing.line.motionLength", 400, 1, 1920) ||
            span < thresholds.Number("fishing.line.endpointSpanRatio", 0.9, 0, 1) * line.Length1080p) return null;
        return line with { X1 = rod.X, Y1 = rod.Y, X2 = fish.X, Y2 = fish.Y, Length1080p = span };

        bool Extend(int direction, out Point end)
        {
            end = default;
            int misses = 0;
            for (double t = length * .5; ; t += direction * Math.Max(1, 4 * scale))
            {
                double x = line.X1 + t * ux, y = line.Y1 + t * uy;
                if (x < margin || y < margin || x >= width - margin || y >= height - margin) return false;
                int peak = 0, center = 0;
                for (int d = -radius; d <= radius; d++)
                {
                    int r = Red(d);
                    if (r > peak) { peak = r; center = d; }
                }
                if (peak >= minRed && peak - Math.Max(Red(center - side), Red(center + side)) >= contrast)
                {
                    end = new Point((int)Math.Round(x - center * uy), (int)Math.Round(y + center * ux));
                    misses = 0;
                }
                else if (++misses >= maxMisses)
                    return end != default;

                int Red(int d) => data[(long)Math.Round(y + d * ux) * step + (int)Math.Round(x - d * uy) * 3 + 2];
            }
        }
    }

    private Candidate? Search(Mat bgr, double scale, VisionThresholds thresholds)
    {
        int length = Math.Max(5, (int)Math.Round(thresholds.Number("fishing.line.topHatLength", 15, 3, 63) * scale) | 1);
        if (_kernelLength != length)
        {
            _vertical?.Dispose();
            _horizontal?.Dispose();
            _vertical = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, length));
            _horizontal = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(length, 1));
            _kernelLength = length;
        }
        Cv2.ExtractChannel(bgr, _red, 2);
        Cv2.Threshold(_red, _bright, thresholds.Number("fishing.line.topHatRed", 184, 1, 255), 255, ThresholdTypes.Binary);
        return SearchDirection(bgr, scale, _vertical!, thresholds)
            ?? SearchDirection(bgr, scale, _horizontal!, thresholds);
    }

    private Candidate? SearchDirection(Mat bgr, double scale, Mat kernel, VisionThresholds thresholds)
    {
        // Threshold before decimation so a thin saturated core is not averaged into the sky.
        Cv2.MorphologyEx(_red, _ridge, MorphTypes.TopHat, kernel);
        Cv2.Threshold(_ridge, _ridge, thresholds.Number("fishing.line.topHatContrast", 21, 1, 255), 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(_ridge, _bright, _ridge);
        if (bgr.Width < 2 || bgr.Height < 2) return null;
        Cv2.Resize(_ridge, _small, new Size(bgr.Width / 2, bgr.Height / 2), 0, 0, InterpolationFlags.Nearest);
        double votes = thresholds.Number("fishing.line.houghVotes", 28, 1, 255);
        var lines = Cv2.HoughLinesP(_small, 1, Math.PI / 360, Math.Max(10, (int)Math.Round(votes * scale)),
            thresholds.Number("fishing.line.houghLength", 85, 5, 500) * scale,
            thresholds.Number("fishing.line.houghGap", 8, 0, 100) * scale);
        // Select only the longest peaks without sorting the full Hough result.
        int peakCount = Math.Min((int)thresholds.Number("fishing.line.houghPeaks", 4, 1, 32), lines.Length);
        for (int i = 0; i < peakCount; i++)
        {
            int longest = i;
            for (int j = i + 1; j < lines.Length; j++)
                if (LengthSquared(lines[j]) > LengthSquared(lines[longest])) longest = j;
            (lines[i], lines[longest]) = (lines[longest], lines[i]);
            var (a, b) = (lines[i].P1, lines[i].P2);
            var result = Verify(bgr, 2 * a.X, 2 * a.Y, 2 * b.X, 2 * b.Y, scale, thresholds);
            if (result.HasValue) return result;
        }
        return null;

        static long LengthSquared(LineSegmentPoint line)
        {
            long dx = line.P2.X - line.P1.X, dy = line.P2.Y - line.P1.Y;
            return dx * dx + dy * dy;
        }
    }

    private static unsafe Candidate? Track(Mat bgr, LineSegmentGeometry line, double scale, VisionThresholds thresholds)
    {
        if ((uint)line.X1 >= bgr.Width || (uint)line.X2 >= bgr.Width) return null;
        int dx = line.X2 - line.X1, dy = line.Y2 - line.Y1;
        double minSpan = thresholds.Number("fishing.line.bandSpan", 240, 10, 1920) * scale;
        int minSupport = (int)thresholds.Number("fishing.line.bandSupport", 64, 3, 100);
        int refitSupport = (int)thresholds.Number("fishing.line.bandRefitSupport", 60, 3, 100);
        double coarse = thresholds.Number("fishing.line.bandCoarseTolerance", 6, 1, 40) * scale;
        double fine = thresholds.Number("fishing.line.bandFineTolerance", 3, 1, 40) * scale;
        double minRed = thresholds.Number("fishing.line.bandRed", 182, 1, 255);
        double minContrast = thresholds.Number("fishing.line.bandContrast", 16, 1, 255);
        if (Math.Abs(dx) < minSpan) return null;
        const int count = 100;
        Span<int> xs = stackalloc int[count], ys = stackalloc int[count];
        Span<bool> valid = stackalloc bool[count];
        int radius = Math.Max(1, (int)Math.Round(thresholds.Number("fishing.line.bandRadius", 39, 1, 150) * scale));
        int flank = Math.Max(1, (int)Math.Round(thresholds.Number("fishing.line.bandFlank", 9, 1, 50) * scale));
        byte* data = bgr.DataPointer;
        int height = bgr.Height;
        long step = bgr.Step();
        for (int i = 0; i < count; i++)
        {
            int x = xs[i] = (int)Math.Round(line.X1 + dx * (double)i / (count - 1));
            int y = (int)Math.Round(line.Y1 + dy * (double)(x - line.X1) / dx);
            int best = 0;
            ys[i] = -1;
            for (int d = Math.Max(-radius, flank - y); d <= radius && y + d + flank < height; d++)
            {
                byte* p = data + (y + d) * step + x * 3 + 2;
                int red = *p;
                if (red < minRed) continue;
                int contrast = red - Math.Max(p[-flank * step], p[flank * step]);
                int score = contrast + red / 2 - Math.Abs(d) / 2;
                if (contrast < minContrast || score <= best) continue;
                best = score;
                ys[i] = y + d;
            }
            valid[i] = ys[i] >= 0;
        }

        double slope = 0, intercept = 0;
        int first = 0, last = 0, accepted = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            double sx = 0, sy = 0, sxx = 0, sxy = 0;
            int n = 0;
            for (int i = 0; i < count; i++)
            {
                if (!valid[i]) continue;
                double x = xs[i], y = ys[i];
                sx += x;
                sy += y;
                sxx += x * x;
                sxy += x * y;
                n++;
            }
            if (n < (pass == 0 ? minSupport : refitSupport) || n * sxx <= sx * sx) return null;
            slope = (n * sxy - sx * sy) / (n * sxx - sx * sx);
            intercept = (sy - slope * sx) / n;
            accepted = 0;
            for (int i = 0; i < count; i++)
            {
                valid[i] = ys[i] >= 0 && Math.Abs(xs[i] * slope + intercept - ys[i]) <= (pass == 0 ? coarse : fine);
                if (!valid[i]) continue;
                if (accepted++ == 0) first = xs[i];
                last = xs[i];
            }
        }
        if (accepted < minSupport || Math.Abs(last - first) < minSpan) return null;
        return Verify(bgr, first, (int)Math.Round(first * slope + intercept),
            last, (int)Math.Round(last * slope + intercept), scale, thresholds);
    }

    private static unsafe Candidate? Verify(Mat bgr, int x1, int y1, int x2, int y2, double scale, VisionThresholds thresholds)
    {
        if ((uint)y1 >= bgr.Height || (uint)y2 >= bgr.Height) return null;
        double dx = x2 - x1, dy = y2 - y1, length = Math.Sqrt(dx * dx + dy * dy);
        if (length < thresholds.Number("fishing.line.minLength", 160, 1, 1920) * scale) return null;
        double nx = -dy / length, ny = dx / length;
        int radius = Math.Max(1, (int)Math.Round(thresholds.Number("fishing.line.sampleRadius", 4, 1, 20) * scale));
        int near = Math.Max(1, (int)Math.Round(thresholds.Number("fishing.line.nearFlank", 5, 1, 40) * scale));
        int far = Math.Max(near, (int)Math.Round(thresholds.Number("fishing.line.farFlank", 15, 1, 60) * scale));
        int margin = radius + far + 1;
        int width = bgr.Width, height = bgr.Height;
        long step = bgr.Step();
        byte* data = bgr.DataPointer;
        Span<byte> blue = stackalloc byte[Stations], green = stackalloc byte[Stations], red = stackalloc byte[Stations];
        double minRed = thresholds.Number("fishing.line.minRed", 185, 1, 255);
        double contrast = thresholds.Number("fishing.line.minContrast", 18, 1, 255);
        double peakTolerance = thresholds.Number("fishing.line.peakTolerance", 8, 0, 255);
        int support = 0;
        for (int i = 0; i < Stations; i++)
        {
            double fraction = .04 + .92 * i / (Stations - 1);
            double x = x1 + fraction * dx, y = y1 + fraction * dy;
            if (x < margin || y < margin || x >= width - margin || y >= height - margin) continue;
            int peak = 0;
            for (int d = -radius; d <= radius; d++)
                peak = Math.Max(peak, Pixel(d)[2]);
            if (peak < minRed) continue;

            int sum = 0, n = 0;
            for (int d = -radius; d <= radius; d++)
                if (Pixel(d)[2] >= peak - peakTolerance) { sum += d; n++; }
            int center = (int)Math.Round((double)sum / n);
            byte* p = Pixel(center);
            if (p[2] < minRed) continue;
            int left = 0, right = 0;
            for (int d = near; d <= far; d++)
            {
                left += Pixel(center - d)[2];
                right += Pixel(center + d)[2];
            }
            if ((p[2] - contrast) * (far - near + 1) < Math.Max(left, right)) continue;
            blue[support] = p[0];
            green[support] = p[1];
            red[support++] = p[2];

            byte* Pixel(int d) => data + (long)Math.Round(y + ny * d) * step + (int)Math.Round(x + nx * d) * 3;
        }

        if (support < thresholds.Number("fishing.line.minSupport", 62, 1, 96)) return null;
        double b = Median(blue[..support]), g = Median(green[..support]), r = Median(red[..support]);
        TensionLevel color;
        if (r - g >= thresholds.Number("fishing.line.redDelta", 95, 1, 255) ||
            (r - g >= thresholds.Number("fishing.line.warmRedDelta", 55, 1, 255) &&
             g - b < thresholds.Number("fishing.line.warmGreenDelta", 25, -255, 255)))
            color = TensionLevel.RedDanger;
        else if (g - b >= thresholds.Number("fishing.line.yellowDelta", 42, 1, 255))
            color = TensionLevel.YellowCaution;
        else if (g >= thresholds.Number("fishing.line.whiteGreen", 165, 1, 255) &&
                 b >= thresholds.Number("fishing.line.whiteBlue", 155, 1, 255))
            color = TensionLevel.WhiteSafe;
        else
            return null;

        if (y1 > y2) (x1, y1, x2, y2) = (x2, y2, x1, y1);
        double angle = (Math.Atan2(dy, dx) * 180 / Math.PI + 180) % 180;
        var line = new LineSegmentGeometry(x1, y1, x2, y2, angle, length / scale, 0, 0, support / (double)Stations);
        return new Candidate(line, color, support, r - g, g - b);

        static double Median(Span<byte> values)
        {
            values.Sort();
            return (values[values.Length / 2] + values[(values.Length - 1) / 2]) * .5;
        }
    }

    public void Dispose()
    {
        _hsv.Dispose();
        _red.Dispose();
        _bright.Dispose();
        _ridge.Dispose();
        _small.Dispose();
        _low.Dispose();
        _high.Dispose();
        _dilated.Dispose();
        _component.Dispose();
        _core.Dispose();
        _ellipse3x3.Dispose();
        _vertical?.Dispose();
        _horizontal?.Dispose();
    }
}
