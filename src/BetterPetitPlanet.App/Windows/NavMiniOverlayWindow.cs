using System.Drawing;
using System.Windows.Input;
using System.Windows.Media;
using BetterPetitPlanet.App.Controls;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Automation.Navigation.Contracts;

namespace BetterPetitPlanet.App.Windows;

/// <summary>
/// Non-activating, draggable path-planning radar. Positions are relative to free client space.
/// Inherits ClickThroughOverlayWindow for Per-Monitor DPI alignment, WDA_EXCLUDEFROMCAPTURE,
/// and smooth cubic fade transitions with zero duplicate Win32 P/Invoke.
/// </summary>
public sealed class NavMiniOverlayWindow : ClickThroughOverlayWindow
{
    private readonly NavLiveRadarControl _radar;

    private System.Windows.Rect _travel;
    private System.Windows.Point _anchor;
    public event Action<double?, double?>? PositionChanged;

    public NavMiniOverlayWindow(UILocalization? text = null) : base(interactive: true)
    {
        Width = 248;
        Height = 286;
        _radar = new NavLiveRadarControl(text);
        Content = _radar;
        Cursor = Cursors.SizeAll;
    }

    public NavLiveRadarControl Radar => _radar;

    public void UpdateState(NavigationLiveSnapshot? snapshot, ImageSource? baseMap, bool followPlayerZoom = true) =>
        _radar.UpdateState(snapshot, baseMap, followPlayerZoom);

    internal static double BottomReservedDip(LiveOverlayHudState? hud) =>
        LiveOverlayHudState.MarginDip + (hud is null ? 0 : hud.CapsuleHeightDip + 10);

    public void DockAtBottomLeft(Rectangle physicalClient, double bottomReservedDip,
        double? xRatio = null, double? yRatio = null)
    {
        if (physicalClient.Width <= 0 || physicalClient.Height <= 0)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        double clientLeft = physicalClient.X / sx;
        double clientTop = physicalClient.Y / sy;
        double clientW = physicalClient.Width / sx;
        double clientH = physicalClient.Height / sy;

        double availableHeight = clientH - 2 * LiveOverlayHudState.MarginDip;
        double radarW = Math.Min(Math.Clamp(clientW * 0.17, 216, 286),
            Math.Min(clientW - 2 * LiveOverlayHudState.MarginDip, availableHeight - 38));
        if (radarW < 1) return;
        double radarH = radarW + 38;
        _travel = new(clientLeft, clientTop, clientW - radarW, clientH - radarH);
        if (IsMouseCaptured)
        {
            SetBounds(Math.Clamp(Left, _travel.Left, _travel.Right),
                Math.Clamp(Top, _travel.Top, _travel.Bottom), radarW, radarH);
            return;
        }
        double x = LiveOverlayHudState.MarginDip;
        double y = Math.Max(x, _travel.Height - Math.Max(bottomReservedDip, Math.Max(180, clientH * .22)));
        if (xRatio is double rx && yRatio is double ry && double.IsFinite(rx) && double.IsFinite(ry))
        {
            x = Math.Clamp(rx, 0, 1) * _travel.Width;
            y = Math.Clamp(ry, 0, 1) * _travel.Height;
        }
        SetBounds(clientLeft + x, clientTop + y, radarW, radarH);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount >= 2)
        {
            PositionChanged?.Invoke(null, null);
            return;
        }
        _anchor = e.GetPosition(this);
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            ReleaseMouseCapture();
            return;
        }
        var delta = e.GetPosition(this) - _anchor;
        Left = Math.Clamp(Left + delta.X, _travel.Left, _travel.Right);
        Top = Math.Clamp(Top + delta.Y, _travel.Top, _travel.Bottom);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        e.Handled = true;
        ReleaseMouseCapture();
        PositionChanged?.Invoke((Left - _travel.Left) / Math.Max(1, _travel.Width),
            (Top - _travel.Top) / Math.Max(1, _travel.Height));
    }
}
