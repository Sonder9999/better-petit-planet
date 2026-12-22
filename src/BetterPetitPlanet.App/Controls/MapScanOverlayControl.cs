using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace BetterPetitPlanet.App.Controls;

/// <summary>
/// 60fps eased scan-beam + corner reticle + floating status pill overlaid on MapScannerPage's
/// preview viewport while scanning. Zero CompositionTarget ticks when idle or hidden.
/// </summary>
public sealed class MapScanOverlayControl : FrameworkElement
{
    private static readonly Color GoldCore = Color.FromArgb(225, 244, 200, 93);
    private static readonly Color GoldMid = Color.FromArgb(95, 244, 200, 93);
    private static readonly Color GoldEdge = Color.FromArgb(0, 244, 200, 93);
    private static readonly SolidColorBrush BeamCoreBrush = Freeze(new SolidColorBrush(GoldCore));
    private static readonly SolidColorBrush ReticleBrush = Freeze(new SolidColorBrush(Color.FromArgb(150, 244, 200, 93)));
    private static readonly SolidColorBrush BadgeBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(222, 24, 21, 19)));
    private static readonly SolidColorBrush BadgeBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(155, 244, 200, 93)));
    private static readonly SolidColorBrush TextPrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush DotBrush = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));

    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private readonly Stopwatch _clock = new();
    private bool _subscribed;
    private double _elapsedSec;

    public static readonly DependencyProperty IsScanningProperty =
        DependencyProperty.Register(nameof(IsScanning), typeof(bool), typeof(MapScanOverlayControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnStateChanged));

    public static readonly DependencyProperty StageLabelProperty =
        DependencyProperty.Register(nameof(StageLabel), typeof(string), typeof(MapScanOverlayControl),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DetailLabelProperty =
        DependencyProperty.Register(nameof(DetailLabel), typeof(string), typeof(MapScanOverlayControl),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsScanning
    {
        get => (bool)GetValue(IsScanningProperty);
        set => SetValue(IsScanningProperty, value);
    }

    public string StageLabel
    {
        get => (string)GetValue(StageLabelProperty);
        set => SetValue(StageLabelProperty, value);
    }

    public string DetailLabel
    {
        get => (string)GetValue(DetailLabelProperty);
        set => SetValue(DetailLabelProperty, value);
    }

    public MapScanOverlayControl()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        IsVisibleChanged += (_, _) => SyncAnimation();
        Unloaded += (_, _) => StopAnimation();
    }

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MapScanOverlayControl ctrl) ctrl.SyncAnimation();
    }

    private void SyncAnimation()
    {
        if (IsVisible && IsScanning)
        {
            if (!_subscribed)
            {
                _clock.Restart();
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
        _clock.Stop();
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (!IsVisible || !IsScanning)
        {
            StopAnimation();
            return;
        }
        _elapsedSec = _clock.Elapsed.TotalSeconds;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (!IsScanning) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 48 || h < 48) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        // Bidirectional sinusoidal ease sweep (2.4s full cycle)
        double cycle = (_elapsedSec / 2.4) % 1.0;
        double dir = cycle < 0.5 ? 1.0 : -1.0;
        double u = cycle < 0.5 ? cycle * 2.0 : (1.0 - cycle) * 2.0;
        double eased = 0.5 - 0.5 * Math.Cos(u * Math.PI);
        double scanY = 10 + eased * Math.Max(1, h - 20);

        // Multi-stop luminous trail following sweep direction
        const double trailH = 44;
        var trailRect = dir > 0
            ? new Rect(0, Math.Max(0, scanY - trailH), w, Math.Min(trailH, scanY))
            : new Rect(0, scanY, w, Math.Min(trailH, h - scanY));
        if (trailRect.Height > 1)
        {
            var grad = new LinearGradientBrush
            {
                StartPoint = new Point(0, dir > 0 ? 0 : 1),
                EndPoint = new Point(0, dir > 0 ? 1 : 0)
            };
            grad.GradientStops.Add(new GradientStop(GoldEdge, 0.0));
            grad.GradientStops.Add(new GradientStop(GoldMid, 0.72));
            grad.GradientStops.Add(new GradientStop(GoldCore, 1.0));
            grad.Freeze();
            dc.DrawRectangle(grad, null, trailRect);
        }

        // Crisp glowing core beam
        var beamPen = new Pen(BeamCoreBrush, 1.6);
        beamPen.Freeze();
        dc.DrawLine(beamPen, new Point(0, scanY), new Point(w, scanY));

        // Subtle animated corner reticle ticks
        double pad = 10;
        double cl = 14 + 2.5 * Math.Sin(_elapsedSec * 3.2);
        var reticlePen = new Pen(ReticleBrush, 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        reticlePen.Freeze();
        DrawCorner(dc, reticlePen, pad, pad, cl, cl);
        DrawCorner(dc, reticlePen, w - pad, pad, -cl, cl);
        DrawCorner(dc, reticlePen, pad, h - pad, cl, -cl);
        DrawCorner(dc, reticlePen, w - pad, h - pad, -cl, -cl);

        // Bottom-left frosted status pill with expanding sonar ripple
        string text = string.IsNullOrWhiteSpace(DetailLabel) ? StageLabel : $"{StageLabel} · {DetailLabel}";
        if (string.IsNullOrWhiteSpace(text)) return;

        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            _typeface, 11.5, TextPrimaryBrush, dpi)
        {
            MaxTextWidth = Math.Max(80, w - 64),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        double pillW = ft.Width + 34;
        double pillH = ft.Height + 10;
        var pillRect = new Rect(14, h - pillH - 14, pillW, pillH);

        var borderPen = new Pen(BadgeBorderBrush, 1.0);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(BadgeBgBrush, borderPen, pillRect, 9, 9);

        var dotCenter = new Point(pillRect.X + 14, pillRect.Y + pillH * 0.5);
        double ripple = (_elapsedSec * 0.9) % 1.0;
        double rippleR = 3.2 + ripple * 6.5;
        byte rippleA = (byte)(155 * (1.0 - ripple));
        var ripplePen = new Pen(Freeze(new SolidColorBrush(Color.FromArgb(rippleA, 56, 189, 248))), 1.2);
        ripplePen.Freeze();
        dc.DrawEllipse(null, ripplePen, dotCenter, rippleR, rippleR);
        dc.DrawEllipse(DotBrush, null, dotCenter, 3.2, 3.2);
        dc.DrawText(ft, new Point(pillRect.X + 25, pillRect.Y + 5));
    }

    private static void DrawCorner(DrawingContext dc, Pen pen, double x, double y, double dx, double dy)
    {
        dc.DrawLine(pen, new Point(x, y), new Point(x + dx, y));
        dc.DrawLine(pen, new Point(x, y), new Point(x, y + dy));
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
