using System;
using BetterPetitPlanet.Core.DataSources.Contracts;
using BetterPetitPlanet.Core.DataSources.Gameta;
using BetterPetitPlanet.Core.DataSources.Mihoyo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.Core.DataSources;

public static class DataSourceServiceCollectionExtensions
{
    /// <summary>
    /// 注册 BetterPetitPlanet 双数据源真实适配器（替换已注册的 MockMarketDataService / MockWikiDataService）。
    /// </summary>
    public static IServiceCollection AddBppDataSources(
        this IServiceCollection services,
        Action<MihoyoMarketOptions>? configureMihoyo = null,
        Action<GametaWikiOptions>? configureGameta = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var mihoyoOptions = new MihoyoMarketOptions();
        configureMihoyo?.Invoke(mihoyoOptions);

        var gametaOptions = new GametaWikiOptions();
        configureGameta?.Invoke(gametaOptions);

        services.RemoveAll<MihoyoMarketOptions>();
        services.AddSingleton(mihoyoOptions);

        services.RemoveAll<GametaWikiOptions>();
        services.AddSingleton(gametaOptions);

        services.TryAddSingleton<IMihoyoCookieProvider>(sp =>
            new FileMihoyoCookieProvider(sp.GetRequiredService<MihoyoMarketOptions>()));

        services.RemoveAll<IMarketDataService>();
        services.AddSingleton<IMarketDataService>(sp =>
            new MihoyoMarketDataService(
                sp.GetRequiredService<IMihoyoCookieProvider>(),
                sp.GetRequiredService<MihoyoMarketOptions>(),
                httpClient: null,
                logger: sp.GetService<ILogger<MihoyoMarketDataService>>()));

        services.RemoveAll<IWikiDataService>();
        services.AddSingleton<IWikiDataService>(sp =>
            new GametaWikiDataService(
                sp.GetRequiredService<GametaWikiOptions>(),
                httpClient: null,
                logger: sp.GetService<ILogger<GametaWikiDataService>>()));

        services.RemoveAll<IGametaRichWikiService>();
        services.AddSingleton<IGametaRichWikiService>(sp =>
            new GametaRichWikiService(
                sp.GetRequiredService<GametaWikiOptions>(),
                logger: sp.GetService<ILogger<GametaRichWikiService>>()));

        services.TryAddSingleton<GametaImageCacheService>();
        services.TryAddSingleton<WikiUnlockStore>();
        services.TryAddSingleton<WikiDisplaySettingsStore>();

        return services;
    }
}
