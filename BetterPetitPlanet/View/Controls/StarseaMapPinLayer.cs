using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.View.Converters;
using BetterPetitPlanet.ViewModel.Pages.Beta;

namespace BetterPetitPlanet.View.Controls;

/// <summary>
/// 星海地图星屿锚点叠加层：根据 XPercent / YPercent 在地图底图上精确定位可点击的星屿图标，
/// 并实时反馈右侧「已解锁」状态（变灰降噪 + 绿色已解锁角标）与当前选中高亮。
/// </summary>
public sealed class StarseaMapPinLayer : Canvas
{
    private static readonly SolidColorBrush PinBgNormal = CreateFrozen("#CC162447");
    private static readonly SolidColorBrush PinBorderNormal = CreateFrozen("#D8C99B");
    private static readonly SolidColorBrush PinBgUnlocked = CreateFrozen("#B83B4352");
    private static readonly SolidColorBrush PinBorderUnlocked = CreateFrozen("#8A93A2");
    private static readonly SolidColorBrush PinBgSelected = CreateFrozen("#F4C85D");
    private static readonly SolidColorBrush PinBgSelectedUnlocked = CreateFrozen("#6E7888");
    private static readonly SolidColorBrush PinBorderSelected = CreateFrozen("#FFF5D6");
    private static readonly SolidColorBrush CheckBadgeBg = CreateFrozen("#5EA86A");
    private static readonly SolidColorBrush CheckBadgeBorder = CreateFrozen("#0A1329");
    private static readonly SolidColorBrush CheckBadgeFg = CreateFrozen("#FFFFFF");

    private INotifyCollectionChanged? _subscribedCollection;
    private readonly List<StarseaIsletItemViewModel> _subscribedItems = [];

    public static readonly DependencyProperty IsletItemsProperty =
        DependencyProperty.Register(
            nameof(IsletItems),
            typeof(IEnumerable<StarseaIsletItemViewModel>),
            typeof(StarseaMapPinLayer),
            new PropertyMetadata(null, OnIsletItemsChanged));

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

    public static readonly DependencyProperty OpenDetailCommandProperty =
        DependencyProperty.Register(
            nameof(OpenDetailCommand),
            typeof(ICommand),
            typeof(StarseaMapPinLayer),
            new PropertyMetadata(null));

