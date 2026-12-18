using System.Runtime.CompilerServices;

namespace BetterPetitPlanet.Test.NavigationV2;

public class ArchitectureBoundaryTest
{
    private static string Source([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "../../../BetterPetitPlanet/GameTask/Navigation/V2"));

    [Theory]
    [InlineData("Contracts")]
    [InlineData("Planning")]
    [InlineData("Twin")]
    [InlineData("Sources/Static")]
    [InlineData("../../Patrol/Coast")]
    [InlineData("../../Patrol/Fishing")]
    [InlineData("../../Patrol/Trees")]
    public void CoreHasNoIslandOrCacheDependencies(string area)
    {
        var files = Directory.GetFiles(Path.Combine(Source(), area), "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (string file in files)
        {
            var code = File.ReadAllText(file);
            if (area == "../../Patrol/Trees")
                Assert.DoesNotContain("AutoTree", code, StringComparison.OrdinalIgnoreCase);
            foreach (var forbidden in new[] { "MapScanner", "IslandNavigationContext", "NVDB", "BTID",
                "Sources.Island", "SceneUgcCache", "Navmesh", "BlockTerrainInfo", "cache_snapshot", "OpenCvSharp" })
                Assert.False(code.Contains(forbidden, StringComparison.OrdinalIgnoreCase), $"{file}: {forbidden}");
            if (area == "Contracts") Assert.DoesNotContain("using BetterPetitPlanet", code);
            if (area != "Sources/Static") Assert.DoesNotContain("Sources.Static", code);
        }
    }
}
