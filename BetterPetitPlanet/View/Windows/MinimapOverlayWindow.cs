using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.View.Controls;

namespace BetterPetitPlanet.View.Windows;

/// <summary>
/// Transparent, click-through, capture-excluded bottom-left minimap HUD overlay hosting the 60fps
/// vector NavLiveRadarControl. Never steals focus from the game window and is excluded from screen
/// capture via WDA_EXCLUDEFROMCAPTURE.
/// </summary>
public sealed class MinimapOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private readonly NavLiveRadarControl _radar;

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
        Width = 248;
        Height = 286;

        _radar = new NavLiveRadarControl
        {
            CompactMode = true
        };
        Content = _radar;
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

    public void UpdateState(
        MinimapSnapshot? minimap,
        NavRunSnapshot? run,
        ImageSource? baseMap,
        string baseMapLabel,
        bool followPlayerZoom,
        double opacity)
    {
        if (!ReferenceEquals(_radar.BaseMapImage, baseMap))
            _radar.BaseMapImage = baseMap;
        if (!string.Equals(_radar.BaseMapLabel, baseMapLabel, StringComparison.Ordinal))
            _radar.BaseMapLabel = baseMapLabel;
        _radar.FollowPlayerZoom = followPlayerZoom;
        _radar.CardOpacity = opacity;
        _radar.Minimap = minimap;
        _radar.RunSnapshot = run;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
