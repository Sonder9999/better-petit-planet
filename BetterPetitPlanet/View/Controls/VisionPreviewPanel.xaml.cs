using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BetterPetitPlanet.Core.Beta;

namespace BetterPetitPlanet.View.Controls;

public partial class VisionPreviewPanel : UserControl
{
    public static readonly DependencyProperty PanelTitleProperty =
        DependencyProperty.Register(nameof(PanelTitle), typeof(string), typeof(VisionPreviewPanel),
            new PropertyMetadata("实时视觉识别画框预览"));

    public static readonly DependencyProperty StatusStripTextProperty =
        DependencyProperty.Register(nameof(StatusStripText), typeof(string), typeof(VisionPreviewPanel),
            new PropertyMetadata("LIVE · 1920×1080 · 等待接入 WGC 画面流"));

    public static readonly DependencyProperty FooterNoteProperty =
        DependencyProperty.Register(nameof(FooterNote), typeof(string), typeof(VisionPreviewPanel),
            new PropertyMetadata("实时画面叠加 ROI 与检测框预留接口"));

    public static readonly DependencyProperty ShowRoiOverlayProperty =
        DependencyProperty.Register(nameof(ShowRoiOverlay), typeof(bool), typeof(VisionPreviewPanel),
            new PropertyMetadata(true, OnOverlayVisualChanged));

    public static readonly DependencyProperty OverlayBoxesProperty =
        DependencyProperty.Register(nameof(OverlayBoxes), typeof(IEnumerable<VisionOverlayBox>), typeof(VisionPreviewPanel),
            new PropertyMetadata(null, OnOverlayVisualChanged));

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

    public ICommand? CaptureSnapshotCommand
    {
        get => (ICommand?)GetValue(CaptureSnapshotCommandProperty);
        set => SetValue(CaptureSnapshotCommandProperty, value);
    }

    public VisionPreviewPanel()
    {
        InitializeComponent();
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

        double w = OverlayCanvas.ActualWidth;
        double h = OverlayCanvas.ActualHeight;
        if (w <= 10 || h <= 10)
            return;

        foreach (var box in OverlayBoxes)
        {
            Color color;
            try
            {
                color = (Color)ColorConverter.ConvertFromString(box.ColorHex);
            }
            catch
            {
                color = Color.FromRgb(56, 189, 248);
            }

            var strokeBrush = new SolidColorBrush(color);
            var fillBrush = new SolidColorBrush(Color.FromArgb(30, color.R, color.G, color.B));

            double bx = box.LeftPercent * w;
            double by = box.TopPercent * h;
            double bw = System.Math.Max(40, box.WidthPercent * w);
            double bh = System.Math.Max(28, box.HeightPercent * h);

            var rectBorder = new Border
            {
                Width = bw,
                Height = bh,
                Background = fillBrush,
                BorderBrush = strokeBrush,
                BorderThickness = new Thickness(1.6),
                CornerRadius = new CornerRadius(5)
            };

            var labelPill = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(225, 11, 15, 25)),
                BorderBrush = strokeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(4, 4, 4, 4),
                Child = new TextBlock
                {
                    Text = box.Label,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = strokeBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };

            rectBorder.Child = labelPill;
            Canvas.SetLeft(rectBorder, bx);
            Canvas.SetTop(rectBorder, by);
            OverlayCanvas.Children.Add(rectBorder);
        }
    }
}
