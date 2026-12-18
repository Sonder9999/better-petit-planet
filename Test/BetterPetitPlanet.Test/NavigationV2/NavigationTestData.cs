using System.Text.Json;
using BetterPetitPlanet.GameTask.MapScanner.Reconstruct;
using BetterPetitPlanet.GameTask.Navigation.V2.Contracts;
using BetterPetitPlanet.GameTask.Navigation.V2.Sources.Island;

namespace BetterPetitPlanet.Test.NavigationV2;

internal sealed class IslandFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Latest = new(() => GameCacheSnapshotService.DiscoverCacheSets()
        .FirstOrDefault(set => set.MapKey.Scene == 2)?.MapKey.Prefix);

    internal static string LatestMapId => Latest.Value ?? throw new InvalidOperationException("Island cache unavailable");

    public IslandFactAttribute(bool requireAtlas = false)
    {
        if (Latest.Value is null)
            Skip = "No local Scene-2 island cache";
        else if (requireAtlas && IslandAtlasBinding.ResolveAtlasDirectory() is null)
            Skip = "No registered island atlas";
    }
}

internal static class NavigationTestData
{
    private static readonly string Root = Environment.GetEnvironmentVariable("BPP_NAV_REPLAY_ROOT")
        ?? Path.Combine(AppContext.BaseDirectory, "Fixtures", "NavigationV2");

    internal static string Phase01Dir => Path.Combine(Root, "nav_v2_phase0", "p0_1_unstuck");
    internal static string Phase02Dir => Path.Combine(Root, "nav_v2_phase0", "p0_2_kinematics_audio");
    internal static string Round4 => Path.Combine(Root, "nav_v2_phase1_qa", "round4", "case1");
    internal static string Round9 => Path.Combine(Root, "nav_v2_phase1_qa", "round9", "case4C", "frames");
    internal static string AtlasPath => IslandAtlasBinding.ResolveAtlasImagePath() ?? string.Empty;

    internal static void AssertRecordedFix(GridPoint actual, string name = "origin")
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Phase01Dir, "fixes.json")));
        var expected = doc.RootElement.EnumerateArray().Single(f => f.GetProperty("name").GetString() == name)
            .GetProperty("coarse");
        Assert.Equal(Math.Round(expected[0].GetDouble()), Math.Round(actual.Col));
        Assert.Equal(Math.Round(expected[1].GetDouble()), Math.Round(actual.Row));
    }

    internal static string? Missing(string[] sources)
    {
        foreach (string source in sources)
        {
            if (source == nameof(AtlasPath) ? File.Exists(AtlasPath) : Directory.Exists(source switch
                {
                    nameof(Phase01Dir) => Phase01Dir,
                    nameof(Phase02Dir) => Phase02Dir,
                    nameof(Round4) => Round4,
                    nameof(Round9) => Round9,
                    _ => throw new ArgumentException(source)
                })) continue;
            return $"Missing replay data: {source}. Set BPP_NAV_REPLAY_ROOT and supply a registered atlas.";
        }
        return null;
    }
}

internal sealed class ReplayFactAttribute : FactAttribute
{
    public ReplayFactAttribute(params string[] sources) => Skip = NavigationTestData.Missing(sources);
}

internal sealed class ReplayTheoryAttribute : TheoryAttribute
{
    public ReplayTheoryAttribute(params string[] sources) => Skip = NavigationTestData.Missing(sources);
}
