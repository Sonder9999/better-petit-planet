namespace BetterPetitPlanet.Integrations.Market;

public sealed class MarketImageCacheService(AppPathResolver paths, HttpClient client)
{
    private readonly RemoteAssetCache _cache = new(new AppPathResolver(paths.CachePath("market-icons")), client);

    public Task<string?> GetImagePathAsync(string URL, CancellationToken cancellationToken = default) =>
        _cache.GetAsync(URL, 8 * 1024 * 1024, TimeSpan.FromDays(7),
            [".webp", ".png", ".jpg", ".jpeg", ".gif"], "https://act.mihoyo.com/", cancellationToken);
}
