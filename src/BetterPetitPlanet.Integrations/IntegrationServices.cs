using System.Diagnostics;
using System.Net;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Localization;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Flowers;
using BetterPetitPlanet.Integrations.Gameta;
using BetterPetitPlanet.Integrations.Market;
using BetterPetitPlanet.Integrations.Mihoyo;
using BetterPetitPlanet.Integrations.Update;
using BetterPetitPlanet.Integrations.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BetterPetitPlanet.Integrations;

public static class IntegrationServices
{
    public const string PublicHTTP = "BetterPetitPlanet.Integrations.Public";
    public const string MihoyoHTTP = "BetterPetitPlanet.Integrations.Mihoyo";
    public const string UpdateHTTP = "BetterPetitPlanet.Integrations.Update";

    public static IServiceCollection AddBetterPetitPlanetIntegrations(this IServiceCollection services)
    {
        services.TryAddSingleton<AppPathResolver>();
        services.TryAddSingleton<IConfigService, ConfigService>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ILocalizationService, JSONLocalizationService>();
        AddHTTPClient(services, PublicHTTP, TimeSpan.FromSeconds(25), allowRedirect: true, decompress: true);
        AddHTTPClient(services, MihoyoHTTP, TimeSpan.FromSeconds(15), allowRedirect: false, decompress: true);
        AddHTTPClient(services, UpdateHTTP, Timeout.InfiniteTimeSpan, allowRedirect: true, decompress: false);

        services.TryAddScoped(provider =>
            GametaWikiOptions.FromProfile(provider.GetRequiredService<IConfigService>().Config.GetActiveClientProfile()));
        services.TryAddScoped(provider => Create<GametaDiskCache>(provider,
            provider.GetRequiredService<GametaWikiOptions>().CacheTTL,
            provider.GetRequiredService<GametaWikiOptions>().CacheKey));
        services.TryAddScoped<IGametaRichWikiService>(provider => CreateWithHTTP<GametaRichWikiService>(provider, PublicHTTP));
        services.TryAddScoped<IWikiDataService>(provider => CreateWithHTTP<GametaWikiDataService>(provider, PublicHTTP));
        services.TryAddSingleton(provider => CreateWithHTTP<GametaImageCacheService>(provider, PublicHTTP));
        services.TryAddSingleton<WikiUnlockStore>();
        services.TryAddSingleton<WikiDisplaySettingsStore>();
        services.TryAddTransient(provider => FlowerHybridizationCalculator.LoadDefault(provider.GetRequiredService<AppPathResolver>()));

        services.TryAddScoped(provider => MihoyoMarketOptions.FromConfig(provider.GetRequiredService<IConfigService>().Config));
        services.TryAddSingleton<ConfigAwareMihoyoCookieProvider>();
        services.TryAddSingleton<IMihoyoCookieProvider>(provider => provider.GetRequiredService<ConfigAwareMihoyoCookieProvider>());
        services.TryAddSingleton<IMihoyoCookieStore>(provider => provider.GetRequiredService<ConfigAwareMihoyoCookieProvider>());
        services.TryAddScoped<IMarketDataService>(provider => CreateWithHTTP<MihoyoMarketDataService>(provider, MihoyoHTTP));
        services.TryAddScoped<IMarketService>(provider => CreateWithHTTP<MarketAPIClient>(provider, MihoyoHTTP));
        services.TryAddScoped<IMihoyoQRLoginService>(provider => CreateWithHTTP<MihoyoQRLoginService>(provider, MihoyoHTTP));
        services.TryAddSingleton(provider => CreateWithHTTP<MarketImageCacheService>(provider, PublicHTTP));
        services.TryAddSingleton<MarketBestPriceCacheStore>();
        services.TryAddSingleton(provider => CreateWithHTTP<OfficialCoverService>(provider, PublicHTTP));

        services.TryAddSingleton(provider => CreateWithHTTP<ManifestClient>(provider, UpdateHTTP));
        services.TryAddSingleton(provider => CreateWithHTTP<PackageDownloader>(provider, UpdateHTTP));
        services.TryAddSingleton<InstallApplier>();
        services.TryAddSingleton<UpdateMonitor>();
        return services;
    }

    private static T Create<T>(IServiceProvider provider, params object[] parameters) =>
        ActivatorUtilities.CreateInstance<T>(provider, parameters);

    private static T CreateWithHTTP<T>(IServiceProvider provider, string name) =>
        Create<T>(provider, provider.GetRequiredService<IHttpClientFactory>().CreateClient(name));

    private static void AddHTTPClient(IServiceCollection services, string name, TimeSpan timeout,
        bool allowRedirect, bool decompress)
    {
        services.AddHttpClient(name, client =>
        {
            client.Timeout = timeout;
            client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("BetterPetitPlanet/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = allowRedirect,
            // A null propagator keeps SocketsHttpHandler from installing its DiagnosticsHandler.
            ActivityHeadersPropagator = name == MihoyoHTTP ? null : DistributedContextPropagator.Current,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = decompress ? DecompressionMethods.All : DecompressionMethods.None
        }).RemoveAllLoggers();
    }
}
