using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Integrations.Update;

public sealed record ReleaseManifest
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Version { get; init; } = "";
    public string Tag { get; init; } = "";
    public DateTimeOffset PublishedAt { get; init; }
    public string ReleaseNotes { get; init; } = "";
    public string Channel { get; init; } = "stable";
    public string? MinCompatibleAppVersion { get; init; }
    public bool Mandatory { get; init; }
    public IReadOnlyList<ReleaseNotice> Notices { get; init; } = [];
    public IReadOnlyList<string> Mirrors { get; init; } = [];
    public ReleasePackages Packages { get; init; } = new();

    public static ReleaseManifest Parse(string JSON)
    {
        using var document = JsonDocument.Parse(JSON);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Update.InvalidManifest");

        var manifest = document.RootElement.Deserialize<ReleaseManifest>(JSONStorage.Options);
        if (manifest is null)
            throw new InvalidDataException("Update.InvalidManifest");

        // Older manifests can omit schemaVersion. Both generations use the same wire field names.
        if (!document.RootElement.EnumerateObject().Any(property =>
                property.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase)))
            manifest = manifest with { SchemaVersion = 1 };

        if (manifest.SchemaVersion is < 1 or > CurrentSchemaVersion ||
            !SemanticVersionComparer.IsValid(manifest.Version) ||
            manifest.MinCompatibleAppVersion is { Length: > 0 } minimum && !SemanticVersionComparer.IsValid(minimum) ||
            !(string.Equals(manifest.Channel, "stable", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(manifest.Channel, "beta", StringComparison.OrdinalIgnoreCase)) ||
            manifest.Packages is null || manifest.Mirrors is null || manifest.Notices is null ||
            manifest.Notices.Any(notice => notice is null || string.IsNullOrWhiteSpace(notice.Id)))
            throw new InvalidDataException("Update.InvalidManifest");

        return manifest with { Channel = manifest.Channel.ToLowerInvariant() };
    }
}

public sealed record ReleaseNotice
{
    public string Id { get; init; } = "";
    public string Severity { get; init; } = "info";
    public string? MinVersion { get; init; }
    public string? MaxVersion { get; init; }
    public string? TitleKey { get; init; }
    public IReadOnlyDictionary<string, string>? Title { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Body { get; init; }
    [JsonPropertyName("url")]
    public string? URL { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }

    public bool AppliesTo(string version, DateTimeOffset now) =>
        (ExpiresAt is null || ExpiresAt > now) &&
        (string.IsNullOrEmpty(MinVersion) || SemanticVersionComparer.Compare(version, MinVersion) >= 0) &&
        (string.IsNullOrEmpty(MaxVersion) || SemanticVersionComparer.Compare(version, MaxVersion) <= 0);
}

public enum PackageKind { RuntimeBase, App, OCRModels, YOLOModels, DataPack, Songs, MusicSkins, BackpackAssets }

public sealed record ReleasePackages
{
    public PackageAsset? RuntimeBase { get; init; }
    public PackageAsset? App { get; init; }
    [JsonPropertyName("ocrModels")]
    public PackageAsset? OCRModels { get; init; }
    [JsonPropertyName("yoloModels")]
    public PackageAsset? YOLOModels { get; init; }
    public PackageAsset? DataPack { get; init; }
    public PackageAsset? Songs { get; init; }
    public PackageAsset? MusicSkins { get; init; }
    public PackageAsset? BackpackAssets { get; init; }

