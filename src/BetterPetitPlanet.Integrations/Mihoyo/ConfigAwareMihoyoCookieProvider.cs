using System.Text.Json.Serialization;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Integrations.Market;

namespace BetterPetitPlanet.Integrations.Mihoyo;

public sealed record MihoyoCookieLoadResult(bool HasCookie, [property: JsonIgnore] string CookieHeader, string? ErrorMessage)
{
    public override string ToString() => $"{nameof(MihoyoCookieLoadResult)} {{ HasCookie = {HasCookie}, ErrorMessage = {ErrorMessage} }}";
}

public interface IMihoyoCookieProvider
{
    Task<MihoyoCookieLoadResult> GetCookieHeaderAsync(CancellationToken ct = default);
}

public interface IMihoyoCookieStore
{
    Task<string> SaveCookiesAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken ct = default);
}

public sealed class ConfigAwareMihoyoCookieProvider(AppPathResolver paths, IConfigService config)
    : IMihoyoCookieProvider, IMihoyoCookieStore
{
    public const string DefaultCookieRelativePath = "data/mihoyo_cookies.json";
    private readonly object _gate = new();

    public Task<MihoyoCookieLoadResult> GetCookieHeaderAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(GetCookieHeader());
    }

    internal MihoyoCookieLoadResult GetCookieHeader()
    {
        lock (_gate)
        {
            var snapshot = config.Config;
            if (snapshot.ActiveClientRegion != GameClientRegion.CN)
                return new(false, "", "Market.UnsupportedRegion");

            var market = snapshot.Market;
            if (!string.IsNullOrWhiteSpace(market.CookieHeader))
                return ToLoadResult(MarketCookieParser.Parse(market.CookieHeader, onlyMihoyo: true));
            if (market.CookieFilePath == "")
                return new(false, "", "Market.MissingCookie");

            try
            {
                string[] candidates =
                [
                    string.IsNullOrWhiteSpace(market.CookieFilePath) ? paths.AppPath(DefaultCookieRelativePath)
                        : paths.ResolveConfiguredPath(market.CookieFilePath),
                    paths.AppPath(DefaultCookieRelativePath),
                    paths.DataPath("act.mihoyo.com_cookies.json"),
                    paths.ConfigPath("act.mihoyo.com_cookies.json"),
                    paths.ConfigPath("mihoyo_cookies.json")
                ];
                string? file = candidates.FirstOrDefault(File.Exists);
                if (file is null)
                    return new(false, "", "Market.MissingCookie");
                using var stream = File.OpenRead(file);
                if (stream.Length > MarketCookieParser.MaxCookieFileBytes)
                    return new(false, "", "Market.InvalidCookie");
                using var reader = new StreamReader(stream);
                return ToLoadResult(MarketCookieParser.Parse(reader.ReadToEnd(), onlyMihoyo: true));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return new(false, "", "Market.CookieReadFailed");
            }
        }
    }

    private static MihoyoCookieLoadResult ToLoadResult(CookieParseResult result) =>
        new(result.HasAuthToken, result.HasAuthToken ? result.CookieHeader : "", result.ErrorMessage);

    public Task<string> SaveCookiesAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(SaveCookies(cookies));
    }

    internal string SaveCookies(IReadOnlyDictionary<string, string> cookies)
    {
        var accepted = cookies.Where(cookie => MarketCookieParser.IsValidPair(cookie.Key, cookie.Value))
            .ToDictionary(cookie => cookie.Key, cookie => cookie.Value, StringComparer.Ordinal);
        if (!CookieParseResult.HasAuthentication(accepted))
            throw new InvalidDataException("Market.MissingCredential");

        lock (_gate)
        {
            string file = paths.AppPath(DefaultCookieRelativePath);
            JSONStorage.Write(file, accepted.Select(cookie => new { domain = ".mihoyo.com", name = cookie.Key, value = cookie.Value }));
            var settings = config.Config.Market;
            if (settings.CookieHeader is not null || settings.CookieFilePath is not (null or DefaultCookieRelativePath))
                config.Update(current => current with
                {
                    Market = current.Market with { CookieFilePath = DefaultCookieRelativePath, CookieHeader = null }
                });
            return file;
        }
    }

    internal void ClearCookie()
    {
        lock (_gate)
        {
            config.Update(current => current with
            {
                Market = current.Market with { CookieHeader = null, CookieFilePath = "" }
            });
            File.Delete(paths.AppPath(DefaultCookieRelativePath));
        }
    }
}
