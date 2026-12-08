using System;
using System.Windows;
using System.Windows.Controls;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// 自适应等宽卡片网格：根据可用宽度与 MinItemWidth 自动计算列数，
/// 每列等宽铺满整个可用宽度（消除右侧留白），且同一行卡片自动等高对齐。
/// </summary>
public sealed class ResponsiveCardGrid : Panel
{
    public static readonly DependencyProperty MinItemWidthProperty =
        DependencyProperty.Register(
            nameof(MinItemWidth),
            typeof(double),
            typeof(ResponsiveCardGrid),
            new FrameworkPropertyMetadata(280.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty HorizontalGapProperty =
        DependencyProperty.Register(
            nameof(HorizontalGap),
            typeof(double),
            typeof(ResponsiveCardGrid),
            new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty VerticalGapProperty =
        DependencyProperty.Register(
            nameof(VerticalGap),
            typeof(double),
            typeof(ResponsiveCardGrid),
            new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty MaxColumnsProperty =
        DependencyProperty.Register(
            nameof(MaxColumns),
            typeof(int),
            typeof(ResponsiveCardGrid),
            new FrameworkPropertyMetadata(6, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinItemWidth
    {
        get => (double)GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    public double HorizontalGap
    {
        get => (double)GetValue(HorizontalGapProperty);
        set => SetValue(HorizontalGapProperty, value);
    }

    public double VerticalGap
    {
        get => (double)GetValue(VerticalGapProperty);
        set => SetValue(VerticalGapProperty, value);
    }

    public int MaxColumns
    {
        get => (int)GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = InternalChildren.Count;
        if (count == 0)
        {
            return new Size(0, 0);
        }

        double width = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? Math.Max(MinItemWidth, 900)
            : availableSize.Width;

        int cols = ComputeColumns(width);
        double hGap = HorizontalGap;
        double vGap = VerticalGap;
        double cellWidth = Math.Max(80, (width - hGap * (cols - 1)) / cols);

        int rows = (count + cols - 1) / cols;
        double totalHeight = 0;

        for (int r = 0; r < rows; r++)
        {
            double rowHeight = 0;
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                if (idx >= count) break;
                var child = InternalChildren[idx];
                child.Measure(new Size(cellWidth, double.PositiveInfinity));
                if (child.DesiredSize.Height > rowHeight)
                {
                    rowHeight = child.DesiredSize.Height;
                }
            }

            totalHeight += rowHeight;
            if (r < rows - 1)
            {
                totalHeight += vGap;
            }
        }

        return new Size(width, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = InternalChildren.Count;
        if (count == 0)
        {
            return finalSize;
        }

        int cols = ComputeColumns(finalSize.Width);
        double hGap = HorizontalGap;
        double vGap = VerticalGap;
        double cellWidth = Math.Max(80, (finalSize.Width - hGap * (cols - 1)) / cols);

        int rows = (count + cols - 1) / cols;
        double y = 0;

        for (int r = 0; r < rows; r++)
        {
            double rowHeight = 0;
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                if (idx >= count) break;
                double h = InternalChildren[idx].DesiredSize.Height;
                if (h > rowHeight) rowHeight = h;
            }

            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                if (idx >= count) break;
                double x = c * (cellWidth + hGap);
                InternalChildren[idx].Arrange(new Rect(x, y, cellWidth, rowHeight));
            }

            y += rowHeight + vGap;
        }

        return finalSize;
    }

    private int ComputeColumns(double availableWidth)
    {
        double minW = Math.Max(60, MinItemWidth);
        double hGap = Math.Max(0, HorizontalGap);
        int maxCols = Math.Max(1, MaxColumns);
        int cols = (int)Math.Floor((availableWidth + hGap) / (minW + hGap));
        return Math.Clamp(cols, 1, maxCols);
    }
}
