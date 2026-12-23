using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Data;

namespace BetterPetitPlanet.App.Converters;

public sealed partial class CompactCaptureBatchConverter : IValueConverter
{
    [GeneratedRegex(@"(\d{4})(\d{2})(\d{2})T(\d{2})(\d{2})(\d{2})")]
    private static partial Regex TimestampPattern();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string raw || string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        string leaf = raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? raw;
        var m = TimestampPattern().Match(leaf);
        if (m.Success)
        {
            string stamp = $"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value} {m.Groups[4].Value}:{m.Groups[5].Value}";
            int dash = leaf.IndexOf('-');
            if (dash > 0 && dash + 7 <= leaf.Length)
                return $"{stamp} ({leaf.Substring(dash + 1, 6)})";
            return stamp;
        }
        return leaf.Length > 24 ? leaf[..21] + "..." : leaf;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
