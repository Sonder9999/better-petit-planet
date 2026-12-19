using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;
using BetterPetitPlanet.Core.Beta;
using BetterPetitPlanet.GameTask.Navigation.V2.Diagnostics;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common;

public sealed class LiveMinimapNavigationService(NavRunCoordinator coordinator, MinimapRenderer renderer,
    IIslandCacheSessionService? cache = null) : IMinimapNavigationService
{
    public MinimapSnapshot? LatestSnapshot => coordinator.LatestMinimap;

    public Mat? RenderLatestBitmap(int? sizePx = null)
    {
        int size = System.Math.Clamp(sizePx ?? 512, 128, 1024);
        if (cache is not null) return cache.Render(new(Size: size));
        return LatestSnapshot is { } snapshot ? renderer.Render(snapshot, width: size, height: size) : null;
    }
}