    public IEnumerable<StarseaIsletItemViewModel>? IsletItems
    {
        get => (IEnumerable<StarseaIsletItemViewModel>?)GetValue(IsletItemsProperty);
        set => SetValue(IsletItemsProperty, value);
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

    public ICommand? OpenDetailCommand
    {
        get => (ICommand?)GetValue(OpenDetailCommandProperty);
        set => SetValue(OpenDetailCommandProperty, value);
    }

    public StarseaMapPinLayer()
    {
        SizeChanged += (_, _) => Rebuild();
        Unloaded += (_, _) => DetachSubscriptions();
        Loaded += (_, _) =>
        {
            AttachSubscriptions(IsletItems);
            Rebuild();
        };
    }

    private static void OnIsletItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StarseaMapPinLayer layer)
        {
            layer.AttachSubscriptions(e.NewValue as IEnumerable<StarseaIsletItemViewModel>);
            layer.Rebuild();
        }
    }

    private static void OnLayoutInputsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StarseaMapPinLayer layer)
        {
            layer.Rebuild();
        }
    }

    private void AttachSubscriptions(IEnumerable<StarseaIsletItemViewModel>? items)
    {
        DetachSubscriptions();
        if (items is null) return;

        if (items is INotifyCollectionChanged ncc)
        {
            _subscribedCollection = ncc;
            _subscribedCollection.CollectionChanged += OnCollectionChanged;
        }

        foreach (var item in items)
        {
            item.PropertyChanged += OnItemPropertyChanged;
            _subscribedItems.Add(item);
        }
    }

    private void DetachSubscriptions()
    {
        if (_subscribedCollection is not null)
        {
            _subscribedCollection.CollectionChanged -= OnCollectionChanged;
            _subscribedCollection = null;
        }

        foreach (var item in _subscribedItems)
        {
            item.PropertyChanged -= OnItemPropertyChanged;
        }
        _subscribedItems.Clear();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        AttachSubscriptions(IsletItems);
        Rebuild();
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StarseaIsletItemViewModel.IsUnlocked)
            or nameof(StarseaIsletItemViewModel.IsSelected)
            or nameof(StarseaIsletItemViewModel.UncollectedCount))
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        Children.Clear();
        var items = IsletItems;
        if (items is null || ActualWidth <= 10 || ActualHeight <= 10)
        {
            return;
        }

        string? selectedSlug = SelectedIslet?.Slug;
        foreach (var item in items)
        {
            var islet = item.Islet;
            bool isSelected = item.IsSelected || string.Equals(islet.Slug, selectedSlug, StringComparison.OrdinalIgnoreCase);
            bool isUnlocked = item.IsUnlocked;
            double size = isSelected ? 40 : 34;

            var container = new Grid
            {
                Width = size + 6,
                Height = size + 6,
                Cursor = Cursors.Hand,
                ToolTip = BuildPinTooltip(item)
            };

            Brush bg = (isSelected, isUnlocked) switch
            {
                (true, true) => PinBgSelectedUnlocked,
                (true, false) => PinBgSelected,
                (false, true) => PinBgUnlocked,
                (false, false) => PinBgNormal
            };

            Brush borderBrush = (isSelected, isUnlocked) switch
            {
                (true, _) => PinBorderSelected,
                (false, true) => PinBorderUnlocked,
                (false, false) => PinBorderNormal
            };

            var border = new Border
            {
                Width = size,
                Height = size,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(size / 2.0),
                Background = bg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(isSelected ? 2.5 : 1.5),
                Opacity = (!isSelected && isUnlocked) ? 0.72 : 1.0
            };

            var img = new Image
            {
                Width = isSelected ? 24 : 20,
                Height = isSelected ? 24 : 20,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = isUnlocked ? (isSelected ? 0.72 : 0.42) : 1.0
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            RemoteImageHelper.SetSourceUrl(img, islet.PinIconUrl);
            border.Child = img;
            container.Children.Add(border);

            if (isUnlocked)
            {
                var checkBadge = new Border
                {
                    Width = 14,
                    Height = 14,
                    CornerRadius = new CornerRadius(7),
                    Background = CheckBadgeBg,
                    BorderBrush = CheckBadgeBorder,
                    BorderThickness = new Thickness(1.2),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Child = new TextBlock
                    {
                        Text = "✓",
                        FontSize = 9,
                        FontWeight = FontWeights.Bold,
                        Foreground = CheckBadgeFg,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, -1, 0, 0)
                    }
                };
                container.Children.Add(checkBadge);
            }

            var captured = islet;
            container.MouseLeftButtonDown += (_, args) =>
            {
                if (args.ClickCount >= 2)
                {
                    if (OpenDetailCommand?.CanExecute(captured) == true)
                    {
                        OpenDetailCommand.Execute(captured);
                        args.Handled = true;
                        return;
                    }
                }

                if (SelectIsletCommand?.CanExecute(captured) == true)
                {
                    SelectIsletCommand.Execute(captured);
                    args.Handled = true;
                }
            };

            double cx = ActualWidth * (islet.XPercent / 100.0);
            double cy = ActualHeight * (islet.YPercent / 100.0);
            SetLeft(container, cx - container.Width / 2.0);
            SetTop(container, cy - container.Height / 2.0);
            SetZIndex(container, isSelected ? 10 : (isUnlocked ? 1 : 5));
            Children.Add(container);
        }
    }

    private static string BuildPinTooltip(StarseaIsletItemViewModel item)
    {
        string unlockText = item.IsUnlocked ? "已解锁" : "未解锁";
        string progressText = item.TrackableTotalCount > 0
            ? (item.UncollectedCount > 0 ? $" · 待收录 {item.UncollectedCount} 项" : " · 图鉴已全收录")
            : string.Empty;
        return $"{item.Name}（{item.Style}）\n{unlockText}{progressText}\n单击右侧预览，双击查看完整详情";
    }

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
