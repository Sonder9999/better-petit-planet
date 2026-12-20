using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BetterPetitPlanet.Capture;
using ClientRectangle = System.Drawing.RectangleF;

namespace BetterPetitPlanet.App.Controls;

public enum PreviewAccent { Primary, Secondary, Tertiary }

public sealed record PreviewRectangle(
    ClientRectangle Bounds,
    PreviewAccent Accent,
    string? Label = null,
    string? ColorHex = null,
    bool IsDashed = false);

public sealed record PreviewFrame(
    BitmapSource Image,
    IReadOnlyList<PreviewRectangle> Rectangles,
    System.Drawing.Size ClientSize = default)
{
    public string ResolutionLabel => FormatResolutionLabel(ClientSize.Width > 0 && ClientSize.Height > 0
        ? ClientSize
        : new System.Drawing.Size(Image.PixelWidth, Image.PixelHeight));

    public static string FormatResolutionLabel(System.Drawing.Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
            return string.Empty;

        int gcd = GreatestCommonDivisor(size.Width, size.Height);
        int rw = size.Width / gcd;
        int rh = size.Height / gcd;
        double ratio = (double)size.Width / size.Height;
        string aspect = Math.Abs(ratio - 16.0 / 9.0) < 0.02 ? "16:9"
            : Math.Abs(ratio - 16.0 / 10.0) < 0.02 ? "16:10"
            : Math.Abs(ratio - 21.0 / 9.0) < 0.04 ? "21:9"
            : Math.Abs(ratio - 4.0 / 3.0) < 0.02 ? "4:3"
            : rw <= 32 && rh <= 32 ? $"{rw}:{rh}"
            : $"{ratio:F2}:1";
        return $"{size.Width}×{size.Height} ({aspect})";
    }

    private static int GreatestCommonDivisor(int a, int b)
    {
        while (b != 0)
            (a, b) = (b, a % b);
        return Math.Max(1, a);
    }

    public static PreviewFrame FromCapture(CaptureFrame frame, IEnumerable<PreviewRectangle>? rectangles = null)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null,
            frame.BGRAPixels.ToArray(), frame.Stride);
        bitmap.Freeze();
        var ROI = frame.SourceROI;
        var mapped = rectangles?.Select(box =>
        {
            var bounds = ClientRectangle.Intersect(ROI, box.Bounds);
            return new PreviewRectangle(
                new((bounds.X - ROI.X) / ROI.Width, (bounds.Y - ROI.Y) / ROI.Height,
                    bounds.Width / ROI.Width, bounds.Height / ROI.Height),
                box.Accent,
                box.Label,
                box.ColorHex,
                box.IsDashed);
        }).Where(box => box.Bounds.Width > 0 && box.Bounds.Height > 0).ToArray() ?? [];
        return new(bitmap, mapped, frame.ClientScreenRect.Size);
    }
}

