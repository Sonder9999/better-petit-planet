using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.View.Converters;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// 1:1 复刻 Gameta 鲜花杂交谱系图的 Canvas 控件：
/// 精确绘制 SVG 连接线 + 品质圆底 + 远端鲜花图片 + 颜色标签。
/// </summary>
public sealed class BreedingTreeCanvas : Canvas
{
    private static readonly SolidColorBrush LineBrush = CreateFrozen("#8F8A75");
    private static readonly SolidColorBrush GreyBrush = CreateFrozen("#A39E92");
    private static readonly SolidColorBrush BlueBrush = CreateFrozen("#6CB4D8");
    private static readonly SolidColorBrush PurpleBrush = CreateFrozen("#A98AC8");
    private static readonly SolidColorBrush GoldBrush = CreateFrozen("#E2B142");
    private static readonly SolidColorBrush RingBrush = CreateFrozen("#40FFFFFF");

    public static readonly DependencyProperty TreeProperty =
        DependencyProperty.Register(
            nameof(Tree),
            typeof(GametaBreedingTree),
            typeof(BreedingTreeCanvas),
            new PropertyMetadata(null, OnTreeChanged));

    public GametaBreedingTree? Tree
    {
        get => (GametaBreedingTree?)GetValue(TreeProperty);
        set => SetValue(TreeProperty, value);
    }

    private static void OnTreeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BreedingTreeCanvas canvas)
        {
            canvas.Rebuild();
        }
    }

    private void Rebuild()
    {
        Children.Clear();
        var tree = Tree;
        if (tree is null)
        {
            Width = 0;
            Height = 0;
            return;
        }

        Width = tree.Width + 24;
        Height = tree.Height + 16;

        // 1. 绘制谱系连接线
        foreach (var l in tree.Lines)
        {
            var line = new Line
            {
                X1 = l.X1 + 12,
                Y1 = l.Y1 + 8,
                X2 = l.X2 + 12,
                Y2 = l.Y2 + 8,
                Stroke = LineBrush,
                StrokeThickness = 2.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                SnapsToDevicePixels = true
            };
            Children.Add(line);
        }

        // 2. 绘制鲜花节点（Gameta CSS 中 .nd 使用 left: X; transform: translateX(-50%)）
        foreach (var node in tree.Nodes)
        {
            const double boxWidth = 64;
            var stack = new StackPanel
            {
                Width = boxWidth,
                HorizontalAlignment = HorizontalAlignment.Center,
                ToolTip = string.IsNullOrWhiteSpace(node.FullTitle) ? node.ColorLabel : node.FullTitle
            };

            var disc = new Border
            {
                Width = 48,
                Height = 48,
                CornerRadius = new CornerRadius(24),
                Background = ResolveQualityBrush(node.QualityClass),
                BorderBrush = RingBrush,
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var img = new Image
            {
                Width = 38,
                Height = 38,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            RemoteImageHelper.SetSourceUrl(img, node.ImageUrl);
            disc.Child = img;

            var label = new TextBlock
            {
                Text = node.ColorLabel,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "PetitTextPrimaryBrush");

            stack.Children.Add(disc);
            stack.Children.Add(label);

            SetLeft(stack, node.Left + 12 - boxWidth / 2.0);
            SetTop(stack, node.Top + 8);
            Children.Add(stack);
        }
    }

    private static Brush ResolveQualityBrush(string quality)
    {
        if (quality.Contains("gold", StringComparison.OrdinalIgnoreCase)) return GoldBrush;
        if (quality.Contains("purple", StringComparison.OrdinalIgnoreCase)) return PurpleBrush;
        if (quality.Contains("blue", StringComparison.OrdinalIgnoreCase)) return BlueBrush;
        return GreyBrush;
    }

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
