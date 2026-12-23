using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BetterPetitPlanet.App.Controls;

/// <summary>Zoomable and pannable image viewport for stitched map previews (wheel zoom, drag pan, double-click reset).</summary>
public sealed class ZoomableImageControl : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source),
        typeof(BitmapSource), typeof(ZoomableImageControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSourceChanged));

    public BitmapSource? Source
    {
        get => (BitmapSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    private double _zoom = 1.0;
    private Vector _pan;
    private Point _dragStart;
    private bool _dragging;

    public ZoomableImageControl()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = Cursors.Hand;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        SizeChanged += (_, _) => ClampPan();
    }

    public void ResetView()
    {
        _zoom = 1.0;
        _pan = default;
        InvalidateVisual();
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ZoomableImageControl ctrl)
            ctrl.ResetView();
    }

    private Rect ImageRect()
    {
        if (Source is not { } image || ActualWidth <= 0 || ActualHeight <= 0 || image.PixelWidth <= 0 || image.PixelHeight <= 0)
            return Rect.Empty;
        double baseScale = Math.Min(ActualWidth / image.PixelWidth, ActualHeight / image.PixelHeight);
        double scale = baseScale * _zoom;
        double w = image.PixelWidth * scale;
        double h = image.PixelHeight * scale;
        return new Rect((ActualWidth - w) / 2.0 + _pan.X, (ActualHeight - h) / 2.0 + _pan.Y, w, h);
    }

    private void ClampPan()
    {
        if (Source is not { } image || ActualWidth <= 0 || ActualHeight <= 0)
        {
            _pan = default;
            return;
        }
        double baseScale = Math.Min(ActualWidth / image.PixelWidth, ActualHeight / image.PixelHeight);
        double w = image.PixelWidth * baseScale * _zoom;
        double h = image.PixelHeight * baseScale * _zoom;
        double maxX = Math.Max(0, (w - ActualWidth) / 2.0);
        double maxY = Math.Max(0, (h - ActualHeight) / 2.0);
        _pan = new Vector(Math.Clamp(_pan.X, -maxX, maxX), Math.Clamp(_pan.Y, -maxY, maxY));
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (Source is not { } image)
            return;
        var rect = ImageRect();
        if (!rect.IsEmpty)
            dc.DrawImage(image, rect);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Source is null || ActualWidth <= 0 || ActualHeight <= 0)
            return;
        double oldZoom = _zoom;
        double factor = e.Delta > 0 ? 1.22 : 1.0 / 1.22;
        double newZoom = Math.Clamp(oldZoom * factor, 1.0, 12.0);
        if (Math.Abs(newZoom - oldZoom) < 1e-4)
            return;

        Point cursor = e.GetPosition(this);
        Point center = new(ActualWidth / 2.0, ActualHeight / 2.0);
        Vector rel = cursor - center - _pan;
        double ratio = newZoom / oldZoom;
        _zoom = newZoom;
        _pan = (cursor - center) - rel * ratio;
        ClampPan();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Source is null)
            return;
        if (e.ClickCount >= 2)
        {
            ResetView();
            e.Handled = true;
            return;
        }
        _dragging = true;
        _dragStart = e.GetPosition(this);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_dragging || !IsMouseCaptured)
            return;
        Point cur = e.GetPosition(this);
        _pan += cur - _dragStart;
        _dragStart = cur;
        ClampPan();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_dragging)
            return;
        _dragging = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }
}
