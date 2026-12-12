using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Overlay;

namespace BetterPetitPlanet.View.Windows;

public partial class InstrumentLayoutAdjustWindow : Window
{
    private MusicOverlayLayoutConfig _layout;
    private readonly Action<MusicOverlayLayoutConfig>? _onPreviewChanged;

    public MusicOverlayLayoutConfig ResultLayout => CloneLayout(_layout);

    public InstrumentLayoutAdjustWindow(
        MusicOverlayLayoutConfig initialLayout,
        GameWindowState? gameWindow,
        Action<MusicOverlayLayoutConfig>? onPreviewChanged = null)
    {
        _layout = Sanitize(initialLayout);
        _onPreviewChanged = onPreviewChanged;

        InitializeComponent();

        if (gameWindow is { Exists: true })
        {
            var dip = gameWindow.DipBounds;
            Left = dip.X;
            Top = dip.Y;
            Width = Math.Max(480, dip.Width);
            Height = Math.Max(320, dip.Height);
        }
        else
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + area.Width * 0.08;
            Top = area.Top + area.Height * 0.08;
            Width = Math.Max(720, area.Width * 0.84);
            Height = Math.Max(460, area.Height * 0.84);
        }

        Loaded += (_, _) => ApplyVisualLayout();
        SizeChanged += (_, _) => ApplyVisualLayout();
    }

    private static MusicOverlayLayoutConfig CloneLayout(MusicOverlayLayoutConfig source) => new()
    {
        X = source.X,
        Y = source.Y,
        Width = source.Width,
        Height = source.Height,
        Scale = source.Scale,
        JudgementLine = source.JudgementLine
    };

    private static MusicOverlayLayoutConfig Sanitize(MusicOverlayLayoutConfig? source)
    {
        var s = source ?? new MusicOverlayLayoutConfig();
        double width = Math.Clamp(double.IsFinite(s.Width) ? s.Width : 1.0, 0.15, 1.0);
        double height = Math.Clamp(double.IsFinite(s.Height) ? s.Height : 0.78, 0.15, 1.0);
        double x = Math.Clamp(double.IsFinite(s.X) ? s.X : 0.0, 0.0, Math.Max(0.0, 1.0 - width));
        double y = Math.Clamp(double.IsFinite(s.Y) ? s.Y : 0.0, 0.0, Math.Max(0.0, 1.0 - height));
        double scale = Math.Clamp(double.IsFinite(s.Scale) ? s.Scale : 1.0, 0.5, 2.0);
        double judge = Math.Clamp(double.IsFinite(s.JudgementLine) ? s.JudgementLine : 0.95, 0.15, 0.98);
        return new MusicOverlayLayoutConfig
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Scale = scale,
            JudgementLine = judge
        };
    }

    private void ApplyVisualLayout()
    {
        double canvasW = Math.Max(1, ActualWidth);
        double canvasH = Math.Max(1, ActualHeight);

        double left = _layout.X * canvasW;
        double top = _layout.Y * canvasH;
        double width = _layout.Width * canvasW;
        double height = _layout.Height * canvasH;

        Canvas.SetLeft(TrackRegionBorder, left);
        Canvas.SetTop(TrackRegionBorder, top);
        TrackRegionBorder.Width = width;
        TrackRegionBorder.Height = height;

        double judgeY = Math.Clamp(
            _layout.JudgementLine * height - JudgementThumb.Height / 2.0,
            0,
            Math.Max(0, height - JudgementThumb.Height));
        JudgementThumb.Margin = new Thickness(0, judgeY, 0, 0);

        RedrawLaneGuides(width, height);
        var culture = CultureInfo.CurrentCulture;
        CoordsText.Text = string.Format(
            culture,
            "X {0:P0} · Y {1:P0} · 宽 {2:P0} · 高 {3:P0} · 判定线 {4:P0}",
            _layout.X, _layout.Y, _layout.Width, _layout.Height, _layout.JudgementLine);
        _onPreviewChanged?.Invoke(CloneLayout(_layout));
    }

    private void RedrawLaneGuides(double width, double height)
    {
        LanePreviewCanvas.Children.Clear();
        double laneAreaLeft = width * 0.14;
        double laneAreaWidth = width * 0.72;
        double judgeY = _layout.JudgementLine * height;
        var brush = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255));
        brush.Freeze();

        for (int i = 0; i < 7; i++)
        {
            double x = laneAreaLeft + laneAreaWidth * (i / 6.0);
            var line = new Line
            {
                X1 = x,
                Y1 = 12,
                X2 = x,
                Y2 = judgeY,
                Stroke = brush,
                StrokeThickness = i == 3 ? 1.8 : 1.0,
                StrokeDashArray = [4, 4]
            };
            LanePreviewCanvas.Children.Add(line);
        }
    }

    private void OnMoveThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        double w = Math.Max(1, ActualWidth);
        double h = Math.Max(1, ActualHeight);
        double nx = Math.Clamp(_layout.X + e.HorizontalChange / w, 0.0, Math.Max(0.0, 1.0 - _layout.Width));
        double ny = Math.Clamp(_layout.Y + e.VerticalChange / h, 0.0, Math.Max(0.0, 1.0 - _layout.Height));
        _layout.X = nx;
        _layout.Y = ny;
        _layout = Sanitize(_layout);
        ApplyVisualLayout();
    }

    private void OnResizeThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { Tag: string corner })
            return;

        double w = Math.Max(1, ActualWidth);
        double h = Math.Max(1, ActualHeight);
        double dx = e.HorizontalChange / w;
        double dy = e.VerticalChange / h;

        double x = _layout.X;
        double y = _layout.Y;
        double width = _layout.Width;
        double height = _layout.Height;

        if (corner.Contains('L'))
        {
            double maxDelta = width - 0.15;
            double clamped = Math.Clamp(dx, -x, maxDelta);
            x += clamped;
            width -= clamped;
        }
        if (corner.Contains('R'))
        {
            width = Math.Clamp(width + dx, 0.15, 1.0 - x);
        }
        if (corner.Contains('T'))
        {
            double maxDelta = height - 0.15;
            double clamped = Math.Clamp(dy, -y, maxDelta);
            y += clamped;
            height -= clamped;
        }
        if (corner.Contains('B'))
        {
            height = Math.Clamp(height + dy, 0.15, 1.0 - y);
        }

        _layout.X = x;
        _layout.Y = y;
        _layout.Width = width;
        _layout.Height = height;
        _layout = Sanitize(_layout);
        ApplyVisualLayout();
    }

    private void OnJudgementThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        double regionH = Math.Max(1, TrackRegionBorder.ActualHeight);
        _layout.JudgementLine = Math.Clamp(_layout.JudgementLine + e.VerticalChange / regionH, 0.15, 0.98);
        _layout = Sanitize(_layout);
        ApplyVisualLayout();
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        _layout = new MusicOverlayLayoutConfig();
        ApplyVisualLayout();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            DialogResult = true;
            Close();
        }
    }
}
