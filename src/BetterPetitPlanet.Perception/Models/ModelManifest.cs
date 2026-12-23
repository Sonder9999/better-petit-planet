using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json.Serialization;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.Perception;

public sealed record ModelSpecification(
    string Key,
    string Path,
    int InputSize,
    float Confidence,
    float NMSIou,
    ImmutableArray<string> Classes,
    bool AllowCPUFallback,
    bool AutoDiscover = false,
    ImmutableArray<string> FilePrefixes = default,
    ImmutableArray<string> RequiredAnyClasses = default,
    ImmutableDictionary<string, ImmutableArray<string>>? ClassAliases = null);

/// <summary>Resolves only configured logical keys within the application model directory.</summary>
public sealed class ModelManifest
{
    private readonly AppPathResolver _paths;
    private readonly Dictionary<string, ModelEntry> _models;

    public ModelManifest(AppPathResolver paths) : this(paths, "Models/manifest.json") { }

    internal ModelManifest(AppPathResolver paths, string manifestPath)
    {
        _paths = paths;
        var manifest = VisionFiles.ReadJSON<ManifestData>(paths.AssetPath(manifestPath), "ModelManifest");
        _models = manifest?.Models ?? [];
    }

    public string YOLOModelsDirectory => _paths.AssetPath(Path.Combine("Models", "YOLO"));

    public IReadOnlyList<string> GetModelSearchDirectories() =>
    [
        YOLOModelsDirectory,
        _paths.AssetPath("Models")
    ];

    public ImmutableArray<string> GetDiscoverableModelKeys() =>
        _models.Where(pair => pair.Value is { AutoDiscover: true })
            .Select(pair => pair.Key)
            .ToImmutableArray();

    public ModelSpecification? GetTemplate(string key)
    {
        if (!_models.TryGetValue(key, out var entry) || entry is null)
            return null;
        return ToSpecification(key, string.Empty, entry);
    }

    public ModelSpecification? Resolve(string key, string locale = "common")
    {
        if (!_models.TryGetValue(key, out var entry) || entry is null)
            return null;

        foreach (string? candidate in LocalePaths(entry, locale))
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            try
            {
                // Resolve within Models, even if a manifest entry contains traversal segments.
                string path = _paths.AssetPath(Path.Combine("Models", candidate));
                string prefix = _paths.AssetPath("Models") + Path.DirectorySeparatorChar;
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Path.GetExtension(path), ".onnx", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                {
                    return ToSpecification(key, path, entry);
                }
            }
            catch (ArgumentException)
            {
                Trace.TraceWarning("ModelPathRejected");
            }
        }
        return null;
    }

    private static ModelSpecification ToSpecification(string key, string path, ModelEntry entry)
    {
        var classes = (entry.Classes ?? []).ToImmutableArray();
        var prefixes = entry.FilePrefixes is { Length: > 0 }
            ? entry.FilePrefixes.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToImmutableArray()
            : ImmutableArray.Create(key + "_");
        var required = (entry.RequiredAnyClasses ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .ToImmutableArray();

        ImmutableDictionary<string, ImmutableArray<string>>? aliases = null;
        if (entry.ClassAliases is { Count: > 0 })
        {
            var builder = ImmutableDictionary.CreateBuilder<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (canonical, values) in entry.ClassAliases)
            {
                if (string.IsNullOrWhiteSpace(canonical) || values is null)
                    continue;
                var list = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToImmutableArray();
                if (!list.IsEmpty)
                    builder[canonical.Trim()] = list;
            }
            if (builder.Count > 0)
                aliases = builder.ToImmutable();
        }

        return new(key, path, entry.InputSize, entry.Confidence, entry.NMSIou, classes, entry.AllowCPUFallback,
            entry.AutoDiscover, prefixes, required, aliases);
    }

    private static IEnumerable<string?> LocalePaths(ModelEntry entry, string locale)
    {
        foreach (string name in VisionFiles.LocaleFallbacks(locale))
        {
            if (entry.LocaleFiles.TryGetValue(name, out string? file))
                yield return file;
        }
        yield return entry.File;
    }

    private sealed record ManifestData(Dictionary<string, ModelEntry>? Models);
    private sealed record ModelEntry
    {
        public string? File { get; init; }
        [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
        public Dictionary<string, string> LocaleFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int InputSize { get; init; } = 640;
        public float Confidence { get; init; } = 0.45f;
        public float NMSIou { get; init; } = 0.45f;
        public string[]? Classes { get; init; }
        public bool AllowCPUFallback { get; init; }
        public bool AutoDiscover { get; init; }
        public string[]? FilePrefixes { get; init; }
        public string[]? RequiredAnyClasses { get; init; }
        public Dictionary<string, string[]>? ClassAliases { get; init; }
    }
}
