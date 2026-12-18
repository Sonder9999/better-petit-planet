using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.MapScanner.Navigation;

/// <summary>Evidence gates for explicitly approximate exploration, never exact-cell proof.</summary>
public static class FeasibilityEvidence
{
    public static IReadOnlyList<MapViewportMatch> ReacquirePondViewport(Mat reference, Mat current,
        IReadOnlyList<Point2d> anchors, IReadOnlyList<Rect> referenceExclusions, IReadOnlyList<Rect> currentExclusions)
    {
        try
        {
            return MapViewportRegistration.Reacquire(reference, current, anchors,
                referenceExclusions: referenceExclusions, currentExclusions: currentExclusions);
        }
        catch (InvalidDataException) when (anchors.Count >= 4)
        {
            // Near the top of a panned map the apparent translation varies more than
            // the affine fit allows. Retry on central terrain, still requiring a unique fit.
            var central = anchors.Where(p => p.Y >= reference.Height * .25 && p.Y <= reference.Height * .75).ToArray();
            if (central.Length < 4 || central.Length == anchors.Count) throw;
            return MapViewportRegistration.Reacquire(reference, current, central,
                referenceExclusions: referenceExclusions, currentExclusions: currentExclusions);
        }
    }

    // Pond exploration only. Match the entire previously arrow-confirmed label, never a
    // generic blue patch. The caller must independently register and compare two frames.
    public static MapPlayerDetection? MatchPondLabel(Mat frame, Mat label)
    {
        if (label.Empty() || label.Width > frame.Width || label.Height > frame.Height) return null;
        using var mask = new Mat();
        Cv2.InRange(frame, new Scalar(170, 90, 20), new Scalar(255, 225, 175), mask);
        using var template = new Mat();
        Cv2.InRange(label, new Scalar(170, 90, 20), new Scalar(255, 225, 175), template);
        if (Cv2.CountNonZero(template) < 100) return null;
        // Match antialiased strokes across subpixel shifts of the panned viewport.
        Cv2.GaussianBlur(mask, mask, new Size(5, 5), 1.2);
        Cv2.GaussianBlur(template, template, new Size(5, 5), 1.2);
        using var scores = new Mat();
        Cv2.MatchTemplate(mask, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point peak);
        if (score < .88) return null;
        Cv2.Rectangle(scores, new Rect(peak.X - 5, peak.Y - 5, 11, 11), Scalar.Black, -1);
        Cv2.MinMaxLoc(scores, out _, out double other);
        if (other >= .75) return null;
        var box = new Rect(peak, label.Size());
        using var roi = new Mat(frame, box);
        using var matched = new Mat();
        Cv2.InRange(roi, new Scalar(170, 90, 20), new Scalar(255, 225, 175), matched);
        return new MapPlayerDetection
        {
            State = MapPlayerLocateState.InView, NameplateBBox = box, BlueNameplatePixels = Cv2.CountNonZero(matched),
            PlayerPos = new(peak.X + box.Width * .5, peak.Y + box.Height * .5 + 47 * frame.Height / 1080d),
            Confidence = score, Source = "pond_label_template"
        };
    }

    // The reconnect spinner precedes the modal and can leave the entire world HUD visible.
    // Require a thin red arc, not a solid red region on the avatar or terrain.
    public static bool HasLoadingSpinner(Mat frame)
    {
        if (frame.Empty() || frame.Width < 320 || frame.Height < 180) return false;
        double scale = frame.Height / 1080d;
        int cx = frame.Width / 2, cy = (int)Math.Round(514 * scale);
        int radius = (int)Math.Ceiling(48 * scale);
        if (cx < radius || cx + radius >= frame.Width || cy < radius || cy + radius >= frame.Height) return false;
        using var crop = new Mat(frame, new Rect(cx - radius, cy - radius, 2 * radius + 1, 2 * radius + 1));
        using var hsv = new Mat();
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
        int arc = 0;
        for (int i = 0; i < 96; i++)
        {
            var (sin, cos) = Math.SinCos(i * Math.Tau / 96);
            bool Red(int r)
            {
                var pixel = hsv.At<Vec3b>(radius + (int)Math.Round(r * scale * sin),
                    radius + (int)Math.Round(r * scale * cos));
                return (pixel.Item0 < 12 || pixel.Item0 > 168) && pixel.Item1 >= 75 && pixel.Item2 > 145;
            }
            if (Red(38) && !Red(30) && !Red(46)) arc++;
        }
        return arc >= 36;
    }

    // A disconnected client still shows the world HUD behind the centered reconnect dialog.
    public static bool HasBlockingDialog(Mat frame)
    {
        if (frame.Empty()) return true;
        double Fraction(double x, double y, double w, double h, Scalar lo, Scalar hi)
        {
            using var roi = new Mat(frame, new Rect((int)(frame.Width * x), (int)(frame.Height * y),
                (int)(frame.Width * w), (int)(frame.Height * h)));
            using var mask = new Mat();
            Cv2.InRange(roi, lo, hi, mask);
            return (double)Cv2.CountNonZero(mask) / mask.Total();
        }
        return Fraction(.31, .32, .38, .24, new(185, 215, 215), new(235, 255, 255)) > .85 &&
               Fraction(.34, .60, .32, .06, new(20, 20, 20), new(85, 85, 85)) > .60;
    }

