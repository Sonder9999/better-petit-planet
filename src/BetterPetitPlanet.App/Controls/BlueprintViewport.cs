using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.App.Pages;
using BetterPetitPlanet.Automation.Modules.BlueprintGuide;

namespace BetterPetitPlanet.App.Controls;

public interface IBlueprintViewportHost
{
    string Hover { set; }
    (int Width, int Height) Dimensions(bool mini);
    GridRect? HoverCell(int x, int y, bool mini);
}

/// <summary>Shared map transform for the guide and the cropped, independently pannable overlay.</summary>
public sealed class BlueprintViewport : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source),
        typeof(BitmapSource), typeof(BlueprintViewport), new FrameworkPropertyMetadata(null,
            FrameworkPropertyMetadataOptions.AffectsRender, OnSourceChanged));

    public BitmapSource? Source
    {
        get => (BitmapSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public bool Mini { get; set; }
    private IBlueprintViewportHost? Model => DataContext as IBlueprintViewportHost;
    private double _zoom = 1;
    private Vector _pan;
    private Point _last;
    private GridRect? _highlight;

    public BlueprintViewport()
    {
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        SizeChanged += (_, _) => ClampPan();
    }

    private static void OnSourceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (BlueprintViewport)sender;
        view._highlight = null;
        if (args.OldValue is not BitmapSource old || args.NewValue is not BitmapSource current ||
            old.PixelWidth != current.PixelWidth || old.PixelHeight != current.PixelHeight)
            view.FocusRegion(null);
    }

    private Rect ImageRect()
    {
        if (Source is not { } image) return Rect.Empty;
        double scale = Math.Min(ActualWidth / image.PixelWidth, ActualHeight / image.PixelHeight) * _zoom;
        double w = image.PixelWidth * scale, h = image.PixelHeight * scale;
        return new Rect((ActualWidth - w) / 2 + _pan.X, (ActualHeight - h) / 2 + _pan.Y, w, h);
    }

    protected override void OnRender(DrawingContext context)
    {
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (Source is null) return;
        Rect rect = ImageRect();
        context.DrawImage(Source, rect);
        if (_highlight is not { } box || Model is not { } model) return;
        var (w, h) = model.Dimensions(Mini);
        if (w == 0 || h == 0) return;
        double dx = rect.Width / w, dy = rect.Height / h;
        context.DrawRectangle(null, new Pen(Brushes.Cyan, 2),
            new Rect(rect.X + dx * box.X, rect.Y + dy * box.Y, dx * box.Width, dy * box.Height));
    }

    public void FocusRegion(GridRect? region)
    {
        _pan = default;
        _zoom = 1;
        if (region is { } box && Source is not null && ActualWidth > 0 && ActualHeight > 0 && Model is { } model)
        {
            var (w, h) = model.Dimensions(Mini);
            Rect rect = ImageRect();
            _zoom = Math.Clamp(Math.Min(ActualWidth * w / (rect.Width * (box.Width + 8)),
                ActualHeight * h / (rect.Height * (box.Height + 8))), 1, 14);
            _pan = new Vector((0.5 - (box.X + box.Width * 0.5) / w) * rect.Width * _zoom,
                (0.5 - (box.Y + box.Height * 0.5) / h) * rect.Height * _zoom);
        }
        ClampPan();
    }

    private void ClampPan()
    {
        Rect rect = ImageRect();
        double x = Math.Max(0, (rect.Width - ActualWidth) / 2);
        double y = Math.Max(0, (rect.Height - ActualHeight) / 2);
        _pan = new Vector(Math.Clamp(_pan.X, -x, x), Math.Clamp(_pan.Y, -y, y));
        InvalidateVisual();
    }

    public void Zoom(double factor, Point? anchor = null)
    {
        if (Source is null) return;
        double next = Math.Clamp(_zoom * factor, 1, 14);
        Vector offset = anchor is { } pt ? pt - new Point(ActualWidth / 2, ActualHeight / 2) : default;
        _pan = offset + (_pan - offset) * (next / _zoom);
        _zoom = next;
        ClampPan();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        Zoom(e.Delta > 0 ? 1.2 : 1 / 1.2, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { FocusRegion(null); return; }
        _last = e.GetPosition(this);
        CaptureMouse();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Source is null) return;
        var point = e.GetPosition(this);
        if (IsMouseCaptured)
        {
            _pan += point - _last;
            _last = point;
            ClampPan();
        }
        if (Model is not { } model) return;
        Rect rect = ImageRect();
        var (w, h) = model.Dimensions(Mini);
        var box = model.HoverCell((int)Math.Floor((point.X - rect.X) * w / rect.Width),
            (int)Math.Floor((point.Y - rect.Y) * h / rect.Height), Mini);
        if (box == _highlight) return;
        _highlight = box;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (Model is { } model) model.Hover = "";
        _highlight = null;
        InvalidateVisual();
    }
}
