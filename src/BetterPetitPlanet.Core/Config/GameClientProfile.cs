using System.Collections.Immutable;
using System.IO.Enumeration;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Core.Config;

public enum GameClientRegion { CN, Global }

public sealed record GameClientEndpoints
{
    public Uri GametaBaseUri { get; init; } = new("https://gameta.gg/");
    public string? GametaLocale { get; init; }
    [JsonPropertyName("CommunityApiBaseUri")]
    public Uri? CommunityAPIBaseUri { get; init; }
}

public sealed record GameClientProfile
{
    public ImmutableArray<string> ProcessNamePatterns { get; init; }
    public ImmutableArray<string> WindowTitlePatterns { get; init; }
    public string? ClientLocale { get; init; }
    public GameClientEndpoints Endpoints { get; init; } = new();

    public bool Equals(GameClientProfile? other) => ReferenceEquals(this, other) ||
        (other is not null && ClientLocale == other.ClientLocale && Endpoints == other.Endpoints &&
         SamePatterns(ProcessNamePatterns, other.ProcessNamePatterns) && SamePatterns(WindowTitlePatterns, other.WindowTitlePatterns));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ClientLocale);
        hash.Add(Endpoints);
        AddPatternsHash(ref hash, ProcessNamePatterns);
        AddPatternsHash(ref hash, WindowTitlePatterns);
        return hash.ToHashCode();
    }

    private static bool SamePatterns(ImmutableArray<string> first, ImmutableArray<string> second) =>
        first.IsDefault == second.IsDefault && first.AsSpan().SequenceEqual(second.AsSpan());

    private static void AddPatternsHash(ref HashCode hash, ImmutableArray<string> patterns)
    {
        hash.Add(patterns.IsDefault ? -1 : patterns.Length);
        foreach (string pattern in patterns.AsSpan())
        {
            hash.Add(pattern);
        }
    }

    internal GameClientProfile WithDefaults(GameClientProfile defaults)
    {
        var endpoints = Endpoints ?? defaults.Endpoints;
        return this with
        {
            ProcessNamePatterns = ProcessNamePatterns.IsDefault ? defaults.ProcessNamePatterns : ProcessNamePatterns,
            WindowTitlePatterns = WindowTitlePatterns.IsDefault ? defaults.WindowTitlePatterns : WindowTitlePatterns,
            ClientLocale = ClientLocale ?? defaults.ClientLocale,
            Endpoints = endpoints with
            {
                GametaBaseUri = endpoints.GametaBaseUri ?? defaults.Endpoints.GametaBaseUri,
                GametaLocale = endpoints.GametaLocale ?? defaults.Endpoints.GametaLocale,
                CommunityAPIBaseUri = endpoints.CommunityAPIBaseUri ?? defaults.Endpoints.CommunityAPIBaseUri
            }
        };
    }

    internal bool MatchesWindow(string processName, string title)
    {
        // When both filters are configured, both must match the same top-level window.
        return (!ProcessNamePatterns.IsDefaultOrEmpty || !WindowTitlePatterns.IsDefaultOrEmpty) &&
            (ProcessNamePatterns.IsDefaultOrEmpty || Matches(ProcessNamePatterns, WithoutExe(processName), true)) &&
            (WindowTitlePatterns.IsDefaultOrEmpty || Matches(WindowTitlePatterns, title, false));
    }

    private static bool Matches(ImmutableArray<string> patterns, string value, bool processName) =>
        patterns.Any(pattern => !string.IsNullOrWhiteSpace(pattern) && FileSystemName.MatchesSimpleExpression(
            processName ? WithoutExe(pattern.Trim()) : pattern.Trim(), value, ignoreCase: true));

    private static string WithoutExe(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
}

public sealed record GameClientProfiles
{
    internal const string CnTitle = "\u661F\u5E03\u8C37\u5730";
    internal const string GlobalTitle = "Petit Planet";
    internal const string GlobalCompactTitle = "PetitPlanet";
    internal const string DefaultProcessName = "PetitPlanet.exe";

    private static readonly GameClientProfile CnDefaults = new()
    {
        ProcessNamePatterns = [DefaultProcessName],
        WindowTitlePatterns = [CnTitle],
        ClientLocale = "zh-Hans",
        Endpoints = new() { GametaLocale = "zh-hans", CommunityAPIBaseUri = new("https://api-takumi.mihoyo.com/") }
    };

    private static readonly GameClientProfile GlobalDefaults = CnDefaults with
    {
        WindowTitlePatterns = [GlobalTitle, GlobalCompactTitle],
        ClientLocale = "en",
        Endpoints = new() { GametaLocale = "en", CommunityAPIBaseUri = new("https://sg-public-api.hoyolab.com/") }
    };

    public GameClientProfile CN { get; init; } = CnDefaults;
    public GameClientProfile Global { get; init; } = GlobalDefaults;

    // A with-expression carries the effective values the editor originally saw.
    internal GameClientProfiles? EditBaseline { get; init; }

    public bool Equals(GameClientProfiles? other) => ReferenceEquals(this, other) ||
        (other is not null && CN == other.CN && Global == other.Global);

    public override int GetHashCode() => HashCode.Combine(CN, Global);

    public GameClientProfile GetProfile(GameClientRegion region) => region switch
    {
        GameClientRegion.CN => CN,
        GameClientRegion.Global => Global,
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    internal GameClientProfiles WithDefaults(GameClientProfiles? shipped = null)
    {
        var cn = shipped?.CN ?? CnDefaults;
        var global = shipped?.Global ?? GlobalDefaults;
        return this with
        {
            CN = CN?.WithDefaults(cn) ?? cn,
            Global = Global?.WithDefaults(global) ?? global
        };
    }
}
