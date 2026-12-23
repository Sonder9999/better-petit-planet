using System;
using System.Collections.Immutable;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;

public sealed partial class MinimapRenderer
{
    private static void DrawTourPath(Mat canvas, ImmutableArray<GridPoint> path, Func<double, double, Point> pixel)
    {
        // Carry the dash phase across short edges in a densely sampled rehearsal trajectory.
        double phase = 0;
        for (int i = 1; i < path.Length; i++)
        {
            var a = pixel(path[i - 1].Col, path[i - 1].Row);
            var b = pixel(path[i].Col, path[i].Row);
            double length = NavMath.Distance(b.X - a.X, b.Y - a.Y);
            if (length < 1) continue;
            Point At(double t) => new((int)Math.Round(a.X + (b.X - a.X) * t / length),
                (int)Math.Round(a.Y + (b.Y - a.Y) * t / length));
            for (double t = -phase; t < length; t += 12)
            {
                if (t + 7 <= 0) continue;
                Cv2.Line(canvas, At(Math.Max(0, t)), At(Math.Min(t + 7, length)), PlannedColor, 2, LineTypes.AntiAlias);
            }
            phase = (phase + length) % 12;
        }
    }

    private static void DrawTourNodes(Mat canvas, MinimapSnapshot snapshot, Func<double, double, Point> pixel)
    {
        var leg = snapshot.CurrentLeg();
        for (int i = 1; i < leg.Length; i++)
            Cv2.Line(canvas, pixel(leg[i - 1].Col, leg[i - 1].Row), pixel(leg[i].Col, leg[i].Row),
                StepColor, 3, LineTypes.AntiAlias);

        for (int i = 0; i < snapshot.TourNodes.Length; i++)
        {
            var node = snapshot.TourNodes[i];
            var origin = pixel(node.Point.Col, node.Point.Row);
            var color = snapshot.StateAt(i) switch
            {
                TourNodeState.Current => StepColor,
                TourNodeState.Visited => PredictedColor,
                TourNodeState.Skipped => SoftObstacleColor,
                TourNodeState.Blacklisted => new Scalar(218, 86, 205),
                TourNodeState.Unreachable => HardObstacleColor,
                _ => PlannedColor
            };
            if (node.SweepEnd is { } end)
                Cv2.Line(canvas, origin, pixel(end.Col, end.Row), color, 6, LineTypes.AntiAlias);
            if (origin.X < -20 || origin.Y < -20 || origin.X > canvas.Width + 20 || origin.Y > canvas.Height + 20) continue;
            var (dx, dy) = NavMath.Unit(node.ViewYawDeg);
            var tip = new Point(origin.X + (int)Math.Round(dx * 16), origin.Y + (int)Math.Round(dy * 16));
            Cv2.ArrowedLine(canvas, origin, tip, color, 2, LineTypes.AntiAlias, 0, .32);
            Cv2.Circle(canvas, origin, 5, BgDark, -1, LineTypes.AntiAlias);
            Cv2.Circle(canvas, origin, 4, color, -1, LineTypes.AntiAlias);
            var label = new Point(tip.X - 3, tip.Y + (dy > 0 ? 12 : -3));
            Cv2.PutText(canvas, node.Id.ToString(), label, HersheyFonts.HersheySimplex, .36, BgDark, 3, LineTypes.AntiAlias);
            Cv2.PutText(canvas, node.Id.ToString(), label, HersheyFonts.HersheySimplex, .36, color, 1, LineTypes.AntiAlias);
        }
    }
}
