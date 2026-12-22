using OpenCvSharp;

namespace BetterPetitPlanet.Perception;

public sealed partial class PlayerNameplateDetector
{
    private PlayerNameplateDetection ClassifyMatchedBox(
        Mat frameBGR,
        Rect box,
        double confidence,
        bool isTemplateRecovery,
        string? recognizedText,
        int candidateCount)
    {
        var det = BuildInViewDetection(frameBGR, box, confidence, isTemplateRecovery, recognizedText)
            with { CandidateCount = candidateCount };
        // Off-screen edge indicators pair full text with a compact cream triangle (no local orange player cone).
        if (!det.OrangeQuadrantDeg.HasValue && TryFindAdjacentOffScreenDirection(frameBGR, box, out var offDir))
        {
            return new PlayerNameplateDetection(
                NameplateState.OffScreen,
                det.LabelCenter,
                det.LabelCenter,
                det.LabelBox,
                0.78,
                false,
                null,
                offDir,
                recognizedText)
            {
                CandidateCount = candidateCount
            };
        }
        return det;
    }

    private static bool TryFindAdjacentOffScreenDirection(Mat frameBGR, Rect box, out ClientPoint dir)
    {
        dir = default;
        int w = frameBGR.Width;
        int h = frameBGR.Height;
        int cx = box.X + box.Width / 2;
        Span<(int Dx, int Dy, Rect Probe)> probes =
        [
            (0, -1, new Rect(cx - (int)(w * 0.017), box.Y - (int)(h * 0.030), (int)(w * 0.034), (int)(h * 0.027))),
            (0, 1, new Rect(cx - (int)(w * 0.017), box.Bottom + (int)(h * 0.003), (int)(w * 0.034), (int)(h * 0.027))),
            (-1, 0, new Rect(box.X - (int)(w * 0.025), box.Y - (int)(h * 0.005), (int)(w * 0.022), box.Height + (int)(h * 0.010))),
            (1, 0, new Rect(box.Right + (int)(w * 0.003), box.Y - (int)(h * 0.005), (int)(w * 0.022), box.Height + (int)(h * 0.010)))
        ];

        foreach (var (dx, dy, raw) in probes)
        {
            if (dy < 0 && box.Y / (double)h > 0.28) continue;
            if (dy > 0 && box.Bottom / (double)h < 0.58) continue;
            if (dx < 0 && box.X / (double)w > 0.24) continue;
            if (dx > 0 && box.Right / (double)w < 0.76) continue;

            var probe = raw & new Rect(0, 0, w, h);
            if (probe.Width <= 6 || probe.Height <= 6) continue;
            using var sub = new Mat(frameBGR, probe);
            using var mask = CreateLowChromaCreamMask(sub, new Scalar(205, 215, 218));
            Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var c in contours)
            {
                double area = Cv2.ContourArea(c);
                var r = Cv2.BoundingRect(c);
                double fill = area / Math.Max(1.0, r.Width * r.Height);
                if (area >= w * h * 0.000018 && area <= w * h * 0.00025 &&
                    r.Width <= w * 0.014 && r.Height <= h * 0.018 && fill is >= 0.42 and <= 0.85)
                {
                    dir = new ClientPoint(dx, dy);
                    return true;
                }
            }

            // On bright snow/sand backgrounds, the entire probe matches the cream mask, so External contours
            // merge the triangle into the white background. Detect the standalone dark-outlined triangle directly.
            if (HasDarkOutlinedCreamArrow(sub, mask, w, h))
            {
                dir = new ClientPoint(dx, dy);
                return true;
            }
        }
        return false;
    }

    public static bool HasDarkOutlinedCreamArrow(Mat subBGR, Mat creamMask, int frameW, int frameH)
    {
        using var gray = new Mat();
        Cv2.CvtColor(subBGR, gray, ColorConversionCodes.BGR2GRAY);
        int len = gray.Rows * gray.Cols;
        if (len < 36) return false;

        var vals = new byte[len];
        gray.GetArray(out vals);
        Array.Sort(vals);
        byte bg80 = vals[(int)(len * 0.80)];
        int darkThr = Math.Clamp(bg80 - 45, 90, 175);

        using var darkMask = new Mat();
        Cv2.InRange(gray, Scalar.All(0), Scalar.All(darkThr), darkMask);
        Cv2.FindContours(darkMask, out Point[][] darkContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        double minW = frameW * 0.0045;
        double maxW = frameW * 0.014;
        double minH = frameH * 0.0055;
        double maxH = frameH * 0.018;
        double minArea = frameW * frameH * 0.000020;
        double maxArea = frameW * frameH * 0.00024;

        foreach (var c in darkContours)
        {
            var r = Cv2.BoundingRect(c);
            if (r.X <= 0 || r.Y <= 0 || r.Right >= subBGR.Width || r.Bottom >= subBGR.Height)
                continue;
            if (r.Width < minW || r.Width > maxW || r.Height < minH || r.Height > maxH)
                continue;
            double aspect = Math.Max(r.Width / (double)r.Height, r.Height / (double)r.Width);
            if (aspect > 2.2)
                continue;

            double area = Cv2.ContourArea(c);
            double fill = area / Math.Max(1.0, r.Width * r.Height);
            if (area < minArea || area > maxArea || fill < 0.40 || fill > 0.88)
                continue;

            using var filled = Mat.Zeros(subBGR.Height, subBGR.Width, MatType.CV_8UC1).ToMat();
            Cv2.DrawContours(filled, [c], 0, Scalar.All(255), thickness: -1);
            using var interior = new Mat();
            Cv2.Subtract(filled, darkMask, interior);
            int interiorPx = Cv2.CountNonZero(interior);
            if (interiorPx < 3)
                continue;

            using var interiorCream = new Mat();
            Cv2.BitwiseAnd(interior, creamMask, interiorCream);
            int creamPx = Cv2.CountNonZero(interiorCream);
            double creamRatio = creamPx / (double)interiorPx;

            Cv2.MinMaxLoc(gray, out _, out double innerMax, out _, out _, mask: interior);
            using var outerGray = new Mat(gray, r);
            Cv2.MinMaxLoc(outerGray, out double outerMin, out _);
            if (innerMax >= 205 && innerMax - outerMin >= 55 && creamPx >= 3 && creamRatio >= 0.45)
                return true;
        }
        return false;
    }

    private static Mat CreateLowChromaCreamMask(Mat bgr, Scalar minBGR)
    {
        var mask = new Mat();
        Cv2.InRange(bgr, minBGR, new Scalar(255, 255, 255), mask);
        using var hsv = new Mat();
        using var lowChroma = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, Scalar.All(0), new Scalar(180, 35, 255), lowChroma);
        Cv2.BitwiseAnd(mask, lowChroma, mask);
        return mask;
    }

    private PlayerNameplateDetection BuildInViewDetection(
        Mat frameBGR,
        Rect box,
        double confidence,
        bool isTemplateRecovery,
        string? recognizedText)
    {
        int w = frameBGR.Width;
        int h = frameBGR.Height;
        var labelCenter = new ClientPoint((box.X + box.Width * 0.5) / w, (box.Y + box.Height * 0.5) / h);
        var anchor = AnchorFromLabelCenter(labelCenter);
        var uvBox = new NormalizedBounds(box.X / (double)w, box.Y / (double)h, (box.X + box.Width) / (double)w, (box.Y + box.Height) / (double)h);
        double? quadrant = TryEstimateOrangeQuadrant(frameBGR, anchor, out double deg) ? deg : null;
        return new PlayerNameplateDetection(NameplateState.InView, labelCenter, anchor, uvBox, confidence, isTemplateRecovery, quadrant, null, recognizedText);
    }

    private bool TryEstimateOrangeQuadrant(Mat frameBGR, ClientPoint anchor, out double quadrantDeg)
    {
        quadrantDeg = 0;
        var search = new NormalizedBounds(
            Math.Clamp(anchor.X - 0.035, 0, 1),
            Math.Clamp(anchor.Y - 0.055, 0, 1),
            Math.Clamp(anchor.X + 0.035, 0, 1),
            Math.Clamp(anchor.Y + 0.055, 0, 1));
        if (!TryPixelRect(frameBGR.Width, frameBGR.Height, search, out var roi))
            return false;

        using var crop = new Mat(frameBGR, roi);
        using var hsv = new Mat();
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        VisionPixels.Mask(hsv, mask, _thresholds, "nameplate.orangeArrow", new Scalar(8, 185, 220), new Scalar(23, 255, 255));

        int count = Cv2.CountNonZero(mask);
        int minArea = Math.Max(8, (int)Math.Round(frameBGR.Width * frameBGR.Height * 0.000012));
        if (count < minArea) return false;

        var m = Cv2.Moments(mask, binaryImage: true);
        if (m.M00 <= 0) return false;
        double ox = (roi.X + m.M10 / m.M00) / frameBGR.Width;
        double oy = (roi.Y + m.M01 / m.M00) / frameBGR.Height;
        double dx = ox - anchor.X;
        double dy = oy - anchor.Y;
        if (double.Hypot(dx, dy) < 0.003) return false;

        double deg = Math.Atan2(dx, -dy) * (180.0 / Math.PI);
        if (deg < 0) deg += 360.0;
        quadrantDeg = Math.Round(deg / 45.0) * 45.0 % 360.0;
        return true;
    }

    private static bool TryFindOffScreenWhiteIndicator(Mat frameBGR, Mat validMask, out ClientPoint center, out ClientPoint dir)
    {
        center = default;
        dir = default;
        int w = frameBGR.Width;
        int h = frameBGR.Height;
        using var mask = CreateLowChromaCreamMask(frameBGR, new Scalar(205, 215, 218));
        Cv2.BitwiseAnd(mask, validMask, mask);

        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double minArea = w * h * 0.000018;
        double maxArea = w * h * 0.00045;

        foreach (var c in contours)
        {
            double area = Cv2.ContourArea(c);
            if (area < minArea || area > maxArea) continue;
            var r = Cv2.BoundingRect(c);
            if (r.Width > w * 0.018 || r.Height > h * 0.022) continue;
            double fill = area / Math.Max(1.0, r.Width * r.Height);
            if (fill < 0.44 || fill > 0.85) continue;

            double nx = (r.X + r.Width * 0.5) / w;
            double ny = (r.Y + r.Height * 0.5) / h;
            bool nearEdge = nx < 0.14 || nx > 0.86 || ny < 0.14 || ny > 0.72;
            if (!nearEdge) continue;

            var approx = Cv2.ApproxPolyDP(c, 0.08 * Cv2.ArcLength(c, true), true);
            if (approx.Length is >= 3 and <= 6)
            {
                center = new ClientPoint(nx, ny);
                double vx = nx - 0.5;
                double vy = ny - 0.43;
                double len = Math.Max(1e-6, double.Hypot(vx, vy));
                dir = new ClientPoint(vx / len, vy / len);
                return true;
            }
        }
        return false;
    }

    private static Mat BuildValidMask(int w, int h)
    {
        var mask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
        foreach (var ex in HUDExclusions)
            if (TryPixelRect(w, h, ex, out var rect))
                Cv2.Rectangle(mask, rect, Scalar.All(0), -1);
        return mask;
    }

    private static bool IntersectsHUD(Rect box, int w, int h)
    {
        foreach (var ex in HUDExclusions)
            if (TryPixelRect(w, h, ex, out var hud) && (box & hud).Width > 0 && (box & hud).Height > 0)
                return true;
        return false;
    }

    private static bool TryPixelRect(int width, int height, NormalizedBounds roi, out Rect rect)
    {
        rect = default;
        if (width <= 0 || height <= 0 ||
            !double.IsFinite(roi.Left) || !double.IsFinite(roi.Top) ||
            !double.IsFinite(roi.Right) || !double.IsFinite(roi.Bottom) ||
            roi.Left >= roi.Right || roi.Top >= roi.Bottom)
            return false;

        int left = Math.Clamp((int)Math.Floor(Math.Clamp(roi.Left, 0, 1) * width), 0, width - 1);
        int top = Math.Clamp((int)Math.Floor(Math.Clamp(roi.Top, 0, 1) * height), 0, height - 1);
        int right = Math.Clamp((int)Math.Ceiling(Math.Clamp(roi.Right, 0, 1) * width), left + 1, width);
        int bottom = Math.Clamp((int)Math.Ceiling(Math.Clamp(roi.Bottom, 0, 1) * height), top + 1, height);
        if (right <= left || bottom <= top) return false;
        rect = new Rect(left, top, right - left, bottom - top);
        return true;
    }

    private static Mat ToGray(Mat source)
    {
        if (source.Channels() == 1) return source.Clone();
        var gray = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }
}
