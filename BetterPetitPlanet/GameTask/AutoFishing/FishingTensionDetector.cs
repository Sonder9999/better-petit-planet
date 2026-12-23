using System;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>Wheel-gated ridge tracking with the original strict red detector as a safety net.</summary>
public sealed class FishingTensionDetector(Core.Config.FishingReelConfig? reel = null) : IDisposable
{
    private readonly int _wheelMaxWhitePx = (reel ?? new()).WheelMaxWhitePx1080p;
    private readonly RoundLineRegionTracker _prediction = new();
    private readonly Mat _buttonHsv = new(), _buttonWhite = new(), _hsv = new();
    private readonly Mat _red = new(), _bright = new(), _ridge = new(), _small = new();
    private readonly Mat _low = new(), _high = new(), _dilated = new();
    private readonly Mat _component = new(), _core = new();
    private readonly Mat _ellipse3x3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
    private Mat? _vertical, _horizontal;
    private int _kernelLength;
    private const int Stations = 96;

    private readonly record struct Candidate(LineSegmentGeometry Line, TensionLevel Color, int Support,
        double RedMinusGreen, double GreenMinusBlue);

    public void Reset() => _prediction.Reset();

    public TensionResult Detect(Mat bgr, long nowMs = 0, RoundLineRegionTracker? regionTracker = null, Mat? sharedHsv = null)
    {
        var tracker = regionTracker ?? _prediction;
        if (bgr is null || bgr.Empty())
        {
            tracker.Reset();
            return new TensionResult(Failure: LineDetectionFailure.EmptyFrame);
        }

        if (bgr.Type() != MatType.CV_8UC3)
            throw new ArgumentException("Expected an 8-bit BGR frame.", nameof(bgr));
        double area = FishingNormalizedRect.AreaScaleFrom1080p(bgr.Width, bgr.Height);
        if (!DetectReelWheelIcon(bgr, area, sharedHsv, out int wheelPx))
        {
            tracker.Reset();
            return new TensionResult(Failure: LineDetectionFailure.MissingWheel, WheelWhitePx1080p: wheelPx);
        }

        return DetectLine(bgr, sharedHsv, nowMs, tracker, regionTracker is not null, area, wheelPx);
    }

