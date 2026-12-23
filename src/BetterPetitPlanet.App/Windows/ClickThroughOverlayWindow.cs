using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BetterPetitPlanet.App.Windows;

/// <summary>
/// Reusable transparent, click-through, non-activating, capture-excluded overlay window
/// with smooth cubic-eased fade transitions and Per-Monitor DPI client alignment.
/// </summary>
public abstract class ClickThroughOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private bool _targetVisible;

    protected ClickThroughOverlayWindow(bool interactive = false)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = interactive;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true;
        Opacity = 0;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        exStyle |= WsExToolWindow | WsExNoActivate;
        if (!IsHitTestVisible) exStyle |= WsExTransparent;
        SetWindowLongPtr(hwnd, GwlExStyle, new nint(exStyle));
        SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    public void AlignToPhysicalClient(Rectangle physicalRect)
    {
        if (physicalRect.Width <= 0 || physicalRect.Height <= 0)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        double left = physicalRect.X / scaleX;
        double top = physicalRect.Y / scaleY;
        double width = physicalRect.Width / scaleX;
        double height = physicalRect.Height / scaleY;

        SetBounds(left, top, width, height);
    }

    protected void SetBounds(double left, double top, double width, double height)
    {
        // WPF defaults to NaN before the first Show, so a delta alone never aligns the first frame.
        if (double.IsNaN(Left) || Math.Abs(Left - left) > 0.5) Left = left;
        if (double.IsNaN(Top) || Math.Abs(Top - top) > 0.5) Top = top;
        if (double.IsNaN(Width) || Math.Abs(Width - width) > 0.5) Width = width;
        if (double.IsNaN(Height) || Math.Abs(Height - height) > 0.5) Height = height;
    }

    public void ShowSmooth()
    {
        if (_targetVisible && IsVisible) return;
        _targetVisible = true;
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        FadeTo(1, 180, EasingMode.EaseOut);
    }

    public void HideSmooth()
    {
        if (!_targetVisible || !IsVisible) return;
        _targetVisible = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        FadeTo(0, 140, EasingMode.EaseIn);
    }

    private void FadeTo(double target, int milliseconds, EasingMode easing)
    {
        double from = Opacity;
        Opacity = target;
        var animation = new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = easing },
            FillBehavior = FillBehavior.Stop
        };
        if (target == 0) animation.Completed += OnFadeOutCompleted;
        BeginAnimation(OpacityProperty, animation);
    }

    private void OnFadeOutCompleted(object? sender, EventArgs e)
    {
        if (!_targetVisible && IsVisible) Hide();
    }

    protected override void OnClosed(EventArgs e)
    {
        BeginAnimation(OpacityProperty, null);
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowDisplayAffinity")]
    private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);
}
