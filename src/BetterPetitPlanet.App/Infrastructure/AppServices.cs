using System.Net.Http;
using System.Windows.Controls;
using BetterPetitPlanet.App.Pages;
using BetterPetitPlanet.AutoInstrument;
using BetterPetitPlanet.AutoInstrument.GPUOverlay;
using BetterPetitPlanet.Automation;
using BetterPetitPlanet.Automation.Modules.BlueprintGuide;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.DailyTodo;
using BetterPetitPlanet.Integrations;
using BetterPetitPlanet.Integrations.Contracts;
using BetterPetitPlanet.Integrations.Gameta;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BetterPetitPlanet.App.Infrastructure;

public static class AppServices
{
    public static IServiceCollection AddBetterPetitPlanetApp(this IServiceCollection services, AppPathResolver paths)
    {
        services.TryAddSingleton(paths);
        services.AddBetterPetitPlanetAutomation()
            .AddBetterPetitPlanetAutoInstrument()
            .AddBetterPetitPlanetAutoInstrumentGPUOverlay()
            .AddBetterPetitPlanetIntegrations();

        services.AddScoped<GametaRichWikiService>(provider =>
            ActivatorUtilities.CreateInstance<GametaRichWikiService>(
                provider,
                provider.GetRequiredService<IHttpClientFactory>().CreateClient(IntegrationServices.PublicHTTP)));
        services.AddSingleton<IGametaRichWikiService, ScopedGametaRichWikiService>();

        services.AddSingleton<UILocalization>();
        services.AddSingleton<AppLifetime>();
        services.AddSingleton<RuntimeLog>();
        services.AddSingleton<DailyTodoStore>();
        services.AddSingleton<ShellAutomation>();
        services.AddSingleton<ShellUpdates>();
        services.AddSingleton<LiveOverlayCoordinator>();
        services.AddSingleton<RemoteImageLoader>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();

        services.AddPage<HomePage, HomePageViewModel>();
        services.AddPage<StarfriendMarketPage, StarfriendMarketPageViewModel>();
        services.AddPage<TriggerSettingsPage, TriggerSettingsPageViewModel>();

        services.AddPage<RecipesPage, RecipesPageViewModel>();
        services.AddPage<NeighborsPage, NeighborsPageViewModel>();
        services.AddPage<StarseaMapPage, StarseaMapPageViewModel>();
        services.AddPage<CompendiumPage, CompendiumPageViewModel>();
        services.AddPage<FlowerBreedingPage, FlowerBreedingPageViewModel>();

        services.AddPage<AutoInstrumentPage, AutoInstrumentPageViewModel>();
        services.AddPage<InstrumentSkinPage, InstrumentSkinPageViewModel>();
        services.AddPage<RhythmGamePage, RhythmGamePageViewModel>();

        services.AddSingleton<BlueprintGuideService>();
        services.AddPage<IslandCachePage, IslandCachePageViewModel>();
        services.AddPage<BlueprintGuidePage, BlueprintGuidePageViewModel>();
        services.AddPage<AutoFishingPage, AutoFishingPageViewModel>();
        services.AddPage<BeachcombingPage, BeachcombingViewModel>();
        services.AddPage<BugCatchingPage, BugCatchingViewModel>();
        services.AddPage<BugDetectionPage, BugDetectionViewModel>();
        services.AddPage<DailyRoutinePage, DailyRoutinePageViewModel>();
        services.AddPage<MapScannerPage, MapScannerPageViewModel>();
        services.AddPage<BackpackScannerPage, BackpackScannerPageViewModel>();
        services.AddPage<VisionLabPage, VisionLabPageViewModel>();

        services.AddTransient<HotkeyPage>();
        services.AddPage<SettingsPage, SettingsPageViewModel>();

        return services;
    }

    private static void AddPage<TPage, TViewModel>(this IServiceCollection services)
        where TPage : Page
        where TViewModel : class
    {
        services.AddSingleton<TViewModel>();
        services.AddTransient<TPage>();
    }
}