    private bool DetectReelWheelIcon(Mat bgr, double area, Mat? sharedHsv, out int whitePx)
    {
        using var button = FishingBiteDetector.BiteButtonRoi.CropView(sharedHsv ?? bgr, out _);
        if (sharedHsv is null)
            Cv2.CvtColor(button, _buttonHsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(sharedHsv is null ? _buttonHsv : button,
            new Scalar(0, 0, 170), new Scalar(180, 60, 255), _buttonWhite);
        whitePx = (int)Math.Round(Cv2.CountNonZero(_buttonWhite) / area);
        return whitePx >= 2000 && whitePx <= _wheelMaxWhitePx && whitePx < button.Total() / area;
    }

    private TensionResult DetectLine(Mat bgr, Mat? sharedHsv, long nowMs, RoundLineRegionTracker tracker,
        bool showLock, double area, int wheelPx)
    {
        int w = bgr.Width, h = bgr.Height;
        double scale = FishingNormalizedRect.LengthScaleFrom1080p(w, h);
        var roi = RoundLineRegionTracker.LineBaseRoi.ToPixelRect(w, h);
        var previous = tracker.BeginFrame(w, h, nowMs);
        var candidate = previous is null ? null : Track(bgr, previous, scale);
        var path = candidate.HasValue ? LineDetectionPath.Track : LineDetectionPath.Search;
        candidate ??= Search(bgr, roi, scale);
        var raw = candidate?.Color ?? TensionLevel.None;
        var level = raw;
        var line = candidate?.Line;
        if (candidate is { } hit &&
            ((tracker.PreviousLevel == TensionLevel.YellowCaution && hit.RedMinusGreen >= 85) ||
             (tracker.PreviousLevel == TensionLevel.RedDanger && hit.RedMinusGreen >= 40 && hit.GreenMinusBlue < 0)))
            level = TensionLevel.RedDanger;

        int redPx = 0;
        if (level != TensionLevel.RedDanger)
        {
            var strict = StrictRed(bgr, sharedHsv, roi, tracker.LockedRoi, area, scale);
            redPx = strict.Sum1080;
            if (redPx >= 120 && strict.BestSeg is not null)
            {
                line = strict.BestSeg;
                level = TensionLevel.RedDanger;
                path = LineDetectionPath.StrictRed;
            }
        }

        tracker.Observe(nowMs, line, level, path);
        var debugRoi = showLock ? tracker.Update(nowMs, w, h, true, line) : null;
        // Legacy pixel fields only hold measured mask areas. Never put station counts in them.
        return new TensionResult(level, RedLinePx1080p: redPx, IsReelIconPresent: true,
            LockedRoi: debugRoi, PrimaryLine: line, HasLineEvidence: line is not null,
            MotionLine: path != LineDetectionPath.StrictRed && line is not null ? FindEndpoints(bgr, line, scale) : null,
            RawLevel: raw, SupportStations: path == LineDetectionPath.StrictRed ? 0 : candidate?.Support ?? 0,
            DetectionPath: path, WheelWhitePx1080p: wheelPx,
            Failure: line is null ? LineDetectionFailure.NoVerifiedLine : LineDetectionFailure.None);
    }

    // Hough and band fitting return a visible core, not necessarily the physical endpoints.
    // Extend both ways from its middle. Refuse clipped, broken or rod-sized observations.
    private static unsafe LineSegmentGeometry? FindEndpoints(Mat bgr, LineSegmentGeometry line, double scale)
    {
        if (line.Length1080p < 350 || line.ContinuityRatio < .85 || line.Y2 - line.Y1 < 70 * scale)
            return null;

        double length = line.Length1080p * scale;
        double ux = (line.X2 - line.X1) / length, uy = (line.Y2 - line.Y1) / length;
        int width = bgr.Width, height = bgr.Height;
        byte* data = bgr.DataPointer;
        long step = bgr.Step();
        int radius = Math.Max(2, (int)Math.Round(4 * scale));
        int side = Math.Max(radius + 1, (int)Math.Round(10 * scale));
        int margin = side + radius + 1;
        if (!Extend(-1, out var rod) || !Extend(1, out var fish)) return null;
        double dx = fish.X - rod.X, dy = fish.Y - rod.Y;
        double span = Math.Sqrt(dx * dx + dy * dy) / scale;
        if (span < 400 || span < .9 * line.Length1080p) return null;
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
                if (peak >= 185 && peak - Math.Max(Red(center - side), Red(center + side)) >= 18)
                {
                    end = new Point((int)Math.Round(x - center * uy), (int)Math.Round(y + center * ux));
                    misses = 0;
                }
                else if (++misses >= 3)
                    return end != default;

                int Red(int d) => data[(long)Math.Round(y + d * ux) * step + (int)Math.Round(x - d * uy) * 3 + 2];
            }
        }
    }

    private Candidate? Search(Mat bgr, FishingPixelRect roi, double scale)
    {
        int length = Math.Max(5, (int)Math.Round(15 * scale) | 1);
        if (_kernelLength != length)
        {
            _vertical?.Dispose();
            _horizontal?.Dispose();
            _vertical = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, length));
            _horizontal = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(length, 1));
            _kernelLength = length;
        }
        using var crop = roi.CropView(bgr);
        Cv2.ExtractChannel(crop, _red, 2);
        Cv2.Threshold(_red, _bright, 184, 255, ThresholdTypes.Binary);
        return SearchDirection(bgr, roi, scale, _vertical!) ?? SearchDirection(bgr, roi, scale, _horizontal!);
    }

    private Candidate? SearchDirection(Mat bgr, FishingPixelRect roi, double scale, Mat kernel)
    {
        // Threshold before decimation so a thin saturated core is not averaged into the sky.
        Cv2.MorphologyEx(_red, _ridge, MorphTypes.TopHat, kernel);
        Cv2.Threshold(_ridge, _ridge, 21, 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(_ridge, _bright, _ridge);
        if (roi.Width < 2 || roi.Height < 2) return null;
        Cv2.Resize(_ridge, _small, new Size(roi.Width / 2, roi.Height / 2), 0, 0, InterpolationFlags.Nearest);
        var lines = Cv2.HoughLinesP(_small, 1, Math.PI / 360, Math.Max(10, (int)Math.Round(28 * scale)),
            85 * scale, 8 * scale);
        // Select only the four longest peaks without sorting the full Hough result.
        for (int i = 0; i < Math.Min(4, lines.Length); i++)
        {
            int longest = i;
            for (int j = i + 1; j < lines.Length; j++)
                if (LengthSquared(lines[j]) > LengthSquared(lines[longest])) longest = j;
            (lines[i], lines[longest]) = (lines[longest], lines[i]);
            var (a, b) = (lines[i].P1, lines[i].P2);
            var result = Verify(bgr, roi.X + 2 * a.X, roi.Y + 2 * a.Y, roi.X + 2 * b.X, roi.Y + 2 * b.Y, scale);
            if (result.HasValue) return result;
        }
        return null;

        static long LengthSquared(LineSegmentPoint line)
        {
            long dx = line.P2.X - line.P1.X, dy = line.P2.Y - line.P1.Y;
            return dx * dx + dy * dy;
        }
    }

    private static unsafe Candidate? Track(Mat bgr, LineSegmentGeometry line, double scale)
    {
        if ((uint)line.X1 >= bgr.Width || (uint)line.X2 >= bgr.Width) return null;
        int dx = line.X2 - line.X1, dy = line.Y2 - line.Y1;
        if (Math.Abs(dx) < 240 * scale) return null;
        const int count = 100;
        Span<int> xs = stackalloc int[count], ys = stackalloc int[count];
        Span<bool> valid = stackalloc bool[count];
        int radius = Math.Max(1, (int)Math.Round(39 * scale)), flank = Math.Max(1, (int)Math.Round(9 * scale));
        byte* data = bgr.DataPointer;
        int height = bgr.Height;
        long step = bgr.Step();
        for (int i = 0; i < count; i++)
        {
            int x = xs[i] = (int)Math.Round(line.X1 + dx * i / 99.0);
            int y = (int)Math.Round(line.Y1 + dy * (double)(x - line.X1) / dx);
            int best = 0;
            ys[i] = -1;
            for (int d = Math.Max(-radius, flank - y); d <= radius && y + d + flank < height; d++)
            {
                byte* p = data + (y + d) * step + x * 3 + 2;
                int red = *p;
                if (red < 182) continue;
                int contrast = red - Math.Max(p[-flank * step], p[flank * step]);
                int score = contrast + red / 2 - Math.Abs(d) / 2;
                if (contrast < 16 || score <= best) continue;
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
            if (n < (pass == 0 ? 64 : 60) || n * sxx <= sx * sx) return null;
            slope = (n * sxy - sx * sy) / (n * sxx - sx * sx);
            intercept = (sy - slope * sx) / n;
            accepted = 0;
            for (int i = 0; i < count; i++)
            {
                valid[i] = ys[i] >= 0 && Math.Abs(xs[i] * slope + intercept - ys[i]) <= (pass == 0 ? 6 : 3) * scale;
                if (!valid[i]) continue;
                if (accepted++ == 0) first = xs[i];
                last = xs[i];
            }
        }
        if (accepted < 64 || Math.Abs(last - first) < 240 * scale) return null;
        return Verify(bgr, first, (int)Math.Round(first * slope + intercept),
            last, (int)Math.Round(last * slope + intercept), scale);
    }

    private static unsafe Candidate? Verify(Mat bgr, int x1, int y1, int x2, int y2, double scale)
    {
        if ((uint)y1 >= bgr.Height || (uint)y2 >= bgr.Height) return null;
        double dx = x2 - x1, dy = y2 - y1, length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 160 * scale) return null;
        double nx = -dy / length, ny = dx / length;
        int radius = Math.Max(1, (int)Math.Round(4 * scale));
        int near = Math.Max(1, (int)Math.Round(5 * scale)), far = Math.Max(near, (int)Math.Round(15 * scale));
        int margin = radius + far + 1;
        int width = bgr.Width, height = bgr.Height;
        long step = bgr.Step();
        byte* data = bgr.DataPointer;
        Span<byte> blue = stackalloc byte[Stations], green = stackalloc byte[Stations], red = stackalloc byte[Stations];
        int support = 0;
        for (int i = 0; i < Stations; i++)
        {
            double fraction = .04 + .92 * i / (Stations - 1);
            double x = x1 + fraction * dx, y = y1 + fraction * dy;
            if (x < margin || y < margin || x >= width - margin || y >= height - margin) continue;
            int peak = 0;
            for (int d = -radius; d <= radius; d++)
                peak = Math.Max(peak, Pixel(d)[2]);
            if (peak < 185) continue;

            int sum = 0, n = 0;
            for (int d = -radius; d <= radius; d++)
                if (Pixel(d)[2] >= peak - 8) { sum += d; n++; }
            int center = (int)Math.Round((double)sum / n);
            byte* p = Pixel(center);
            if (p[2] < 185) continue;
            int left = 0, right = 0;
            for (int d = near; d <= far; d++)
            {
                left += Pixel(center - d)[2];
                right += Pixel(center + d)[2];
            }
            if ((p[2] - 18) * (far - near + 1) < Math.Max(left, right)) continue;
            blue[support] = p[0];
            green[support] = p[1];
            red[support++] = p[2];

            byte* Pixel(int d) => data + (long)Math.Round(y + ny * d) * step + (int)Math.Round(x + nx * d) * 3;
        }

        if (support < 62) return null;
        double b = Median(blue[..support]), g = Median(green[..support]), r = Median(red[..support]);
        var color = r - g >= 95 || (r - g >= 55 && g - b < 25) ? TensionLevel.RedDanger
            : g - b >= 42 ? TensionLevel.YellowCaution
            : g >= 165 && b >= 155 ? TensionLevel.WhiteSafe : TensionLevel.None;
        if (color == TensionLevel.None) return null;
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

    private (int Sum1080, LineSegmentGeometry? BestSeg) StrictRed(
        Mat bgr, Mat? sharedHsv, FishingPixelRect roi, FishingPixelRect? locked, double area, double scale)
    {
        using var crop = roi.CropView(sharedHsv ?? bgr);
        if (sharedHsv is null) Cv2.CvtColor(crop, _hsv, ColorConversionCodes.BGR2HSV);
        var hsv = sharedHsv is null ? _hsv : crop;
        Cv2.InRange(hsv, new Scalar(0, 165, 185), new Scalar(6, 255, 255), _low);
        Cv2.InRange(hsv, new Scalar(170, 165, 185), new Scalar(180, 255, 255), _high);
        Cv2.BitwiseOr(_low, _high, _low);
        if (Cv2.CountNonZero(_low) < Math.Max(18, (int)(25 * area))) return (0, null);
        Cv2.Dilate(_low, _dilated, _ellipse3x3);
        var full = MeasureLinePixels(_dilated, _low, roi, area, scale, 85);
        if (full.Sum1080 >= 120 || locked is not { } box || box == roi) return full;

        // Preserve the legacy cropped contour test without converting or thresholding twice.
        var rect = new Rect(box.X - roi.X, box.Y - roi.Y, box.Width, box.Height);
        using var raw = new Mat(_low, rect);
        if (Cv2.CountNonZero(raw) < Math.Max(18, (int)(25 * area))) return full;
        using var dilated = new Mat(_dilated, rect);
        Cv2.Dilate(raw, dilated, _ellipse3x3, borderType: BorderTypes.Isolated);
        var local = MeasureLinePixels(dilated, raw, box, area, scale, 85);
        return local.Sum1080 > full.Sum1080 ? local : full;
    }

    private (int Sum1080, LineSegmentGeometry? BestSeg) MeasureLinePixels(
        Mat dilatedMask,
        Mat rawColorMask,
        FishingPixelRect roiRect,
        double areaScale,
        double lenScale,
        double minSpan1080)
    {
        var contours = Cv2.FindContoursAsMat(dilatedMask, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        int sum1080 = 0;
        LineSegmentGeometry? bestSeg = null;
        double bestLen = 0.0;

        try
        {
            foreach (var c in contours)
            {
                Rect box = Cv2.BoundingRect(c);
                double span1080 = Math.Max(box.Width, box.Height) / lenScale;
                if (span1080 < minSpan1080)
                    continue;

                _component.Create(box.Height, box.Width, MatType.CV_8UC1);
                var compU8 = _component;
                compU8.SetTo(Scalar.Black);
                Cv2.DrawContours(compU8, new[] { c }, 0, Scalar.All(255), -1, LineTypes.Link8, null, int.MaxValue, new Point(-box.X, -box.Y));
                using Mat dilatedSub = new(dilatedMask, box);
                Cv2.BitwiseAnd(compU8, dilatedSub, compU8);

                int rawArea = Cv2.CountNonZero(compU8);
                double fill = rawArea / (double)Math.Max(1, box.Width * box.Height);
                if (fill > 0.22)
                    continue;

                using Mat rawSub = new(rawColorMask, box);
                var compCore = _core;
                Cv2.BitwiseAnd(compU8, rawSub, compCore);
                int coreCount = Cv2.CountNonZero(compCore);
                if (coreCount == 0)
                    continue;

                double coreWidth1080 = (coreCount / areaScale) / span1080;
                if (coreWidth1080 > 3.8)
                    continue;

                Moments m = Cv2.Moments(compCore, binaryImage: true);
                double spread = m.Mu20 + m.Mu02;
                double offAxis = m.Mu20 * m.Mu02 - m.Mu11 * m.Mu11;
                if (spread <= 0.0 || offAxis > 0.007 * spread * spread)
                    continue;

                var seg = VerifySectionAndContinuity(
                    compU8,
                    compCore,
                    m,
                    roiRect.X + box.X,
                    roiRect.Y + box.Y,
                    lenScale,
                    coreWidth1080);

                if (seg is null)
                    continue;

                sum1080 += (int)Math.Round(rawArea / areaScale);
                if (seg.Length1080p > bestLen)
                {
                    bestLen = seg.Length1080p;
                    bestSeg = seg;
                }
            }
        }
        finally
        {
            foreach (var contour in contours) contour.Dispose();
        }

        return (sum1080, bestSeg);
    }

    private static unsafe LineSegmentGeometry? VerifySectionAndContinuity(
        Mat compDilatedU8,
        Mat compCoreU8,
        Moments m,
        int offsetX,
        int offsetY,
        double lenScale,
        double coreWidth1080)
    {
        if (m.M00 <= 0.0)
            return null;

        double cx = m.M10 / m.M00;
        double cy = m.M01 / m.M00;
        double theta = 0.5 * Math.Atan2(2.0 * m.Mu11, m.Mu20 - m.Mu02);
        double ux = Math.Cos(theta);
        double uy = Math.Sin(theta);
        double nx = -uy;
        double ny = ux;

        int hBox = compCoreU8.Rows;
        int wBox = compCoreU8.Cols;

        double tMin = double.PositiveInfinity;
        double tMax = double.NegativeInfinity;
        int nzCount = 0;

        byte* coreBytes = compCoreU8.DataPointer;
        long coreStep = compCoreU8.Step();
        byte* dilBytes = compDilatedU8.DataPointer;
        long dilStep = compDilatedU8.Step();

        for (int y = 0; y < hBox; y++)
        {
            long rowOff = y * coreStep;
            double dy = y - cy;
            for (int x = 0; x < wBox; x++)
            {
                if (coreBytes[rowOff + x] != 0)
                {
                    nzCount++;
                    double t = (x - cx) * ux + dy * uy;
                    if (t < tMin) tMin = t;
                    if (t > tMax) tMax = t;
                }
            }
        }

        if (nzCount < 12)
            return null;

        double segLenPx = tMax - tMin;
        double segLen1080 = segLenPx / lenScale;
        if (segLen1080 < 80.0)
            return null;

        int maxS = Math.Max(4, (int)Math.Round(10.0 * lenScale));
        Span<int> hits9 = stackalloc int[9];
        int validCount = 0;
        for (int i = 0; i < 9; i++)
        {
            double tk = tMin + (0.1 + i * 0.1) * segLenPx;
            double bx0 = cx + tk * ux;
            double by0 = cy + tk * uy;
            int hits = 0;
            bool anyValid = false;
            for (int s = -maxS; s <= maxS; s++)
            {
                int sx = (int)Math.Round(bx0 + s * nx);
                int sy = (int)Math.Round(by0 + s * ny);
                if ((uint)sx < (uint)wBox && (uint)sy < (uint)hBox)
                {
                    anyValid = true;
                    if (coreBytes[sy * coreStep + sx] != 0)
                        hits++;
                }
            }
            if (anyValid)
                hits9[validCount++] = hits;
        }

        if (validCount == 0)
            return null;

        var validSpan = hits9[..validCount];
        validSpan.Sort();
        double medianHits = (validCount & 1) == 1
            ? validSpan[validCount / 2]
            : 0.5 * (validSpan[validCount / 2 - 1] + validSpan[validCount / 2]);
        double medianThick1080 = medianHits / lenScale;
        if (medianThick1080 > 8.0)
            return null;

        int tolS = Math.Max(2, (int)Math.Round(3.5 * lenScale));
        int stationHits = 0;
        for (int i = 0; i < 40; i++)
        {
            double tk = tMin + (i / 39.0) * segLenPx;
            double bx0 = cx + tk * ux;
            double by0 = cy + tk * uy;
            bool hit = false;
            for (int s = -tolS; s <= tolS; s++)
            {
                int sx = (int)Math.Round(bx0 + s * nx);
                int sy = (int)Math.Round(by0 + s * ny);
                if ((uint)sx < (uint)wBox && (uint)sy < (uint)hBox && dilBytes[sy * dilStep + sx] != 0)
                {
                    hit = true;
                    break;
                }
            }
            if (hit) stationHits++;
        }

        double continuity = stationHits / 40.0;
        if (continuity < 0.65)
            return null;

        int x1 = (int)Math.Round(offsetX + cx + tMin * ux);
        int y1 = (int)Math.Round(offsetY + cy + tMin * uy);
        int x2 = (int)Math.Round(offsetX + cx + tMax * ux);
        int y2 = (int)Math.Round(offsetY + cy + tMax * uy);
        // Orient top-to-bottom: (x1, y1) = rod tip, (x2, y2) = fish/bobber
        if (y1 > y2)
        {
            (x1, x2) = (x2, x1);
            (y1, y2) = (y2, y1);
        }
        double angleDeg = ((theta * 180.0 / Math.PI) % 180.0 + 180.0) % 180.0;

        return new LineSegmentGeometry(
            x1, y1, x2, y2,
            angleDeg,
            segLen1080,
            coreWidth1080,
            medianThick1080,
            continuity);
    }

    public void Dispose()
    {
        _buttonHsv.Dispose();
        _buttonWhite.Dispose();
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