public sealed class FramePreview : FrameworkElement
{
    private static readonly Typeface LabelTypeface = new("Microsoft YaHei UI");
    private static readonly SolidColorBrush LabelBackdrop = Freeze(new SolidColorBrush(Color.FromArgb(205, 20, 22, 26)));
    private static readonly DashStyle DashedOutline = Freeze(new DashStyle([4, 3], 0));
    private static readonly Dictionary<string, Brush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly DependencyProperty FrameProperty = DependencyProperty.Register(nameof(Frame), typeof(PreviewFrame),
        typeof(FramePreview), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowRectanglesProperty = DependencyProperty.Register(
        nameof(ShowRectangles), typeof(bool), typeof(FramePreview),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BackdropProperty = RegisterBrush(nameof(Backdrop));
    public static readonly DependencyProperty PrimaryStrokeProperty = RegisterBrush(nameof(PrimaryStroke));
    public static readonly DependencyProperty SecondaryStrokeProperty = RegisterBrush(nameof(SecondaryStroke));
    public static readonly DependencyProperty TertiaryStrokeProperty = RegisterBrush(nameof(TertiaryStroke));

    public PreviewFrame? Frame { get => (PreviewFrame?)GetValue(FrameProperty); set => SetValue(FrameProperty, value); }
    public bool ShowRectangles { get => (bool)GetValue(ShowRectanglesProperty); set => SetValue(ShowRectanglesProperty, value); }
    public Brush? Backdrop { get => (Brush?)GetValue(BackdropProperty); set => SetValue(BackdropProperty, value); }
    public Brush? PrimaryStroke { get => (Brush?)GetValue(PrimaryStrokeProperty); set => SetValue(PrimaryStrokeProperty, value); }
    public Brush? SecondaryStroke { get => (Brush?)GetValue(SecondaryStrokeProperty); set => SetValue(SecondaryStrokeProperty, value); }
    public Brush? TertiaryStroke { get => (Brush?)GetValue(TertiaryStrokeProperty); set => SetValue(TertiaryStrokeProperty, value); }

    private static DependencyProperty RegisterBrush(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(FramePreview),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext drawingContext)
    {
        var bounds = new Rect(RenderSize);
        drawingContext.DrawRoundedRectangle(Backdrop, null, bounds, 8, 8);
        if (Frame is not { } frame || bounds.Width <= 0 || bounds.Height <= 0)
            return;

        double scale = Math.Min(bounds.Width / frame.Image.PixelWidth, bounds.Height / frame.Image.PixelHeight);
        double width = frame.Image.PixelWidth * scale;
        double height = frame.Image.PixelHeight * scale;
        var imageBounds = new Rect((bounds.Width - width) / 2, (bounds.Height - height) / 2, width, height);
        drawingContext.PushClip(new RectangleGeometry(imageBounds));
        drawingContext.DrawImage(frame.Image, imageBounds);
        double dpiScale = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        foreach (var rectangle in ShowRectangles ? frame.Rectangles : [])
        {
            var box = rectangle.Bounds;
            Brush? stroke = ResolveBrush(rectangle.ColorHex) ?? rectangle.Accent switch
            {
                PreviewAccent.Secondary => SecondaryStroke,
                PreviewAccent.Tertiary => TertiaryStroke,
                _ => PrimaryStroke
            };
            var pen = new Pen(stroke, 1.8);
            if (rectangle.IsDashed)
                pen.DashStyle = DashedOutline;
            pen.Freeze();

            double rx = imageBounds.X + box.X * width;
            double ry = imageBounds.Y + box.Y * height;
            double rw = box.Width * width;
            double rh = box.Height * height;
            drawingContext.DrawRectangle(null, pen, new Rect(rx, ry, rw, rh));

            if (!string.IsNullOrWhiteSpace(rectangle.Label))
            {
                var text = new FormattedText(
                    rectangle.Label,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    LabelTypeface,
                    11,
                    Brushes.White,
                    dpiScale);
                double padX = 5, padY = 1.5;
                double badgeW = text.Width + padX * 2;
                double badgeH = text.Height + padY * 2;
                double badgeX = Math.Clamp(rx, imageBounds.Left, Math.Max(imageBounds.Left, imageBounds.Right - badgeW));
                double badgeY = ry - badgeH >= imageBounds.Top ? ry - badgeH : Math.Min(ry + 1, imageBounds.Bottom - badgeH);
                drawingContext.DrawRoundedRectangle(LabelBackdrop, null, new Rect(badgeX, badgeY, badgeW, badgeH), 3, 3);
                drawingContext.DrawText(text, new Point(badgeX + padX, badgeY + padY));
            }
        }
        drawingContext.Pop();
    }

    private static Brush? ResolveBrush(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return null;
        if (BrushCache.TryGetValue(hex, out var cached))
            return cached;
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var brush = Freeze(new SolidColorBrush(color));
            BrushCache[hex] = brush;
            return brush;
        }
        catch
        {
            return null;
        }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
