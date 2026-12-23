using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// 60fps vector minimap and A* path-planning radar visualizer for Navigation V2.
/// Uses CompositionTarget.Rendering with zero idle cost, cubic-eased route reveals,
/// marching golden dashed paths with soft glow, glowing sky-blue trails,
/// exponential camera follow smoothing, directional FOV cone, and live intent HUD.
/// </summary>
public sealed partial class NavLiveRadarControl : FrameworkElement
{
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
    private static readonly SolidColorBrush HudBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(220, 28, 24, 22)));
    private static readonly SolidColorBrush TextPrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(186, 176, 166)));

    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameSec;
    private double _planRevealT = 1.0;
    private int _lastPathHash;
    private double _camCol = double.NaN;
    private double _camRow = double.NaN;
    private bool _subscribed;

    public static readonly DependencyProperty MinimapProperty =
        DependencyProperty.Register(nameof(Minimap), typeof(MinimapSnapshot), typeof(NavLiveRadarControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnMinimapChanged));

    public static readonly DependencyProperty RunSnapshotProperty =
        DependencyProperty.Register(nameof(RunSnapshot), typeof(NavRunSnapshot), typeof(NavLiveRadarControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnRunSnapshotChanged));

    public static readonly DependencyProperty CompactModeProperty =
        DependencyProperty.Register(nameof(CompactMode), typeof(bool), typeof(NavLiveRadarControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BaseMapImageProperty =
        DependencyProperty.Register(nameof(BaseMapImage), typeof(ImageSource), typeof(NavLiveRadarControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BaseMapLabelProperty =
        DependencyProperty.Register(nameof(BaseMapLabel), typeof(string), typeof(NavLiveRadarControl),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FollowPlayerZoomProperty =
        DependencyProperty.Register(nameof(FollowPlayerZoom), typeof(bool), typeof(NavLiveRadarControl),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnViewOptionChanged));

    public static readonly DependencyProperty CardOpacityProperty =
        DependencyProperty.Register(nameof(CardOpacity), typeof(double), typeof(NavLiveRadarControl),
            new FrameworkPropertyMetadata(0.92, FrameworkPropertyMetadataOptions.AffectsRender));

    public MinimapSnapshot? Minimap
    {
        get => (MinimapSnapshot?)GetValue(MinimapProperty);
        set => SetValue(MinimapProperty, value);
    }

    public NavRunSnapshot? RunSnapshot
    {
        get => (NavRunSnapshot?)GetValue(RunSnapshotProperty);
        set => SetValue(RunSnapshotProperty, value);
    }

    public bool CompactMode
    {
        get => (bool)GetValue(CompactModeProperty);
        set => SetValue(CompactModeProperty, value);
    }

    public ImageSource? BaseMapImage
    {
        get => (ImageSource?)GetValue(BaseMapImageProperty);
        set => SetValue(BaseMapImageProperty, value);
    }

    public string BaseMapLabel
    {
        get => (string)GetValue(BaseMapLabelProperty);
        set => SetValue(BaseMapLabelProperty, value);
    }

    public bool FollowPlayerZoom
    {
        get => (bool)GetValue(FollowPlayerZoomProperty);
        set => SetValue(FollowPlayerZoomProperty, value);
    }

    public double CardOpacity
    {
        get => (double)GetValue(CardOpacityProperty);
        set => SetValue(CardOpacityProperty, value);
    }

    public NavLiveRadarControl()
    {
        ClipToBounds = true;
        IsVisibleChanged += (_, _) => SyncAnimation();
        Unloaded += (_, _) => StopAnimation();
    }

    private static void OnMinimapChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not NavLiveRadarControl ctrl) return;
        if (e.NewValue is MinimapSnapshot snap)
        {
            int hash = ComputePathHash(snap);
            if (hash != 0 && hash != ctrl._lastPathHash)
            {
                ctrl._lastPathHash = hash;
                ctrl._planRevealT = 0.0;
            }
        }
        ctrl.SyncAnimation();
    }

    private static void OnRunSnapshotChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavLiveRadarControl ctrl)
            ctrl.SyncAnimation();
    }

    private static void OnViewOptionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavLiveRadarControl ctrl)
            ctrl.SyncAnimation();
    }

    private static int ComputePathHash(MinimapSnapshot snap)
    {
        if (snap.PlannedPath.IsDefaultOrEmpty) return 0;
        var first = snap.PlannedPath[0];
        var last = snap.PlannedPath[^1];
        return HashCode.Combine(snap.PlannedPath.Length,
            (int)Math.Round(first.Col * 4), (int)Math.Round(first.Row * 4),
            (int)Math.Round(last.Col * 4), (int)Math.Round(last.Row * 4));
    }

    private bool IsActiveRun()
    {
        if (RunSnapshot is { } run)
        {
            return run.State is not (NavCoordinatorState.Idle or NavCoordinatorState.Completed
                or NavCoordinatorState.Cancelled or NavCoordinatorState.Failed or NavCoordinatorState.ReleaseFault);
        }
        return Minimap is not null && _planRevealT < 1.0;
    }

    private bool NeedsCameraSmoothing()
    {
        if (!FollowPlayerZoom || Minimap is not { Pose: { PositionValid: true } pose })
            return false;
        double tc = pose.State.Col, tr = pose.State.Row;
        if (!double.IsFinite(tc) || !double.IsFinite(tr))
            return false;
        if (!double.IsFinite(_camCol) || !double.IsFinite(_camRow))
            return true;
        return Math.Abs(tc - _camCol) > 0.05 || Math.Abs(tr - _camRow) > 0.05;
    }

    private void SyncAnimation()
    {
        bool shouldAnimate = IsVisible && (IsActiveRun() || _planRevealT < 1.0 || NeedsCameraSmoothing());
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
        if (!IsVisible)
        {
            StopAnimation();
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastFrameSec, 0.001, 0.08);
        _lastFrameSec = now;

        if (_planRevealT < 1.0)
            _planRevealT = Math.Min(1.0, _planRevealT + dt / 0.48);

        if (Minimap is { Pose: { PositionValid: true } pose } &&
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

        if (!IsActiveRun() && _planRevealT >= 1.0 && !NeedsCameraSmoothing())
            StopAnimation();

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 60 || h < 80) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double now = _clock.Elapsed.TotalSeconds;
        double opacity = double.IsFinite(CardOpacity) ? Math.Clamp(CardOpacity, 0.35, 1.0) : 0.92;
        double hudHeight = CompactMode ? 44 : 48;
        double mapH = Math.Max(40, h - hudHeight);

        byte bgAlpha = (byte)Math.Clamp((int)Math.Round(232 * opacity), 100, 245);
        var bgBrush = Freeze(new SolidColorBrush(Color.FromArgb(bgAlpha, 24, 21, 19)));
        var borderPen = new Pen(BorderBrush, 1.1);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(bgBrush, borderPen, new Rect(0.5, 0.5, w - 1, h - 1), 11, 11);

        // Subtle radar grid lines
        var gridPen = new Pen(GridBrush, 0.75);
        gridPen.Freeze();
        double gridStep = Math.Max(22, Math.Min(w, mapH) / 6.0);
        for (double gx = gridStep; gx < w; gx += gridStep)
            dc.DrawLine(gridPen, new Point(gx, 4), new Point(gx, mapH - 2));
        for (double gy = gridStep; gy < mapH; gy += gridStep)
            dc.DrawLine(gridPen, new Point(4, gy), new Point(w - 4, gy));

        if (Minimap is not { } snap)
        {
            DrawIdleBaseMap(dc, w, mapH, dpi, opacity);
            DrawFooterHud(dc, w, mapH, hudHeight, dpi, now);
            return;
        }

        int gridW = Math.Max(1, snap.Spec.Width);
        int gridH = Math.Max(1, snap.Spec.Height);
        double pad = 6;
        double viewW = Math.Max(20, w - pad * 2);
        double viewH = Math.Max(20, mapH - pad * 2);
        double fitScale = Math.Min(viewW / gridW, viewH / gridH);

        bool hasPose = snap.Pose.PositionValid &&
            double.IsFinite(snap.Pose.State.Col) &&
            double.IsFinite(snap.Pose.State.Row);
        bool usingZoom = FollowPlayerZoom && hasPose;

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

        if (BaseMapImage is not null)
        {
            dc.PushOpacity(opacity);
            dc.DrawImage(BaseMapImage, new Rect(ox, oy, gridW * scale, gridH * scale));
            dc.Pop();
        }

        Point ToPt(double col, double row) => new(ox + (col + 0.5) * scale, oy + (row + 0.5) * scale);
        double cellPx = Math.Max(2.4, scale);

        DrawMapLayers(dc, snap, ToPt, cellPx, now);
        if (hasPose)
            DrawPlayerMarker(dc, snap, ToPt, now);

        dc.Pop();

        // Top-left tactical compass + mode + layer badge
        string modeTag = usingZoom ? "追踪" : "全图";
        string layerTag = string.IsNullOrWhiteSpace(BaseMapLabel) ? string.Empty : $" · {BaseMapLabel}";
        string badgeText = $"N · L{snap.DisplayLayer} · {modeTag}{layerTag}";
        var badgeFt = MakeText(badgeText, 10, TextMutedBrush, dpi, FontWeights.SemiBold, w - 24);
        dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(8, 8, badgeFt.Width + 12, badgeFt.Height + 4), 5, 5);
        dc.DrawText(badgeFt, new Point(14, 10));

        DrawFooterHud(dc, w, mapH, hudHeight, dpi, now);
    }

    private void DrawIdleBaseMap(DrawingContext dc, double w, double mapH, double dpi, double opacity)
    {
        if (BaseMapImage is { Width: > 0, Height: > 0 } img)
        {
            var clipGeo = new RectangleGeometry(new Rect(4, 4, Math.Max(1, w - 8), Math.Max(1, mapH - 6)), 8, 8);
            clipGeo.Freeze();
            dc.PushClip(clipGeo);
            double pad = 6;
            double s = Math.Min((w - pad * 2) / img.Width, (mapH - pad * 2) / img.Height);
            double dw = img.Width * s, dh = img.Height * s;
            dc.PushOpacity(opacity);
            dc.DrawImage(img, new Rect((w - dw) * 0.5, (mapH - dh) * 0.5, dw, dh));
            dc.Pop();
            dc.Pop();

            string modeTag = FollowPlayerZoom ? "追踪" : "全图";
            string layerTag = string.IsNullOrWhiteSpace(BaseMapLabel) ? string.Empty : $" · {BaseMapLabel}";
            var bFt = MakeText($"N · {modeTag}{layerTag}", 10, TextMutedBrush, dpi, FontWeights.SemiBold, w - 24);
            dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(8, 8, bFt.Width + 12, bFt.Height + 4), 5, 5);
            dc.DrawText(bFt, new Point(14, 10));
            return;
        }

        var tFt = MakeText("尚未读取岛屿地图", 12, TextPrimaryBrush, dpi, FontWeights.SemiBold, w - 24);
        dc.DrawText(tFt, new Point((w - tFt.Width) * 0.5, mapH * 0.5 - tFt.Height - 2));
        if (!CompactMode)
        {
            var sFt = MakeText("请先在「岛屿缓存」读取缓存或完成扫图", 10.5, TextMutedBrush, dpi, FontWeights.Normal, w - 24);
            dc.DrawText(sFt, new Point((w - sFt.Width) * 0.5, mapH * 0.5 + 4));
        }
    }

    private void DrawMapLayers(DrawingContext dc, MinimapSnapshot snap, Func<double, double, Point> toPt,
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

        // Planned A* path with cubic-eased reveal, golden glow under-stroke, marching gold dashes, and goal reticle
        if (!snap.TourPath.IsDefaultOrEmpty)
            DrawTourPath(dc, snap.TourPath, toPt, TourPathPen);
        else if (!snap.PlannedPath.IsDefaultOrEmpty && snap.PlannedPath.Length >= 2)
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

        // Live predicted trail with sky-blue glow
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

        if (!snap.TourNodes.IsDefaultOrEmpty) DrawTourNodes(dc, snap, toPt);

        // Observed M-map fixes + coral deviation vectors
        if (!snap.ObservedFixes.IsDefaultOrEmpty)
        {
            var devPen = new Pen(DeviationBrush, 1.35);
            devPen.Freeze();
            foreach (var fix in snap.ObservedFixes)
            {
                var obs = toPt(fix.Observed.Col, fix.Observed.Row);
                if (fix.Predicted is { } pred && double.IsFinite(pred.Col) && double.IsFinite(pred.Row))
                    dc.DrawLine(devPen, toPt(pred.Col, pred.Row), obs);
                dc.DrawEllipse(FixBrush, null, obs, 3.2, 3.2);
            }
        }
    }

    private static void DrawPlayerMarker(DrawingContext dc, MinimapSnapshot snap, Func<double, double, Point> toPt, double now)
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

    private void DrawFooterHud(DrawingContext dc, double w, double mapH, double hudHeight, double dpi, double now)
    {
        dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(4, mapH, w - 8, hudHeight - 4), 7, 7);

        bool active = IsActiveRun();
        var dotCenter = new Point(15, mapH + 14);
        if (active)
        {
            double ripple = (now * 0.85) % 1.0;
            var rp = new Pen(Freeze(new SolidColorBrush(Color.FromArgb((byte)(150 * (1.0 - ripple)), 56, 189, 248))), 1.2);
            rp.Freeze();
            dc.DrawEllipse(null, rp, dotCenter, 3.2 + ripple * 5.2, 3.2 + ripple * 5.2);
        }
        dc.DrawEllipse(active ? TrailBrush : TextMutedBrush, null, dotCenter, 3.4, 3.4);

        var (headline, detail) = DescribeCurrentIntent();
        var headFt = MakeText(headline, 11.2, TextPrimaryBrush, dpi, FontWeights.SemiBold, w - 34);
        var subFt = MakeText(detail, 10.0, TextMutedBrush, dpi, FontWeights.Normal, w - 22);
        dc.DrawText(headFt, new Point(25, mapH + 5));
        dc.DrawText(subFt, new Point(12, mapH + 23));
    }

    private (string Headline, string Detail) DescribeCurrentIntent()
    {
        string stateLabel = RunSnapshot?.State switch
        {
            NavCoordinatorState.Preflight => "启动前检查",
            NavCoordinatorState.Acquired => "已加载岛屿网格",
            NavCoordinatorState.NorthReady => "已完成朝北校准",
            NavCoordinatorState.PitchLocked => "已锁定视角俯仰",
            NavCoordinatorState.Anchored => "正在定位当前位置",
            NavCoordinatorState.Rehearsed => "已完成路径规划",
            NavCoordinatorState.Travelling => DescribeMotionPhase(),
            NavCoordinatorState.AtGoal => "已抵达目标点",
            NavCoordinatorState.Draining => "正在安全释放键鼠",
            NavCoordinatorState.Completed => "导航已完成",
            NavCoordinatorState.Cancelled => "导航已停止",
            NavCoordinatorState.Failed or NavCoordinatorState.ReleaseFault => "导航异常中止",
            _ => "待机中"
        };

        string detail;
        if (Minimap is { } snap)
        {
            string pos = snap.Pose.PositionValid && double.IsFinite(snap.Pose.State.Col) && double.IsFinite(snap.Pose.State.Row)
                ? $"({snap.Pose.State.Col:F0},{snap.Pose.State.Row:F0})"
                : "(--,--)";
            string goal = !snap.PlannedPath.IsDefaultOrEmpty
                ? $" -> ({snap.PlannedPath[^1].Col:F0},{snap.PlannedPath[^1].Row:F0})"
                : string.Empty;
            string suffix = !string.IsNullOrWhiteSpace(snap.StatusText) ? $" · {snap.StatusText}" : string.Empty;
            detail = $"{pos}{goal}{suffix}";
            if (snap.Telemetry is { } tour)
            {
                var (elapsed, rate) = tour.ReadClock();
                detail = $"预计 {tour.EstimatedSeconds:F0}s · 已用 {elapsed:F0}s · {rate:F1} 条/小时";
            }
        }
        else if (RunSnapshot is { } run && !string.IsNullOrWhiteSpace(run.ProgressText))
        {
            detail = run.ProgressText;
        }
        else
        {
            detail = "就绪 · 启动巡逻或导航后实时显示路线";
        }

        return (stateLabel, detail);
    }

    private string DescribeMotionPhase()
    {
        if (Minimap is null) return "沿规划路径行进中";
        return Minimap.Pose.Phase switch
        {
            MotionPhase.Turning => "调整朝向对准航段",
            MotionPhase.Moving => "沿规划路径前进中",
            MotionPhase.Jumping => "跳跃翻越台阶",
            MotionPhase.Landing => "落地稳定姿态",
            MotionPhase.Blocked => "检测到阻挡 · 触发绕行/脱困",
            MotionPhase.Sliding => "沿海岸边缘滑行修正",
            MotionPhase.WaitingForPrompt => "等待交互提示",
            _ => "路径行进中"
        };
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
