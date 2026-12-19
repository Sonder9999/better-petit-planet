using System.Drawing;
using System.Globalization;

namespace BetterPetitPlanet.AutoInstrument.Skins;

internal static class InstrumentSkinColor
{
    public static Color Parse(string? value, Color fallback) => TryParse(value, out var color) ? color : fallback;

    public static bool TryParse(string? text, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var value = text.Trim();
        if (value[0] != '#')
        {
            var named = Color.FromName(value);
            if (!named.IsKnownColor || named.IsSystemColor)
                return false;
            color = named;
            return true;
        }

        int digits = value.Length - 1;
        if (digits is not (3 or 4 or 6 or 8) ||
            !uint.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint packed))
            return false;

        color = digits <= 4
            ? Color.FromArgb(digits == 4 ? (int)(packed >> 12) * 17 : 255,
                (int)((packed >> 8) & 15) * 17, (int)((packed >> 4) & 15) * 17, (int)(packed & 15) * 17)
            : Color.FromArgb(unchecked((int)(digits == 8 ? packed : 0xff000000 | packed)));
        return true;
    }
}
