using BetterPetitPlanet.Perception;
using OpenCvSharp;

namespace BetterPetitPlanet.Automation.Modules.MapScanner;

public static partial class MapPlayerLocator
{
    private static List<Rect> DetectNameplateCandidates(
        Mat frameBGR,
        Mat validMask,
        double scale, VisionThresholds thresholds)
    {
        int h = frameBGR.Rows;
        int w = frameBGR.Cols;

        using var creamBox = new Mat();
        Cv2.InRange(frameBGR, new Scalar(136, 154, 158), new Scalar(245, 252, 255), creamBox);
        Cv2.BitwiseAnd(creamBox, validMask, creamBox);

        Mat[] channels = Cv2.Split(frameBGR);
        using var bCh = channels[0];
        using var gCh = channels[1];
        using var rCh = channels[2];

        using var lum = new Mat();
        Cv2.CvtColor(frameBGR, lum, ColorConversionCodes.BGR2GRAY);

        using var rbSub = new Mat();
        using var gbSub = new Mat();
        using var rgAbs = new Mat();
        Cv2.Subtract(rCh, bCh, rbSub);
        Cv2.Subtract(gCh, bCh, gbSub);
        Cv2.Absdiff(rCh, gCh, rgAbs);

        using var rbOk = new Mat();
        using var gbOk = new Mat();
        using var rgOk = new Mat();
        Cv2.InRange(rbSub, new Scalar(0), new Scalar(48), rbOk);
        Cv2.InRange(gbSub, new Scalar(0), new Scalar(42), gbOk);
        Cv2.Compare(rgAbs, new Scalar(26), rgOk, CmpType.LE);

        using var creamMask = new Mat();
        Cv2.BitwiseAnd(creamBox, rbOk, creamMask);
        Cv2.BitwiseAnd(creamMask, gbOk, creamMask);
        Cv2.BitwiseAnd(creamMask, rgOk, creamMask);
        Cv2.Compare(rCh, bCh, rbOk, CmpType.GE);
        Cv2.Compare(gCh, bCh, gbOk, CmpType.GE);
        Cv2.BitwiseAnd(creamMask, rbOk, creamMask);
        Cv2.BitwiseAnd(creamMask, gbOk, creamMask);

        using var darkMask = new Mat();
        Cv2.Compare(lum, new Scalar(172), darkMask, CmpType.LT);

        int reachR = Math.Max(2, (int)Math.Round(5.0 * scale));
        using var kerReach = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * reachR + 1, 2 * reachR + 1));
        using var nearDark = new Mat();
        Cv2.Dilate(darkMask, nearDark, kerReach);

        using var strokedCream = new Mat();
        Cv2.BitwiseAnd(creamMask, nearDark, strokedCream);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int num = Cv2.ConnectedComponentsWithStats(strokedCream, labels, stats, centroids, PixelConnectivity.Connectivity8);

        int minArea = Math.Max(4, (int)Math.Round(8.0 * scale * scale));
        int maxArea = (int)Math.Round(850.0 * scale * scale);
        int maxGw = Math.Max(6, (int)Math.Round(42.0 * scale));
        int maxGh = Math.Max(6, (int)Math.Round(36.0 * scale));

        int ringR = Math.Max(1, (int)Math.Round(2.0 * scale));
        using var kerRing = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * ringR + 1, 2 * ringR + 1));
        using var glyphMask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));

        for (int i = 1; i < num; i++)
        {
            int x = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int y = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int bw = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int bh = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);

            if (area < minArea || area > maxArea || bw > maxGw || bh > maxGh)
                continue;

            int pad = ringR + 2;
            int x1 = Math.Max(0, x - pad);
            int y1 = Math.Max(0, y - pad);
            int x2 = Math.Min(w, x + bw + pad);
            int y2 = Math.Min(h, y + bh + pad);
            var subRect = new Rect(x1, y1, x2 - x1, y2 - y1);

            using var subLabels = new Mat(labels, subRect);
            using var subComp = new Mat();
            Cv2.Compare(subLabels, new Scalar(i), subComp, CmpType.EQ);

            using var dilated = new Mat();
            Cv2.Dilate(subComp, dilated, kerRing);
            using var ring = new Mat();
            Cv2.Subtract(dilated, subComp, ring);

            int ringCnt = Cv2.CountNonZero(ring);
            if (ringCnt <= 0)
                continue;

            using var subLum = new Mat(lum, subRect);
            double fillLum = Cv2.Mean(subLum, subComp).Val0;

            double darkRatio = ComputeRingDarkRatio(subLum, ring, fillLum, 172.0, 42.0);
            if (darkRatio >= thresholds.Number("map.nameStrokeMin", .42))
            {
                using var dstSub = new Mat(glyphMask, subRect);
                Cv2.BitwiseOr(dstSub, subComp, dstSub);
            }
        }

        // Tight horizontal merge so characters join while an off-screen left/right white arrow stays separate
        int mw = Math.Max(3, (int)Math.Round(5.5 * scale));
        int mh = Math.Max(1, (int)Math.Round(3.5 * scale));
        using var kerMerge = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(mw, mh));
        using var merged = new Mat();
        Cv2.MorphologyEx(glyphMask, merged, MorphTypes.Close, kerMerge);

        using var labels2 = new Mat();
        using var stats2 = new Mat();
        using var cent2 = new Mat();
        int num2 = Cv2.ConnectedComponentsWithStats(merged, labels2, stats2, cent2, PixelConnectivity.Connectivity8);

        int minPw = Math.Max(8, (int)Math.Round(16.0 * scale));
        int maxPw = (int)Math.Round(320.0 * scale);
        int minPh = Math.Max(6, (int)Math.Round(10.0 * scale));
        int maxPh = (int)Math.Round(38.0 * scale);
        int minRawPx = Math.Max(12, (int)Math.Round(36.0 * scale * scale));

        var plates = new List<Rect>();
        for (int i = 1; i < num2; i++)
        {
            int x = stats2.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int y = stats2.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int bw = stats2.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int bh = stats2.At<int>(i, (int)ConnectedComponentsTypes.Height);

            if (bw < minPw || bw > maxPw || bh < minPh || bh > maxPh)
                continue;

            var rect = new Rect(x, y, bw, bh);
            using var subG = new Mat(glyphMask, rect);
            int rawPx = Cv2.CountNonZero(subG);
            if (rawPx < minRawPx)
                continue;

            double fillDensity = rawPx / (double)(bw * bh);
            if (fillDensity < 0.14 || fillDensity > 0.76)
                continue;

            // Reject smooth solid snow and terrain tiles.
            double hTrans = ComputeHorizontalTransitionsPerRow(subG);
            if (hTrans < 2.2)
                continue;

            plates.Add(rect);
        }

        plates.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        return plates;
    }

    private static unsafe double ComputeRingDarkRatio(Mat subLum, Mat ringMask, double fillLum, double strokeLumMax, double minContrast)
    {
        Mat? lumOwned = subLum.IsContinuous() ? null : subLum.Clone();
        Mat? ringOwned = ringMask.IsContinuous() ? null : ringMask.Clone();
        try
        {
            Mat lumCont = lumOwned ?? subLum;
            Mat ringCont = ringOwned ?? ringMask;
            int total = lumCont.Rows * lumCont.Cols;
            byte* pLum = lumCont.DataPointer;
            byte* pRing = ringCont.DataPointer;

            int ringCount = 0;
            int darkCount = 0;
            double maxAllowed = Math.Min(strokeLumMax, fillLum - minContrast);
            for (int i = 0; i < total; i++)
            {
                if (pRing[i] != 0)
                {
                    ringCount++;
                    if (pLum[i] < maxAllowed)
                        darkCount++;
                }
            }
            return ringCount > 0 ? darkCount / (double)ringCount : 0.0;
        }
        finally
        {
            lumOwned?.Dispose();
            ringOwned?.Dispose();
        }
    }

    private static unsafe double ComputeHorizontalTransitionsPerRow(Mat binaryMask)
    {
        if (binaryMask.Rows <= 0 || binaryMask.Cols <= 1) return 0.0;
        Mat? owned = binaryMask.IsContinuous() ? null : binaryMask.Clone();
        try
        {
            Mat cont = owned ?? binaryMask;
            int rows = cont.Rows;
            int cols = cont.Cols;
            byte* ptr = cont.DataPointer;

            int transitions = 0;
            for (int r = 0; r < rows; r++)
            {
                byte* row = ptr + r * cols;
                bool prev = row[0] != 0;
                for (int c = 1; c < cols; c++)
                {
                    bool cur = row[c] != 0;
                    if (cur != prev)
                    {
                        transitions++;
                        prev = cur;
                    }
                }
            }
            return transitions / (double)rows;
        }
        finally
        {
            owned?.Dispose();
        }
    }
}
