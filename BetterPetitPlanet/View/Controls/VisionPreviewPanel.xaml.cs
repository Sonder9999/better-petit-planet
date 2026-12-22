using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BetterPetitPlanet.Core.Beta;

namespace BetterPetitPlanet.View.Controls;

public partial class VisionPreviewPanel : UserControl
{
    private static readonly SolidColorBrush LabelBackdropBrush = Freeze(new SolidColorBrush(Color.FromArgb(220, 11, 15, 25)));
    private static readonly DoubleCollection DashedStrokePattern = Freeze(new DoubleCollection { 4, 3 });
    private static readonly Dictionary<string, (SolidColorBrush Stroke, SolidColorBrush Fill)> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly DependencyProperty PanelTitleProperty =
        DependencyProperty.Register(nameof(PanelTitle), typeof(string), typeof(VisionPreviewPanel),
            new PropertyMetadata("实时识别预览"));

    public static readonly DependencyProperty StatusStripTextProperty =
        DependencyProperty.Register(nameof(StatusStripText), typeof(string), typeof(VisionPreviewPanel),
            new PropertyMetadata("待机 · 等待启动预览"));

    public static readonly DependencyProperty FooterNoteProperty =
        DependencyProperty.Register(nameof(FooterNote), typeof(string), typeof(VisionPreviewPanel),
            new PropertyMetadata("实时画面与识别框预览"));

    public static readonly DependencyProperty ShowRoiOverlayProperty =
        DependencyProperty.Register(nameof(ShowRoiOverlay), typeof(bool), typeof(VisionPreviewPanel),
            new PropertyMetadata(true, OnOverlayVisualChanged));

    public static readonly DependencyProperty OverlayBoxesProperty =
        DependencyProperty.Register(nameof(OverlayBoxes), typeof(IEnumerable<VisionOverlayBox>), typeof(VisionPreviewPanel),
            new PropertyMetadata(null, OnOverlayVisualChanged));

    public static readonly DependencyProperty PreviewImageProperty =
        DependencyProperty.Register(nameof(PreviewImage), typeof(ImageSource), typeof(VisionPreviewPanel),
            new PropertyMetadata(null, OnPreviewImageChanged));

    public static readonly DependencyProperty CaptureSnapshotCommandProperty =
        DependencyProperty.Register(nameof(CaptureSnapshotCommand), typeof(ICommand), typeof(VisionPreviewPanel),
            new PropertyMetadata(null));

    public string PanelTitle
    {
        get => (string)GetValue(PanelTitleProperty);
        set => SetValue(PanelTitleProperty, value);
    }

    public string StatusStripText
    {
        get => (string)GetValue(StatusStripTextProperty);
        set => SetValue(StatusStripTextProperty, value);
    }

    public string FooterNote
    {
        get => (string)GetValue(FooterNoteProperty);
        set => SetValue(FooterNoteProperty, value);
    }

    public bool ShowRoiOverlay
    {
        get => (bool)GetValue(ShowRoiOverlayProperty);
        set => SetValue(ShowRoiOverlayProperty, value);
    }

    public IEnumerable<VisionOverlayBox>? OverlayBoxes
    {
        get => (IEnumerable<VisionOverlayBox>?)GetValue(OverlayBoxesProperty);
        set => SetValue(OverlayBoxesProperty, value);
    }

    public ImageSource? PreviewImage
    {
        get => (ImageSource?)GetValue(PreviewImageProperty);
        set => SetValue(PreviewImageProperty, value);
    }

    public ICommand? CaptureSnapshotCommand
    {
        get => (ICommand?)GetValue(CaptureSnapshotCommandProperty);
        set => SetValue(CaptureSnapshotCommandProperty, value);
    }

