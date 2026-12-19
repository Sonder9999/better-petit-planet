using BetterPetitPlanet.AutoInstrument.Instruments;
using BetterPetitPlanet.AutoInstrument.Playback;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.AutoInstrument.Skins;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Core.Vision;
using BetterPetitPlanet.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BetterPetitPlanet.AutoInstrument;

public static class AutoInstrumentServices
{
    public static IServiceCollection AddBetterPetitPlanetAutoInstrument(this IServiceCollection services)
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
        services.TryAddSingleton<VisionOverrides>();
        services.TryAddSingleton<PetitScoreParser>();
        services.TryAddSingleton<MIDIScoreParser>();
        services.TryAddSingleton<AutoInstrumentLibraryService>();
        services.TryAddSingleton<InstrumentRegistry>();
        services.TryAddSingleton<InstrumentCoordinateService>();
        services.TryAddSingleton<InstrumentDetector>();
        services.TryAddSingleton<AutoInstrumentPlaybackOptions>();
        services.TryAddSingleton<AutoInstrumentReadinessGate>();
        services.TryAddSingleton<AutoInstrumentReadinessCoordinator>();
        services.TryAddSingleton<AutoInstrumentPlaybackService>();
        services.TryAddSingleton<AutoInstrumentSessionCoordinator>();
        services.TryAddSingleton<AutoInstrumentTimelineControl>();
        services.TryAddSingleton<InstrumentSkinResourceLimits>();
        services.TryAddSingleton<InstrumentSkinPackageValidator>();
        services.TryAddSingleton<InstrumentSkinAssetCache>();
        services.TryAddSingleton<ReferenceSkinCatalog>();
        services.TryAddSingleton<InstrumentSkinRepository>();
        services.TryAddSingleton<InstrumentSkinPackageImporter>();
        return services;
    }
}
