using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

        _resolutionPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _resolutionPollTimer.Tick += (_, _) => ViewModel.RefreshDetectedWindowResolution();
        Loaded += (_, _) =>
        {
            ViewModel.RefreshDetectedWindowResolution();
            _resolutionPollTimer.Start();
        };
        Unloaded += (_, _) => _resolutionPollTimer.Stop();
    }

    private void PreviewViewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!ViewModel.HasPreviewImage) return;
        e.Handled = true;

        double oldScale = PreviewScaleTransform.ScaleX;
        double factor = e.Delta > 0 ? 1.18 : 1.0 / 1.18;
        double newScale = Math.Clamp(oldScale * factor, MinZoom, MaxZoom);
        if (Math.Abs(newScale - oldScale) < 1e-4) return;

        // Zoom around the cursor relative to the viewport center
        Point mousePos = e.GetPosition(PreviewViewport);
        double cx = mousePos.X - PreviewViewport.ActualWidth * 0.5;
        double cy = mousePos.Y - PreviewViewport.ActualHeight * 0.5;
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
        PreviewViewport.CaptureMouse();
    }

    private void PreviewViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        PreviewViewport.ReleaseMouseCapture();
    }

    private void PreviewViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        Point cur = e.GetPosition(PreviewViewport);
        PreviewTranslateTransform.X = _panStartX + (cur.X - _panStartMouse.X);
        PreviewTranslateTransform.Y = _panStartY + (cur.Y - _panStartMouse.Y);
    }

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
