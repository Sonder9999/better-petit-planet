using System;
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

            double bx = originX + box.LeftPercent * drawW;
            double by = originY + box.TopPercent * drawH;
            double bw = Math.Max(24, box.WidthPercent * drawW);
            double bh = Math.Max(20, box.HeightPercent * drawH);

            var rectBorder = new Border
            {
                Width = bw,
                Height = bh,
                Background = fillBrush,
                BorderBrush = strokeBrush,
                BorderThickness = new Thickness(1.8),
                CornerRadius = new CornerRadius(4)
            };

            Canvas.SetLeft(rectBorder, bx);
            Canvas.SetTop(rectBorder, by);
            OverlayCanvas.Children.Add(rectBorder);

            var labelPill = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 11, 15, 25)),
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

            double labelTop = by >= 22 ? by - 21 : by + 2;
            Canvas.SetLeft(labelPill, bx);
            Canvas.SetTop(labelPill, labelTop);
            OverlayCanvas.Children.Add(labelPill);
        }
    }
}
