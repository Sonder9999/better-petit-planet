using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace BetterPetitPlanet.View.Converters;

/// <summary>
/// 将 Gameta 品质等级 (0=灰, 1=蓝, 2=紫, 3=金) 或 CSS class (q-grey/q-blue/q-purple/q-gold) 转为对应圆底画刷。
/// </summary>
public sealed class GametaQualityBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush GreyBrush = CreateFrozen("#9E9A8E");
    private static readonly SolidColorBrush BlueBrush = CreateFrozen("#6CB4D8");
    private static readonly SolidColorBrush PurpleBrush = CreateFrozen("#A78BC7");
    private static readonly SolidColorBrush GoldBrush = CreateFrozen("#E3B448");
    private static readonly SolidColorBrush PrismaticBrush = CreateFrozen("#D28AE3");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int r)
        {
            return r switch
            {
                1 => BlueBrush,
                2 => PurpleBrush,
                3 => GoldBrush,
                >= 4 => PrismaticBrush,
                _ => GreyBrush
            };
        }

        if (value is string cls)
        {
            if (cls.Contains("prismatic", StringComparison.OrdinalIgnoreCase)) return PrismaticBrush;
            if (cls.Contains("gold", StringComparison.OrdinalIgnoreCase)) return GoldBrush;
            if (cls.Contains("purple", StringComparison.OrdinalIgnoreCase)) return PurpleBrush;
            if (cls.Contains("blue", StringComparison.OrdinalIgnoreCase)) return BlueBrush;
        }

        return GreyBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}

/// <summary>
/// 将十六进制颜色字符串（如 #EBEDF1）安全转为冻结的 SolidColorBrush。
/// </summary>
public sealed class HexColorToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush FallbackBrush = CreateFrozen("#B8AEA3");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                var obj = ColorConverter.ConvertFromString(hex.Trim());
                if (obj is Color color)
                {
                    var brush = new SolidColorBrush(color);
                    brush.Freeze();
                    return brush;
                }
            }
            catch
            {
                // 无效色值时回退默认中性色
            }
        }
        return FallbackBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}

/// <summary>
/// 非空字符串转 Visibility（非空 Visible，空 Collapsed）。
/// </summary>
public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>
/// 食材品质等级转文字颜色：0=默认(浅灰白)，1=特优(紫色)，2=顶级(金色)。
/// </summary>
public sealed class IngredientQualityForegroundConverter : IValueConverter
{
    private static readonly SolidColorBrush NormalBrush = CreateFrozen("#C5BCB0");
    private static readonly SolidColorBrush PurpleBrush = CreateFrozen("#C89BFF");
    private static readonly SolidColorBrush GoldBrush = CreateFrozen("#F6C851");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int tier)
        {
            return tier switch
            {
                1 => PurpleBrush,
                2 => GoldBrush,
                _ => NormalBrush
            };
        }
        return NormalBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}
