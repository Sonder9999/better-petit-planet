using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// Lightweight animated scanline + progress HUD overlaid on MapScannerPage's preview viewport while scanning.
/// Completely inactive (zero timer ticks) when IsScanning is false.
/// </summary>
public sealed class MapScanOverlayControl : FrameworkElement
{
    private static readonly SolidColorBrush BeamBrush = Freeze(new SolidColorBrush(Color.FromArgb(165, 244, 200, 93)));
    private static readonly SolidColorBrush BeamGlowBrush = Freeze(new SolidColorBrush(Color.FromArgb(42, 244, 200, 93)));
    private static readonly SolidColorBrush BadgeBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(208, 24, 21, 19)));
    private static readonly SolidColorBrush BadgeBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(140, 244, 200, 93)));
    private static readonly SolidColorBrush TextPrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(250, 247, 236)));
    private static readonly SolidColorBrush DotBrush = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));

    private readonly Typeface _typeface = new("Microsoft YaHei UI");
    private readonly DispatcherTimer _animTimer;
    private double _animPhase;

    public static readonly DependencyProperty IsScanningProperty =
        DependencyProperty.Register(nameof(IsScanning), typeof(bool), typeof(MapScanOverlayControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnIsScanningChanged));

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
        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(45)
        };
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible || !IsScanning)
            {
                _animTimer.Stop();
                return;
            }
            _animPhase = (_animPhase + 0.028) % 1.0;
            InvalidateVisual();
        };

        IsVisibleChanged += (_, _) => SyncTimer();
        Unloaded += (_, _) => _animTimer.Stop();
    }

    private static void OnIsScanningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MapScanOverlayControl ctrl) ctrl.SyncTimer();
    }

    private void SyncTimer()
    {
        if (IsVisible && IsScanning)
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
        if (!IsScanning) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double scanY = _animPhase * h;

        // Soft glowing scan band + crisp leading line
        dc.DrawRectangle(BeamGlowBrush, null, new Rect(0, Math.Max(0, scanY - 22), w, 22));
        var beamPen = new Pen(BeamBrush, 1.8);
        beamPen.Freeze();
        dc.DrawLine(beamPen, new Point(0, scanY), new Point(w, scanY));

        // Bottom-left floating status pill
        string text = string.IsNullOrWhiteSpace(DetailLabel) ? StageLabel : $"{StageLabel} · {DetailLabel}";
        if (string.IsNullOrWhiteSpace(text)) return;

        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            _typeface, 11.5, TextPrimaryBrush, dpi)
        {
            MaxTextWidth = Math.Max(80, w - 56),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        double pillW = ft.Width + 30;
        double pillH = ft.Height + 10;
        var pillRect = new Rect(12, h - pillH - 12, pillW, pillH);

        var borderPen = new Pen(BadgeBorderBrush, 1.0);
        borderPen.Freeze();
        dc.DrawRoundedRectangle(BadgeBgBrush, borderPen, pillRect, 8, 8);

        double pulse = 0.5 + 0.5 * Math.Sin(_animPhase * Math.PI * 4.0);
        dc.DrawEllipse(DotBrush, null, new Point(pillRect.X + 12, pillRect.Y + pillH * 0.5), 3.2 + pulse, 3.2 + pulse);
        dc.DrawText(ft, new Point(pillRect.X + 22, pillRect.Y + 5));
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
