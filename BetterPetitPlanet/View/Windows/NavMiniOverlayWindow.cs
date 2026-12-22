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
/// Transparent, click-through, capture-excluded mini radar window docked at the bottom-left
/// corner of the game client area during live navigation runs.
/// </summary>
public sealed class NavMiniOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private readonly NavLiveRadarControl _radar;

    public NavMiniOverlayWindow()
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
        SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    public void UpdateState(MinimapSnapshot? minimap, NavRunSnapshot? run, ImageSource? baseMap = null,
        string? baseMapLabel = null, bool followPlayerZoom = true)
    {
        if (baseMap is not null || !ReferenceEquals(_radar.BaseMapImage, baseMap))
            _radar.BaseMapImage = baseMap;
        if (baseMapLabel is not null)
            _radar.BaseMapLabel = baseMapLabel;
        _radar.FollowPlayerZoom = followPlayerZoom;
        _radar.Minimap = minimap;
        _radar.RunSnapshot = run;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowDisplayAffinity")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
