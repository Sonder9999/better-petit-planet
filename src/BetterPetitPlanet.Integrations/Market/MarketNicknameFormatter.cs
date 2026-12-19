using System.Text.RegularExpressions;

namespace BetterPetitPlanet.Integrations.Market;

/// <summary>
/// 清理星布谷地玩家昵称中的富文本颜色标签（如 &lt;#4af&gt;泥棒猫、&lt;color=#fa93bf&gt;晴&lt;/color&gt;）。
/// </summary>
public static partial class MarketNicknameFormatter
{
    [GeneratedRegex(@"<(?:color\s*=\s*#[0-9a-fA-F]{3,8}|#[0-9a-fA-F]{3,8}|/color)>", RegexOptions.IgnoreCase)]
    private static partial Regex RichColorTagRegex();

    [GeneratedRegex(@"<(?:#|color\s*=\s*#)(?<hex>[0-9a-fA-F]{3,8})>", RegexOptions.IgnoreCase)]
    private static partial Regex FirstHexColorRegex();

    public static string StripColorTags(string? nickname)
    {
        if (string.IsNullOrWhiteSpace(nickname))
        {
            return "Market.UnknownPublisher";
        }

        string cleaned = RichColorTagRegex().Replace(nickname, string.Empty).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? nickname.Trim() : cleaned;
    }

    public static string? ExtractAccentHex(string? nickname)
    {
        if (string.IsNullOrWhiteSpace(nickname))
        {
            return null;
        }

        var match = FirstHexColorRegex().Match(nickname);
        if (!match.Success)
        {
            return null;
        }

        string hex = match.Groups["hex"].Value;
        if (hex.Length == 3)
        {
            return $"#{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
        }

        if (hex.Length is 6 or 8)
        {
            return $"#{hex}";
        }

        return null;
    }
}
