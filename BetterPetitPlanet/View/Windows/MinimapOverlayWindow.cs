using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using BetterPetitPlanet.View.Controls;

namespace BetterPetitPlanet.View.Windows;

/// <summary>
/// Transparent, draggable, capture-excluded floating minimap HUD overlay hosting the 60fps
/// vector NavLiveRadarControl. Never steals focus from the game window (WS_EX_NOACTIVATE)
/// and is excluded from screen capture via WDA_EXCLUDEFROMCAPTURE.
/// Left-drag moves the HUD freely; double-click resets to the default position.
/// </summary>
public sealed class MinimapOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private readonly NavLiveRadarControl _radar;

    public bool IsDragging { get; private set; }
    public event Action<double, double>? DragCompleted;
    public event Action? ResetPositionRequested;

    public MinimapOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = true;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true;
        Cursor = Cursors.SizeAll;
        ToolTip = "左键拖动自由调整位置 · 双击恢复默认位置";
        Width = 248;
        Height = 286;

        _radar = new NavLiveRadarControl
        {
            CompactMode = true
        };
        Content = _radar;

        MouseLeftButtonDown += OnMouseLeftButtonDown;
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2)
        {
            ResetPositionRequested?.Invoke();
            e.Handled = true;
            return;
        }

        IsDragging = true;
        try
        {
            DragMove();
            DragCompleted?.Invoke(Left, Top);
        }
        catch
        {
            // Ignore transient DragMove cancellation if mouse button released immediately.
        }
        finally
        {
            IsDragging = false;
        }
        e.Handled = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        exStyle |= WsExToolWindow | WsExNoActivate;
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
