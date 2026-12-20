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
}
