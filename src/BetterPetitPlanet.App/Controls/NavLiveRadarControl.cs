using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.App.Controls;

/// <summary>
/// 60fps vector minimap and A* path-planning radar visualizer for live navigation.
/// Uses CompositionTarget.Rendering with zero idle cost, cubic-eased path reveals,
/// exponential camera follow smoothing, and localized tactical HUD telemetry.
/// </summary>
public sealed class NavLiveRadarControl : FrameworkElement
{
    private static readonly SolidColorBrush BgBrush = Freeze(new SolidColorBrush(Color.FromArgb(232, 24, 21, 19)));
    private static readonly SolidColorBrush GridBrush = Freeze(new SolidColorBrush(Color.FromArgb(30, 250, 247, 236)));
    private static readonly SolidColorBrush BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(145, 244, 200, 93)));
    private static readonly SolidColorBrush PlannedGlowBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 244, 200, 93)));
    private static readonly SolidColorBrush PlannedBrush = Freeze(new SolidColorBrush(Color.FromRgb(244, 200, 93)));
    private static readonly SolidColorBrush WaveBrush = Freeze(new SolidColorBrush(Color.FromArgb(115, 56, 189, 248)));
    private static readonly SolidColorBrush TrailGlowBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 56, 189, 248)));
    private static readonly SolidColorBrush TrailBrush = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));
    private static readonly SolidColorBrush FixBrush = Freeze(new SolidColorBrush(Color.FromRgb(251, 146, 60)));
    private static readonly SolidColorBrush DeviationBrush = Freeze(new SolidColorBrush(Color.FromArgb(190, 248, 113, 113)));
    private static readonly SolidColorBrush HardObsBrush = Freeze(new SolidColorBrush(Color.FromArgb(196, 239, 68, 68)));
    private static readonly SolidColorBrush SoftObsBrush = Freeze(new SolidColorBrush(Color.FromArgb(150, 245, 158, 11)));
    private static readonly SolidColorBrush StepBrush = Freeze(new SolidColorBrush(Color.FromArgb(165, 52, 211, 153)));
    private static readonly SolidColorBrush PlayerBrush = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush FovBrush = Freeze(new SolidColorBrush(Color.FromArgb(76, 56, 189, 248)));
    private static readonly SolidColorBrush HudBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(222, 28, 24, 22)));
    private static readonly SolidColorBrush TextPrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(186, 176, 166)));

    private readonly UILocalization? _text;
    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameSec;
    private double _planRevealT = 1.0;
    private int _lastPathHash;
    private double _camCol = double.NaN;
    private double _camRow = double.NaN;
    private bool _subscribed;

    private NavigationLiveSnapshot? _snapshot;
    private ImageSource? _baseMapImage;
    private bool _followPlayerZoom = true;

    public NavLiveRadarControl(UILocalization? text = null)
    {
        _text = text;
        ClipToBounds = true;
        IsVisibleChanged += (_, _) => SyncAnimation();
        Unloaded += (_, _) => StopAnimation();
    }

    public void UpdateState(NavigationLiveSnapshot? snapshot, ImageSource? baseMap, bool followPlayerZoom = true)
    {
        if (snapshot is null || _snapshot?.Map != snapshot.Map)
        {
            _lastPathHash = 0;
            _planRevealT = 1;
            _camCol = _camRow = double.NaN;
        }
        if (snapshot is not null)
        {
            int hash = ComputePathHash(snapshot);
            if (hash != 0 && hash != _lastPathHash)
            {
                _lastPathHash = hash;
                _planRevealT = 0.0;
            }
        }
        _snapshot = snapshot;
        _baseMapImage = baseMap;
        _followPlayerZoom = followPlayerZoom;
        SyncAnimation();
        InvalidateVisual();
    }

    private void SyncAnimation()
    {
        bool shouldAnimate = IsVisible && ((_snapshot?.IsActive ?? false) || _planRevealT < 1.0);
        if (shouldAnimate)
        {
            if (!_subscribed)
            {
                _lastFrameSec = _clock.Elapsed.TotalSeconds;
                CompositionTarget.Rendering += OnRenderTick;
                _subscribed = true;
            }
        }
        else
        {
            StopAnimation();
        }
    }

    private void StopAnimation()
    {
        if (_subscribed)
        {
            CompositionTarget.Rendering -= OnRenderTick;
            _subscribed = false;
        }
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (!IsVisible) { StopAnimation(); return; }
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrameSec, 0.001, 0.08);
        _lastFrameSec = now;

        if (_planRevealT < 1.0)
            _planRevealT = Math.Min(1.0, _planRevealT + dt / 0.48);

        if (_snapshot is { Pose: { PositionValid: true } pose } &&
            double.IsFinite(pose.State.Col) && double.IsFinite(pose.State.Row))
        {
            double tc = pose.State.Col, tr = pose.State.Row;
            if (!double.IsFinite(_camCol) || !double.IsFinite(_camRow) ||
                Math.Abs(tc - _camCol) > 18 || Math.Abs(tr - _camRow) > 18)
            {
                _camCol = tc;
                _camRow = tr;
            }
            else
            {
                double alpha = 1.0 - Math.Exp(-10.0 * dt);
                _camCol += (tc - _camCol) * alpha;
                _camRow += (tr - _camRow) * alpha;
            }
        }

        if (!(_snapshot?.IsActive ?? false) && _planRevealT >= 1.0)
            StopAnimation();

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w < 60 || h < 80) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double now = _clock.Elapsed.TotalSeconds;
        double hudHeight = 46;
        double mapH = Math.Max(40, h - hudHeight);

        var borderPen = new Pen(BorderBrush, 1.1);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(BgBrush, borderPen, new Rect(0.5, 0.5, w - 1, h - 1), 11, 11);

        var gridPen = new Pen(GridBrush, 0.75);
        gridPen.Freeze();
        double gridStep = Math.Max(22, Math.Min(w, mapH) / 6.0);
        for (double gx = gridStep; gx < w; gx += gridStep)
            dc.DrawLine(gridPen, new Point(gx, 4), new Point(gx, mapH - 2));
        for (double gy = gridStep; gy < mapH; gy += gridStep)
            dc.DrawLine(gridPen, new Point(4, gy), new Point(w - 4, gy));

        if (_snapshot is not { } snap)
        {
            DrawIdleBaseMap(dc, w, mapH, dpi);
            DrawFooterHud(dc, w, mapH, hudHeight, dpi, now, null);
            return;
        }

        int gridW = Math.Max(1, snap.Spec.Width);
        int gridH = Math.Max(1, snap.Spec.Height);
        double pad = 6;
        double viewW = Math.Max(20, w - pad * 2);
        double viewH = Math.Max(20, mapH - pad * 2);
        double fitScale = Math.Min(viewW / gridW, viewH / gridH);

        bool hasPose = snap.Pose.PositionValid &&
            double.IsFinite(snap.Pose.State.Col) && double.IsFinite(snap.Pose.State.Row);
        bool usingZoom = _followPlayerZoom && hasPose;

        double scale, ox, oy;
        if (usingZoom)
        {
            double camCol = double.IsFinite(_camCol) ? _camCol : snap.Pose.State.Col;
            double camRow = double.IsFinite(_camRow) ? _camRow : snap.Pose.State.Row;
            scale = fitScale * 2.6;
            double halfCols = (viewW / scale) * 0.5;
            double halfRows = (viewH / scale) * 0.5;
            double cc = gridW > halfCols * 2 ? Math.Clamp(camCol, halfCols, gridW - halfCols) : gridW * 0.5;
            double cr = gridH > halfRows * 2 ? Math.Clamp(camRow, halfRows, gridH - halfRows) : gridH * 0.5;
            ox = pad + viewW * 0.5 - (cc + 0.5) * scale;
            oy = pad + viewH * 0.5 - (cr + 0.5) * scale;
        }
        else
        {
            scale = fitScale;
            ox = (w - gridW * scale) * 0.5;
            oy = (mapH - gridH * scale) * 0.5;
        }

        var clipGeo = new RectangleGeometry(new Rect(4, 4, Math.Max(1, w - 8), Math.Max(1, mapH - 6)), 8, 8);
        clipGeo.Freeze();
        dc.PushClip(clipGeo);

        if (_baseMapImage is not null)
            dc.DrawImage(_baseMapImage, new Rect(ox, oy, gridW * scale, gridH * scale));

        Point ToPt(double col, double row) => new(ox + (col + 0.5) * scale, oy + (row + 0.5) * scale);
        double cellPx = Math.Max(2.4, scale);

        DrawMapLayers(dc, snap, ToPt, cellPx, now);
        if (hasPose)
            DrawPlayerMarker(dc, snap, ToPt, now);

        dc.Pop();

        // Top-left tactical header badge
        string modeTag = Loc(usingZoom ? "UI.Overlay.Nav.Mode.Follow" : "UI.Overlay.Nav.Mode.Overview");
        string badgeText = Loc("UI.Overlay.Nav.Badge", ("layer", snap.DisplayLayer), ("mode", modeTag), ("opens", snap.MapOpens));
        var badgeFt = MakeText(badgeText, 10, TextMutedBrush, dpi, FontWeights.SemiBold, w - 24);
        dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(8, 8, badgeFt.Width + 12, badgeFt.Height + 4), 5, 5);
        dc.DrawText(badgeFt, new Point(14, 10));

        DrawFooterHud(dc, w, mapH, hudHeight, dpi, now, snap);
    }

    private void DrawIdleBaseMap(DrawingContext dc, double w, double mapH, double dpi)
    {
        if (_baseMapImage is { Width: > 0, Height: > 0 } img)
        {
            double pad = 8;
            double s = Math.Min((w - pad * 2) / img.Width, (mapH - pad * 2) / img.Height);
            double dw = img.Width * s, dh = img.Height * s;
            dc.DrawImage(img, new Rect((w - dw) * 0.5, (mapH - dh) * 0.5, dw, dh));
            return;
        }
        var msg = MakeText(Loc("UI.Overlay.Nav.NoMap"), 11.5, TextMutedBrush, dpi, FontWeights.Normal, w - 24);
        dc.DrawText(msg, new Point((w - msg.Width) * 0.5, (mapH - msg.Height) * 0.5));
    }

    private void DrawMapLayers(DrawingContext dc, NavigationLiveSnapshot snap, Func<double, double, Point> toPt,
        double cellPx, double now)
    {
        if (!snap.StepCells.IsDefaultOrEmpty)
        {
            foreach (var c in snap.StepCells)
            {
                if (c.Layer != snap.DisplayLayer) continue;
                var p = toPt(c.Col, c.Row);
                dc.DrawRoundedRectangle(StepBrush, null, new Rect(p.X - cellPx * 0.5, p.Y - cellPx * 0.5, cellPx, cellPx), 2, 2);
            }
        }

        foreach (var kv in snap.SoftObstacles)
        {
            if (kv.Key.Layer != snap.DisplayLayer) continue;
            var p = toPt(kv.Key.Col, kv.Key.Row);
            dc.DrawRectangle(SoftObsBrush, null, new Rect(p.X - cellPx * 0.6, p.Y - cellPx * 0.6, cellPx * 1.2, cellPx * 1.2));
        }

        foreach (var c in snap.HardObstacles)
        {
            if (c.Layer != snap.DisplayLayer) continue;
            var p = toPt(c.Col, c.Row);
            dc.DrawRectangle(HardObsBrush, null, new Rect(p.X - cellPx * 0.7, p.Y - cellPx * 0.7, cellPx * 1.4, cellPx * 1.4));
        }

        // SpotTour closed-cycle route preview and color-coded station nodes
        if (!snap.TourPath.IsDefaultOrEmpty && snap.TourPath.Length >= 2)
        {
            var tourPen = new Pen(new SolidColorBrush(Color.FromArgb(145, 96, 210, 224)), 1.5)
            {
                DashStyle = new DashStyle([4, 3], 0),
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            tourPen.Freeze();
            for (int i = 1; i < snap.TourPath.Length; i++)
                dc.DrawLine(tourPen, toPt(snap.TourPath[i - 1].Col, snap.TourPath[i - 1].Row),
                    toPt(snap.TourPath[i].Col, snap.TourPath[i].Row));
        }

        if (!snap.TourNodes.IsDefaultOrEmpty)
        {
            foreach (var node in snap.TourNodes)
            {
                var np = toPt(node.Point.Col, node.Point.Row);
                Color fill = node.State switch
                {
                    RadarTourNodeState.Current => Color.FromRgb(255, 216, 102),
                    RadarTourNodeState.Visited => Color.FromRgb(110, 220, 152),
                    RadarTourNodeState.Skipped => Color.FromRgb(150, 156, 166),
                    RadarTourNodeState.Blacklisted => Color.FromRgb(236, 98, 98),
                    RadarTourNodeState.Unreachable => Color.FromRgb(236, 156, 84),
                    _ => Color.FromArgb(190, 114, 214, 232)
                };
                var brush = new SolidColorBrush(fill);
                brush.Freeze();
                double radius = node.State == RadarTourNodeState.Current ? 4.4 + 1.2 * Math.Sin(now * 6.0) : 2.9;
                dc.DrawEllipse(brush, null, np, radius, radius);
            }
        }

        // Planned A* path with cubic-eased reveal, glow under-stroke, marching gold dashes, and goal reticle
        if (!snap.PlannedPath.IsDefaultOrEmpty && snap.PlannedPath.Length >= 2)
        {
            double eased = 1.0 - Math.Pow(1.0 - _planRevealT, 3.0);
            int visible = Math.Max(2, (int)Math.Ceiling(snap.PlannedPath.Length * eased));

            var glowPen = new Pen(PlannedGlowBrush, 5.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            glowPen.Freeze();
            var dashPen = new Pen(PlannedBrush, 2.0)
            {
                DashStyle = new DashStyle([5, 3], -(now * 16.0) % 8.0),
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dashPen.Freeze();

            for (int i = 1; i < visible; i++)
            {
                var a = toPt(snap.PlannedPath[i - 1].Col, snap.PlannedPath[i - 1].Row);
                var b = toPt(snap.PlannedPath[i].Col, snap.PlannedPath[i].Row);
                dc.DrawLine(glowPen, a, b);
                dc.DrawLine(dashPen, a, b);
            }

            if (_planRevealT < 1.0)
            {
                var front = snap.PlannedPath[Math.Min(visible - 1, snap.PlannedPath.Length - 1)];
                var fp = toPt(front.Col, front.Row);
                double r = 6 + (1.0 - eased) * 26;
                var wavePen = new Pen(WaveBrush, 2.0);
                wavePen.Freeze();
                dc.DrawEllipse(null, wavePen, fp, r, r);
            }

            var goal = snap.PlannedPath[^1];
            var gp = toPt(goal.Col, goal.Row);
            double gPulse = 0.5 + 0.5 * Math.Sin(now * 5.2);
            var goalOuter = new Pen(PlannedGlowBrush, 2.4);
            goalOuter.Freeze();
            var goalInner = new Pen(PlannedBrush, 1.6);
            goalInner.Freeze();
            dc.DrawEllipse(null, goalOuter, gp, 7.5 + gPulse * 4.5, 7.5 + gPulse * 4.5);
            dc.DrawEllipse(null, goalInner, gp, 5.0 + gPulse * 2.5, 5.0 + gPulse * 2.5);
            dc.DrawEllipse(PlannedBrush, null, gp, 3.0, 3.0);
        }

        // Actual predicted trail with cyan glow
        if (!snap.PredictedTrail.IsDefaultOrEmpty && snap.PredictedTrail.Length >= 2)
        {
            var glowPen = new Pen(TrailGlowBrush, 4.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            glowPen.Freeze();
            var trailPen = new Pen(TrailBrush, 2.1) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            trailPen.Freeze();
            for (int i = 1; i < snap.PredictedTrail.Length; i++)
            {
                var a = toPt(snap.PredictedTrail[i - 1].Col, snap.PredictedTrail[i - 1].Row);
                var b = toPt(snap.PredictedTrail[i].Col, snap.PredictedTrail[i].Row);
                dc.DrawLine(glowPen, a, b);
                dc.DrawLine(trailPen, a, b);
            }
        }

        // Observed M-map fixes + coral deviation vectors
        if (!snap.ObservedFixes.IsDefaultOrEmpty)
        {
            var devPen = new Pen(DeviationBrush, 1.35);
            devPen.Freeze();
            foreach (var fix in snap.ObservedFixes)
            {
                var obs = toPt(fix.Observed.Col, fix.Observed.Row);
                if (fix.Predicted is { } pred)
                    dc.DrawLine(devPen, toPt(pred.Col, pred.Row), obs);
                dc.DrawEllipse(FixBrush, null, obs, 3.2, 3.2);
            }
        }
    }

    private static void DrawPlayerMarker(DrawingContext dc, NavigationLiveSnapshot snap, Func<double, double, Point> toPt, double now)
    {
        var p = toPt(snap.Pose.State.Col, snap.Pose.State.Row);
        double yawRad = (snap.Pose.State.CameraYawDeg - 90.0) * Math.PI / 180.0;
        double fovLen = 20.0;
        double halfAngle = 25.0 * Math.PI / 180.0;
        var fovGeo = new StreamGeometry();
        using (var ctx = fovGeo.Open())
        {
            ctx.BeginFigure(p, true, true);
            ctx.LineTo(new Point(p.X + Math.Cos(yawRad - halfAngle) * fovLen, p.Y + Math.Sin(yawRad - halfAngle) * fovLen), false, false);
            ctx.LineTo(new Point(p.X + Math.Cos(yawRad + halfAngle) * fovLen, p.Y + Math.Sin(yawRad + halfAngle) * fovLen), false, false);
        }
        fovGeo.Freeze();
        dc.DrawGeometry(FovBrush, null, fovGeo);

        double ripple = (now * 0.9) % 1.0;
        var ripplePen = new Pen(Freeze(new SolidColorBrush(Color.FromArgb((byte)(170 * (1.0 - ripple)), 56, 189, 248))), 1.4);
        ripplePen.Freeze();
        dc.DrawEllipse(null, ripplePen, p, 5.5 + ripple * 9.0, 5.5 + ripple * 9.0);
        dc.DrawEllipse(TrailBrush, null, p, 5.2, 5.2);
        dc.DrawEllipse(PlayerBrush, null, p, 3.4, 3.4);
    }

    private void DrawFooterHud(DrawingContext dc, double w, double mapH, double hudHeight, double dpi, double now,
        NavigationLiveSnapshot? snap)
    {
        dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(4, mapH, w - 8, hudHeight - 4), 7, 7);

        bool active = snap?.IsActive ?? false;
        var dotCenter = new Point(15, mapH + 14);
        if (active)
        {
            double ripple = (now * 0.85) % 1.0;
            var rp = new Pen(Freeze(new SolidColorBrush(Color.FromArgb((byte)(150 * (1.0 - ripple)), 56, 189, 248))), 1.2);
            rp.Freeze();
            dc.DrawEllipse(null, rp, dotCenter, 3.2 + ripple * 5.2, 3.2 + ripple * 5.2);
        }
        dc.DrawEllipse(active ? TrailBrush : TextMutedBrush, null, dotCenter, 3.4, 3.4);

        var (headline, detail) = DescribeIntent(snap);
        var headFt = MakeText(headline, 11.2, TextPrimaryBrush, dpi, FontWeights.SemiBold, w - 34);
        var subFt = MakeText(detail, 10.0, TextMutedBrush, dpi, FontWeights.Normal, w - 22);
        dc.DrawText(headFt, new Point(25, mapH + 6));
        dc.DrawText(subFt, new Point(12, mapH + 24));
    }

    private (string Headline, string Detail) DescribeIntent(NavigationLiveSnapshot? snap)
    {
        if (snap is null)
            return (Loc("UI.Overlay.Nav.State.Idle"), Loc("UI.Overlay.Nav.ReadyHint"));

        string headline = snap.State == NavigationLiveState.Travelling
            ? Loc($"UI.Overlay.Nav.Motion.{snap.Pose.Phase}")
            : Loc(snap.StatusKey);

        string pos = snap.Pose.PositionValid && double.IsFinite(snap.Pose.State.Col) && double.IsFinite(snap.Pose.State.Row)
            ? $"({snap.Pose.State.Col:F0},{snap.Pose.State.Row:F0})"
            : "(--,--)";
        string goal = !snap.PlannedPath.IsDefaultOrEmpty
            ? $" -> ({snap.PlannedPath[^1].Col:F0},{snap.PlannedPath[^1].Row:F0})"
            : string.Empty;
        string suffix = !string.IsNullOrWhiteSpace(snap.StatusDetail) ? $" · {snap.StatusDetail}" : string.Empty;
        return (headline, $"{pos}{goal}{suffix}");
    }

    private string Loc(string key, params (string Name, object? Value)[] args) =>
        _text is not null ? _text.Get(key, args) : key;

    private static int ComputePathHash(NavigationLiveSnapshot snap)
    {
        if (snap.PlannedPath.IsDefaultOrEmpty) return 0;
        var a = snap.PlannedPath[0];
        var b = snap.PlannedPath[^1];
        return HashCode.Combine(snap.PlannedPath.Length,
            (int)Math.Round(a.Col * 4), (int)Math.Round(a.Row * 4),
            (int)Math.Round(b.Col * 4), (int)Math.Round(b.Row * 4));
    }

    private FormattedText MakeText(string text, double size, Brush brush, double dpi, FontWeight weight, double maxW) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(_typeface.FontFamily, FontStyles.Normal, weight, FontStretches.Normal),
            size, brush, dpi)
        {
            MaxTextWidth = Math.Max(20, maxW),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
