using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Windows;
using System.Windows.Media;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Patrol.Fishing.Telemetry;

namespace BetterPetitPlanet.View.Controls;

public sealed partial class NavLiveRadarControl
{
    private static readonly Pen TourPathPen = Freeze(new Pen(Brushes.SkyBlue, 1.6) { DashStyle = DashStyles.Dash });
    private static readonly Pen ActiveLegPen = Freeze(new Pen(Brushes.Gold, 3));
    private static readonly Pen[] TourPens =
    [
        Freeze(new Pen(Brushes.SkyBlue, 1.6)), Freeze(new Pen(Brushes.Gold, 1.6)),
        Freeze(new Pen(Brushes.SpringGreen, 1.6)), Freeze(new Pen(Brushes.DarkOrange, 1.6)),
        Freeze(new Pen(Brushes.Orchid, 1.6)), Freeze(new Pen(Brushes.Tomato, 1.6))
    ];
    private readonly Dictionary<int, FormattedText> _tourLabels = [];

    private static void DrawTourPath(DrawingContext dc, ImmutableArray<GridPoint> path,
        Func<double, double, Point> pixel, Pen pen)
    {
        if (path.Length < 2) return;
        var geometry = new StreamGeometry();
        using (var line = geometry.Open())
        {
            line.BeginFigure(pixel(path[0].Col, path[0].Row), false, false);
            for (int i = 1; i < path.Length; i++) line.LineTo(pixel(path[i].Col, path[i].Row), true, false);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private void DrawTourNodes(DrawingContext dc, MinimapSnapshot snap, Func<double, double, Point> pixel)
    {
        DrawTourPath(dc, snap.CurrentLeg(), pixel, ActiveLegPen);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (int i = 0; i < snap.TourNodes.Length; i++)
        {
            var node = snap.TourNodes[i];
            var p = pixel(node.Point.Col, node.Point.Row);
            var pen = TourPens[(int)snap.StateAt(i)];
            if (node.SweepEnd is { } end) dc.DrawLine(new Pen(pen.Brush, 5), p, pixel(end.Col, end.Row));
            if (p.X < -20 || p.Y < -20 || p.X > ActualWidth + 20 || p.Y > ActualHeight + 20) continue;
            var (dx, dy) = NavMath.Unit(node.ViewYawDeg);
            var direction = new Vector(dx, dy);
            var tip = p + direction * 13;
            var side = new Vector(-dy, dx) * 3;
            dc.DrawLine(pen, p, tip);
            dc.DrawLine(pen, tip, tip - direction * 4 + side);
            dc.DrawLine(pen, tip, tip - direction * 4 - side);
            dc.DrawEllipse(pen.Brush, null, p, 3.5, 3.5);
            if (!_tourLabels.TryGetValue(node.Id, out var text) || text.PixelsPerDip != dpi)
                _tourLabels[node.Id] = text = MakeText(node.Id.ToString(), 9, TextPrimaryBrush, dpi, FontWeights.Bold, 32);
            var label = new Point(tip.X - text.Width / 2, tip.Y + (dy > 0 ? 1 : -text.Height));
            dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(label, new Size(text.Width, text.Height)), 2, 2);
            dc.DrawText(text, label);
        }
    }
}
