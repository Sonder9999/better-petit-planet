using System.Globalization;
using System.Windows.Data;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.App.Converters;

public sealed class CompactPathConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string path ? DisplayPathFormatter.FormatForDisplay(path) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
