using System.Runtime.CompilerServices;
using BetterPetitPlanet.Core;
using OpenCvSharp;
using CoreVision = BetterPetitPlanet.Core.Vision;

namespace BetterPetitPlanet.Perception;

/// <summary>Load once at startup. Reload publishes an immutable revision for newly admitted frames.</summary>
public sealed class VisionOverrides
{
    private readonly CoreVision.VisionOverrides _overrides;
    private readonly ConditionalWeakTable<CoreVision.VisionThresholds, VisionThresholds> _views = new();

    public VisionOverrides(AppPathResolver paths) : this(new CoreVision.VisionOverrides(paths)) { }

    public VisionOverrides(CoreVision.VisionOverrides overrides) => _overrides = overrides;

    public VisionThresholds Current => _views.GetValue(_overrides.Current, static thresholds => new(thresholds));

    public void Reload() => _overrides.Reload();
}

public sealed class VisionThresholds
{
    private readonly CoreVision.VisionThresholds _thresholds;

    internal VisionThresholds(CoreVision.VisionThresholds thresholds)
    {
        _thresholds = thresholds;
    }

    public static VisionThresholds Empty { get; } = new(CoreVision.VisionThresholds.Empty);

    public double Number(string key, double fallback, double min = 0, double max = 1) =>
        _thresholds.Number(key, fallback, min, max);

    public (Scalar Lower, Scalar Upper) Color(string key, Scalar lower, Scalar upper)
    {
        if (_thresholds.TryGetColor(key, out var first, out var last))
            return (new Scalar(first.Hue, first.Saturation, first.Value), new Scalar(last.Hue, last.Saturation, last.Value));
        return (lower, upper);
    }
}
