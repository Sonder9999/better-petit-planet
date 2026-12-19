using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapPlayerLocator
{
    private static (Mat Mask, Mat HSV, Mat Lab) SegmentOrangeMask(Mat roiBGR, int sMin, int vMin, int labAMin, double rgRatioMin, int rbDiffMin)
    {
        var hsv = new Mat();
        var lab = new Mat();
        var mask = new Mat();
        try
        {
            Cv2.CvtColor(roiBGR, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.CvtColor(roiBGR, lab, ColorConversionCodes.BGR2Lab);
            mask.Create(roiBGR.Rows, roiBGR.Cols, MatType.CV_8UC1);
            unsafe
            {
                for (int y = 0; y < roiBGR.Rows; y++)
                {
                    byte* pixel = (byte*)roiBGR.Ptr(y);
                    byte* color = (byte*)hsv.Ptr(y);
                    byte* chroma = (byte*)lab.Ptr(y);
                    byte* dst = (byte*)mask.Ptr(y);
                    for (int x = 0; x < roiBGR.Cols; x++, pixel += 3, color += 3, chroma += 3)
                        dst[x] = (color[0] <= 21 || color[0] >= 176) && color[1] >= sMin && color[2] >= vMin &&
                            chroma[1] >= labAMin && pixel[2] - pixel[0] >= rbDiffMin && pixel[2] >= pixel[1] * rgRatioMin
                            ? (byte)255 : (byte)0;
                }
            }
            return (mask, hsv, lab);
        }
        catch
        {
            mask.Dispose();
            hsv.Dispose();
            lab.Dispose();
            throw;
        }
    }

    private static MapOrangeArrowInfo? FindLocalOrangeArrow(Mat frameBGR, Mat validMask, Rect plate, double scale, VisionThresholds thresholds)
    {
        int h = frameBGR.Rows;
        int w = frameBGR.Cols;

        double pcx = plate.X + plate.Width * 0.5;
        double pcy = plate.Y + plate.Height * 0.5;
        int dxRad = Math.Max((int)Math.Round(55.0 * scale), (int)Math.Round(plate.Height * 2.8));
        int dyMin = (int)Math.Round(plate.Height * 0.20);
        int dyMax = Math.Max((int)Math.Round(95.0 * scale), (int)Math.Round(plate.Height * 4.8));

        int x1 = Math.Max(0, (int)Math.Round(pcx) - dxRad);
        int x2 = Math.Min(w, (int)Math.Round(pcx) + dxRad);
        int y1 = Math.Max(0, (int)Math.Round(pcy) + dyMin);
        int y2 = Math.Min(h, (int)Math.Round(pcy) + dyMax);
        if (x2 - x1 < 8 || y2 - y1 < 8)
            return null;

        var roiRect = new Rect(x1, y1, x2 - x1, y2 - y1);
        using var roi = new Mat(frameBGR, roiRect);
        using var allowed = new Mat(validMask, roiRect);
        var playerHint = new Point2d(pcx, pcy + 47.0 * scale);

        // Pass 1: Standard vignette-invariant orange arrow
        var (omaskRaw, hsv, lab) = SegmentOrangeMask(roi, sMin: (int)thresholds.Number("map.orangeSaturation", 138, 0, 255), vMin: 40, labAMin: 139, rgRatioMin: 1.36, rbDiffMin: 38);
        using (omaskRaw)
        using (hsv)
        using (lab)
        {
            Cv2.BitwiseAnd(omaskRaw, allowed, omaskRaw);
            var found = SearchOrangeInMask(roi, omaskRaw, hsv, lab, x1, y1, scale, playerHint, strict: false, relaxedBlur: false);
            if (found is not null)
                return found;

            int kClose = Math.Max(3, ((int)Math.Round(3.0 * scale)) | 1);
            using var ker = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kClose, kClose));
            using var closed = new Mat();
            Cv2.MorphologyEx(omaskRaw, closed, MorphTypes.Close, ker);
            found = SearchOrangeInMask(roi, closed, hsv, lab, x1, y1, scale, playerHint, strict: false, relaxedBlur: false);
            if (found is not null)
                return found;
        }

        // Pass 2: Extreme-blur edge fallback (handles heavy DOF blur at bottom/right map edges)
        var (blurMask, hsv2, lab2) = SegmentOrangeMask(roi, sMin: 105, vMin: 35, labAMin: 134, rgRatioMin: 1.24, rbDiffMin: 26);
        using (blurMask)
        using (hsv2)
        using (lab2)
        {
            Cv2.BitwiseAnd(blurMask, allowed, blurMask);
            return SearchOrangeInMask(roi, blurMask, hsv2, lab2, x1, y1, scale, playerHint, strict: false, relaxedBlur: true);
        }
    }

    private static MapOrangeArrowInfo? SearchOrangeInMask(
        Mat roiBGR,
        Mat omask,
        Mat hsv,
        Mat lab,
        int ox,
        int oy,
        double scale,
        Point2d? playerHint,
        bool strict,
        bool relaxedBlur)
    {
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int num = Cv2.ConnectedComponentsWithStats(omask, labels, stats, centroids, PixelConnectivity.Connectivity8);
        if (num <= 1) return null;

        MapOrangeArrowInfo? best = null;
        double bestScore = -1.0;

        for (int i = 1; i < num; i++)
        {
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            double minA = (strict ? 220.0 : (relaxedBlur ? 90.0 : 130.0)) * scale * scale;
            double maxA = (strict ? 1600.0 : 2600.0) * scale * scale;
            if (area < Math.Max(20.0, minA) || area > maxA)
                continue;

            int bx = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int by = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int bw = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int bh = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            var subRect = new Rect(bx, by, bw, bh);

            using var subLabels = new Mat(labels, subRect);
            using var comp = new Mat();
            Cv2.Compare(subLabels, new Scalar(i), comp, CmpType.EQ);

            var info = ExtractOrangeArrow(
                roiBGR, comp, subRect, ox, oy, hsv, lab, scale, playerHint, strict, relaxedBlur);
            if (info is null) continue;

            double score = info.Confidence;
            if (playerHint is { } hint)
            {
                double dist = double.Hypot(info.Centroid.X - hint.X, info.Centroid.Y - hint.Y);
                double distScore = Math.Max(0.0, 1.0 - dist / Math.Max(1.0, 65.0 * scale));
                score = 0.65 * info.Confidence + 0.35 * distScore;
                if (dist < 10 * scale && info.MeanLabA < 150) score *= .55;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = info;
            }
        }

        return best;
    }

    private static List<MapOrangeArrowInfo> FindGlobalOrangeArrows(Mat frameBGR, Mat validMask, double scale, VisionThresholds thresholds)
    {
        var results = new List<MapOrangeArrowInfo>();
        var (omask, hsv, lab) = SegmentOrangeMask(frameBGR, sMin: 170, vMin: 40, labAMin: 146, rgRatioMin: 1.36, rbDiffMin: 38);
        using (omask)
        using (hsv)
        using (lab)
        {
            Cv2.BitwiseAnd(omask, validMask, omask);
            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            int num = Cv2.ConnectedComponentsWithStats(omask, labels, stats, centroids, PixelConnectivity.Connectivity8);

            double minA = Math.Max(20.0, 220.0 * scale * scale);
            double maxA = 1600.0 * scale * scale;

            for (int i = 1; i < num; i++)
            {
                int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                if (area < minA || area > maxA) continue;

                int bx = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
                int by = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
                int bw = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
                int bh = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
                var subRect = new Rect(bx, by, bw, bh);

                using var subLabels = new Mat(labels, subRect);
                using var comp = new Mat();
                Cv2.Compare(subLabels, new Scalar(i), comp, CmpType.EQ);

                var info = ExtractOrangeArrow(
                    frameBGR, comp, subRect, 0, 0, hsv, lab, scale, playerHint: null, strict: true, relaxedBlur: false);
                if (info is not null && info.Confidence >= thresholds.Number("map.globalOrangeMin", .72))
                    results.Add(info);
            }
        }
        return results;
    }

    private static MapOrangeArrowInfo? ExtractOrangeArrow(
        Mat roiBGR,
        Mat compMask,
        Rect compRectInROI,
        int ox,
        int oy,
        Mat hsv,
        Mat lab,
        double scale,
        Point2d? playerHint,
        bool strict,
        bool relaxedBlur)
    {
        Cv2.FindContours(compMask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) return null;

        Point[] cnt = contours[0];
        double cntArea = Cv2.ContourArea(cnt);
        for (int k = 1; k < contours.Length; k++)
        {
            double a = Cv2.ContourArea(contours[k]);
            if (a > cntArea) { cntArea = a; cnt = contours[k]; }
        }

        Point[] hull = Cv2.ConvexHull(cnt);
        double hullArea = Cv2.ContourArea(hull);
        if (hullArea <= 1.0) return null;

        double solidity = cntArea / hullArea;
        double minSol = strict ? 0.80 : (relaxedBlur ? 0.65 : 0.70);
        if (solidity < minSol) return null;

        int area = Cv2.CountNonZero(compMask);
        var minRect = Cv2.MinAreaRect(cnt);
        double rectFill = area / Math.Max(1.0, (double)minRect.Size.Width * minRect.Size.Height);
        double maxRectFill = strict ? 0.75 : (relaxedBlur ? 0.88 : 0.82);
        if (rectFill > maxRectFill) return null;

        // Collect foreground pixels in component-local coords for PCA + 3rd-moment skewness
        var xs = new List<double>(area);
        var ys = new List<double>(area);
        Mat? compOwned = compMask.IsContinuous() ? null : compMask.Clone();
        try
        {
            Mat cont = compOwned ?? compMask;
            int rows = cont.Rows;
            int cols = cont.Cols;
            unsafe
            {
                byte* p = cont.DataPointer;
                for (int r = 0; r < rows; r++)
                {
                    byte* row = p + r * cols;
                    for (int c = 0; c < cols; c++)
                    {
                        if (row[c] != 0)
                        {
                            xs.Add(c);
                            ys.Add(r);
                        }
                    }
                }
            }
        }
        finally
        {
            compOwned?.Dispose();
        }

        if (xs.Count < 10) return null;

        double meanX = xs.Average();
        double meanY = ys.Average();
        double sxx = 0, syy = 0, sxy = 0;
        for (int k = 0; k < xs.Count; k++)
        {
            double dx = xs[k] - meanX;
            double dy = ys[k] - meanY;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }
        sxx /= xs.Count;
        syy /= xs.Count;
        sxy /= xs.Count;

        // Analytic 2x2 symmetric eigendecomposition -> minor eigenvector (smallest eigenvalue) is triangle altitude!
        double trace = sxx + syy;
        double disc = Math.Sqrt(Math.Max(0.0, (sxx - syy) * (sxx - syy) + 4.0 * sxy * sxy));
        double lambdaMin = 0.5 * (trace - disc);

        double minVx, minVy;
        if (Math.Abs(sxy) > 1e-9)
        {
            minVx = lambdaMin - syy;
            minVy = sxy;
        }
        else if (sxx <= syy)
        {
            minVx = 1.0;
            minVy = 0.0;
        }
        else
        {
            minVx = 0.0;
            minVy = 1.0;
        }
        double norm = double.Hypot(minVx, minVy);
        if (norm < 1e-9) return null;
        minVx /= norm;
        minVy /= norm;
        double majVx = -minVy;
        double majVy = minVx;

        var projMinor = new double[xs.Count];
        double minP = double.MaxValue, maxP = double.MinValue;
        double minMaj = double.MaxValue, maxMaj = double.MinValue;
        double m3 = 0, m2 = 0;
        for (int k = 0; k < xs.Count; k++)
        {
            double dx = xs[k] - meanX;
            double dy = ys[k] - meanY;
            double pm = dx * minVx + dy * minVy;
            double pj = dx * majVx + dy * majVy;
            projMinor[k] = pm;
            if (pm < minP) minP = pm;
            if (pm > maxP) maxP = pm;
            if (pj < minMaj) minMaj = pj;
            if (pj > maxMaj) maxMaj = pj;
            m2 += pm * pm;
            m3 += pm * pm * pm;
        }

        double baseLen = maxMaj - minMaj;
        double heightLen = maxP - minP;
        if (heightLen < 3.0 || baseLen < 4.0) return null;

        double aspectSep = baseLen / heightLen;
        double minAsp = relaxedBlur ? 1.00 : 1.12;
        if (aspectSep < minAsp || aspectSep > 3.20) return null;

        double skew = m3 / xs.Count;
        double stdMinor = Math.Sqrt(Math.Max(1e-9, m2 / xs.Count));
        double normSkew = Math.Abs(skew) / Math.Max(1e-6, stdMinor * stdMinor * stdMinor);
        if (strict && normSkew < 0.22) return null;

        if (skew < 0.0)
        {
            minVx = -minVx;
            minVy = -minVy;
            for (int k = 0; k < projMinor.Length; k++) projMinor[k] = -projMinor[k];
        }

        double cx = meanX + compRectInROI.X + ox;
        double cy = meanY + compRectInROI.Y + oy;

        // Cross-check minor-axis sign against nameplate/player-center hint
        if (playerHint is { } hint)
        {
            double vx = cx - hint.X;
            double vy = cy - hint.Y;
            double vnorm = double.Hypot(vx, vy);
            if (vnorm > 4.0 * scale)
            {
                double dot = (vx * minVx + vy * minVy) / vnorm;
                if (dot < -0.25)
                {
                    minVx = -minVx;
                    minVy = -minVy;
                    for (int k = 0; k < projMinor.Length; k++) projMinor[k] = -projMinor[k];
                }
            }
        }

        // Tip = average of top 5% points along +minor
        var sortedPm = (double[])projMinor.Clone();
        Array.Sort(sortedPm);
        double tipThresh = sortedPm[(int)Math.Clamp(sortedPm.Length * 0.95, 0, sortedPm.Length - 1)];
        double tipSumX = 0, tipSumY = 0;
        int tipCnt = 0;
        for (int k = 0; k < xs.Count; k++)
        {
            if (projMinor[k] >= tipThresh)
            {
                tipSumX += xs[k];
                tipSumY += ys[k];
                tipCnt++;
            }
        }
        double tx = (tipCnt > 0 ? tipSumX / tipCnt : meanX) + compRectInROI.X + ox;
        double ty = (tipCnt > 0 ? tipSumY / tipCnt : meanY) + compRectInROI.Y + oy;
        double facingAngle = Math.Atan2(minVy, minVx) * (180.0 / Math.PI);

        using var subHSV = new Mat(hsv, compRectInROI);
        using var subLab = new Mat(lab, compRectInROI);
        var meanHSV = Cv2.Mean(subHSV, compMask);
        var meanLab = Cv2.Mean(subLab, compMask);

        if (strict && meanHSV.Val0 > 16.0 && meanHSV.Val0 < 175.0)
            return null;

        // Measure local edge sharpness around arrow to detect heavy DOF blur near map boundary
        double sharpness = MeasureArrowSharpness(roiBGR, compRectInROI);
        bool isBlurred = relaxedBlur || sharpness < 18.0 || meanHSV.Val2 < 78.0;

        double solScore = Math.Clamp((solidity - 0.65) / 0.30, 0.0, 1.0);
        double satScore = Math.Clamp((meanHSV.Val1 - 125.0) / 85.0, 0.0, 1.0);
        double labScore = Math.Clamp((meanLab.Val1 - 135.0) / 25.0, 0.0, 1.0);
        double skewScore = Math.Clamp((normSkew - .08) / .30, 0, 1);
        double valueScore = Math.Clamp((meanHSV.Val2 - 135) / 85, 0, 1);
        double conf = .25 * (solScore + satScore + labScore) + .15 * skewScore + .10 * valueScore;
        if (relaxedBlur) conf *= 0.80;

        return new MapOrangeArrowInfo(
            new Rect(compRectInROI.X + ox, compRectInROI.Y + oy, compRectInROI.Width, compRectInROI.Height),
            new Point2d(cx, cy),
            new Point2d(tx, ty),
            new Point2d(minVx, minVy),
            facingAngle,
            area,
            baseLen,
            heightLen,
            solidity,
            meanHSV.Val0,
            meanHSV.Val1,
            meanHSV.Val2,
            meanLab.Val1,
            sharpness,
            isBlurred,
            conf);
    }

    private static double MeasureArrowSharpness(Mat roiBGR, Rect compRect)
    {
        int pad = 4;
        int x1 = Math.Max(0, compRect.X - pad);
        int y1 = Math.Max(0, compRect.Y - pad);
        int x2 = Math.Min(roiBGR.Cols, compRect.X + compRect.Width + pad);
        int y2 = Math.Min(roiBGR.Rows, compRect.Y + compRect.Height + pad);
        if (x2 - x1 < 6 || y2 - y1 < 6) return 0.0;

        using var patch = new Mat(roiBGR, new Rect(x1, y1, x2 - x1, y2 - y1));
        using var gray = new Mat();
        Cv2.CvtColor(patch, gray, ColorConversionCodes.BGR2GRAY);
        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1, 3);
        using var mag = new Mat();
        Cv2.Magnitude(gx, gy, mag);
        Cv2.MinMaxLoc(mag, out _, out double maxGrad);
        // Mean gradient scaled down (Sobel 3x3 factor ~4); sharp arrows yield >25, heavily blurred <16
        return (Cv2.Mean(mag).Val0 + maxGrad * 0.15) * 0.25;
    }

    private static Point2d EstimatePlayerCenter(Rect plate, MapOrangeArrowInfo orange, double scale)
    {
        double rOrbit = 0.56 * orange.BaseLen;
        double paX = orange.Centroid.X - rOrbit * orange.FacingVec.X;
        double paY = orange.Centroid.Y - rOrbit * orange.FacingVec.Y;

        double ppX = plate.X + plate.Width * 0.5;
        double ppY = plate.Y + plate.Height * 0.5 + 47.0 * scale;

        if (double.Hypot(paX - ppX, paY - ppY) <= 18.0 * scale)
            return new Point2d(0.70 * paX + 0.30 * ppX, 0.70 * paY + 0.30 * ppY);

        return new Point2d(paX, paY);
    }
}
