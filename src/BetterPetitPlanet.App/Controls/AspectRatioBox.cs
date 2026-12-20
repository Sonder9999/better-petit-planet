using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.App.Controls;

/// <summary>
/// Centers and sizes a single child to fit within the available bounds while maintaining
/// a fixed aspect ratio (default 16:9). Prevents preview stages from stretching vertically
/// when sibling columns expand or when windows are resized across aspect ratios.
/// </summary>
public sealed class AspectRatioBox : Decorator
{
    public static readonly DependencyProperty AspectRatioProperty = DependencyProperty.Register(
        nameof(AspectRatio),
        typeof(double),
        typeof(AspectRatioBox),
        new FrameworkPropertyMetadata(16.0 / 9.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange),
        static value => value is double ratio && double.IsFinite(ratio) && ratio > 0.05);

    public double AspectRatio
    {
        get => (double)GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        double ratio = AspectRatio;
        Size target = ComputeFittedSize(constraint, ratio);
        Child?.Measure(target);
        return target;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is null)
            return arrangeSize;

        Size fitted = ComputeFittedSize(arrangeSize, AspectRatio);
        double x = Math.Max(0, (arrangeSize.Width - fitted.Width) * 0.5);
        double y = Math.Max(0, (arrangeSize.Height - fitted.Height) * 0.5);
        Child.Arrange(new Rect(x, y, fitted.Width, fitted.Height));
        return arrangeSize;
    }

    internal static Size ComputeFittedSize(Size available, double ratio)
    {
        if (!double.IsFinite(ratio) || ratio <= 0.05)
            ratio = 16.0 / 9.0;

        bool finiteW = !double.IsInfinity(available.Width) && !double.IsNaN(available.Width);
        bool finiteH = !double.IsInfinity(available.Height) && !double.IsNaN(available.Height);

        if (finiteW && finiteH)
        {
            double maxW = Math.Max(0, available.Width);
            double maxH = Math.Max(0, available.Height);
            double w = Math.Min(maxW, maxH * ratio);
            double h = w / ratio;
            return new Size(w, h);
        }

        if (finiteW)
        {
            double w = Math.Max(0, available.Width);
            return new Size(w, w / ratio);
        }

        if (finiteH)
        {
            double h = Math.Max(0, available.Height);
            return new Size(h * ratio, h);
        }

        return new Size(640, 640 / ratio);
    }
}
