using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Windows;

public partial class BlueprintMiniOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;

    private const double MinZoom = 1.0;
    private const double MaxZoom = 8.0;
    private const double ZoomStep = 1.2;

    private readonly BlueprintGuidePageViewModel _viewModel;
    private double _zoom = 1.0;
    private bool _isPanning;
    private Point _panStartScreen;
    private double _panStartTx;
    private double _panStartTy;

    public BlueprintMiniOverlayWindow(BlueprintGuidePageViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        SourceInitialized += (_, _) => ApplyClickThrough(_viewModel.MiniOverlayClickThrough);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SizeChanged += (_, _) => ClampTranslation();
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.IsMiniOverlayOpen = false;
            _viewModel.MiniOverlayClickThrough = false;
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BlueprintGuidePageViewModel.MiniOverlayClickThrough))
        {
            ApplyClickThrough(_viewModel.MiniOverlayClickThrough);
        }
        else if (e.PropertyName == nameof(BlueprintGuidePageViewModel.SelectedZone))
        {
            ResetZoom();
        }
    }

    private void ApplyClickThrough(bool enabled)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = GetWindowLong(hwnd, GwlExStyle);
        if (enabled)
            exStyle |= WsExTransparent;
        else
            exStyle &= ~WsExTransparent;
        _ = SetWindowLong(hwnd, GwlExStyle, exStyle);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
            return;

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ZoomIn_Click(object sender, RoutedEventArgs e) =>
        ApplyZoomAtCenter(_zoom * 1.35);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) =>
        ApplyZoomAtCenter(_zoom / 1.35);

    private void ResetZoom_Click(object sender, RoutedEventArgs e) => ResetZoom();

    private void OverlayViewport_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (OverlayImageControl.Source is null) return;
        double factor = e.Delta > 0 ? ZoomStep : 1.0 / ZoomStep;
        Point cursor = e.GetPosition(OverlayViewport);
        ApplyZoomAtPoint(_zoom * factor, cursor);
        e.Handled = true;
    }

    private void OverlayViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideToolbar(e.OriginalSource as DependencyObject))
            return;

        if (e.ClickCount == 2)
        {
            ResetZoom();
            e.Handled = true;
            return;
        }

        if (OverlayImageControl.Source is null) return;
        _isPanning = true;
        _panStartScreen = e.GetPosition(OverlayViewport);
        _panStartTx = OverlayTranslateTransform.X;
        _panStartTy = OverlayTranslateTransform.Y;
        OverlayViewport.Cursor = Cursors.Hand;
        OverlayViewport.CaptureMouse();
        e.Handled = true;
    }

    private void OverlayViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        OverlayViewport.Cursor = Cursors.Cross;
        OverlayViewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OverlayViewport_MouseMove(object sender, MouseEventArgs e)
    {
        Point pos = e.GetPosition(OverlayViewport);
        if (_isPanning && e.LeftButton == MouseButtonState.Pressed)
        {
            OverlayTranslateTransform.X = _panStartTx + (pos.X - _panStartScreen.X);
            OverlayTranslateTransform.Y = _panStartTy + (pos.Y - _panStartScreen.Y);
            ClampTranslation();
            return;
        }

        if (IsInsideToolbar(e.OriginalSource as DependencyObject))
        {
            HideHoverBanner();
            return;
        }

        UpdateHoverTooltip(pos);
    }

    private void OverlayViewport_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            OverlayViewport.Cursor = Cursors.Cross;
            OverlayViewport.ReleaseMouseCapture();
        }
        HideHoverBanner();
    }

    private void ApplyZoomAtCenter(double targetZoom)
    {
        Point center = new(OverlayViewport.ActualWidth * 0.5, OverlayViewport.ActualHeight * 0.5);
        ApplyZoomAtPoint(targetZoom, center);
    }

    private void ApplyZoomAtPoint(double targetZoom, Point viewportPos)
    {
        double nextZoom = Math.Clamp(targetZoom, MinZoom, MaxZoom);
        if (Math.Abs(nextZoom - _zoom) < 1e-4) return;

        double cx = OverlayViewport.ActualWidth * 0.5;
        double cy = OverlayViewport.ActualHeight * 0.5;
        double ratio = nextZoom / _zoom;

        OverlayTranslateTransform.X = (viewportPos.X - cx) * (1 - ratio) + OverlayTranslateTransform.X * ratio;
        OverlayTranslateTransform.Y = (viewportPos.Y - cy) * (1 - ratio) + OverlayTranslateTransform.Y * ratio;

        _zoom = nextZoom;
        OverlayScaleTransform.ScaleX = _zoom;
        OverlayScaleTransform.ScaleY = _zoom;
        ClampTranslation();
        UpdateZoomText();
    }

    private void ResetZoom()
    {
        _zoom = 1.0;
        OverlayScaleTransform.ScaleX = 1.0;
        OverlayScaleTransform.ScaleY = 1.0;
        OverlayTranslateTransform.X = 0.0;
        OverlayTranslateTransform.Y = 0.0;
        UpdateZoomText();
    }

    private void ClampTranslation()
    {
        double vw = OverlayViewport.ActualWidth;
        double vh = OverlayViewport.ActualHeight;
        if (vw <= 1 || vh <= 1) return;

        if (_zoom <= 1.01)
        {
            OverlayTranslateTransform.X = 0;
            OverlayTranslateTransform.Y = 0;
            return;
        }

        double maxTx = vw * (_zoom - 1.0) * 0.5 + 40;
        double maxTy = vh * (_zoom - 1.0) * 0.5 + 40;
        OverlayTranslateTransform.X = Math.Clamp(OverlayTranslateTransform.X, -maxTx, maxTx);
        OverlayTranslateTransform.Y = Math.Clamp(OverlayTranslateTransform.Y, -maxTy, maxTy);
    }

    private void UpdateZoomText()
    {
        OverlayZoomText.Text = $"{(int)Math.Round(_zoom * 100)}%";
    }

    private void UpdateHoverTooltip(Point viewportPos)
    {
        var diff = _viewModel.CurrentDiff;
        if (diff is null || OverlayImageControl.ActualWidth <= 1 || OverlayImageControl.ActualHeight <= 1)
        {
            HideHoverBanner();
            return;
        }

        var crop = _viewModel.MiniOverlayCropRect;
        int x0 = crop is { } c ? c.X : 0;
        int y0 = crop is { } c2 ? c2.Y : 0;
        int viewW = crop is { } c3 ? c3.Width : diff.Width;
        int viewH = crop is { } c4 ? c4.Height : diff.Height;

        GeneralTransform transform = OverlayViewport.TransformToDescendant(OverlayImageControl);
        Point imgPos = transform.Transform(viewportPos);

        if (imgPos.X < 0 || imgPos.Y < 0 ||
            imgPos.X >= OverlayImageControl.ActualWidth ||
            imgPos.Y >= OverlayImageControl.ActualHeight)
        {
            HideHoverBanner();
            return;
        }

        int gx = x0 + (int)Math.Floor(imgPos.X / OverlayImageControl.ActualWidth * viewW);
        int gy = y0 + (int)Math.Floor(imgPos.Y / OverlayImageControl.ActualHeight * viewH);

        string text = _viewModel.FormatOverlayHoverText(gx, gy);
        if (string.IsNullOrEmpty(text))
        {
            HideHoverBanner();
            return;
        }

        OverlayHoverText.Text = text;
        OverlayHoverBanner.Visibility = Visibility.Visible;
    }

    private void HideHoverBanner()
    {
        OverlayHoverBanner.Visibility = Visibility.Collapsed;
    }

    private bool IsInsideToolbar(DependencyObject? source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, OverlayZoomToolbar)) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is Button) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