    internal IEnumerable<(PackageKind Kind, PackageAsset Asset)> Enumerate()
    {
        if (RuntimeBase is not null) yield return (PackageKind.RuntimeBase, RuntimeBase);
        if (App is not null) yield return (PackageKind.App, App);
        if (OCRModels is not null) yield return (PackageKind.OCRModels, OCRModels);
        if (YOLOModels is not null) yield return (PackageKind.YOLOModels, YOLOModels);
        if (DataPack is not null) yield return (PackageKind.DataPack, DataPack);
        if (Songs is not null) yield return (PackageKind.Songs, Songs);
        if (MusicSkins is not null) yield return (PackageKind.MusicSkins, MusicSkins);
        if (BackpackAssets is not null) yield return (PackageKind.BackpackAssets, BackpackAssets);
    }
}

public sealed record PackageAsset
{
    public string FileName { get; init; } = "";
    [JsonPropertyName("url")]
    public string URL { get; init; } = "";
    [JsonPropertyName("sha256")]
    public string SHA256 { get; init; } = "";
    public long SizeBytes { get; init; }
    public string Version { get; init; } = "";
    public string TargetSubPath { get; init; } = "";
    public IReadOnlyList<PackageFileAsset>? Files { get; init; }

    [JsonIgnore]
    public bool HasMultiFilePayload => Files is { Count: > 0 };

    public string ComputeEffectiveDigest()
    {
        if (Files is { Count: > 0 })
        {
            string joined = string.Join(
                ";",
                Files
                    .OrderBy(file => file.EffectiveRelativePath, StringComparer.OrdinalIgnoreCase)
                    .Select(file => $"{file.EffectiveRelativePath}:{file.SHA256.Trim().ToLowerInvariant()}"));
            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(joined));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        return SHA256.Trim();
    }
}

public sealed record PackageFileAsset
{
    public string FileName { get; init; } = "";
    [JsonPropertyName("url")]
    public string URL { get; init; } = "";
    [JsonPropertyName("sha256")]
    public string SHA256 { get; init; } = "";
    public long SizeBytes { get; init; }
    public string RelativePath { get; init; } = "";

    [JsonIgnore]
    internal string EffectiveRelativePath =>
        (string.IsNullOrWhiteSpace(RelativePath) ? FileName : RelativePath).Replace('\\', '/');
}

public sealed record InstalledState
{
    public string AppVersion { get; init; } = "";
    public string AppSHA256 { get; init; } = "";
    public string RuntimeBaseSHA256 { get; init; } = "";
    public string OCRModelsSHA256 { get; init; } = "";
    public string YOLOModelsSHA256 { get; init; } = "";
    public string DataPackSHA256 { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DataPackGeneration { get; init; }
    public string SongsSHA256 { get; init; } = "";
    public string MusicSkinsSHA256 { get; init; } = "";
    public string BackpackAssetsSHA256 { get; init; } = "";
    public DateTimeOffset UpdatedAt { get; init; }

    [JsonInclude]
    internal Dictionary<PackageKind, string[]> PackageFiles { get; init; } = [];

    internal InstalledState WithFiles(PackageKind kind, List<string> files) =>
        kind is PackageKind.Songs or PackageKind.MusicSkins ? this :
        this with { PackageFiles = new(PackageFiles) { [kind] = files.ToArray() } };

    internal string GetSHA256(PackageKind kind) => kind switch
    {
        PackageKind.App => AppSHA256,
        PackageKind.RuntimeBase => RuntimeBaseSHA256,
        PackageKind.OCRModels => OCRModelsSHA256,
        PackageKind.YOLOModels => YOLOModelsSHA256,
        PackageKind.DataPack => DataPackSHA256,
        PackageKind.Songs => SongsSHA256,
        PackageKind.MusicSkins => MusicSkinsSHA256,
        PackageKind.BackpackAssets => BackpackAssetsSHA256,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal InstalledState WithPackage(PackageKind kind, string digest, string releaseVersion) => kind switch
    {
        PackageKind.App => this with { AppVersion = releaseVersion, AppSHA256 = digest },
        PackageKind.RuntimeBase => this with { RuntimeBaseSHA256 = digest },
        PackageKind.OCRModels => this with { OCRModelsSHA256 = digest },
        PackageKind.YOLOModels => this with { YOLOModelsSHA256 = digest },
        PackageKind.DataPack => this with { DataPackSHA256 = digest },
        PackageKind.Songs => this with { SongsSHA256 = digest },
        PackageKind.MusicSkins => this with { MusicSkinsSHA256 = digest },
        PackageKind.BackpackAssets => this with { BackpackAssetsSHA256 = digest },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
