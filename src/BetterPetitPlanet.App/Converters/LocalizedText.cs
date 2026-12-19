using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace BetterPetitPlanet.App.Converters;

public sealed class LocalizedText : IMultiValueConverter
{
    public static readonly DependencyProperty TemplateProperty = DependencyProperty.RegisterAttached(
        "Template", typeof(string), typeof(LocalizedText));

    public static string? GetTemplate(DependencyObject element) => (string?)element.GetValue(TemplateProperty);

    public static void SetTemplate(DependencyObject element, string? value) => element.SetValue(TemplateProperty, value);

    public object? Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        object? value = values[1];
        return parameter switch
        {
            "Unset" when value == DependencyProperty.UnsetValue => values[0],
            "Null" when value is null => values[0],
            "Format" when value != DependencyProperty.UnsetValue && values[0] is string template =>
                string.Format(culture, template, value),
            _ => value
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
