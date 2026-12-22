using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Beta;

namespace BetterPetitPlanet.View.Windows;

/// <summary>
/// Transparent, click-through, capture-excluded overlay window that renders
/// normalized VisionOverlayBox rectangles with tech corner brackets and subtle pulse directly over the game client area.
/// </summary>
public sealed class VisionOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private IReadOnlyList<VisionOverlayBox> _boxes = Array.Empty<VisionOverlayBox>();
    private readonly Dictionary<string, (SolidColorBrush Stroke, SolidColorBrush Fill, SolidColorBrush Glow)> _brushCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Typeface _labelTypeface = new("Microsoft YaHei UI");
    private readonly DispatcherTimer _animTimer;
    private double _animPhase;

    public VisionOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true;

        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible || _boxes.Count == 0)
            {
                _animTimer.Stop();
                return;
            }
            _animPhase = (_animPhase + 0.05) % 1.0;
            InvalidateVisual();
        };

        IsVisibleChanged += (_, _) => UpdateAnimTimer();
        Closed += (_, _) => _animTimer.Stop();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        exStyle |= WsExToolWindow | WsExNoActivate | WsExTransparent;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle));

        // Exclude this overlay from CopyFromScreen / PrintWindow so detectors never see their own boxes.
        SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    public void UpdateBoxes(IReadOnlyList<VisionOverlayBox> boxes)
    {
        _boxes = boxes ?? Array.Empty<VisionOverlayBox>();
        UpdateAnimTimer();
        InvalidateVisual();
    }

    private void UpdateAnimTimer()
    {
        if (IsVisible && _boxes.Count > 0)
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
        if (_boxes.Count == 0) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double pulse = 0.5 + 0.5 * Math.Sin(_animPhase * Math.PI * 2.0);

        foreach (var box in _boxes)
        {
            double x = Math.Clamp(box.LeftPercent, 0, 1) * w;
            double y = Math.Clamp(box.TopPercent, 0, 1) * h;
            double bw = Math.Clamp(box.WidthPercent, 0, 1) * w;
            double bh = Math.Clamp(box.HeightPercent, 0, 1) * h;
            if (bw < 2 || bh < 2) continue;

            var (stroke, fill, glow) = GetBrushes(box.ColorHex);
            var rect = new Rect(x, y, bw, bh);

            var borderPen = new Pen(stroke, box.IsDashed ? 1.4 : 1.5);
            if (box.IsDashed)
            {
                borderPen.DashStyle = new DashStyle(new double[] { 4, 3 }, _animPhase * 7.0);
            }
            borderPen.Freeze();

            dc.DrawRectangle(fill, borderPen, rect);

            // Tech corner brackets
            double cl = Math.Clamp(Math.Min(bw, bh) * 0.24, 6, 20);
            var cornerPen = new Pen(stroke, 2.4 + pulse * 0.6)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            cornerPen.Freeze();

            dc.DrawLine(cornerPen, new Point(x, y), new Point(x + cl, y));
            dc.DrawLine(cornerPen, new Point(x, y), new Point(x, y + cl));
            dc.DrawLine(cornerPen, new Point(x + bw, y), new Point(x + bw - cl, y));
            dc.DrawLine(cornerPen, new Point(x + bw, y), new Point(x + bw, y + cl));
            dc.DrawLine(cornerPen, new Point(x, y + bh), new Point(x + cl, y + bh));
            dc.DrawLine(cornerPen, new Point(x, y + bh), new Point(x, y + bh - cl));
            dc.DrawLine(cornerPen, new Point(x + bw, y + bh), new Point(x + bw - cl, y + bh));
            dc.DrawLine(cornerPen, new Point(x + bw, y + bh), new Point(x + bw, y + bh - cl));

            // Animated horizontal scanline inside solid active target boxes
            if (!box.IsDashed && bh >= 24)
            {
                double scanY = y + _animPhase * bh;
                var scanPen = new Pen(glow, 1.4);
                scanPen.Freeze();
                dc.DrawLine(scanPen, new Point(x + 2, scanY), new Point(x + bw - 2, scanY));
            }

            if (!string.IsNullOrWhiteSpace(box.Label))
            {
                var ft = new FormattedText(
                    box.Label,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    _labelTypeface,
                    11,
                    Brushes.White,
                    dpiScale);

                double labelW = ft.Width + 10;
                double labelH = ft.Height + 3;
                double labelY = y - labelH - 2 >= 0 ? y - labelH - 2 : y + 2;

                var bgBrush = new SolidColorBrush(Color.FromArgb(205, 20, 18, 17));
                bgBrush.Freeze();
                var pillPen = new Pen(stroke, 1.0);
                pillPen.Freeze();
                dc.DrawRoundedRectangle(bgBrush, pillPen, new Rect(x, labelY, labelW, labelH), 4, 4);
                dc.DrawText(ft, new Point(x + 5, labelY + 1.5));
            }
        }
    }

    private (SolidColorBrush Stroke, SolidColorBrush Fill, SolidColorBrush Glow) GetBrushes(string? hex)
    {
        string key = string.IsNullOrWhiteSpace(hex) ? "#22C55E" : hex;
        if (_brushCache.TryGetValue(key, out var cached))
            return cached;

        Color color;
        try
        {
            color = (Color)ColorConverter.ConvertFromString(key);
        }
        catch
        {
            color = Color.FromRgb(0x22, 0xC5, 0x5E);
        }

        var stroke = new SolidColorBrush(color);
        var fill = new SolidColorBrush(Color.FromArgb(30, color.R, color.G, color.B));
        var glow = new SolidColorBrush(Color.FromArgb(145, color.R, color.G, color.B));
        stroke.Freeze();
        fill.Freeze();
        glow.Freeze();
        var tuple = (stroke, fill, glow);
        _brushCache[key] = tuple;
        return tuple;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowDisplayAffinity")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
