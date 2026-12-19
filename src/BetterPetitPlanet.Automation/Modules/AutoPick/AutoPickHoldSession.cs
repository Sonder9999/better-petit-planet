using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.AutoPick;

internal sealed class AutoPickHoldSession(VisionThresholds thresholds)
{
    private double _peak;
    private double? _fullSinceMs;
    public int MaxDurationMs { get; } = (int)thresholds.Number("pickup.hold.maxMs", 700, 100, 2000);

    public static bool ShouldHold(AutoPickTriggerMode mode, double elapsedMs, bool clustered, VisionThresholds settings) =>
        mode switch
        {
            AutoPickTriggerMode.AlwaysHold => true,
            AutoPickTriggerMode.Smart => clustered
                ? elapsedMs < settings.Number("pickup.smart.decayMs", 4000, 1, 30000)
                : elapsedMs <= settings.Number("pickup.smart.windowMs", 2200, 1, 30000),
            _ => false
        };

    public bool ShouldRelease(HoldProgressSnapshot progress, double elapsedMs)
    {
        if (elapsedMs >= MaxDurationMs)
            return true;

        double fill = progress.YellowRatio;
        _peak = Math.Max(_peak, fill);
        if (_peak < thresholds.Number("pickup.hold.seen", .12))
        {
            return (elapsedMs >= thresholds.Number("pickup.hold.disappearMs", 90, 0, 2000) &&
                    progress.PillPresenceRatio < thresholds.Number("pickup.hold.presence", .35)) ||
                   (elapsedMs >= thresholds.Number("pickup.hold.noProgressMs", 320, 0, 2000) &&
                    _peak < thresholds.Number("pickup.hold.noProgress", .08));
        }

        // Require a falling edge, not a first sample inside the overlapping 12-15% band.
        if (fill < _peak && fill < thresholds.Number("pickup.hold.vanished", .15))
            return true;
        if (fill < thresholds.Number("pickup.hold.full", .85) ||
            progress.RightEdgeYellowRatio < thresholds.Number("pickup.hold.edgeFull", .90))
        {
            _fullSinceMs = null;
            return false;
        }
        _fullSinceMs ??= elapsedMs;
        return elapsedMs - _fullSinceMs >= thresholds.Number("pickup.hold.fullMs", 80, 0, 2000);
    }
}
