using System.Text.Json.Serialization;

namespace BetterPetitPlanet.UpdateCore;

public sealed class ReleaseManifest
{
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonPropertyName("publishedAt")]
    public DateTimeOffset PublishedAt { get; set; }

    [JsonPropertyName("releaseNotes")]
    public string ReleaseNotes { get; set; } = string.Empty;

    [JsonPropertyName("mirrors")]
    public List<string> Mirrors { get; set; } = [];

    [JsonPropertyName("packages")]
    public ReleasePackages Packages { get; set; } = new();
}

public sealed class ReleasePackages
{
    [JsonPropertyName("runtimeBase")]
    public PackageAsset? RuntimeBase { get; set; }

    [JsonPropertyName("app")]
    public PackageAsset? App { get; set; }

    [JsonPropertyName("ocrModels")]
    public PackageAsset? OcrModels { get; set; }

    [JsonPropertyName("yoloModels")]
    public PackageAsset? YoloModels { get; set; }

    [JsonPropertyName("songs")]
    public PackageAsset? Songs { get; set; }

    [JsonPropertyName("musicSkins")]
    public PackageAsset? MusicSkins { get; set; }

    [JsonPropertyName("backpackAssets")]
    public PackageAsset? BackpackAssets { get; set; }
}

public sealed class PackageAsset
{
    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("targetSubPath")]
    public string TargetSubPath { get; set; } = string.Empty;

    [JsonPropertyName("files")]
    public List<PackageFileAsset>? Files { get; set; }
}

public sealed class PackageFileAsset
{
    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;
}

public sealed class InstalledState
{
    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = string.Empty;

    [JsonPropertyName("runtimeBaseSha256")]
    public string RuntimeBaseSha256 { get; set; } = string.Empty;

    [JsonPropertyName("ocrModelsSha256")]
    public string OcrModelsSha256 { get; set; } = string.Empty;

    [JsonPropertyName("yoloModelsSha256")]
    public string YoloModelsSha256 { get; set; } = string.Empty;

    [JsonPropertyName("songsSha256")]
    public string SongsSha256 { get; set; } = string.Empty;

    [JsonPropertyName("musicSkinsSha256")]
    public string MusicSkinsSha256 { get; set; } = string.Empty;

    [JsonPropertyName("backpackAssetsSha256")]
    public string BackpackAssetsSha256 { get; set; } = string.Empty;

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class SemanticVersionComparer
{
    public static int Compare(string? left, string? right)
    {
        var a = Parse(left);
        var b = Parse(right);

        var cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0) return cmp;
        cmp = a.Minor.CompareTo(b.Minor);
        if (cmp != 0) return cmp;
        cmp = a.Patch.CompareTo(b.Patch);
        if (cmp != 0) return cmp;
        cmp = a.Revision.CompareTo(b.Revision);
        if (cmp != 0) return cmp;

        var aHasPre = !string.IsNullOrEmpty(a.Prerelease);
        var bHasPre = !string.IsNullOrEmpty(b.Prerelease);
        if (!aHasPre && !bHasPre) return 0;
        if (!aHasPre && bHasPre) return 1;
        if (aHasPre && !bHasPre) return -1;

        return string.Compare(a.Prerelease, b.Prerelease, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNewer(string? candidate, string? current) => Compare(candidate, current) > 0;

    private static (int Major, int Minor, int Patch, int Revision, string Prerelease) Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (0, 0, 0, 0, string.Empty);
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        var prerelease = string.Empty;
        var dashIndex = trimmed.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = trimmed[(dashIndex + 1)..];
            trimmed = trimmed[..dashIndex];
        }

        var parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int GetPart(int index) =>
            index < parts.Length && int.TryParse(parts[index], out var value) ? value : 0;

        return (GetPart(0), GetPart(1), GetPart(2), GetPart(3), prerelease);
    }
}
