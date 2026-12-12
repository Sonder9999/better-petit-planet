using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BetterPetitPlanet.GameTask.BlueprintGuide;
using BetterPetitPlanet.View.Windows;
using BetterPetitPlanet.ViewModel;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class BlueprintGuidePage : Page
{
    private const double MinZoom = 0.75;
    private const double MaxZoom = 14.0;

    private BlueprintMiniOverlayWindow? _miniOverlay;
    private bool _isPanning;
    private Point _panStartMouse;
    private double _panStartX;
    private double _panStartY;

    public BlueprintGuidePageViewModel ViewModel { get; }

    public BlueprintGuidePage(BlueprintGuidePageViewModel viewModel, MainWindowViewModel mainWindowViewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        ViewModel.FocusZoneRequested += OnFocusZoneRequested;
        ViewModel.FocusRectRequested += OnFocusRectRequested;
        ViewModel.ResetViewRequested += (_, _) => ResetTransform();
        ViewModel.MiniOverlayToggleRequested += OnMiniOverlayToggleRequested;
        ViewModel.NavigateHomeRequested += (_, _) => mainWindowViewModel.NavigateByKeyCommand.Execute("Home");
        ViewModel.HighlightOverlayChanged += (_, _) => UpdateWaterBodyHighlightBox();
        DiffViewport.SizeChanged += (_, _) => UpdateWaterBodyHighlightBox();
    }

    private void ZoneListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source)
        {
            DependencyObject? current = source;
            while (current is not null && current is not ListBoxItem)
            {
                current = VisualTreeHelper.GetParent(current);
            }

            if (current is ListBoxItem { DataContext: BlueprintZoneItem zone })
            {
                ViewModel.FocusZoneCommand.Execute(zone);
            }
        }
    }

    private void WaterBodyListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source)
        {
            DependencyObject? current = source;
            while (current is not null && current is not ListBoxItem)
            {
                current = VisualTreeHelper.GetParent(current);
            }

            if (current is ListBoxItem { DataContext: WaterBodyOverlayItem wb })
            {
                ViewModel.FocusWaterBodyCommand.Execute(wb);
            }
        }
    }

    private void OnMiniOverlayToggleRequested(object? sender, bool shouldOpen)
    {
        if (shouldOpen)
        {
            if (_miniOverlay is null)
            {
                _miniOverlay = new BlueprintMiniOverlayWindow(ViewModel);
                _miniOverlay.Closed += (_, _) =>
                {
                    _miniOverlay = null;
                    ViewModel.IsMiniOverlayOpen = false;
                };
                _miniOverlay.Show();
                ViewModel.IsMiniOverlayOpen = true;
            }
            else
            {
                _miniOverlay.Activate();
            }
        }
        else if (_miniOverlay is not null)
        {
            _miniOverlay.Close();
            _miniOverlay = null;
            ViewModel.IsMiniOverlayOpen = false;
        }
    }

    private void OnFocusZoneRequested(object? sender, BlueprintZoneItem zone)
    {
        OnFocusRectRequested(sender, new GridRect(zone.MinX, zone.MinY, zone.Width, zone.Height));
    }

    private void OnFocusRectRequested(object? sender, GridRect rect)
    {
        int gridW = ViewModel.ActiveGridWidth;
        int gridH = ViewModel.ActiveGridHeight;
        if (gridW <= 0 || gridH <= 0 || DiffViewport.ActualWidth <= 20 || DiffViewport.ActualHeight <= 20)
            return;

        double padX = Math.Max(12, rect.Width + 10);
        double padY = Math.Max(12, rect.Height + 10);
        double targetScale = Math.Min(gridW / padX, gridH / padY);
        double clampedScale = Math.Clamp(targetScale, 1.5, 8.0);

        var (baseW, baseH, _, _) = GetUnscaledImageMetrics();
        if (baseW <= 0 || baseH <= 0) return;

        double normX = ((rect.X + rect.Width * 0.5) / gridW) - 0.5;
        double normY = ((rect.Y + rect.Height * 0.5) / gridH) - 0.5;

        DiffScaleTransform.ScaleX = clampedScale;
        DiffScaleTransform.ScaleY = clampedScale;
        DiffTranslateTransform.X = -normX * baseW * clampedScale;
        DiffTranslateTransform.Y = -normY * baseH * clampedScale;
        UpdateZoomText(clampedScale);
        UpdateWaterBodyHighlightBox();
    }

    private void DiffViewport_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!ViewModel.HasDiffImage) return;
        e.Handled = true;
        double factor = e.Delta > 0 ? 1.22 : 1.0 / 1.22;
        ApplyZoomAroundPoint(factor, e.GetPosition(DiffViewport));
    }

    private void DiffViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!ViewModel.HasDiffImage) return;
        if (IsInsideToolbar(e.OriginalSource as DependencyObject)) return;

        if (e.ClickCount == 2)
        {
            ResetTransform();
            e.Handled = true;
            return;
        }

        _isPanning = true;
        _panStartMouse = e.GetPosition(DiffViewport);
        _panStartX = DiffTranslateTransform.X;
        _panStartY = DiffTranslateTransform.Y;
        DiffViewport.Focus();
        DiffViewport.CaptureMouse();
        e.Handled = true;
    }

    private void DiffViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        DiffViewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void DiffViewport_MouseMove(object sender, MouseEventArgs e)
    {
        Point cur = e.GetPosition(DiffViewport);

        if (_isPanning)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _isPanning = false;
                DiffViewport.ReleaseMouseCapture();
                return;
            }
            DiffTranslateTransform.X = _panStartX + (cur.X - _panStartMouse.X);
            DiffTranslateTransform.Y = _panStartY + (cur.Y - _panStartMouse.Y);
            UpdateWaterBodyHighlightBox();
            e.Handled = true;
            return;
        }

        UpdateHoverFromViewportPoint(cur);
    }

    private void DiffViewport_MouseLeave(object sender, MouseEventArgs e)
    {
        ViewModel.ClearHoverCell();
    }

    private void UpdateHoverFromViewportPoint(Point ptInViewport)
    {
        int gridW = ViewModel.ActiveGridWidth;
        int gridH = ViewModel.ActiveGridHeight;
        if (gridW <= 0 || gridH <= 0 || !ViewModel.HasDiffImage) return;

        var (baseW, baseH, centerX, centerY) = GetUnscaledImageMetrics();
        if (baseW <= 0 || baseH <= 0) return;

        double scale = DiffScaleTransform.ScaleX;
        double localX = (ptInViewport.X - centerX - DiffTranslateTransform.X) / scale + baseW * 0.5;
        double localY = (ptInViewport.Y - centerY - DiffTranslateTransform.Y) / scale + baseH * 0.5;

        int gx = (int)Math.Floor(localX / baseW * gridW);
        int gy = (int)Math.Floor(localY / baseH * gridH);
        ViewModel.UpdateHoverCell(gx, gy);
    }

    private void UpdateWaterBodyHighlightBox()
    {
        var wb = ViewModel.ActiveHighlightWaterBody;
        int gridW = ViewModel.ActiveGridWidth;
        int gridH = ViewModel.ActiveGridHeight;
        if (wb is null || !ViewModel.IsLiveCacheView || !ViewModel.HasDiffImage || gridW <= 0 || gridH <= 0)
        {
            WaterBodyHighlightRect.Visibility = Visibility.Collapsed;
            return;
        }

        var (baseW, baseH, centerX, centerY) = GetUnscaledImageMetrics();
        if (baseW <= 0 || baseH <= 0)
        {
            WaterBodyHighlightRect.Visibility = Visibility.Collapsed;
            return;
        }

        double scale = DiffScaleTransform.ScaleX;
        double leftLocal = (wb.MinX / (double)gridW) * baseW;
        double topLocal = (wb.MinY / (double)gridH) * baseH;
        double widthLocal = (wb.Width / (double)gridW) * baseW;
        double heightLocal = (wb.Height / (double)gridH) * baseH;

        double leftViewport = centerX + DiffTranslateTransform.X + (leftLocal - baseW * 0.5) * scale;
        double topViewport = centerY + DiffTranslateTransform.Y + (topLocal - baseH * 0.5) * scale;
        double widthViewport = Math.Max(4.0, widthLocal * scale);
        double heightViewport = Math.Max(4.0, heightLocal * scale);

        Canvas.SetLeft(WaterBodyHighlightRect, leftViewport);
        Canvas.SetTop(WaterBodyHighlightRect, topViewport);
        WaterBodyHighlightRect.Width = widthViewport;
        WaterBodyHighlightRect.Height = heightViewport;
        WaterBodyHighlightRect.Visibility = Visibility.Visible;
    }

    private (double BaseW, double BaseH, double CenterX, double CenterY) GetUnscaledImageMetrics()
    {
        double vw = DiffViewport.ActualWidth;
        double vh = DiffViewport.ActualHeight;
        var bmp = ViewModel.DiffImage;
        if (bmp is null || vw <= 16 || vh <= 16) return (0, 0, vw * 0.5, vh * 0.5);

        double availW = Math.Max(1, vw - 16);
        double availH = Math.Max(1, vh - 16);
        double aspect = bmp.PixelWidth / (double)bmp.PixelHeight;
        double baseW, baseH;
        if (availW / availH > aspect)
        {
            baseH = availH;
            baseW = baseH * aspect;
        }
        else
        {
            baseW = availW;
            baseH = baseW / aspect;
        }

        return (baseW, baseH, vw * 0.5, vh * 0.5);
    }

    private void ApplyZoomAroundPoint(double factor, Point anchor)
    {
        double oldScale = DiffScaleTransform.ScaleX;
        double newScale = Math.Clamp(oldScale * factor, MinZoom, MaxZoom);
        if (Math.Abs(newScale - oldScale) < 1e-4) return;

        double cx = anchor.X - DiffViewport.ActualWidth * 0.5;
        double cy = anchor.Y - DiffViewport.ActualHeight * 0.5;
        double ratio = newScale / oldScale;

        DiffTranslateTransform.X = cx - (cx - DiffTranslateTransform.X) * ratio;
        DiffTranslateTransform.Y = cy - (cy - DiffTranslateTransform.Y) * ratio;
        DiffScaleTransform.ScaleX = newScale;
        DiffScaleTransform.ScaleY = newScale;
        UpdateZoomText(newScale);
        UpdateWaterBodyHighlightBox();
    }

    private bool IsInsideToolbar(DependencyObject? source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, DiffZoomToolbar)) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) =>
        ApplyZoomAroundPoint(1.25, new Point(DiffViewport.ActualWidth * 0.5, DiffViewport.ActualHeight * 0.5));

    private void ZoomOut_Click(object sender, RoutedEventArgs e) =>
        ApplyZoomAroundPoint(1.0 / 1.25, new Point(DiffViewport.ActualWidth * 0.5, DiffViewport.ActualHeight * 0.5));

    private void ResetZoom_Click(object sender, RoutedEventArgs e) => ResetTransform();

    private void ResetTransform()
    {
        DiffScaleTransform.ScaleX = 1.0;
        DiffScaleTransform.ScaleY = 1.0;
        DiffTranslateTransform.X = 0.0;
        DiffTranslateTransform.Y = 0.0;
        UpdateZoomText(1.0);
        UpdateWaterBodyHighlightBox();
    }

    private void UpdateZoomText(double scale) =>
        DiffZoomText.Text = $"{Math.Round(scale * 100):F0}% · 滚轮缩放 / 拖拽";
}
