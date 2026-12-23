using System.Drawing;
using BetterPetitPlanet.Core.Geometry;

namespace BetterPetitPlanet.Perception.Fishing;

internal static class FishingRegions
{
    public static readonly AnchoredRect Viewport = new(0, 0, 1, 1, AnchorMode.Center16x9);
    public static readonly AnchoredRect Button = new(0.012, 0.012, 0.067, 0.119, AnchorMode.BottomRight);
    public static readonly AnchoredRect WaterHook = new(0.160, 0.140, 0.700, 0.700, AnchorMode.Center16x9);
    public static readonly AnchoredRect InitialAimRing = new(0.260, 0.230, 0.480, 0.420, AnchorMode.Center16x9);
    // Include the perimeter of the ring even when steering at the edge of WaterShadow.
    public static readonly AnchoredRect AimRing = new(0.095, 0.070, 0.810, 0.710, AnchorMode.Center16x9);
    public static readonly AnchoredRect InvalidRing = new(0.200, 0.220, 0.600, 0.560, AnchorMode.Center16x9);
    public static readonly AnchoredRect LineBase = new(0.260, 0.180, 0.680, 0.520, AnchorMode.Center16x9);
    public static readonly AnchoredRect WaterShadow = new(0.151, 0.139, 0.698, 0.565, AnchorMode.Center16x9);
    public static readonly AnchoredRect Sparkles = new(0.200, 0.200, 0.600, 0.520, AnchorMode.Center16x9);

    public static double LengthScale(Size client) => CoordinateMapper.ToClientPixels(Viewport, client).Height / 1080.0;
}
