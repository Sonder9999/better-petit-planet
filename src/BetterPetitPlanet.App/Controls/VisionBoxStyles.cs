using BetterPetitPlanet.App.Infrastructure;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.App.Controls;

internal static class VisionBoxStyles
{
    public static (string Label, string? ColorHex, bool IsDashed) DescribeClass(string classKey, UILocalization text, float? confidence = null)
    {
        var (locKey, colorHex, isDashed) = classKey switch
        {
            "flower_seedling" => ("UI.Vision.Class.flower_seedling", "#94A3B8", true),
            "flower_bud" => ("UI.Vision.Class.flower_bud", "#FBBF24", true),
            "flower_bloom" => ("UI.Vision.Class.flower_bloom", "#EC4899", false),
            "crop" => ("UI.Vision.Class.crop", "#84CC16", false),
            "tree_mature" => ("UI.Vision.Class.tree_mature", "#22C55E", false),
            "tree_medium" => ("UI.Vision.Class.tree_medium", "#F59E0B", true),
            "bamboo" => ("UI.Vision.Class.bamboo", "#10B981", false),
            "cactus" => ("UI.Vision.Class.cactus", "#84CC16", false),
            FishingModelClasses.SingleShadow => ("UI.Vision.Class.single_shadow", "#34D399", true),
            FishingModelClasses.FiveSchool => ("UI.Vision.Class.five_school", "#38BDF8", false),
            FishingModelClasses.GoldenShadow => ("UI.Vision.Class.golden_shadow", "#FFB900", false),
            FishingModelClasses.Bobber => ("UI.Vision.Class.bobber", "#A78BFA", false),
            FishingModelClasses.AimRingSolid => ("UI.Vision.Class.aim_ring_solid", "#22C55E", false),
            FishingModelClasses.AimRingDashed => ("UI.Vision.Class.aim_ring_dashed", "#F97316", true),
            "aim_ring_invalid" => ("UI.Vision.Class.aim_ring_invalid", "#EF4444", true),
            "water_hook" => ("UI.Vision.Class.water_hook", "#FACC15", false),
            "fishing_line" => ("UI.Vision.Class.fishing_line", "#38BDF8", false),
            "line_search" => ("UI.Vision.Class.line_search", "#F59E0B", true),
            "bug_pin" => ("UI.Vision.Class.bug_pin", "#22C55E", false),
            "beach_pin" => ("UI.Vision.Class.beach_pin", "#38BDF8", false),
            _ => (string.Empty, null, false)
        };

        string name = string.IsNullOrEmpty(locKey) ? classKey : text.Get(locKey);
        string label = confidence is > 0f ? $"{name} {confidence.Value.ToString("P0", text.Culture)}" : name;
        return (label, colorHex, isDashed);
    }

    public static string DisplayName(string classKey, UILocalization text) => DescribeClass(classKey, text).Label;

    public static PreviewRectangle FromVisionBox(VisionOverlayBox box, UILocalization text)
    {
        var (label, colorHex, isDashed) = DescribeClass(box.Key, text, box.Confidence);
        return new PreviewRectangle(box.Bounds, PreviewAccent.Primary, label, colorHex, isDashed);
    }
}
