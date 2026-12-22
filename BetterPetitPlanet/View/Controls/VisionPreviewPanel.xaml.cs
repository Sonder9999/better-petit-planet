using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BetterPetitPlanet.Core.Beta;

namespace BetterPetitPlanet.View.Controls;

public partial class VisionPreviewPanel : UserControl
{
    private static readonly SolidColorBrush LabelBackdropBrush = Freeze(new SolidColorBrush(Color.FromArgb(220, 18, 16, 15)));
    private static readonly DoubleCollection DashedStrokePattern = Freeze(new DoubleCollection { 4, 3 });
    private static readonly Dictionary<string, (SolidColorBrush Stroke, SolidColorBrush Fill, SolidColorBrush Glow)> BrushCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _animTimer;
    private double _animPhase;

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
        Loaded += (_, _) =>
        {
            RedrawBoxes();
            SyncAnimTimer();
        };

        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible || !ShowRoiOverlay || !HasAnyBox())
            {
                _animTimer.Stop();
                return;
            }
            _animPhase = (_animPhase + 0.045) % 1.0;
            RedrawBoxes();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RedrawBoxes();
            SyncAnimTimer();
        };
        Unloaded += (_, _) => _animTimer.Stop();
    }

    private bool HasAnyBox()
    {
        if (OverlayBoxes is null) return false;
        foreach (var _ in OverlayBoxes) return true;
        return false;
    }

    private void SyncAnimTimer()
    {
        if (IsVisible && ShowRoiOverlay && HasAnyBox())
        {
            if (!_animTimer.IsEnabled) _animTimer.Start();
        }
        else if (_animTimer.IsEnabled)
        {
            _animTimer.Stop();
        }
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
            panel.SyncAnimTimer();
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

        double pulse = 0.5 + 0.5 * Math.Sin(_animPhase * Math.PI * 2.0);

        foreach (var box in OverlayBoxes)
        {
            var (strokeBrush, fillBrush, glowBrush) = ResolveBrushes(box.ColorHex);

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
                StrokeThickness = box.IsDashed ? 1.4 : 1.5,
                RadiusX = 3,
                RadiusY = 3,
                StrokeDashArray = box.IsDashed ? DashedStrokePattern : null,
                StrokeDashOffset = box.IsDashed ? _animPhase * 7.0 : 0
            };

            Canvas.SetLeft(rectShape, bx);
            Canvas.SetTop(rectShape, by);
            OverlayCanvas.Children.Add(rectShape);

            // Tech corner brackets
            double cl = Math.Clamp(Math.Min(bw, bh) * 0.24, 5, 18);
            double cornerThickness = 2.2 + pulse * 0.5;
            AddCorner(bx, by, bx + cl, by, bx, by + cl, strokeBrush, cornerThickness);
            AddCorner(bx + bw, by, bx + bw - cl, by, bx + bw, by + cl, strokeBrush, cornerThickness);
            AddCorner(bx, by + bh, bx + cl, by + bh, bx, by + bh - cl, strokeBrush, cornerThickness);
            AddCorner(bx + bw, by + bh, bx + bw - cl, by + bh, bx + bw, by + bh - cl, strokeBrush, cornerThickness);

            // Animated horizontal scanline inside solid target boxes
            if (!box.IsDashed && bh >= 22)
            {
                double scanY = by + _animPhase * bh;
                var scanLine = new Line
                {
                    X1 = bx + 2,
                    Y1 = scanY,
                    X2 = bx + bw - 2,
                    Y2 = scanY,
                    Stroke = glowBrush,
                    StrokeThickness = 1.4
                };
                OverlayCanvas.Children.Add(scanLine);
            }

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

    private void AddCorner(double cx, double cy, double hx, double hy, double vx, double vy, Brush stroke, double thickness)
    {
        var poly = new Polyline
        {
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Points = new PointCollection { new(hx, hy), new(cx, cy), new(vx, vy) }
        };
        OverlayCanvas.Children.Add(poly);
    }

    private static (SolidColorBrush Stroke, SolidColorBrush Fill, SolidColorBrush Glow) ResolveBrushes(string? colorHex)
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
        var glow = Freeze(new SolidColorBrush(Color.FromArgb(150, color.R, color.G, color.B)));
        var tuple = (stroke, fill, glow);
        BrushCache[key] = tuple;
        return tuple;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
