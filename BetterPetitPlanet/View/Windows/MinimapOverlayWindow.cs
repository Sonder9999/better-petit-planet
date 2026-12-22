using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BetterPetitPlanet.View.Windows;

/// <summary>
/// Transparent, click-through, capture-excluded bottom-left minimap HUD overlay.
/// Never steals focus from the game window and is excluded from screen capture via WDA_EXCLUDEFROMCAPTURE.
/// </summary>
public sealed class MinimapOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private static readonly SolidColorBrush BorderBrushCard = Freeze(new SolidColorBrush(Color.FromArgb(110, 220, 235, 245)));
    private static readonly Pen CardBorderPen = Freeze(new Pen(BorderBrushCard, 1.0));
    private static readonly SolidColorBrush PillBg = Freeze(new SolidColorBrush(Color.FromArgb(185, 16, 22, 30)));
    private static readonly SolidColorBrush PillText = Freeze(new SolidColorBrush(Color.FromArgb(245, 240, 245, 250)));

    private readonly Typeface _badgeTypeface = new("Microsoft YaHei UI");
    private BitmapSource? _frame;
    private string _modeBadge = "全图";
    private string _layerBadge = "缓存";
    private double _cardOpacity = 0.92;

    public MinimapOverlayWindow()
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

        // Exclude HUD from capture so vision/localization pipelines never see the overlay.
        SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    public void UpdateFrame(BitmapSource? frame, string modeBadge, string layerBadge, double opacity)
    {
        _frame = frame;
        _modeBadge = string.IsNullOrWhiteSpace(modeBadge) ? "全图" : modeBadge;
        _layerBadge = string.IsNullOrWhiteSpace(layerBadge) ? "缓存" : layerBadge;
        _cardOpacity = double.IsFinite(opacity) ? Math.Clamp(opacity, 0.35, 1.0) : 0.92;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_frame is null) return;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 8 || h <= 8) return;

        byte bgAlpha = (byte)Math.Clamp((int)Math.Round(220 * _cardOpacity), 80, 240);
        var cardBg = new SolidColorBrush(Color.FromArgb(bgAlpha, 18, 22, 28));
        cardBg.Freeze();

        var outerRect = new Rect(0.5, 0.5, w - 1.0, h - 1.0);
        dc.DrawRoundedRectangle(cardBg, CardBorderPen, outerRect, 10, 10);

        const double inset = 4.0;
        var mapRect = new Rect(inset, inset, Math.Max(1.0, w - inset * 2), Math.Max(1.0, h - inset * 2));
        var clip = new RectangleGeometry(mapRect, 7, 7);
        clip.Freeze();

        dc.PushClip(clip);
        dc.PushOpacity(_cardOpacity);
        DrawUniformImage(dc, _frame, mapRect);
        dc.Pop();
        dc.Pop();

        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        DrawBadge(dc, _modeBadge, mapRect.Left + 6, mapRect.Bottom - 6, alignRight: false, dpiScale);
        DrawBadge(dc, _layerBadge, mapRect.Right - 6, mapRect.Bottom - 6, alignRight: true, dpiScale);
    }

    private static void DrawUniformImage(DrawingContext dc, BitmapSource image, Rect target)
    {
        double iw = image.PixelWidth;
        double ih = image.PixelHeight;
        if (iw <= 0 || ih <= 0) return;

        double scale = Math.Min(target.Width / iw, target.Height / ih);
        double dw = iw * scale;
        double dh = ih * scale;
        double dx = target.Left + (target.Width - dw) * 0.5;
        double dy = target.Top + (target.Height - dh) * 0.5;
        dc.DrawImage(image, new Rect(dx, dy, dw, dh));
    }

    private void DrawBadge(DrawingContext dc, string text, double anchorX, double bottomY, bool alignRight, double dpiScale)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            _badgeTypeface,
            10.5,
            PillText,
            dpiScale);

        double pw = ft.Width + 10;
        double ph = ft.Height + 3;
        double x = alignRight ? anchorX - pw : anchorX;
        double y = bottomY - ph;
        dc.DrawRoundedRectangle(PillBg, null, new Rect(x, y, pw, ph), 4, 4);
        dc.DrawText(ft, new Point(x + 5, y + 1.5));
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
