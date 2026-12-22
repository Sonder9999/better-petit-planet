using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// Live vector minimap and pathfinding visualizer for Navigation V2.
/// Consumes MinimapSnapshot and NavRunSnapshot directly with zero extra allocation on idle,
/// animates A* path planning reveals on route changes, and displays human-readable intent text.
/// </summary>
public sealed class NavLiveRadarControl : FrameworkElement
{
    private static readonly SolidColorBrush BgBrush = Freeze(new SolidColorBrush(Color.FromArgb(230, 24, 21, 19)));
    private static readonly SolidColorBrush GridBrush = Freeze(new SolidColorBrush(Color.FromArgb(34, 250, 247, 236)));
    private static readonly SolidColorBrush BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(120, 244, 200, 93)));
    private static readonly SolidColorBrush PlannedBrush = Freeze(new SolidColorBrush(Color.FromRgb(244, 200, 93)));
    private static readonly SolidColorBrush WaveBrush = Freeze(new SolidColorBrush(Color.FromArgb(80, 56, 189, 248)));
    private static readonly SolidColorBrush TrailBrush = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));
    private static readonly SolidColorBrush FixBrush = Freeze(new SolidColorBrush(Color.FromRgb(251, 146, 60)));
    private static readonly SolidColorBrush DeviationBrush = Freeze(new SolidColorBrush(Color.FromArgb(180, 248, 113, 113)));
    private static readonly SolidColorBrush HardObsBrush = Freeze(new SolidColorBrush(Color.FromArgb(190, 239, 68, 68)));
    private static readonly SolidColorBrush SoftObsBrush = Freeze(new SolidColorBrush(Color.FromArgb(145, 245, 158, 11)));
    private static readonly SolidColorBrush StepBrush = Freeze(new SolidColorBrush(Color.FromArgb(160, 52, 211, 153)));
    private static readonly SolidColorBrush PlayerBrush = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush FovBrush = Freeze(new SolidColorBrush(Color.FromArgb(70, 56, 189, 248)));
    private static readonly SolidColorBrush HudBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(215, 28, 24, 22)));
    private static readonly SolidColorBrush TextPrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(186, 176, 166)));

    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private readonly DispatcherTimer _animTimer;
    private double _pulsePhase;
    private double _planRevealProgress = 1.0;
    private int _lastPathHash;
    private double _camCol = double.NaN;
    private double _camRow = double.NaN;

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
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public NavLiveRadarControl()
    {
        ClipToBounds = true;
        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible)
            {
                _animTimer.Stop();
                return;
            }
            _pulsePhase = (_pulsePhase + 0.05) % 1.0;
            if (_planRevealProgress < 1.0)
                _planRevealProgress = Math.Min(1.0, _planRevealProgress + 0.075);

            if (!IsActiveRun() && _planRevealProgress >= 1.0)
            {
                _animTimer.Stop();
            }
            InvalidateVisual();
        };

        IsVisibleChanged += (_, _) => SyncTimer();
        Unloaded += (_, _) => _animTimer.Stop();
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
                ctrl._planRevealProgress = 0.05;
            }
        }
        ctrl.SyncTimer();
    }

    private static void OnRunSnapshotChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavLiveRadarControl ctrl)
            ctrl.SyncTimer();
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
        return Minimap is not null && _planRevealProgress < 1.0;
    }

    private void SyncTimer()
    {
        if (IsVisible && (IsActiveRun() || _planRevealProgress < 1.0))
        {
            if (!_animTimer.IsEnabled) _animTimer.Start();
        }
        else if (_animTimer.IsEnabled)
        {
            _animTimer.Stop();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 20 || h < 20) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double hudHeight = CompactMode ? 44 : 50;
        double mapH = Math.Max(40, h - hudHeight);

        // Background card
        var borderPen = new Pen(BorderBrush, 1.0);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(BgBrush, borderPen, new Rect(0.5, 0.5, w - 1, h - 1), 10, 10);

        // Subtle radar grid lines
        var gridPen = new Pen(GridBrush, 0.8);
        gridPen.Freeze();
        double step = Math.Max(20, Math.Min(w, mapH) / 6.0);
        for (double gx = step; gx < w; gx += step)
            dc.DrawLine(gridPen, new Point(gx, 4), new Point(gx, mapH - 2));
        for (double gy = step; gy < mapH; gy += step)
            dc.DrawLine(gridPen, new Point(4, gy), new Point(w - 4, gy));

        if (Minimap is null)
        {
            if (BaseMapImage is { Width: > 0, Height: > 0 } idleImg)
            {
                double idlePad = 8;
                double idleScale = Math.Min((w - idlePad * 2) / idleImg.Width, (mapH - idlePad * 2) / idleImg.Height);
                double drawW = idleImg.Width * idleScale;
                double drawH = idleImg.Height * idleScale;
                var imgRect = new Rect((w - drawW) * 0.5, (mapH - drawH) * 0.5, drawW, drawH);
                dc.DrawImage(idleImg, imgRect);

                if (!string.IsNullOrWhiteSpace(BaseMapLabel))
                {
                    var bFt = MakeText(BaseMapLabel, 10.5, TextPrimaryBrush, dpi);
                    dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(8, 8, bFt.Width + 12, bFt.Height + 4), 4, 4);
                    dc.DrawText(bFt, new Point(14, 10));
                }
            }
            else
            {
                DrawCenteredMessage(dc, w, mapH, dpi, "尚未读取岛屿地图", "请先在「岛屿缓存」读取缓存或完成地图扫描");
            }
            DrawFooterHud(dc, w, mapH, hudHeight, dpi);
            return;
        }

        var snap = Minimap;
        int gridW = Math.Max(1, snap.Spec.Width);
        int gridH = Math.Max(1, snap.Spec.Height);
        double pad = 6;
        double viewW = Math.Max(20, w - pad * 2);
        double viewH = Math.Max(20, mapH - pad * 2);
        double fitScale = Math.Min(viewW / gridW, viewH / gridH);

        bool hasValidPose = snap.Pose.PositionValid &&
            double.IsFinite(snap.Pose.State.Col) &&
            double.IsFinite(snap.Pose.State.Row);

        double scale;
        double ox;
        double oy;
        bool usingZoom = FollowPlayerZoom && hasValidPose;
        if (usingZoom)
        {
            double targetCol = snap.Pose.State.Col;
            double targetRow = snap.Pose.State.Row;
            if (!double.IsFinite(_camCol) || !double.IsFinite(_camRow) ||
                Math.Abs(targetCol - _camCol) > 18 || Math.Abs(targetRow - _camRow) > 18)
            {
                _camCol = targetCol;
                _camRow = targetRow;
            }
            else
            {
                _camCol += (targetCol - _camCol) * 0.35;
                _camRow += (targetRow - _camRow) * 0.35;
            }

            double zoomFactor = 2.8;
            scale = fitScale * zoomFactor;
            double halfVisCols = (viewW / scale) * 0.5;
            double halfVisRows = (viewH / scale) * 0.5;
            double clampedCol = gridW > halfVisCols * 2
                ? Math.Clamp(_camCol, halfVisCols, gridW - halfVisCols)
                : gridW * 0.5;
            double clampedRow = gridH > halfVisRows * 2
                ? Math.Clamp(_camRow, halfVisRows, gridH - halfVisRows)
                : gridH * 0.5;

            ox = pad + viewW * 0.5 - (clampedCol + 0.5) * scale;
            oy = pad + viewH * 0.5 - (clampedRow + 0.5) * scale;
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

        var mapRect = new Rect(ox, oy, gridW * scale, gridH * scale);
        if (BaseMapImage is not null)
        {
            dc.DrawImage(BaseMapImage, mapRect);
        }

        Point ToPt(double col, double row) => new(ox + (col + 0.5) * scale, oy + (row + 0.5) * scale);
        double cellSize = Math.Max(2.2, scale);

        // Step cells
        if (!snap.StepCells.IsDefaultOrEmpty)
        {
            foreach (var c in snap.StepCells)
            {
                if (c.Layer != snap.DisplayLayer) continue;
                var p = ToPt(c.Col, c.Row);
                dc.DrawRectangle(StepBrush, null, new Rect(p.X - cellSize * 0.5, p.Y - cellSize * 0.5, cellSize, cellSize));
            }
        }

        // Dynamic soft & hard obstacles
        foreach (var kv in snap.SoftObstacles)
        {
            if (kv.Key.Layer != snap.DisplayLayer) continue;
            var p = ToPt(kv.Key.Col, kv.Key.Row);
            dc.DrawRectangle(SoftObsBrush, null, new Rect(p.X - cellSize * 0.6, p.Y - cellSize * 0.6, cellSize * 1.2, cellSize * 1.2));
        }
        foreach (var c in snap.HardObstacles)
        {
            if (c.Layer != snap.DisplayLayer) continue;
            var p = ToPt(c.Col, c.Row);
            dc.DrawRectangle(HardObsBrush, null, new Rect(p.X - cellSize * 0.7, p.Y - cellSize * 0.7, cellSize * 1.4, cellSize * 1.4));
        }

        // Planned path with A* reveal animation
        if (!snap.PlannedPath.IsDefaultOrEmpty && snap.PlannedPath.Length >= 2)
        {
            int visibleCount = Math.Max(2, (int)Math.Ceiling(snap.PlannedPath.Length * _planRevealProgress));
            var planPen = new Pen(PlannedBrush, 2.0)
            {
                DashStyle = new DashStyle(new double[] { 5, 3 }, -_pulsePhase * 8.0),
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            planPen.Freeze();

            for (int i = 1; i < visibleCount; i++)
            {
                dc.DrawLine(planPen,
                    ToPt(snap.PlannedPath[i - 1].Col, snap.PlannedPath[i - 1].Row),
                    ToPt(snap.PlannedPath[i].Col, snap.PlannedPath[i].Row));
            }

            // A* wavefront expansion ripple during reveal
            if (_planRevealProgress < 1.0)
            {
                var front = snap.PlannedPath[Math.Min(visibleCount - 1, snap.PlannedPath.Length - 1)];
                var fp = ToPt(front.Col, front.Row);
                double r = 6 + (1.0 - _planRevealProgress) * 26;
                var wavePen = new Pen(WaveBrush, 2.0);
                wavePen.Freeze();
                dc.DrawEllipse(null, wavePen, fp, r, r);
            }

            // Goal target pulsing ring
            var goal = snap.PlannedPath[^1];
            var gp = ToPt(goal.Col, goal.Row);
            double pulse = 0.5 + 0.5 * Math.Sin(_pulsePhase * Math.PI * 2.0);
            var goalPen = new Pen(PlannedBrush, 1.8);
            goalPen.Freeze();
            dc.DrawEllipse(null, goalPen, gp, 5 + pulse * 4, 5 + pulse * 4);
            dc.DrawEllipse(PlannedBrush, null, gp, 3.2, 3.2);
        }

        // Predicted trail (actual movement path)
        if (!snap.PredictedTrail.IsDefaultOrEmpty && snap.PredictedTrail.Length >= 2)
        {
            var trailPen = new Pen(TrailBrush, 2.2)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            trailPen.Freeze();
            for (int i = 1; i < snap.PredictedTrail.Length; i++)
            {
                dc.DrawLine(trailPen,
                    ToPt(snap.PredictedTrail[i - 1].Col, snap.PredictedTrail[i - 1].Row),
                    ToPt(snap.PredictedTrail[i].Col, snap.PredictedTrail[i].Row));
            }
        }

        // Observed M-map fixes + deviation vectors
        if (!snap.ObservedFixes.IsDefaultOrEmpty)
        {
            var devPen = new Pen(DeviationBrush, 1.3);
            devPen.Freeze();
            foreach (var fix in snap.ObservedFixes)
            {
                var obsPt = ToPt(fix.Observed.Col, fix.Observed.Row);
                if (fix.Predicted is { } pred)
                    dc.DrawLine(devPen, ToPt(pred.Col, pred.Row), obsPt);
                dc.DrawEllipse(FixBrush, null, obsPt, 3.2, 3.2);
            }
        }

        // Player pose + directional FOV cone + radar pulse
        var playerPt = ToPt(snap.Pose.State.Col, snap.Pose.State.Row);
        double yawRad = (snap.Pose.State.CameraYawDeg - 90.0) * Math.PI / 180.0;
        double fovLen = 18;
        double halfAngle = 24.0 * Math.PI / 180.0;
        var fovGeo = new StreamGeometry();
        using (var ctx = fovGeo.Open())
        {
            ctx.BeginFigure(playerPt, true, true);
            ctx.LineTo(new Point(playerPt.X + Math.Cos(yawRad - halfAngle) * fovLen,
                playerPt.Y + Math.Sin(yawRad - halfAngle) * fovLen), false, false);
            ctx.LineTo(new Point(playerPt.X + Math.Cos(yawRad + halfAngle) * fovLen,
                playerPt.Y + Math.Sin(yawRad + halfAngle) * fovLen), false, false);
        }
        fovGeo.Freeze();
        dc.DrawGeometry(FovBrush, null, fovGeo);

        double pPulse = 0.5 + 0.5 * Math.Sin(_pulsePhase * Math.PI * 2.0);
        var pRingPen = new Pen(TrailBrush, 1.4);
        pRingPen.Freeze();
        dc.DrawEllipse(null, pRingPen, playerPt, 6 + pPulse * 5, 6 + pPulse * 5);
        dc.DrawEllipse(PlayerBrush, null, playerPt, 4.0, 4.0);

        // Top-left north compass & layer badge
        dc.Pop();
        string modeTag = usingZoom ? "追踪" : "全局";
        var badgeFt = MakeText($"N · L{snap.DisplayLayer} · {modeTag} · 开图 {snap.MapOpens}", 10.5, TextMutedBrush, dpi);
        dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(8, 8, badgeFt.Width + 12, badgeFt.Height + 4), 4, 4);
        dc.DrawText(badgeFt, new Point(14, 10));

        DrawFooterHud(dc, w, mapH, hudHeight, dpi);
    }

    private void DrawCenteredMessage(DrawingContext dc, double w, double mapH, double dpi, string title, string sub)
    {
        var tFt = MakeText(title, 12.5, TextPrimaryBrush, dpi, FontWeights.SemiBold);
        var sFt = MakeText(sub, 10.5, TextMutedBrush, dpi);
        dc.DrawText(tFt, new Point((w - tFt.Width) * 0.5, mapH * 0.5 - tFt.Height - 2));
        if (!CompactMode)
            dc.DrawText(sFt, new Point((w - sFt.Width) * 0.5, mapH * 0.5 + 4));
    }

    private void DrawFooterHud(DrawingContext dc, double w, double mapH, double hudHeight, double dpi)
    {
        dc.DrawRoundedRectangle(HudBgBrush, null, new Rect(4, mapH, w - 8, hudHeight - 4), 6, 6);

        var (headline, detail) = DescribeCurrentIntent();
        var activeDotBrush = IsActiveRun() ? TrailBrush : TextMutedBrush;
        dc.DrawEllipse(activeDotBrush, null, new Point(14, mapH + 14), 3.5, 3.5);

        var headFt = MakeText(headline, 11.5, TextPrimaryBrush, dpi, FontWeights.SemiBold, Math.Max(40, w - 32));
        dc.DrawText(headFt, new Point(23, mapH + 6));

        var subFt = MakeText(detail, 10.5, TextMutedBrush, dpi, FontWeights.Normal, Math.Max(40, w - 22));
        dc.DrawText(subFt, new Point(12, mapH + 24));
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

        string detail = string.Empty;
        if (Minimap is { } snap)
        {
            string pos = $"({snap.Pose.State.Col:F0},{snap.Pose.State.Row:F0})";
            string goal = !snap.PlannedPath.IsDefaultOrEmpty
                ? $" -> ({snap.PlannedPath[^1].Col:F0},{snap.PlannedPath[^1].Row:F0})"
                : string.Empty;
            string reason = !string.IsNullOrWhiteSpace(snap.NextAnchorReason)
                ? $" · {snap.NextAnchorReason}"
                : (!string.IsNullOrWhiteSpace(snap.StatusText) ? $" · {snap.StatusText}" : string.Empty);
            detail = $"{pos}{goal}{reason}";
        }
        else if (RunSnapshot is { } run && !string.IsNullOrWhiteSpace(run.ProgressText))
        {
            detail = run.ProgressText;
        }
        else
        {
            detail = "就绪 · 启动后实时显示路线与意图";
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

    private FormattedText MakeText(string text, double size, Brush brush, double dpi,
        FontWeight? weight = null, double maxWidth = double.PositiveInfinity)
    {
        var tf = weight.HasValue ? new Typeface(_typeface.FontFamily, FontStyles.Normal, weight.Value, FontStretches.Normal) : _typeface;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, size, brush, dpi);
        if (double.IsFinite(maxWidth))
        {
            ft.MaxTextWidth = maxWidth;
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        return ft;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
