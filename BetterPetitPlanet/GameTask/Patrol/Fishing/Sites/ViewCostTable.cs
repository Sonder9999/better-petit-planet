using System;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Twin;

namespace BetterPetitPlanet.GameTask.Patrol.Fishing.Sites;

internal sealed class ViewCostTable(FishingConfig config, MotionProfile profile)
{
    // Required view offsets indexed by the body's clockwise quarter turns from the local baseline.
    private readonly double[] _offsets = config.SideCastAllowed ? [0, 0, 180, 0] : [0, 90, 180, -90];
    internal double Baseline { get; } = CastSectorModel.ViewYawDeg(config.DefaultViewYawInland);

    internal double View(double bodyYaw, double? baseline = null)
    {
        double origin = baseline ?? Baseline;
        int index = (int)Math.Round(NavMath.Wrap360(bodyYaw - origin) / 90) % _offsets.Length;
        return NavMath.Wrap180(origin + _offsets[index]);
    }

    internal double Turn(double from, double to) => profile.CameraSeconds(NavMath.Wrap180(to - from));
    internal double Visit(double viewYaw) => 2 * Turn(Baseline, viewYaw);
}
