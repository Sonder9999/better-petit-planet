using System.Globalization;

namespace BetterPetitPlanet.Integrations.Update;

public static class SemanticVersionComparer
{
    public static bool IsValid(string? value) => TryParse(value, out _, out _);

    public static bool IsNewer(string? candidate, string? current) => Compare(candidate, current) > 0;

    public static int Compare(string? left, string? right)
    {
        bool leftValid = TryParse(left, out var leftVersion, out var leftPrerelease);
        bool rightValid = TryParse(right, out var rightVersion, out var rightPrerelease);
        if (!leftValid || !rightValid)
            return leftValid.CompareTo(rightValid);

        int order = leftVersion!.CompareTo(rightVersion);
        if (order != 0)
            return order;
        if (leftPrerelease.Length == 0 || rightPrerelease.Length == 0)
            return (leftPrerelease.Length == 0).CompareTo(rightPrerelease.Length == 0);

        for (int i = 0; i < Math.Min(leftPrerelease.Length, rightPrerelease.Length); i++)
        {
            string first = leftPrerelease[i], second = rightPrerelease[i];
            bool firstNumeric = first.All(char.IsAsciiDigit), secondNumeric = second.All(char.IsAsciiDigit);
            if (firstNumeric && secondNumeric)
            {
                first = first.TrimStart('0');
                second = second.TrimStart('0');
                order = first.Length.CompareTo(second.Length);
                if (order == 0)
                    order = string.CompareOrdinal(first, second);
            }
            else
            {
                order = firstNumeric == secondNumeric ? string.CompareOrdinal(first, second) : firstNumeric ? -1 : 1;
            }
            if (order != 0)
                return order;
        }
        return leftPrerelease.Length.CompareTo(rightPrerelease.Length);
    }

    private static bool TryParse(string? value, out Version? version, out string[] prerelease)
    {
        version = null;
        prerelease = [];
        if (string.IsNullOrWhiteSpace(value))
            return false;

        string raw = value.Trim().TrimStart('v', 'V').Split('+', 2)[0];
        string[] parts = raw.Split('-', 2);
        string[] numbers = parts[0].Split('.');
        if (numbers.Length > 4)
            return false;
        Span<int> digits = stackalloc int[4];
        for (int i = 0; i < numbers.Length; i++)
            if (!int.TryParse(numbers[i], NumberStyles.None, CultureInfo.InvariantCulture, out digits[i]))
                return false;
        if (parts.Length == 2)
        {
            prerelease = parts[1].Split('.');
            if (prerelease.Any(segment => segment.Length == 0 || segment.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))))
                return false;
        }
        version = new Version(digits[0], digits[1], digits[2], digits[3]);
        return true;
    }
}
