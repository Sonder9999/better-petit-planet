using BetterPetitPlanet.Automation.Navigation.Contracts;
using BetterPetitPlanet.Automation.Navigation.Runtime;
using BetterPetitPlanet.Automation.Navigation.Sources;
using BetterPetitPlanet.Automation.Primitives;
using BetterPetitPlanet.Automation.Modules.Backpack;
using BetterPetitPlanet.Automation.IslandCache;
using BetterPetitPlanet.Automation.Modules.AutoDialogue;
using BetterPetitPlanet.Automation.Modules.AutoFishing;
using BetterPetitPlanet.Automation.Modules.AutoFishing.Patrol;
using BetterPetitPlanet.Automation.Modules.AutoPick;
using BetterPetitPlanet.Automation.Modules.MapScanner;
using BetterPetitPlanet.Automation.Modules.QuickCatch;
using BetterPetitPlanet.Automation.Modules.RhythmGame;
using BetterPetitPlanet.Automation.Modules.StaminaGuard;
using BetterPetitPlanet.Automation.Modules.VisionLab;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;
using BetterPetitPlanet.Perception;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BetterPetitPlanet.Automation;

public static class AutomationServices
{
    public static IServiceCollection AddBetterPetitPlanetAutomation(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AppPathResolver>();
        services.TryAddSingleton<IConfigService, ConfigService>();
        services.TryAddSingleton<IGameWindowMonitor, GameWindowMonitor>();
        services.TryAddSingleton<ICaptureHub>(provider => CaptureHub.GetOrCreate(
            provider.GetRequiredService<IGameWindowMonitor>(), provider.GetRequiredService<IConfigService>(),
            provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IInputArbiter, InputArbiter>();
        services.TryAddSingleton<IInputActivityMonitor>(provider => (IInputActivityMonitor)provider.GetRequiredService<IInputArbiter>());
        services.TryAddSingleton<Core.Vision.VisionOverrides>();
        services.TryAddSingleton(provider => new VisionOverrides(provider.GetRequiredService<Core.Vision.VisionOverrides>()));
        services.TryAddSingleton<ModelManifest>();
        services.TryAddSingleton<YOLOModelManager>();
        services.TryAddSingleton<DirectMLOCREngine>();
        services.TryAddSingleton<IOCREngine>(provider => provider.GetRequiredService<DirectMLOCREngine>());
        services.TryAddSingleton<BackpackTextRecognizer>();
        services.TryAddSingleton<BackpackScanService>();
        services.TryAddSingleton<DirectMLDetEngine>();
        services.TryAddSingleton<PickupOCR>();
        services.TryAddSingleton<CollectibleOCRTracker>();
        services.TryAddSingleton<IPerceptionBus, PerceptionBus>();
        services.TryAddSingleton<ISceneGuard, SceneGuard>();
        services.TryAddSingleton<IStaminaGuardService, StaminaGuardService>();
        services.TryAddSingleton<IDialogSkipGuard, DialogSkipGuard>();
        services.TryAddSingleton<ISceneTransitionService, SceneTransitionService>();
        services.TryAddSingleton<IToolWheelService, ToolWheelService>();
        services.TryAddSingleton<VisionLabSnapshots>();
        services.TryAddSingleton<IIslandAtlasAligner, IslandAtlasAligner>();
        services.TryAddSingleton<IIslandCacheSession, IslandCacheSession>();
        services.TryAddSingleton<IMapRevisionView>(provider => provider.GetRequiredService<IIslandCacheSession>());
        services.TryAddSingleton<IIslandAtlasSource>(provider => provider.GetRequiredService<IIslandCacheSession>());
        services.TryAddSingleton<IMapRevisionSource>(provider => provider.GetRequiredService<IIslandCacheSession>());
        services.TryAddSingleton<MapScannerPipeline>();
        services.TryAddSingleton<RescueDialogReader>();
        services.TryAddSingleton<IUnstuckService, UnstuckService>();
        services.TryAddSingleton<INavMapSource, IslandNavigationMapSource>();
        services.TryAddSingleton<INavigationService, NavigationService>();
        services.TryAddSingleton<FishingHotspotRecorder>();
        services.TryAddSingleton<FishingPatrolCoordinator>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, AutoFishingModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, AutoPickModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, AutoDialogueModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, StaminaGuardModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, BeachcombingModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, BugCatchingModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, BugDetectionModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, VisionLabModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, RhythmGameModule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAutomationModule, MapScannerModule>());
        services.TryAddSingleton<IAutomationHost, AutomationHost>();
        return services;
    }
}
