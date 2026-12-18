using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation;

/// <summary>Short straight motion between two registered M-map nameplate anchors.
/// Terrain moves opposite the avatar in player-centred coordinates, even after a viewport pan.
/// No colour, costume, arrow pixels or commanded bearing enter the measurement.</summary>
internal static class MapAvatarMotion
{
    internal static double? Measure(Mat before, Mat after, Point2d from, Point2d to,
        CacheGridFix first, CacheGridFix last)
    {
        double sx = last.PxPerCellX, sy = last.PxPerCellY;
        double dc = last.Col - first.Col, dr = last.Row - first.Row;
        double distance = double.Hypot(dc, dr);
        if (before.Empty() || before.Size() != after.Size() ||
            !(distance is >= 0.75 and <= 8) || first.Layer != last.Layer ||
            !(Math.Min(first.Correlation, last.Correlation) >= .30) ||
            !(sx is >= 6 and <= 48 && sy is >= 6 and <= 48) ||
            !(Math.Abs(first.PxPerCellX / sx - 1) <= .04 && Math.Abs(first.PxPerCellY / sy - 1) <= .04))
            return null;

        // Match a ring of separated patches outside the animated sprite and label.
        // Registration bounds the search, but each patch measures its own translation.
        int half = (int)Math.Round(2.5 * sx);
        int search = (int)Math.Ceiling(1.5 * sx);
        var bounds = new Rect(0, 0, before.Width, before.Height);
        var votes = new List<Point2d>();
        using var scores = new Mat();
        for (int i = 0; i < 12; i++)
        {
            double a = i * Math.PI / 6;
            int x = (int)Math.Round(from.X + 10 * sx * Math.Cos(a)) - half;
            int y = (int)Math.Round(from.Y + 10 * sy * Math.Sin(a)) - half;
            var tile = new Rect(x, y, half * 2, half * 2);
            int left = x + (int)Math.Round(to.X - from.X - dc * sx) - search;
            int top = y + (int)Math.Round(to.Y - from.Y - dr * sy) - search;
            var window = new Rect(left, top, tile.Width + 2 * search, tile.Height + 2 * search);
            if (tile.Intersect(bounds) != tile || window.Intersect(bounds) != window) continue;
            using var pattern = new Mat(before, tile);
            Cv2.MeanStdDev(pattern, out _, out Scalar deviation);
            if (deviation.Val0 < 6) continue;
            using var region = new Mat(after, window);
            Cv2.MatchTemplate(region, pattern, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double peak, out _, out Point match);
            if (peak < .82 || match.X <= 0 || match.Y <= 0 ||
                match.X >= scores.Width - 1 || match.Y >= scores.Height - 1) continue;
            votes.Add(new((to.X - from.X - (left + match.X - x)) / sx,
                          (to.Y - from.Y - (top + match.Y - y)) / sy));
        }
        if (votes.Count < 3) return null;
        double col = votes.Select(p => p.X).Order().ElementAt(votes.Count / 2);
        double row = votes.Select(p => p.Y).Order().ElementAt(votes.Count / 2);
        int support = votes.Count(p => double.Hypot(p.X - col, p.Y - row) < .4);
        if (support < 3 || support * 2 <= votes.Count ||
            double.Hypot(col, row) < 1 || double.Hypot(col - dc, row - dr) > 1.2)
            return null;
        return NavigationMath.DeltaCellToWorldYawDeg(col, row);
    }
}
