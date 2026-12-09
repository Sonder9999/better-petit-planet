using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>
/// Pure-vision M-map player 3-DOF pose locator:
/// detects the bright-orange player triangle (with minEnclosingTriangle yaw extraction),
/// small orange dot fallback, and four-edge offscreen tracking arrows without hardcoded player names.
/// </summary>
public static class PlayerMapLocator
{
    public static IReadOnlyList<PlayerArrowDetection> DetectPlayerPoses(
        Mat mapBgr,
        bool applyUiMask = true)
    {
        if (mapBgr is null || mapBgr.Empty() || mapBgr.Width < 32 || mapBgr.Height < 32)
            return Array.Empty<PlayerArrowDetection>();

        int w = mapBgr.Width;
        int h = mapBgr.Height;
        double scale = h / 720.0;
        double areaScale = scale * scale;

        using var hsv = new Mat();
        Cv2.CvtColor(mapBgr, hsv, ColorConversionCodes.BGR2HSV);

        // Bright orange player arrow/dot in OpenCV HSV (H: 0..179)
        using var orangeMask = new Mat();
        Cv2.InRange(hsv, new Scalar(7, 130, 150), new Scalar(27, 255, 255), orangeMask);

        if (applyUiMask)
        {
            ApplyUiExclusionMask(orangeMask, w, h);
        }

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.MorphologyEx(orangeMask, orangeMask, MorphTypes.Open, kernel);
        Cv2.MorphologyEx(orangeMask, orangeMask, MorphTypes.Close, kernel);

        Cv2.FindContours(orangeMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var detections = new List<PlayerArrowDetection>();

        double minDotArea = Math.Max(8.0, 12.0 * areaScale);
        double minTriangleArea = Math.Max(30.0, 55.0 * areaScale);
        double maxArrowArea = Math.Max(800.0, 1800.0 * areaScale);

        foreach (var cnt in contours)
        {
            double area = Cv2.ContourArea(cnt);
            if (area < minDotArea || area > maxArrowArea)
                continue;

            var moments = Cv2.Moments(cnt);
            if (Math.Abs(moments.M00) < 1e-6)
                continue;

            double cx = moments.M10 / moments.M00;
            double cy = moments.M01 / moments.M00;

            var offscreen = ClassifyOffscreenEdge(cx, cy, w, h);
            if (offscreen != OffscreenDirection.None && area >= minDotArea)
            {
                double offYaw = offscreen switch
                {
                    OffscreenDirection.North => 0.0,
                    OffscreenDirection.East => 90.0,
                    OffscreenDirection.South => 180.0,
                    OffscreenDirection.West => 270.0,
                    _ => 0.0
                };
                detections.Add(new PlayerArrowDetection(
                    cx, cy, offYaw, false, Math.Clamp(area / (minTriangleArea * 2.0), 0.35, 0.85),
                    PlayerDetectionKind.OffscreenArrow, offscreen));
                continue;
            }

            if (area >= minTriangleArea && TryExtractTriangleYaw(cnt, cx, cy, out double yawDeg, out double sharpness))
            {
                double conf = Math.Clamp(0.65 + 0.35 * sharpness, 0.65, 0.99);
                detections.Add(new PlayerArrowDetection(
                    cx, cy, yawDeg, true, conf, PlayerDetectionKind.OrangeTriangle, OffscreenDirection.None));
            }
            else
            {
                double conf = Math.Clamp(0.45 + 0.25 * (area / Math.Max(minTriangleArea, 1.0)), 0.45, 0.72);
                detections.Add(new PlayerArrowDetection(
                    cx, cy, 0.0, false, conf, PlayerDetectionKind.SmallOrangeDot, OffscreenDirection.None));
            }
        }

        return detections
            .OrderByDescending(d => d.Kind == PlayerDetectionKind.OrangeTriangle ? 2 : d.Kind == PlayerDetectionKind.SmallOrangeDot ? 1 : 0)
            .ThenByDescending(d => d.Confidence)
            .ToList();
    }

    public static PlayerArrowDetection? DetectBestPlayerPose(
        Mat mapBgr,
        Point2D? hintPx = null,
        bool applyUiMask = true)
    {
        var all = DetectPlayerPoses(mapBgr, applyUiMask);
        if (all.Count == 0)
            return null;

        if (!hintPx.HasValue)
            return all[0];

        var hint = hintPx.Value;
        // Prefer in-bounds detections closest to the prior hint (friend-island multi-player disambiguation).
        var inBounds = all.Where(d => d.Kind != PlayerDetectionKind.OffscreenArrow).ToList();
        if (inBounds.Count > 0)
        {
            return inBounds
                .OrderBy(d => double.Hypot(d.CenterX - hint.X, d.CenterY - hint.Y) - (d.YawKnown ? 40.0 : 0.0))
                .First();
        }

        return all[0];
    }

    public static (double SwipeDx, double SwipeDy) ComputeOffscreenFollowSwipe(
        OffscreenDirection direction,
        double horizontalSwipePx = 340.0,
        double verticalSwipePx = 180.0) => direction switch
    {
        // Dragging the map opposite to the arrow brings the offscreen player into view.
        OffscreenDirection.North => (0.0, verticalSwipePx),
        OffscreenDirection.South => (0.0, -verticalSwipePx),
        OffscreenDirection.East => (-horizontalSwipePx, 0.0),
        OffscreenDirection.West => (horizontalSwipePx, 0.0),
        _ => (0.0, 0.0)
    };

    private static bool TryExtractTriangleYaw(
        Point[] contour,
        double cx,
        double cy,
        out double yawDeg,
        out double sharpness)
    {
        yawDeg = 0.0;
        sharpness = 0.0;

        using var ptsMat = Mat.FromArray(contour);
        using var ptsFloat = new Mat();
        ptsMat.ConvertTo(ptsFloat, MatType.CV_32FC2);
        using var triMat = new Mat();

        double triArea = Cv2.MinEnclosingTriangle(ptsFloat, triMat);
        if (triMat.Empty() || triMat.Total() < 3 || triArea < 1e-3)
            return false;

        using var triFlat = triMat.Reshape(2, 3);
        Point2f[] triangle =
        [
            triFlat.At<Point2f>(0),
            triFlat.At<Point2f>(1),
            triFlat.At<Point2f>(2)
        ];

        // Identify the sharpest apex (farthest from centroid, or vertex opposite the shortest edge).
        var d01 = Dist(triangle[0], triangle[1]);
        var d12 = Dist(triangle[1], triangle[2]);
        var d20 = Dist(triangle[2], triangle[0]);

        double[] oppEdge = [d12, d20, d01];
        double[] distCenter =
        [
            double.Hypot(triangle[0].X - cx, triangle[0].Y - cy),
            double.Hypot(triangle[1].X - cx, triangle[1].Y - cy),
            double.Hypot(triangle[2].X - cx, triangle[2].Y - cy)
        ];

        // Score each vertex: tip is farthest from centroid AND opposite the shortest base edge.
        int tipIdx = 0;
        double bestTipScore = double.NegativeInfinity;
        double meanDist = (distCenter[0] + distCenter[1] + distCenter[2]) / 3.0;
        for (int i = 0; i < 3; i++)
        {
            double score = distCenter[i] - 0.35 * oppEdge[i];
            if (score > bestTipScore)
            {
                bestTipScore = score;
                tipIdx = i;
            }
        }

        var tip = triangle[tipIdx];
        double dx = tip.X - cx;
        double dy = tip.Y - cy;
        double tipDist = double.Hypot(dx, dy);
        if (tipDist < 2.5 || meanDist < 1e-3)
            return false;

        // Require clear directional asymmetry so circular dots aren't misread as directional arrows.
        double ratio = tipDist / meanDist;
        if (ratio < 1.08)
            return false;

        // 0 deg = North (-Y), 90 deg = East (+X)
        yawDeg = MetricField.WrapDeg360(Math.Atan2(dx, -dy) * (180.0 / Math.PI));
        sharpness = Math.Clamp((ratio - 1.08) / 0.45, 0.0, 1.0);
        return true;
    }

    private static OffscreenDirection ClassifyOffscreenEdge(double cx, double cy, int w, int h)
    {
        double marginX = Math.Max(14.0, w * 0.045);
        double marginY = Math.Max(14.0, h * 0.065);
        if (cy <= marginY) return OffscreenDirection.North;
        if (cy >= h - marginY) return OffscreenDirection.South;
        if (cx <= marginX) return OffscreenDirection.West;
        if (cx >= w - marginX) return OffscreenDirection.East;
        return OffscreenDirection.None;
    }

    private static void ApplyUiExclusionMask(Mat mask, int w, int h)
    {
        // Mask out top-right region-load toggle & bottom-left tab bar where orange/yellow UI badges appear.
        Cv2.Rectangle(mask, new Rect((int)(w * 0.74), 0, w - (int)(w * 0.74), (int)(h * 0.11)), Scalar.Black, -1);
        Cv2.Rectangle(mask, new Rect(0, (int)(h * 0.86), (int)(w * 0.42), h - (int)(h * 0.86)), Scalar.Black, -1);
    }

    private static double Dist(Point2f a, Point2f b) => double.Hypot(a.X - b.X, a.Y - b.Y);
}
