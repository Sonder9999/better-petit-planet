using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.View.Converters;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// 星海地图星屿锚点叠加层：根据 XPercent / YPercent 在地图底图上精确定位可点击的星屿图标。
/// </summary>
public sealed class StarseaMapPinLayer : Canvas
{
    private static readonly SolidColorBrush PinBgNormal = CreateFrozen("#CC162447");
    private static readonly SolidColorBrush PinBorderNormal = CreateFrozen("#D8C99B");
    private static readonly SolidColorBrush PinBgSelected = CreateFrozen("#F4C85D");
    private static readonly SolidColorBrush PinBorderSelected = CreateFrozen("#FFF5D6");

    public static readonly DependencyProperty IsletsProperty =
        DependencyProperty.Register(
            nameof(Islets),
            typeof(IReadOnlyList<GametaStarseaIslet>),
            typeof(StarseaMapPinLayer),
            new PropertyMetadata(null, OnLayoutInputsChanged));

    public static readonly DependencyProperty SelectedIsletProperty =
        DependencyProperty.Register(
            nameof(SelectedIslet),
            typeof(GametaStarseaIslet),
            typeof(StarseaMapPinLayer),
            new PropertyMetadata(null, OnLayoutInputsChanged));

    public static readonly DependencyProperty SelectIsletCommandProperty =
        DependencyProperty.Register(
            nameof(SelectIsletCommand),
            typeof(ICommand),
            typeof(StarseaMapPinLayer),
            new PropertyMetadata(null));

    public IReadOnlyList<GametaStarseaIslet>? Islets
    {
        get => (IReadOnlyList<GametaStarseaIslet>?)GetValue(IsletsProperty);
        set => SetValue(IsletsProperty, value);
    }

    public GametaStarseaIslet? SelectedIslet
    {
        get => (GametaStarseaIslet?)GetValue(SelectedIsletProperty);
        set => SetValue(SelectedIsletProperty, value);
    }

    public ICommand? SelectIsletCommand
    {
        get => (ICommand?)GetValue(SelectIsletCommandProperty);
        set => SetValue(SelectIsletCommandProperty, value);
    }

    public StarseaMapPinLayer()
    {
        SizeChanged += (_, _) => Rebuild();
    }

    private static void OnLayoutInputsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StarseaMapPinLayer layer)
        {
            layer.Rebuild();
        }
    }

    private void Rebuild()
    {
        Children.Clear();
        var islets = Islets;
        if (islets is null || islets.Count == 0 || ActualWidth <= 10 || ActualHeight <= 10)
        {
            return;
        }

        string? selectedSlug = SelectedIslet?.Slug;
        foreach (var islet in islets)
        {
            bool isSelected = string.Equals(islet.Slug, selectedSlug, StringComparison.OrdinalIgnoreCase);
            double size = isSelected ? 40 : 34;

            var border = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size / 2.0),
                Background = isSelected ? PinBgSelected : PinBgNormal,
                BorderBrush = isSelected ? PinBorderSelected : PinBorderNormal,
                BorderThickness = new Thickness(isSelected ? 2.5 : 1.5),
                Cursor = Cursors.Hand,
                ToolTip = $"{islet.Name}（{islet.Style}）"
            };

            var img = new Image
            {
                Width = isSelected ? 24 : 20,
                Height = isSelected ? 24 : 20,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            RemoteImageHelper.SetSourceUrl(img, islet.PinIconUrl);
            border.Child = img;

            var captured = islet;
            border.MouseLeftButtonUp += (_, _) =>
            {
                if (SelectIsletCommand?.CanExecute(captured) == true)
                {
                    SelectIsletCommand.Execute(captured);
                }
            };

            double cx = ActualWidth * (islet.XPercent / 100.0);
            double cy = ActualHeight * (islet.YPercent / 100.0);
            SetLeft(border, cx - size / 2.0);
            SetTop(border, cy - size / 2.0);
            Children.Add(border);
        }
    }

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
