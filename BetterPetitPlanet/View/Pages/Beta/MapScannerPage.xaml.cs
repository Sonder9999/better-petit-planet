using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Pages.Beta;

public partial class MapScannerPage : Page
{
    private const double MinZoom = 0.5;
    private const double MaxZoom = 12.0;

    private readonly DispatcherTimer _resolutionPollTimer;
    private bool _isPanning;
    private Point _panStartMouse;
    private double _panStartX;
    private double _panStartY;

    public MapScannerPageViewModel ViewModel { get; }

    public MapScannerPage(MapScannerPageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        // Intercept wheel at page level (handledEventsToo: true) so nested WPF-UI ScrollViewers never swallow it
        AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(PageScrollViewer_PreviewMouseWheel), handledEventsToo: true);

        _resolutionPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _resolutionPollTimer.Tick += (_, _) => ViewModel.RefreshDetectedWindowResolution();
        Loaded += (_, _) =>
        {
            ViewModel.RefreshDetectedWindowResolution();
            _resolutionPollTimer.Start();
        };
        Unloaded += (_, _) => _resolutionPollTimer.Stop();
    }

    private void PageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!ViewModel.HasPreviewImage || !PreviewViewport.IsMouseOver) return;
        e.Handled = true;

        double factor = e.Delta > 0 ? 1.20 : 1.0 / 1.20;
        Point mousePos = e.GetPosition(PreviewViewport);
        ApplyZoomAroundPoint(factor, mousePos);
    }

    private void ApplyZoomAroundPoint(double factor, Point anchorInViewport)
    {
        double oldScale = PreviewScaleTransform.ScaleX;
        double newScale = Math.Clamp(oldScale * factor, MinZoom, MaxZoom);
        if (Math.Abs(newScale - oldScale) < 1e-4) return;

        double cx = anchorInViewport.X - PreviewViewport.ActualWidth * 0.5;
        double cy = anchorInViewport.Y - PreviewViewport.ActualHeight * 0.5;
        double ratio = newScale / oldScale;

        PreviewTranslateTransform.X = cx - (cx - PreviewTranslateTransform.X) * ratio;
        PreviewTranslateTransform.Y = cy - (cy - PreviewTranslateTransform.Y) * ratio;
        PreviewScaleTransform.ScaleX = newScale;
        PreviewScaleTransform.ScaleY = newScale;
        UpdateZoomIndicator(newScale);
    }

    private void PreviewViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!ViewModel.HasPreviewImage) return;
        if (IsInsideToolbar(e.OriginalSource as DependencyObject)) return;

        if (e.ClickCount == 2)
        {
            ResetPreviewTransform();
            e.Handled = true;
            return;
        }

        _isPanning = true;
        _panStartMouse = e.GetPosition(PreviewViewport);
        _panStartX = PreviewTranslateTransform.X;
        _panStartY = PreviewTranslateTransform.Y;
        PreviewViewport.Focus();
        PreviewViewport.CaptureMouse();
        e.Handled = true;
    }

    private void PreviewViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        PreviewViewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void PreviewViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _isPanning = false;
            PreviewViewport.ReleaseMouseCapture();
            return;
        }
        Point cur = e.GetPosition(PreviewViewport);
        PreviewTranslateTransform.X = _panStartX + (cur.X - _panStartMouse.X);
        PreviewTranslateTransform.Y = _panStartY + (cur.Y - _panStartMouse.Y);
        e.Handled = true;
    }

    private bool IsInsideToolbar(DependencyObject? source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, PreviewZoomToolbar)) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void ZoomInPreview_Click(object sender, RoutedEventArgs e) =>
        ApplyZoomAroundPoint(1.25, new Point(PreviewViewport.ActualWidth * 0.5, PreviewViewport.ActualHeight * 0.5));

    private void ZoomOutPreview_Click(object sender, RoutedEventArgs e) =>
        ApplyZoomAroundPoint(1.0 / 1.25, new Point(PreviewViewport.ActualWidth * 0.5, PreviewViewport.ActualHeight * 0.5));

    private void ResetPreviewZoom_Click(object sender, RoutedEventArgs e) => ResetPreviewTransform();

    private void ResetPreviewTransform()
    {
        PreviewScaleTransform.ScaleX = 1.0;
        PreviewScaleTransform.ScaleY = 1.0;
        PreviewTranslateTransform.X = 0.0;
        PreviewTranslateTransform.Y = 0.0;
        UpdateZoomIndicator(1.0);
    }

    private void UpdateZoomIndicator(double scale)
    {
        PreviewZoomText.Text = $"{Math.Round(scale * 100):F0}% · 滚轮缩放 / 拖拽移动";
    }
}
