using System.Security.Cryptography;
using System.Text;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Integrations.Gameta;

public sealed record GametaWikiOptions
{
    public string BaseURL { get; init; } = "https://gameta.gg";
    public string BasePath { get; init; } = "/petit-planet";
    public string Locale { get; init; } = "zh-hans";
    public string MessagesPath => $"{BasePath.TrimEnd('/')}/_i18n/f8a491de/{Locale}/messages.json";
    public TimeSpan CacheTTL { get; init; } = TimeSpan.FromHours(24);
    public int MaxConcurrency { get; init; } = 3;

    internal string LocalePath => Locale.Equals("en", StringComparison.OrdinalIgnoreCase)
        ? BasePath.TrimEnd('/') : $"{BasePath.TrimEnd('/')}/{Locale}";
    internal string CacheKey => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{BaseURL.TrimEnd('/')}{LocalePath}")));

    public static GametaWikiOptions FromProfile(GameClientProfile profile)
    {
        var endpoint = profile.Endpoints.GametaBaseUri;
        string? locale = profile.Endpoints.GametaLocale ?? profile.ClientLocale;
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 ||
            string.IsNullOrWhiteSpace(locale) || locale.Length > 32 ||
            !locale.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
            throw new ArgumentException("Wiki.InvalidProfile", nameof(profile));
        return new() { BaseURL = endpoint.GetLeftPart(UriPartial.Path).TrimEnd('/'), Locale = locale.ToLowerInvariant() };
    }
}