    public VisionPreviewPanel()
    {
        InitializeComponent();
        Loaded += (_, _) => RedrawBoxes();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RedrawBoxes();
        };
    }

    private static void OnPreviewImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VisionPreviewPanel panel)
        {
            panel.PlaceholderPanel.Visibility = e.NewValue is ImageSource ? Visibility.Collapsed : Visibility.Visible;
            panel.RedrawBoxes();
        }
    }

    private static void OnOverlayVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VisionPreviewPanel panel)
        {
            panel.RedrawBoxes();
        }
    }

    private void OverlayCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RedrawBoxes();
    }

    private void RedrawBoxes()
    {
        OverlayCanvas.Children.Clear();
        if (!ShowRoiOverlay || OverlayBoxes == null)
            return;

        double canvasW = OverlayCanvas.ActualWidth;
        double canvasH = OverlayCanvas.ActualHeight;
        if (canvasW <= 10 || canvasH <= 10)
            return;

        // Compute exact letterboxed rect of the live PreviewImage (Stretch="Uniform")
        double originX = 0;
        double originY = 0;
        double drawW = canvasW;
        double drawH = canvasH;
        if (PreviewImage is { Width: > 0, Height: > 0 } img)
        {
            double imgAspect = img.Width / img.Height;
            double canvasAspect = canvasW / canvasH;
            if (canvasAspect > imgAspect)
            {
                drawH = canvasH;
                drawW = canvasH * imgAspect;
                originX = (canvasW - drawW) * 0.5;
            }
            else
            {
                drawW = canvasW;
                drawH = canvasW / imgAspect;
                originY = (canvasH - drawH) * 0.5;
            }
        }

        foreach (var box in OverlayBoxes)
        {
            var (strokeBrush, fillBrush) = ResolveBrushes(box.ColorHex);

            double bx = originX + box.LeftPercent * drawW;
            double by = originY + box.TopPercent * drawH;
            double bw = Math.Max(12, box.WidthPercent * drawW);
            double bh = Math.Max(12, box.HeightPercent * drawH);

            var rectShape = new Rectangle
            {
                Width = bw,
                Height = bh,
                Fill = fillBrush,
                Stroke = strokeBrush,
                StrokeThickness = 1.8,
                RadiusX = 4,
                RadiusY = 4,
                StrokeDashArray = box.IsDashed ? DashedStrokePattern : null
            };

            Canvas.SetLeft(rectShape, bx);
            Canvas.SetTop(rectShape, by);
            OverlayCanvas.Children.Add(rectShape);

            if (!string.IsNullOrWhiteSpace(box.Label))
            {
                var labelPill = new Border
                {
                    Background = LabelBackdropBrush,
                    BorderBrush = strokeBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1.5, 6, 1.5),
                    Child = new TextBlock
                    {
                        Text = box.Label,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = strokeBrush
                    }
                };

                labelPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double pillW = labelPill.DesiredSize.Width;
                double pillH = labelPill.DesiredSize.Height;
                double clampedX = Math.Clamp(bx, originX, Math.Max(originX, originX + drawW - pillW));
                double labelTop = by - pillH - 2 >= originY
                    ? by - pillH - 2
                    : Math.Min(by + 2, Math.Max(originY, originY + drawH - pillH));

                Canvas.SetLeft(labelPill, clampedX);
                Canvas.SetTop(labelPill, labelTop);
                OverlayCanvas.Children.Add(labelPill);
            }
        }
    }

    private static (SolidColorBrush Stroke, SolidColorBrush Fill) ResolveBrushes(string? colorHex)
    {
        string key = string.IsNullOrWhiteSpace(colorHex) ? "#38BDF8" : colorHex;
        if (BrushCache.TryGetValue(key, out var cached))
            return cached;

        Color color;
        try
        {
            color = (Color)ColorConverter.ConvertFromString(key);
        }
        catch
        {
            color = Color.FromRgb(56, 189, 248);
        }

        var stroke = Freeze(new SolidColorBrush(color));
        var fill = Freeze(new SolidColorBrush(Color.FromArgb(28, color.R, color.G, color.B)));
        var pair = (stroke, fill);
        BrushCache[key] = pair;
        return pair;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
