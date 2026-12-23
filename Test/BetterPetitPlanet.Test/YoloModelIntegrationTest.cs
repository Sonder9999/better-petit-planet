using System;
using System.IO;
using BetterPetitPlanet.GameTask.Common.Yolo;
using Xunit;

namespace BetterPetitPlanet.Test;

public sealed class YoloModelIntegrationTest
{
    [Fact]
    public void ModelCatalogUsesUniqueRelativeFilesAndConsistentLookup()
    {
        var specs = YoloModelCatalog.All;
        Assert.NotEmpty(specs);
        Assert.Equal(specs.Count, specs.Select(spec => spec.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var spec in specs)
        {
            Assert.Same(spec, YoloModelCatalog.Get(spec.Kind));
            Assert.Equal(spec.Id + ".onnx", spec.FileName);
            Assert.Equal(Path.GetFileName(spec.FileName), spec.FileName);
            Assert.NotEmpty(spec.Classes);
        }
    }

    [Fact]
    public void InspectorMapsStandardAndAliasFishingClassNames()
    {
        var parsed = YoloModelInspector.ParseClassNames(
            "{0: 'single_shadow', 1: 'five_school', 2: 'golden_shadow', 3: 'bobber', 4: 'aim_ring_solid', 5: 'aim_ring_dashed'}");
        Assert.Equal(6, parsed.Count);
        Assert.Equal("golden_shadow", parsed[2]);

        int[] standard = YoloModelInspector.BuildCanonicalClassMap(
            YoloModelCatalog.Fishing,
            ["single_shadow", "five_school", "golden_shadow", "bobber", "aim_ring_solid", "aim_ring_dashed"],
            hasMetadataNames: true);
        Assert.Equal([0, 1, 2, 3, 4, 5], standard);

        int[] genericAliases = YoloModelInspector.BuildCanonicalClassMap(
            YoloModelCatalog.Fishing,
            ["fish", "gold_fish", "float"],
            hasMetadataNames: true);
        Assert.Equal([0, 2, 3], genericAliases);

        int[] nonFishing = YoloModelInspector.BuildCanonicalClassMap(
            YoloModelCatalog.Fishing,
            ["tree_mature", "bamboo", "cactus"],
            hasMetadataNames: true);
        Assert.All(nonFishing, id => Assert.Equal(-1, id));
    }
}
