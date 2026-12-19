using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Geometry;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;

namespace BetterPetitPlanet.Perception.Fishing;

/// <summary>OpenCV silhouettes, fish schools and golden sparkles sampled in a 960x540-equivalent water crop.</summary>
internal sealed class FishingShadowDetector : IDisposable
{
    private const int AnalysisWidth = 960;
    private const int AnalysisHeight = 540;
    private static readonly Rect Water = ReferenceBounds(FishingRegions.WaterShadow);
    private static readonly Rect Sparkle = ReferenceBounds(FishingRegions.Sparkles);
    private static readonly Rect Search = new(
        Math.Min(Water.Left, Sparkle.Left), Math.Min(Water.Top, Sparkle.Top),
        Math.Max(Water.Right, Sparkle.Right) - Math.Min(Water.Left, Sparkle.Left),
        Math.Max(Water.Bottom, Sparkle.Bottom) - Math.Min(Water.Top, Sparkle.Top));

    private readonly Mat _ellipse3x3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
    private readonly Mat _foamDilate13x13 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(13, 13));

    private readonly record struct Blob(double Cx, double Cy, int Area, double Contrast);

    public FishingShadowObservation Detect(CaptureFrameRef frame, VisionThresholds thresholds)
    {
        var client = frame.Info.ClientScreenRect.Size;
        var region = new AnchoredRect(Search.X / (double)AnalysisWidth, Search.Y / (double)AnalysisHeight,
            Search.Width / (double)AnalysisWidth, Search.Height / (double)AnalysisHeight, AnchorMode.Center16x9);
        var sample = frame.CaptureROI(region);
        if (sample is null)
            return new(frame.Info, []);

        using var source = VisionPixels.Convert(sample, ColorConversionCodes.BGRA2BGR);
        using var resized = new Mat();
        Cv2.Resize(source, resized, Search.Size, interpolation: InterpolationFlags.Area);
        using var cropHSV = new Mat();
        Cv2.CvtColor(resized, cropHSV, ColorConversionCodes.BGR2HSV);
        using var water = new Mat(resized, Local(Water));
        using var hsv = new Mat(cropHSV, Local(Water));
        using var sparkleHSV = new Mat(cropHSV, Local(Sparkle));
        using var sparkleMask = new Mat();
        VisionPixels.Mask(sparkleHSV, sparkleMask, thresholds, "fishing.shadow.sparkle", new(20, 95, 225), new(34, 230, 255));

        var candidates = new List<ShadowCandidate>();
        var (gold, goldArea) = LocateGoldenShadow(hsv, thresholds);
        if (gold is { } gp)
            AddCandidate(ShadowType.GoldenShadow, gp, 100_000 + goldArea, goldArea, separation: 0);
        var (blue, blueArea) = FindBlueWaterSchool(water, hsv, thresholds);
        if (blue is { } bp)
            AddCandidate(ShadowType.FiveFishSchool, bp, 55_000 + blueArea, blueArea, separation: 0);

        var dark = FindDarkShadows(water, hsv, thresholds);
        var (school, schoolArea) = ClusterSchool(dark.Where(blob => blob.Area <= 340 && blob.Contrast >= 30).ToList());
        if (school is { } sp)
            AddCandidate(ShadowType.FiveFishSchool, sp, 50_000 + schoolArea, schoolArea, separation: 0.06);
        foreach (var blob in dark.Where(blob => blob.Area >= 85 && blob.Contrast >= 18)
                     .OrderByDescending(blob => blob.Area * (blob.Contrast - 15)).Take(3))
        {
            AddCandidate(ShadowType.SingleShadow, (blob.Cx, blob.Cy),
                Math.Min(40_000, blob.Area * (blob.Contrast - 15)), blob.Area, separation: 0.05);
        }

        return new(frame.Info, candidates, Cv2.CountNonZero(sparkleMask) * 4);

        void AddCandidate(ShadowType type, (double X, double Y) point, double score, int area, double separation)
        {
            var roi = sample.SourceROI;
            double scaleX = roi.Width / (double)Search.Width;
            double scaleY = roi.Height / (double)Search.Height;
            double x = roi.X + (Water.X - Search.X + point.X) * scaleX;
            double y = roi.Y + (Water.Y - Search.Y + point.Y) * scaleY;
            var center = VisionPixels.ToClientPoint(x, y, client);
            if (separation > 0 && candidates.Any(candidate => Math.Abs(candidate.Center.X - center.X) <= separation &&
                    Math.Abs(candidate.Center.Y - center.Y) <= separation * AnalysisWidth / AnalysisHeight))
                return;

            // Contour clusters supply centers and areas. Draw a marker scaled to their measured area.
            int radius = Math.Max(4, (int)Math.Round(Math.Sqrt(area) * scaleY));
            var box = new PixelRect((int)Math.Round(x) - radius, (int)Math.Round(y) - radius, radius * 2, radius * 2);
            candidates.Add(new(type, center, score, PixelRect.Intersect(box, new PixelRect(System.Drawing.Point.Empty, client))));
        }
    }

    private static Rect Local(Rect box) => new(box.X - Search.X, box.Y - Search.Y, box.Width, box.Height);

    private static Rect ReferenceBounds(AnchoredRect region)
    {
        int left = (int)Math.Round(region.X * AnalysisWidth);
        int top = (int)Math.Round(region.Y * AnalysisHeight);
        int right = (int)Math.Round((region.X + region.Width) * AnalysisWidth);
        int bottom = (int)Math.Round((region.Y + region.Height) * AnalysisHeight);
        return new(left, top, right - left, bottom - top);
    }

    private static ((double X, double Y)? Center, int Area) LocateGoldenShadow(Mat hsv, VisionThresholds thresholds)
    {
        // Pass A: Standard water + luminous warm-gold aura/sparkles
        using Mat goldRaw = new();
        VisionPixels.Mask(hsv, goldRaw, thresholds, "fishing.shadow.gold", new(19, 35, 228), new(43, 145, 255));
        int hW = goldRaw.Rows;
        int wW = goldRaw.Cols;
        int qx2 = Math.Clamp((int)Math.Round((0.29 - FishingRegions.WaterShadow.X) * AnalysisWidth), 0, wW);
        int qy1 = Math.Clamp((int)Math.Round((0.18 - FishingRegions.WaterShadow.Y) * AnalysisHeight), 0, hW);
        int qy2 = Math.Clamp((int)Math.Round((0.38 - FishingRegions.WaterShadow.Y) * AnalysisHeight), 0, hW);
        if (qx2 > 0 && qy2 > qy1)
        {
            using Mat hudSub = new(goldRaw, new Rect(0, qy1, qx2, qy2 - qy1));
            hudSub.SetTo(Scalar.All(0));
        }

        if (Cv2.CountNonZero(goldRaw) >= 18)
        {
            var rawSparks = ReadHighlights(goldRaw, 5, 350);
            bool hasPlausible = rawSparks.Any(s => s.Area >= 80);
            if (!hasPlausible && rawSparks.Count >= 5)
            {
                foreach (var s in rawSparks)
                {
                    var grp = rawSparks.Where(p => Math.Abs(p.X - s.X) <= 62.0 && Math.Abs(p.Y - s.Y) <= 48.0).ToList();
                    if (grp.Count >= 5 && grp.Sum(p => p.Area) >= 135)
                    {
                        hasPlausible = true;
                        break;
                    }
                }
            }

            if (hasPlausible)
            {
                using Mat water = new();
                using Mat limeGrass = new();
                using Mat notGrass = new();
                using Mat density = new();
                using Mat gold = new();

                VisionPixels.Mask(hsv, water, thresholds, "fishing.shadow.goldWater", new(48, 52, 37), new(118, 255, 225));
                VisionPixels.Mask(hsv, limeGrass, thresholds, "fishing.shadow.grass", new(42, 138, 160), new(65, 255, 255));
                Cv2.BitwiseNot(limeGrass, notGrass);
                Cv2.BitwiseAnd(water, notGrass, water);
                Cv2.Blur(water, density, new Size(41, 41));
                Cv2.Threshold(density, density, 165, 255, ThresholdTypes.Binary);
                Cv2.BitwiseAnd(goldRaw, density, gold);

                var sparks = ReadHighlights(gold, 5, 350);
                sparks.Sort((a, b) => b.Area.CompareTo(a.Area));
                foreach (var (sx, sy, sArea) in sparks)
                {
                    if (sArea >= 80)
                        return ((sx, sy), sArea);
                    var nearby = sparks.Where(p => Math.Abs(p.X - sx) <= 62.0 && Math.Abs(p.Y - sy) <= 48.0).ToList();
                    int totalArea = nearby.Sum(p => p.Area);
                    if (nearby.Count >= 5 && totalArea >= 135)
                    {
                        double wx = nearby.Sum(p => p.X * p.Area) / totalArea;
                        double wy = nearby.Sum(p => p.Y * p.Area) / totalArea;
                        return ((wx, wy), totalArea);
                    }
                }
            }
        }

        // Pass B: Dusk olive pond (#82) gated via contiguous 64x32 thumbnail
        using Mat thumb = new();
        Cv2.Resize(hsv, thumb, new Size(64, 32), 0, 0, InterpolationFlags.Nearest);
        using Mat thumbOlive = new();
        VisionPixels.Mask(thumb, thumbOlive, thresholds, "fishing.shadow.oliveWater", new(26, 59, 26), new(79, 255, 115));
        if (Cv2.CountNonZero(thumbOlive) >= 24)
        {
            using Mat oliveWater = new();
            VisionPixels.Mask(hsv, oliveWater, thresholds, "fishing.shadow.oliveWater", new(26, 59, 26), new(79, 255, 115));
            if (Cv2.CountNonZero(oliveWater) >= 2500)
            {
                using Mat dimGoldRaw = new();
                VisionPixels.Mask(hsv, dimGoldRaw, thresholds, "fishing.shadow.dimGold", new(19, 45, 175), new(44, 220, 255));
                if (Cv2.CountNonZero(dimGoldRaw) >= 20)
                {
                    using Mat densityOlive = new();
                    using Mat dimGold = new();
                    Cv2.Blur(oliveWater, densityOlive, new Size(41, 41));
                    Cv2.Threshold(densityOlive, densityOlive, 183, 255, ThresholdTypes.Binary);
                    Cv2.BitwiseAnd(dimGoldRaw, densityOlive, dimGold);

                    var dimSparks = ReadHighlights(dimGold, 4, 150);
                    foreach (var (hx, hy, _) in dimSparks)
                    {
                        var nearby = dimSparks.Where(p => Math.Abs(p.X - hx) <= 54.0 && Math.Abs(p.Y - hy) <= 46.0).ToList();
                        int totalArea = nearby.Sum(p => p.Area);
                        int largeCnt = nearby.Count(p => p.Area >= 18);
                        if (nearby.Count >= 4 && totalArea >= 100 && largeCnt >= 2)
                        {
                            double minX = nearby.Min(p => p.X);
                            double maxX = nearby.Max(p => p.X);
                            double minY = nearby.Min(p => p.Y);
                            double maxY = nearby.Max(p => p.Y);
                            if ((maxX - minX) >= 28.0 && (maxY - minY) >= 24.0)
                            {
                                double wx = nearby.Sum(p => p.X * p.Area) / totalArea;
                                double wy = nearby.Sum(p => p.Y * p.Area) / totalArea;
                                return ((wx, wy), totalArea);
                            }
                        }
                    }
                }
            }
        }

        return (null, 0);
    }

    private static List<(double X, double Y, int Area)> ReadHighlights(Mat mask, int minArea, int maxArea)
    {
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var outList = new List<(double, double, int)>();
        foreach (var c in contours)
        {
            Rect box = Cv2.BoundingRect(c);
            if (box.Width * box.Height < minArea) continue;

            using Mat sub = new(mask, box);
            int area;
            if (contours.Length == 1)
            {
                area = Cv2.CountNonZero(sub);
            }
            else
            {
                using Mat comp = new(box.Height, box.Width, MatType.CV_8UC1, Scalar.All(0));
                Cv2.DrawContours(comp, new[] { c }, 0, Scalar.All(255), -1, LineTypes.Link8, null, int.MaxValue, new Point(-box.X, -box.Y));
                Cv2.BitwiseAnd(comp, sub, comp);
                area = Cv2.CountNonZero(comp);
            }

            if (area >= minArea && area <= maxArea)
            {
                Moments m = Cv2.Moments(c);
                double cx = m.M00 > 0 ? m.M10 / m.M00 : box.X + box.Width * 0.5;
                double cy = m.M00 > 0 ? m.M01 / m.M00 : box.Y + box.Height * 0.5;
                outList.Add((cx, cy, area));
            }
        }
        return outList;
    }

    private List<Blob> FindDarkShadows(Mat water, Mat hsv, VisionThresholds thresholds)
    {
        // Reject open grassland/plains frames where bright green grass dominates and almost no teal/blue water exists.
        using (Mat grassCheck = new())
        using (Mat cyanWaterCheck = new())
        {
            VisionPixels.Mask(hsv, grassCheck, thresholds, "fishing.shadow.grass", new(35, 110, 120), new(68, 255, 255));
            VisionPixels.Mask(hsv, cyanWaterCheck, thresholds, "fishing.shadow.waterVerify", new(72, 40, 35), new(125, 255, 235));
            double totalPixels = Math.Max(1.0, hsv.Rows * hsv.Cols);
            double grassRatio = Cv2.CountNonZero(grassCheck) / totalPixels;
            double waterRatio = Cv2.CountNonZero(cyanWaterCheck) / totalPixels;
            if (grassRatio >= 0.40 && waterRatio < 0.12)
                return [];
        }

        using Mat gray = new();
        Cv2.CvtColor(water, gray, ColorConversionCodes.BGR2GRAY);
        int hW = gray.Rows;
        int wW = gray.Cols;

        using Mat halfGray = new();
        using Mat halfBlur = new();
        using Mat baseline = new();
        using Mat contrast = new();
        Cv2.Resize(gray, halfGray, new Size(Math.Max(1, wW / 2), Math.Max(1, hW / 2)), 0, 0, InterpolationFlags.Area);
        Cv2.GaussianBlur(halfGray, halfBlur, new Size(0, 0), 6.0);
        Cv2.Resize(halfBlur, baseline, new Size(wW, hW), 0, 0, InterpolationFlags.Linear);
        Cv2.Subtract(baseline, gray, contrast);

        using Mat mask = new();
        using Mat darkGate = new();
        using Mat scaledBase = new();
        using Mat dynThresh = new();
        using Mat contrastGate = new();

        VisionPixels.Mask(hsv, mask, thresholds, "fishing.shadow.darkWater", new(37, 46, 0), new(117, 255, 255));
        Cv2.Threshold(gray, darkGate, 90, 255, ThresholdTypes.BinaryInv);
        Cv2.BitwiseAnd(mask, darkGate, mask);

        Cv2.ConvertScaleAbs(baseline, scaledBase, 0.15, 0.0);
        Cv2.Max(scaledBase, 7, dynThresh);
        Cv2.Compare(contrast, dynThresh, contrastGate, CmpType.GE);
        Cv2.BitwiseAnd(mask, contrastGate, mask);

        // Sunset/dusk warm-water dark silhouettes
        using Mat sunsetDark = new();
        using Mat sunsetScaled = new();
        using Mat sunsetDyn = new();
        using Mat sunsetCt = new();
        using Mat sunsetMask = new();
        VisionPixels.Mask(hsv, sunsetDark, thresholds, "fishing.shadow.sunsetDark", new(0, 10, 0), new(179, 52, 72));
        Cv2.ConvertScaleAbs(baseline, sunsetScaled, 0.24, 0.0);
        Cv2.Max(sunsetScaled, 18, sunsetDyn);
        Cv2.Compare(contrast, sunsetDyn, sunsetCt, CmpType.GE);
        Cv2.BitwiseAnd(sunsetDark, sunsetCt, sunsetMask);
        Cv2.BitwiseOr(mask, sunsetMask, mask);

        // Exclude pink-lavender sunset shoreline wave-foam mesh
        using Mat pinkFoam = new();
        VisionPixels.Mask(hsv, pinkFoam, thresholds, "fishing.shadow.pinkFoam", new(135, 15, 95), new(179, 125, 255));
        if (Cv2.CountNonZero(pinkFoam) >= 40)
        {
            using Mat foamBand = new();
            using Mat notFoam = new();
            Cv2.Dilate(pinkFoam, foamBand, _foamDilate13x13);
            Cv2.BitwiseNot(foamBand, notFoam);
            Cv2.BitwiseAnd(mask, notFoam, mask);
        }

        // Exclude left-side Quest Tracker HUD
        int hudX2 = Math.Min(wW, (int)Math.Round((0.29 - FishingRegions.WaterShadow.X) * AnalysisWidth));
        int hudY1 = Math.Max(0, (int)Math.Round((0.18 - FishingRegions.WaterShadow.Y) * AnalysisHeight));
        int hudY2 = Math.Min(hW, (int)Math.Round((0.38 - FishingRegions.WaterShadow.Y) * AnalysisHeight));
        if (hudX2 > 0 && hudY2 > hudY1)
        {
            using Mat sub = new(mask, new Rect(0, hudY1, hudX2, hudY2 - hudY1));
            sub.SetTo(Scalar.All(0));
        }

        // Exclude character body & feet shadow at center
        int charX1 = Math.Max(0, (int)Math.Round((0.47 - FishingRegions.WaterShadow.X) * AnalysisWidth));
        int charX2 = Math.Min(wW, (int)Math.Round((0.53 - FishingRegions.WaterShadow.X) * AnalysisWidth));
        int charY1 = Math.Max(0, (int)Math.Round((0.50 - FishingRegions.WaterShadow.Y) * AnalysisHeight));
        int charY2 = Math.Min(hW, (int)Math.Round((0.62 - FishingRegions.WaterShadow.Y) * AnalysisHeight));
        if (charX2 > charX1 && charY2 > charY1)
        {
            using Mat sub = new(mask, new Rect(charX1, charY1, charX2 - charX1, charY2 - charY1));
            sub.SetTo(Scalar.All(0));
        }

        return ExtractBlobs(mask, contrast, 25, 2000, 80);
    }

    private ((double X, double Y)? Center, int Area) FindBlueWaterSchool(Mat water, Mat hsv, VisionThresholds thresholds)
    {
        using Mat thumb = new();
        Cv2.Resize(hsv, thumb, new Size(64, 32), 0, 0, InterpolationFlags.Nearest);
        using Mat thumbBlue = new();
        VisionPixels.Mask(thumb, thumbBlue, thresholds, "fishing.shadow.blueWater", new(88, 112, 0), new(115, 255, 255));
        if (Cv2.CountNonZero(thumbBlue) < 12)
            return (null, 0);

        using Mat blueHueGate = new();
        VisionPixels.Mask(hsv, blueHueGate, thresholds, "fishing.shadow.blueWater", new(88, 112, 0), new(115, 255, 255));
        if (Cv2.CountNonZero(blueHueGate) < 1200)
            return (null, 0);

        Mat[] bgrChannels = Cv2.Split(water);
        try
        {
            Mat blue = bgrChannels[0];
            Mat green = bgrChannels[1];

            using Mat medianBlue = FastMedian43(blue);
            using Mat contrast = new();
            Cv2.Subtract(medianBlue, blue, contrast);

            // Pass 1: Bright saturated blue water (#85 night canal, ambient H_med >= 99)
            using Mat thumbBright = new();
            VisionPixels.Mask(thumb, thumbBright, thresholds, "fishing.shadow.brightBlueWater", new(90, 170, 0), new(112, 255, 255));
            if (Cv2.CountNonZero(thumbBright) >= 8 && ComputeMaskedChannelMedian(thumb, 0, thumbBright) >= 99)
            {
                using Mat maskBright = new();
                VisionPixels.Mask(hsv, maskBright, thresholds, "fishing.shadow.brightBlueWater", new(90, 170, 0), new(112, 255, 255));
                if (Cv2.CountNonZero(maskBright) >= 800)
                {
                    using Mat mbGate = new();
                    using Mat ctGate = new();
                    Cv2.Threshold(medianBlue, mbGate, 124, 255, ThresholdTypes.Binary);
                    Cv2.Threshold(contrast, ctGate, 19, 255, ThresholdTypes.Binary);
                    Cv2.BitwiseAnd(maskBright, mbGate, maskBright);
                    Cv2.BitwiseAnd(maskBright, ctGate, maskBright);
                    var blobsBright = ExtractBlobs(maskBright, contrast, 25, 450, 43);
                    var (pt, area) = ClusterSchool(blobsBright);
                    if (pt is not null)
                        return (pt, area);
                }
            }

            // Pass 2: Dark ink-blue snowy sea (#60/#64/#68), gated on muted ambient saturation <= 210
            if (ComputeMaskedChannelMedian(thumb, 1, thumbBlue) > 210)
                return (null, 0);

            using Mat medRange = new();
            using Mat darkBlueGate = new();
            Cv2.InRange(medianBlue, new Scalar(70), new Scalar(112), medRange);
            Cv2.BitwiseAnd(blueHueGate, medRange, darkBlueGate);
            if (Cv2.CountNonZero(darkBlueGate) < 800)
                return (null, 0);

            using Mat medianGreen = FastMedian43(green);
            using Mat ambientChroma = new();
            using Mat chroma = new();
            using Mat chromaDrop = new();
            Cv2.Subtract(medianBlue, medianGreen, ambientChroma);
            Cv2.Subtract(blue, green, chroma);
            Cv2.Subtract(ambientChroma, chroma, chromaDrop);

            using Mat acGate = new();
            using Mat cdGate = new();
            using Mat c3Gate = new();
            using Mat maskDark = new();
            Cv2.Threshold(ambientChroma, acGate, 17, 255, ThresholdTypes.Binary);
            Cv2.Threshold(chromaDrop, cdGate, 3, 255, ThresholdTypes.Binary);
            Cv2.Threshold(contrast, c3Gate, 2, 255, ThresholdTypes.Binary);
            Cv2.BitwiseAnd(darkBlueGate, acGate, maskDark);
            Cv2.BitwiseAnd(maskDark, cdGate, maskDark);
            Cv2.BitwiseAnd(maskDark, c3Gate, maskDark);

            var blobsDark = ExtractBlobs(maskDark, contrast, 20, 450, 43);
            return ClusterSchool(blobsDark);
        }
        finally
        {
            foreach (var ch in bgrChannels) ch.Dispose();
        }
    }

    private static int ComputeMaskedChannelMedian(Mat hsv3Ch, int channelIdx, Mat mask)
    {
        var vals = new List<byte>();
        int rows = hsv3Ch.Rows;
        int cols = hsv3Ch.Cols;
        hsv3Ch.GetArray(out Vec3b[] pixels);
        mask.GetArray(out byte[] mBytes);
        for (int i = 0; i < rows * cols; i++)
        {
            if (mBytes[i] != 0)
            {
                vals.Add(channelIdx switch
                {
                    0 => pixels[i].Item0,
                    1 => pixels[i].Item1,
                    _ => pixels[i].Item2
                });
            }
        }
        if (vals.Count == 0) return 0;
        vals.Sort();
        int mid = vals.Count / 2;
        return (vals.Count & 1) == 1 ? vals[mid] : (vals[mid - 1] + vals[mid]) / 2;
    }

    private static Mat FastMedian43(Mat channel)
    {
        int h = channel.Rows;
        int w = channel.Cols;
        int sh = (h + 3) / 4;
        int sw = (w + 3) / 4;
        using Mat sub = new(sh, sw, MatType.CV_8UC1);
        channel.GetArray(out byte[] src);
        byte[] dst = new byte[sh * sw];
        for (int sy = 0; sy < sh; sy++)
        {
            int srcRow = (sy * 4) * w;
            int dstRow = sy * sw;
            for (int sx = 0; sx < sw; sx++)
                dst[dstRow + sx] = src[srcRow + sx * 4];
        }
        sub.SetArray(dst);
        using Mat med = new();
        Cv2.MedianBlur(sub, med, 11);
        Mat full = new();
        Cv2.Resize(med, full, new Size(w, h), 0, 0, InterpolationFlags.Nearest);
        return full;
    }

    private List<Blob> ExtractBlobs(Mat mask, Mat contrast, int minArea, int maxArea, int maxSpan)
    {
        using Mat opened = new();
        Cv2.MorphologyEx(mask, opened, MorphTypes.Open, _ellipse3x3);
        Cv2.FindContours(opened, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var results = new List<Blob>();
        foreach (var c in contours)
        {
            Rect box = Cv2.BoundingRect(c);
            if (Math.Min(box.Width, box.Height) < 4 || Math.Max(box.Width, box.Height) < 8 || Math.Max(box.Width, box.Height) > maxSpan)
                continue;
            if (box.Width * box.Height < minArea)
                continue;

            using Mat comp = new(box.Height, box.Width, MatType.CV_8UC1, Scalar.All(0));
            Cv2.DrawContours(comp, new[] { c }, 0, Scalar.All(255), -1, LineTypes.Link8, null, int.MaxValue, new Point(-box.X, -box.Y));
            using Mat openSub = new(opened, box);
            Cv2.BitwiseAnd(comp, openSub, comp);

            int area = Cv2.CountNonZero(comp);
            if (area < minArea || area > maxArea)
                continue;

            double fill = area / (double)(box.Width * box.Height);
            if (fill < 0.24 || fill > 0.90)
                continue;

            using Mat ctSub = new(contrast, box);
            double meanC = Cv2.Mean(ctSub, comp).Val0;
            Moments m = Cv2.Moments(comp, binaryImage: true);
            double cx = box.X + (m.M00 > 0 ? m.M10 / m.M00 : box.Width * 0.5);
            double cy = box.Y + (m.M00 > 0 ? m.M01 / m.M00 : box.Height * 0.5);
            results.Add(new Blob(cx, cy, area, meanC));
        }

        return results;
    }

    private static ((double X, double Y)? Center, int Area) ClusterSchool(List<Blob> candidates)
    {
        List<Blob>? best = null;
        foreach (var seed in candidates)
        {
            var nearby = candidates.Where(b => Math.Abs(b.Cx - seed.Cx) <= 76.0 && Math.Abs(b.Cy - seed.Cy) <= 46.0).ToList();
            if (nearby.Count < 4 || (best is not null && nearby.Count <= best.Count))
                continue;
            double minX = nearby.Min(b => b.Cx);
            double maxX = nearby.Max(b => b.Cx);
            double minY = nearby.Min(b => b.Cy);
            double maxY = nearby.Max(b => b.Cy);
            if ((maxX - minX) < 40.0 || (maxY - minY) < 18.0)
                continue;
            best = nearby;
        }

        if (best is null)
            return (null, 0);

        double avgX = best.Average(b => b.Cx);
        double avgY = best.Average(b => b.Cy);
        int totalArea = best.Sum(b => b.Area);
        return ((avgX, avgY), totalArea);
    }

    public void Dispose()
    {
        _ellipse3x3.Dispose();
        _foamDilate13x13.Dispose();
    }
}