    public static bool HasGroundStep(NavigationTopology topology, GridCell from, GridCell to,
        IReadOnlySet<GridCell>? blocked = null)
    {
        bool Free(GridCell c) => topology.IsWalkable(c) && !(blocked?.Contains(c) ?? false);
        bool Edge(GridCell a, GridCell b) => topology.GetEdges(a).Any(e => e.To == b && e.Kind == NavigationEdgeKind.Ground);
        if (!Free(to)) return false;
        if (from == to) return true;
        if (Math.Abs(to.Col - from.Col) > 1 || Math.Abs(to.Row - from.Row) > 1) return false;
        if (from.Col == to.Col || from.Row == to.Row) return Edge(from, to);
        // A diagonal measured pulse crosses both cardinal corridors; no corner cutting.
        var horizontal = new GridCell(to.Col, from.Row);
        var vertical = new GridCell(from.Col, to.Row);
        return Free(horizontal) && Free(vertical) && Edge(from, horizontal) && Edge(horizontal, to) &&
            Edge(from, vertical) && Edge(vertical, to);
    }

    public static bool AgreesWithBasis(double observedCol, double observedRow,
        double expectedCol, double expectedRow)
    {
        double observed = double.Hypot(observedCol, observedRow), expected = double.Hypot(expectedCol, expectedRow);
        return double.IsFinite(observed + expected) && expected > 0 &&
            (observed < .35 || (observedCol * expectedCol + observedRow * expectedRow) / (observed * expected) >= .25);
    }

    public static bool IsPhysicalStall(double displacementCells,
        IReadOnlyList<NavigationMotionSample> motion, int holdMilliseconds)
    {
        if (!double.IsFinite(displacementCells) || displacementCells is < 0 or > .45 ||
            holdMilliseconds is < 1000 or > 1200 || motion.Count == 0) return false;
        // Fail closed on absent/invalid background evidence. Local animation is not camera motion.
        if (motion.Any(m => m.BackgroundTiles < 8 || m.BackgroundTranslationPixels is not { } translation ||
                !double.IsFinite(translation) || translation < 0)) return false;
        var background = motion.Select(m => m with
        {
            MeanAbsoluteDifference = 0,
            MeanOpticalFlowPixels = m.BackgroundTranslationPixels!.Value,
        }).ToArray();
        return LiveCacheNavExecutor.HasSustainedStall(background, new(), TimeSpan.FromMilliseconds(holdMilliseconds));
    }

    /// <summary>Robust tile translation at 320x180 scale, excluding HUD and center 35% x 45% avatar ROI.</summary>
    public static (double TranslationPixels, int Tiles) MeasureBackgroundTranslation(Mat before, Mat after)
    {
        if (before.Empty() || after.Empty() || before.Size() != after.Size())
            throw new ArgumentException("Background motion requires matching nonempty world frames.");
        using var a = Gray(before); using var b = Gray(after); using var flow = new Mat();
        Cv2.CalcOpticalFlowFarneback(a, b, flow, .5, 3, 15, 3, 5, 1.2, OpticalFlowFlags.None);
        var excluded = new Rect(104, 50, 112, 81);
        var translations = new List<double>();
        for (int y = 24; y < 144; y += 30)
            for (int x = 32; x < 288; x += 32)
            {
                var tile = new Rect(x, y, 32, 30);
                var intersection = tile & excluded;
                if (intersection.Width > 0 && intersection.Height > 0) continue;
                using var texture = new Mat(a, tile);
                Cv2.MeanStdDev(texture, out _, out Scalar deviation);
                if (deviation.Val0 < 8) continue;
                var dx = new List<double>(); var dy = new List<double>();
                for (int py = y + 2; py < y + 28; py += 2)
                    for (int px = x + 2; px < x + 30; px += 2)
                    {
                        var vector = flow.At<Vec2f>(py, px);
                        dx.Add(vector.Item0); dy.Add(vector.Item1);
                    }
                dx.Sort(); dy.Sort();
                translations.Add(double.Hypot(dx[dx.Count / 2], dy[dy.Count / 2]));
            }
        translations.Sort();
        // Upper quartile requires most textured border tiles to agree that the camera is stationary.
        return (translations.Count < 8 ? double.NaN : translations[(int)((translations.Count - 1) * .75)], translations.Count);

        static Mat Gray(Mat input)
        {
            using var small = new Mat();
            Cv2.Resize(input, small, new Size(320, 180), 0, 0, InterpolationFlags.Area);
            var result = new Mat();
            if (small.Channels() == 1) small.CopyTo(result);
            else Cv2.CvtColor(small, result, ColorConversionCodes.BGR2GRAY);
            return result;
        }
    }

    /// <summary>Image-space proxy only; cannot establish facing, reach, or an unobscured trunk.</summary>
    public static bool IsTreeFront(double confidence, double horizontalOffset,
        double bottomY, double height) =>
        double.IsFinite(confidence + horizontalOffset + bottomY + height) &&
        confidence is >= .75 and <= 1 && Math.Abs(horizontalOffset) <= .13 &&
        bottomY is >= .50 and <= .82 && height is >= .28 and <= 1;
}
