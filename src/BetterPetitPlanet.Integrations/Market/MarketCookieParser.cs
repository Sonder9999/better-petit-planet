using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Integrations.Market;

public sealed class CookieParseResult
{
    public bool IsValid => Cookies.Count > 0;
    [JsonIgnore]
    public string CookieHeader => string.Join("; ", Cookies.Select(cookie => $"{cookie.Key}={cookie.Value}"));
    public int CookieCount => Cookies.Count;
    public bool HasAuthToken => HasAuthentication(Cookies);
    public string? ErrorMessage { get; init; }
    internal IReadOnlyDictionary<string, string> Cookies { get; init; } = new Dictionary<string, string>();

    internal static bool HasAuthentication(IReadOnlyDictionary<string, string> cookies) =>
        new[] { "e_hyg_token", "cookie_token_v2", "cookie_token", "ltoken_v2", "ltoken" }
            .Any(name => cookies.TryGetValue(name, out string? value) && value.Length > 0);
}

public static class MarketCookieParser
{
    internal const int MaxCookieFileBytes = 256 * 1024;

    public static CookieParseResult Parse(string? input) => Parse(input, onlyMihoyo: false);

    internal static CookieParseResult Parse(string? input, bool onlyMihoyo)
    {
        if (string.IsNullOrWhiteSpace(input))
            return Failed("Market.MissingCookie");
        if (input.Length > MaxCookieFileBytes)
            return Failed("Market.InvalidCookie");

        string content = input.Trim();
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        if (content.StartsWith('[') || content.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("cookies", out var nested))
                    root = nested;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    ReadBrowserExport(root, onlyMihoyo, cookies);
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (string key in new[] { "cookie_header", "cookieHeader", "cookie", "Cookie" })
                        if (GetString(root, key) is { } header)
                            return ParseHeader(header.Trim(), cookies);
                    foreach (var item in root.EnumerateObject())
                        if (item.Value.ValueKind == JsonValueKind.String &&
                            IsValidPair(item.Name, item.Value.GetString()?.Trim()))
                            cookies[item.Name] = item.Value.GetString()!.Trim();
                }
                else
                    return Failed("Market.InvalidCookie");
            }
            catch (JsonException)
            {
                return Failed("Market.InvalidCookie");
            }
        }
        else
            return ParseHeader(content, cookies);

        return BuildResult(cookies);
    }

    private static void ReadBrowserExport(JsonElement array, bool onlyMihoyo, Dictionary<string, string> cookies)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string? domain = GetString(item, "domain")?.Trim().TrimStart('.');
            if (!string.IsNullOrEmpty(domain) && !IsPublisherHost(domain, "mihoyo.com") &&
                (onlyMihoyo || (!IsPublisherHost(domain, "hoyolab.com") && !IsPublisherHost(domain, "hoyoverse.com"))))
                continue;
            string? name = GetString(item, "name")?.Trim();
            string? value = GetString(item, "value")?.Trim();
            if (IsValidPair(name, value))
                cookies[name!] = value!;
        }
    }

    private static CookieParseResult ParseHeader(string content, Dictionary<string, string> cookies)
    {
        if (content.Any(char.IsControl))
            return Failed("Market.InvalidCookie");
        if (content.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            content = content["Cookie:".Length..].Trim();
        foreach (string pair in content.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0)
                continue;
            string name = pair[..separator].Trim();
            string value = pair[(separator + 1)..].Trim();
            if (IsValidPair(name, value))
                cookies[name] = value;
        }
        return BuildResult(cookies);
    }

    private static CookieParseResult BuildResult(Dictionary<string, string> cookies)
    {
        return new() { Cookies = cookies, ErrorMessage = CookieParseResult.HasAuthentication(cookies) ? null : "Market.MissingCredential" };
    }

    internal static CookieParseResult Failed(string key) => new() { ErrorMessage = key };

    internal static bool IsPublisherHost(string host, string publisher) =>
        host.Equals(publisher, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + publisher, StringComparison.OrdinalIgnoreCase);

    internal static bool IsValidPair(string? name, string? value) =>
        !string.IsNullOrEmpty(name) && value is not null &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)) &&
        value.All(c => c is >= '!' and <= '~' && c is not ('"' or ',' or ';' or '\\'));

    private static string? GetString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
