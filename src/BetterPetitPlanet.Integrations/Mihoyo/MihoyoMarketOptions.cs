using System.Text;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Integrations.Market;

namespace BetterPetitPlanet.Integrations.Mihoyo;

public sealed record MihoyoMarketOptions
{
    public string APIBaseURL { get; init; } = "https://api-takumi.mihoyo.com";
    public string GameBiz { get; init; } = "hyg_cn";
    public string Lang { get; init; } = "zh-cn";
    public string Referer { get; init; } = "https://act.mihoyo.com/";
    public string Origin { get; init; } = "https://act.mihoyo.com";
    public string UserAgent { get; init; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    public int FilterPageLimit { get; init; } = 20;
    public int MinScanDelayMs { get; init; } = 900;
    public int MaxScanDelayMs { get; init; } = 1400;
    public int MaxRetryAttempts { get; init; } = 2;
    public int RetryBaseDelayMs { get; init; } = 500;
    public bool IsSupported { get; init; } = true;

    public static MihoyoMarketOptions FromConfig(AppConfig config)
    {
        var profile = config.GetActiveClientProfile();
        var endpoint = profile.Endpoints.CommunityAPIBaseUri;
        return new()
        {
            APIBaseURL = endpoint is { IsAbsoluteUri: true } ? endpoint.GetLeftPart(UriPartial.Path).TrimEnd('/') : "",
            IsSupported = config.ActiveClientRegion == GameClientRegion.CN && IsMihoyoURL(endpoint),
            Lang = string.Equals(profile.ClientLocale, "zh-Hans", StringComparison.OrdinalIgnoreCase)
                ? "zh-cn" : profile.ClientLocale?.ToLowerInvariant() ?? "zh-cn"
        };
    }

    internal HttpRequestMessage CreateRequest(HttpMethod method, string URL, string cookie, string? body = null)
    {
        if (!IsSupported || !Uri.TryCreate(URL, UriKind.Absolute, out var endpoint) || !IsMihoyoURL(endpoint))
            throw new InvalidOperationException("Market.UnsupportedRegion");
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        request.Headers.TryAddWithoutValidation("Referer", Referer);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (!string.IsNullOrEmpty(cookie))
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    internal static bool IsMihoyoURL(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } &&
        MarketCookieParser.IsPublisherHost(uri.Host, "mihoyo.com");
}
