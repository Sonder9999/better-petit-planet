namespace BetterPetitPlanet.Integrations.Gameta;

public sealed class GametaImageCacheService(AppPathResolver paths, HttpClient client)
{
    private readonly RemoteAssetCache _cache = new(new AppPathResolver(paths.CachePath("gameta-images")), client);

    public Task<string?> GetImagePathAsync(string URL, CancellationToken cancellationToken = default) =>
        _cache.GetAsync(URL, 16 * 1024 * 1024, TimeSpan.FromDays(7),
            [".webp", ".png", ".jpg", ".jpeg", ".gif", ".svg"], null, cancellationToken);
}
