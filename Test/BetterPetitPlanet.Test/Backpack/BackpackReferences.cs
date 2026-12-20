using BetterPetitPlanet.GameTask.Backpack;
using BetterPetitPlanet.GameTask.Common;

namespace BetterPetitPlanet.Test.Backpack;

public sealed class BackpackReferences
{
    [Fact]
    public void ExternalCorrectionsAndCategoryPriority()
    {
        using var data = new ScanDirectory();
        File.WriteAllText(Path.Combine(data.Path, "collections_materials.json"),
            """{"Kind":"materials","Items":[{"Name":"银杏木"},{"Name":"红花"},{"Name":"白花"}]}""");
        File.WriteAllText(Path.Combine(data.Path, "collections_fish.json"),
            """{"Kind":"fish","Items":[{"Name":"银杏鱼"}]}""");
        var file = Path.Combine(data.Path, "typos.json");
        File.WriteAllText(file, """{"exactReplacements":{"很杏朩":"银杏木"}}""");
        var catalog = new BackpackCatalog(data.Path, CollectibleOcrCorrectionMap.LoadFromFiles(file));
        var mapped = catalog.Calibrate(BackpackTab.Planting, "很 杏 朩");
        Assert.Equal(MatchSource.Correction, mapped.MatchSource);
        Assert.Equal("银杏木", mapped.CalibratedName);
        Assert.Equal("银杏木", catalog.Calibrate(BackpackTab.Planting, "银杏术").CalibratedName);
        Assert.Equal("银杏鱼", catalog.Calibrate(BackpackTab.Creatures, "银杏术").CalibratedName);
        Assert.Equal(MatchSource.Ambiguous, catalog.Calibrate(BackpackTab.Planting, "蓝花").MatchSource);
        Assert.Equal(MatchSource.Unknown, catalog.Calibrate(BackpackTab.Planting, "123").MatchSource);
    }
}
