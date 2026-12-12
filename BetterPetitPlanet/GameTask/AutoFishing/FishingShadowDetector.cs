using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// Multi-weather fish shadow detector: single silhouettes, 5-fish schools, and rare golden shadows.
/// Includes wave-filtering guards (ambient hue >= 99 on bright-blue canal, ambient saturation <= 210 on
/// snowy ink-blue sea, sunset pink surf foam exclusion, left quest HUD and character-feet masking).
/// </summary>
public sealed class FishingShadowDetector : IDisposable
{
    public const int AnalysisWidth = 960;
    public const int AnalysisHeight = 540;

    public static readonly FishingNormalizedRect WaterSearchRoi = new(0.151, 0.139, 0.849, 0.704);
    public static readonly FishingNormalizedRect GoldSparkleRoi = new(0.200, 0.200, 0.800, 0.720);

    private readonly Mat _ellipse3x3 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
    private readonly Mat _foamDilate13x13 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(13, 13));

    public bool PreferGolden { get; set; }

    public FishingShadowDetector(bool preferGolden = true)
    {
        PreferGolden = preferGolden;
    }

    private readonly record struct Blob(double Cx, double Cy, int Area, double Contrast);

    public ShadowResult Detect(Mat bgr)
    {
        if (bgr is null || bgr.Empty())
            return new ShadowResult();

        int origH = bgr.Height;
        int origW = bgr.Width;

        using Mat resized = new();
        Cv2.Resize(bgr, resized, new Size(AnalysisWidth, AnalysisHeight), 0, 0, InterpolationFlags.Area);
        using Mat fullHsv540 = new();
        Cv2.CvtColor(resized, fullHsv540, ColorConversionCodes.BGR2HSV);

        int goldPx1080 = CountGoldSparkles1080p(fullHsv540);

        var waterBox = WaterSearchRoi.ToPixelRect(AnalysisWidth, AnalysisHeight);
        using Mat water = waterBox.CropView(resized);
        using Mat hsv = waterBox.CropView(fullHsv540);

        var candidates = new List<ShadowCandidate>();

        // 1. Golden shadow
        if (PreferGolden)
        {
            var (goldPt, goldArea) = LocateGoldenShadow(hsv);
            if (goldPt is { } gp)
            {
                candidates.Add(new ShadowCandidate(
                    ShadowType.GoldenShadow,
                    ToFramePoint(gp, waterBox, origW, origH),
                    100_000.0 + goldArea,
                    goldArea));
            }
        }

        // 2. Blue-water 5-fish school (snowy deep sea #60/#64/#68 & night canal #85)
        var (blueSchoolPt, blueArea) = FindBlueWaterSchool(water, hsv);
        if (blueSchoolPt is { } bp)
        {
            candidates.Add(new ShadowCandidate(
                ShadowType.FiveFishSchool,
                ToFramePoint(bp, waterBox, origW, origH),
                55_000.0 + blueArea,
                blueArea));
        }

        if (!PreferGolden)
        {
            var (goldPt, goldArea) = LocateGoldenShadow(hsv);
            if (goldPt is { } gp)
            {
                candidates.Add(new ShadowCandidate(
                    ShadowType.GoldenShadow,
                    ToFramePoint(gp, waterBox, origW, origH),
                    100_000.0 + goldArea,
                    goldArea));
            }
        }

        // 3. Dark silhouettes (5-fish school & single shadow)
        var darkBlobs = FindDarkShadows(water, hsv);
        var schoolSeeds = darkBlobs.Where(b => b.Area <= 340 && b.Contrast >= 30.0).ToList();
        var (darkSchoolPt, darkSchoolArea) = ClusterSchool(schoolSeeds);
        if (darkSchoolPt is { } dsp)
        {
            var mappedDs = ToFramePoint(dsp, waterBox, origW, origH);
            if (!IsNearExisting(mappedDs, candidates, origW * 0.06))
            {
                candidates.Add(new ShadowCandidate(
                    ShadowType.FiveFishSchool,
                    mappedDs,
                    50_000.0 + darkSchoolArea,
                    darkSchoolArea));
            }
        }

        var singles = darkBlobs
            .Where(b => b.Area >= 85 && b.Contrast >= 18.0)
            .OrderByDescending(b => b.Area * (b.Contrast - 15.0))
            .Take(3);

        foreach (var s in singles)
        {
            var mappedS = ToFramePoint((s.Cx, s.Cy), waterBox, origW, origH);
            if (!IsNearExisting(mappedS, candidates, origW * 0.05))
            {
                candidates.Add(new ShadowCandidate(
                    ShadowType.SingleShadow,
                    mappedS,
                    Math.Min(40_000.0, s.Area * (s.Contrast - 15.0)),
                    s.Area));
            }
        }

        if (candidates.Count == 0)
            return new ShadowResult(ShadowType.None, null, goldPx1080, Array.Empty<ShadowCandidate>());

        if (PreferGolden)
        {
            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        }
        else
        {
            double midX = origW * 0.5;
            candidates.Sort((a, b) => Math.Abs(a.Center.X - midX).CompareTo(Math.Abs(b.Center.X - midX)));
        }

        var best = candidates[0];
        return new ShadowResult(best.ShadowType, best.Center, goldPx1080, candidates);
    }

    private static int CountGoldSparkles1080p(Mat fullHsv540)
    {
        using Mat crop = GoldSparkleRoi.CropView(fullHsv540, out _);
        using Mat mask = new();
        Cv2.InRange(crop, new Scalar(20, 95, 225), new Scalar(34, 230, 255), mask);
        return Cv2.CountNonZero(mask) * 4;
    }

    private static ((double X, double Y)? Center, int Area) LocateGoldenShadow(Mat hsv)
    {
        // Pass A: Standard water + luminous warm-gold aura/sparkles
        using Mat goldRaw = new();
        Cv2.InRange(hsv, new Scalar(19, 35, 228), new Scalar(43, 145, 255), goldRaw);
        int hW = goldRaw.Rows;
        int wW = goldRaw.Cols;
        int qx2 = Math.Clamp((int)Math.Round((0.29 - WaterSearchRoi.X1) * AnalysisWidth), 0, wW);
        int qy1 = Math.Clamp((int)Math.Round((0.18 - WaterSearchRoi.Y1) * AnalysisHeight), 0, hW);
        int qy2 = Math.Clamp((int)Math.Round((0.38 - WaterSearchRoi.Y1) * AnalysisHeight), 0, hW);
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

                Cv2.InRange(hsv, new Scalar(48, 52, 37), new Scalar(118, 255, 225), water);
                Cv2.InRange(hsv, new Scalar(42, 138, 160), new Scalar(65, 255, 255), limeGrass);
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
        Cv2.InRange(thumb, new Scalar(26, 59, 26), new Scalar(79, 255, 115), thumbOlive);
        if (Cv2.CountNonZero(thumbOlive) >= 24)
        {
            using Mat oliveWater = new();
            Cv2.InRange(hsv, new Scalar(26, 59, 26), new Scalar(79, 255, 115), oliveWater);
            if (Cv2.CountNonZero(oliveWater) >= 2500)
            {
                using Mat dimGoldRaw = new();
                Cv2.InRange(hsv, new Scalar(19, 45, 175), new Scalar(44, 220, 255), dimGoldRaw);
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

    private List<Blob> FindDarkShadows(Mat water, Mat hsv)
    {
        // Reject open grassland/plains frames where bright green grass dominates and almost no teal/blue water exists.
        using (Mat grassCheck = new())
        using (Mat cyanWaterCheck = new())
        {
            Cv2.InRange(hsv, new Scalar(35, 110, 120), new Scalar(68, 255, 255), grassCheck);
            Cv2.InRange(hsv, new Scalar(72, 40, 35), new Scalar(125, 255, 235), cyanWaterCheck);
            double totalPixels = Math.Max(1.0, hsv.Rows * hsv.Cols);
            double grassRatio = Cv2.CountNonZero(grassCheck) / totalPixels;
            double waterRatio = Cv2.CountNonZero(cyanWaterCheck) / totalPixels;
            if (grassRatio >= 0.40 && waterRatio < 0.12)
                return new List<Blob>();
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

        Cv2.InRange(hsv, new Scalar(37, 46, 0), new Scalar(117, 255, 255), mask);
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
        Cv2.InRange(hsv, new Scalar(0, 10, 0), new Scalar(179, 52, 72), sunsetDark);
        Cv2.ConvertScaleAbs(baseline, sunsetScaled, 0.24, 0.0);
        Cv2.Max(sunsetScaled, 18, sunsetDyn);
        Cv2.Compare(contrast, sunsetDyn, sunsetCt, CmpType.GE);
        Cv2.BitwiseAnd(sunsetDark, sunsetCt, sunsetMask);
        Cv2.BitwiseOr(mask, sunsetMask, mask);

        // Exclude pink-lavender sunset shoreline wave-foam mesh
        using Mat pinkFoam = new();
        Cv2.InRange(hsv, new Scalar(135, 15, 95), new Scalar(179, 125, 255), pinkFoam);
        if (Cv2.CountNonZero(pinkFoam) >= 40)
        {
            using Mat foamBand = new();
            using Mat notFoam = new();
            Cv2.Dilate(pinkFoam, foamBand, _foamDilate13x13);
            Cv2.BitwiseNot(foamBand, notFoam);
            Cv2.BitwiseAnd(mask, notFoam, mask);
        }

        // Exclude left-side Quest Tracker HUD
        int hudX2 = Math.Min(wW, (int)Math.Round((0.29 - WaterSearchRoi.X1) * AnalysisWidth));
        int hudY1 = Math.Max(0, (int)Math.Round((0.18 - WaterSearchRoi.Y1) * AnalysisHeight));
        int hudY2 = Math.Min(hW, (int)Math.Round((0.38 - WaterSearchRoi.Y1) * AnalysisHeight));
        if (hudX2 > 0 && hudY2 > hudY1)
        {
            using Mat sub = new(mask, new Rect(0, hudY1, hudX2, hudY2 - hudY1));
            sub.SetTo(Scalar.All(0));
        }

        // Exclude character body & feet shadow at center
        int charX1 = Math.Max(0, (int)Math.Round((0.47 - WaterSearchRoi.X1) * AnalysisWidth));
        int charX2 = Math.Min(wW, (int)Math.Round((0.53 - WaterSearchRoi.X1) * AnalysisWidth));
        int charY1 = Math.Max(0, (int)Math.Round((0.50 - WaterSearchRoi.Y1) * AnalysisHeight));
        int charY2 = Math.Min(hW, (int)Math.Round((0.62 - WaterSearchRoi.Y1) * AnalysisHeight));
        if (charX2 > charX1 && charY2 > charY1)
        {
            using Mat sub = new(mask, new Rect(charX1, charY1, charX2 - charX1, charY2 - charY1));
            sub.SetTo(Scalar.All(0));
        }

        return ExtractBlobs(mask, contrast, 25, 2000, 80);
    }

    private ((double X, double Y)? Center, int Area) FindBlueWaterSchool(Mat water, Mat hsv)
    {
        using Mat thumb = new();
        Cv2.Resize(hsv, thumb, new Size(64, 32), 0, 0, InterpolationFlags.Nearest);
        using Mat thumbBlue = new();
        Cv2.InRange(thumb, new Scalar(88, 112, 0), new Scalar(115, 255, 255), thumbBlue);
        if (Cv2.CountNonZero(thumbBlue) < 12)
            return (null, 0);

        using Mat blueHueGate = new();
        Cv2.InRange(hsv, new Scalar(88, 112, 0), new Scalar(115, 255, 255), blueHueGate);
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
            Cv2.InRange(thumb, new Scalar(90, 170, 0), new Scalar(112, 255, 255), thumbBright);
            if (Cv2.CountNonZero(thumbBright) >= 8 && ComputeMaskedChannelMedian(thumb, 0, thumbBright) >= 99)
            {
                using Mat maskBright = new();
                Cv2.InRange(hsv, new Scalar(90, 170, 0), new Scalar(112, 255, 255), maskBright);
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

    private static FishingPoint2f ToFramePoint((double X, double Y) ptWater, FishingPixelRect waterBox, int origW, int origH)
    {
        float fx = (float)((waterBox.X + ptWater.X) * origW / AnalysisWidth);
        float fy = (float)((waterBox.Y + ptWater.Y) * origH / AnalysisHeight);
        return new FishingPoint2f(fx, fy);
    }

    private static bool IsNearExisting(FishingPoint2f pt, List<ShadowCandidate> existing, double tolPx)
    {
        foreach (var c in existing)
        {
            if (Math.Abs(c.Center.X - pt.X) <= tolPx && Math.Abs(c.Center.Y - pt.Y) <= tolPx)
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        _ellipse3x3.Dispose();
        _foamDilate13x13.Dispose();
    }
}
