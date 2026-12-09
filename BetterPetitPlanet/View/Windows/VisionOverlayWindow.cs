using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BetterPetitPlanet.Core.Beta;

namespace BetterPetitPlanet.View.Windows;

/// <summary>
/// Transparent, click-through, capture-excluded overlay window that renders
/// normalized VisionOverlayBox rectangles directly over the game client area.
/// </summary>
public sealed class VisionOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private IReadOnlyList<VisionOverlayBox> _boxes = Array.Empty<VisionOverlayBox>();
    private readonly Dictionary<string, Brush> _brushCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Typeface _labelTypeface = new("Microsoft YaHei UI");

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
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_boxes.Count == 0) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        foreach (var box in _boxes)
        {
            double x = Math.Clamp(box.LeftPercent, 0, 1) * w;
            double y = Math.Clamp(box.TopPercent, 0, 1) * h;
            double bw = Math.Clamp(box.WidthPercent, 0, 1) * w;
            double bh = Math.Clamp(box.HeightPercent, 0, 1) * h;
            if (bw < 2 || bh < 2) continue;

            var brush = GetBrush(box.ColorHex);
            var pen = new Pen(brush, 1.8);
            if (box.IsDashed)
            {
                pen.DashStyle = new DashStyle(new double[] { 4, 3 }, 0);
            }
            pen.Freeze();

            dc.DrawRectangle(null, pen, new Rect(x, y, bw, bh));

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

                double labelW = ft.Width + 8;
                double labelH = ft.Height + 2;
                double labelY = y - labelH >= 0 ? y - labelH : y;

                var bgBrush = new SolidColorBrush(Color.FromArgb(190, 24, 24, 28));
                bgBrush.Freeze();
                dc.DrawRoundedRectangle(bgBrush, null, new Rect(x, labelY, labelW, labelH), 3, 3);
                dc.DrawText(ft, new Point(x + 4, labelY + 1));
            }
        }
    }

    private Brush GetBrush(string? hex)
    {
        string key = string.IsNullOrWhiteSpace(hex) ? "#22C55E" : hex;
        if (_brushCache.TryGetValue(key, out var cached))
            return cached;

        try
        {
            var color = (Color)ColorConverter.ConvertFromString(key);
            var b = new SolidColorBrush(color);
            b.Freeze();
            _brushCache[key] = b;
            return b;
        }
        catch
        {
            return Brushes.LimeGreen;
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
