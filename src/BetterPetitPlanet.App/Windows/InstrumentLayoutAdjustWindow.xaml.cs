using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.App.Windows;

public partial class InstrumentLayoutAdjustWindow : Window
{
    private readonly UILocalization _text;
    private InstrumentOverlayLayoutConfig _layout;
    private readonly Action<InstrumentOverlayLayoutConfig>? _onPreviewChanged;

    public InstrumentOverlayLayoutConfig ResultLayout => _layout;

    public InstrumentLayoutAdjustWindow(
        UILocalization text,
        InstrumentOverlayLayoutConfig initialLayout,
        GameWindowSnapshot gameWindow,
        Action<InstrumentOverlayLayoutConfig>? onPreviewChanged = null)
    {
        _text = text;
        _layout = initialLayout.Sanitize();
        _onPreviewChanged = onPreviewChanged;

        InitializeComponent();

        if (gameWindow.CanCapture)
        {
            double dpiScale = gameWindow.DPIScale > 0 ? gameWindow.DPIScale : 1.0;
            Left = gameWindow.ClientScreenRect.X / dpiScale;
            Top = gameWindow.ClientScreenRect.Y / dpiScale;
            Width = Math.Max(480, gameWindow.ClientScreenRect.Width / dpiScale);
            Height = Math.Max(320, gameWindow.ClientScreenRect.Height / dpiScale);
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

        double judgeY = Math.Clamp(_layout.JudgementLine * height - JudgementThumb.Height / 2.0, 0, Math.Max(0, height - JudgementThumb.Height));
        JudgementThumb.Margin = new Thickness(0, judgeY, 0, 0);

        RedrawLaneGuides(width, height);
        var culture = _text.Culture;
        CoordsText.Text = _text.Get("UI.Instrument.Layout.Coordinates",
            ("x", _layout.X.ToString("P0", culture)), ("y", _layout.Y.ToString("P0", culture)),
            ("width", _layout.Width.ToString("P0", culture)), ("height", _layout.Height.ToString("P0", culture)),
            ("hitLine", _layout.JudgementLine.ToString("P0", culture)));
        _onPreviewChanged?.Invoke(_layout);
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
        _layout = (_layout with { X = nx, Y = ny }).Sanitize();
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

        _layout = (_layout with { X = x, Y = y, Width = width, Height = height }).Sanitize();
        ApplyVisualLayout();
    }

    private void OnJudgementThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        double regionH = Math.Max(1, TrackRegionBorder.ActualHeight);
        double nextJudge = Math.Clamp(_layout.JudgementLine + e.VerticalChange / regionH, 0.15, 0.98);
        _layout = (_layout with { JudgementLine = nextJudge }).Sanitize();
        ApplyVisualLayout();
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        _layout = new InstrumentOverlayLayoutConfig();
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
