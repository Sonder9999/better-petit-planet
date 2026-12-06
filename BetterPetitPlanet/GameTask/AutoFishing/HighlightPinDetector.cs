using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

/// <summary>
/// World yellow teardrop highlight pin detector and silhouette classifier (FishHook / Bug / BeachCreature).
/// </summary>
public sealed class HighlightPinDetector
{
    public static readonly FishingNormalizedRect WorldPinRoi = new(0.08, 0.10, 0.91, 0.92);
    private const int NormPinW = 64;
    private const int NormPinH = 72;
    private static readonly FishingPixelRect SilhouetteRect = new(8, 11, 48, 46);

    private readonly (HighlightPinType PinType, Mat Template)[] _templates;

    public HighlightPinDetector(FishingTemplateBank templates)
    {
        var list = new List<(HighlightPinType, Mat)>();
        if (templates.HighlightPins.TryGetValue("Bug", out var bug))
            list.Add((HighlightPinType.Bug, bug));
        if (templates.HighlightPins.TryGetValue("BeachCreature", out var beach))
            list.Add((HighlightPinType.BeachCreature, beach));
        if (templates.HighlightPins.TryGetValue("FishHook", out var hook))
            list.Add((HighlightPinType.FishHook, hook));
        _templates = list.ToArray();
    }

    public HighlightPinResult Detect(Mat bgr, Mat? sharedHsv = null)
    {
        if (bgr is null || bgr.Empty())
            return new HighlightPinResult();

        int hImg = bgr.Height;
        int wImg = bgr.Width;
        double areaScale = FishingNormalizedRect.AreaScaleFrom1080p(wImg, hImg);

        using Mat searchBgr = WorldPinRoi.CropView(bgr, out var worldRect);
        Mat? ownedHsv = null;
        Mat hsv;
        if (sharedHsv is not null)
        {
            hsv = worldRect.CropView(sharedHsv);
        }
        else
        {
            ownedHsv = new Mat();
            Cv2.CvtColor(searchBgr, ownedHsv, ColorConversionCodes.BGR2HSV);
            hsv = ownedHsv;
        }

        try
        {
            // Fast 64x32 thumbnail gate
            using Mat thumb = new();
            Cv2.Resize(hsv, thumb, new Size(64, 32), 0, 0, InterpolationFlags.Nearest);
            using Mat thumbYellow = new();
            Cv2.InRange(thumb, new Scalar(18, 145, 200), new Scalar(32, 255, 255), thumbYellow);
            if (Cv2.CountNonZero(thumbYellow) < 1)
                return new HighlightPinResult();

            using Mat yellow = new();
            Cv2.InRange(hsv, new Scalar(18, 145, 200), new Scalar(32, 255, 255), yellow);
            Cv2.FindContours(yellow, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

            var best = new HighlightPinResult();
            double interiorPixels = SilhouetteRect.Width * SilhouetteRect.Height;

            foreach (var contour in contours)
            {
                Rect bbox = Cv2.BoundingRect(contour);
                double contourArea = Cv2.ContourArea(contour);
                if (!IsTeardrop(contour, bbox.X, bbox.Y, bbox.Width, bbox.Height, contourArea, areaScale))
                    continue;

                using Mat patch = new(searchBgr, bbox);
                using Mat normalized = new();
                Cv2.Resize(patch, normalized, new Size(NormPinW, NormPinH), 0, 0, InterpolationFlags.Linear);
                using Mat normHsv = new();
                Cv2.CvtColor(normalized, normHsv, ColorConversionCodes.BGR2HSV);
                using Mat interior = SilhouetteRect.CropView(normHsv);

                using Mat silhouette = new();
                using Mat brightCenter = new();
                Cv2.InRange(interior, new Scalar(8, 45, 15), new Scalar(40, 230, 155), silhouette);
                Cv2.InRange(interior, new Scalar(16, 70, 170), new Scalar(41, 255, 255), brightCenter);

                double darkRatio = Cv2.CountNonZero(silhouette) / interiorPixels;
                double brightRatio = Cv2.CountNonZero(brightCenter) / interiorPixels;
                if (darkRatio < 0.09 || darkRatio > 0.55 || brightRatio < 0.35)
                    continue;

                var (pinType, conf) = Classify(silhouette);
                bool take =
                    best.PinType == HighlightPinType.None ||
                    (best.PinType == pinType && conf > best.Confidence) ||
                    (pinType != HighlightPinType.Unknown &&
                     (best.PinType == HighlightPinType.Unknown || conf > best.Confidence));

                if (take)
                {
                    best = new HighlightPinResult(
                        pinType,
                        conf,
                        new FishingPixelRect(worldRect.X + bbox.X, worldRect.Y + bbox.Y, bbox.Width, bbox.Height),
                        (int)Math.Round(contourArea / areaScale));
                }
            }

            return best;
        }
        finally
        {
            if (ownedHsv is not null) ownedHsv.Dispose();
            else hsv.Dispose();
        }
    }

    private static bool IsTeardrop(Point[] contour, int bx, int by, int bw, int bh, double contourArea, double areaScale)
    {
        double lenScale = Math.Sqrt(areaScale);
        double w1080 = bw / lenScale;
        double h1080 = bh / lenScale;
        if (w1080 < 45.0 || w1080 > 105.0 || h1080 < 50.0 || h1080 > 115.0)
            return false;

        double aspect = w1080 / h1080;
        if (aspect < 0.72 || aspect > 1.08)
            return false;

        double fill = contourArea / (bw * (double)bh);
        if (fill < 0.59 || fill > 0.83)
            return false;

        using Mat shape = new(bh, bw, MatType.CV_8UC1, Scalar.All(0));
        Cv2.DrawContours(shape, new[] { contour }, 0, Scalar.All(255), -1, LineTypes.Link8, null, int.MaxValue, new Point(-bx, -by));

        double RowFill(double frac)
        {
            int r = Math.Clamp((int)Math.Round(frac * (bh - 1)), 0, bh - 1);
            using Mat row = shape.Row(r);
            return Cv2.CountNonZero(row) / (double)bw;
        }

        return RowFill(0.20) >= 0.69 &&
               RowFill(0.50) >= 0.82 &&
               RowFill(0.66) >= 0.73 &&
               RowFill(0.90) <= 0.51;
    }

    private (HighlightPinType PinType, double Confidence) Classify(Mat silhouette)
    {
        var bestType = HighlightPinType.Unknown;
        double bestScore = 0.0;
        double secondScore = 0.0;

        using Mat res = new();
        foreach (var (candidate, tpl) in _templates)
        {
            if (silhouette.Width < tpl.Width || silhouette.Height < tpl.Height)
                continue;
            Cv2.MatchTemplate(silhouette, tpl, res, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(res, out _, out double maxVal);
            if (maxVal > bestScore)
            {
                secondScore = bestScore;
                bestScore = maxVal;
                bestType = candidate;
            }
            else if (maxVal > secondScore)
            {
                secondScore = maxVal;
            }
        }

        if (bestScore >= 0.72 && (bestScore - secondScore) >= 0.10)
            return (bestType, bestScore);
        return (HighlightPinType.Unknown, bestScore);
    }
}
