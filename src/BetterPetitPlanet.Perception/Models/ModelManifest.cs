using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json.Serialization;
using BetterPetitPlanet.Core;

namespace BetterPetitPlanet.Perception;

public sealed record ModelSpecification(
    string Key, string Path, int InputSize, float Confidence, float NMSIou, ImmutableArray<string> Classes,
    bool AllowCPUFallback);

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

    public string YoloModelsDirectory => _paths.AssetPath(Path.Combine("Models", "YOLO"));

    public IReadOnlyList<string> GetModelSearchDirectories() =>
    [
        _paths.AssetPath(Path.Combine("Models", "YOLO")),
        _paths.AssetPath("Models")
    ];

    public ModelSpecification? GetTemplate(string key)
    {
        if (!_models.TryGetValue(key, out var entry) || entry is null)
            return null;
        return new(key, string.Empty, entry.InputSize, entry.Confidence, entry.NMSIou,
            (entry.Classes ?? []).ToImmutableArray(), entry.AllowCPUFallback);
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
                    return new(key, path, entry.InputSize, entry.Confidence, entry.NMSIou,
                        (entry.Classes ?? []).ToImmutableArray(), entry.AllowCPUFallback);
                }
            }
            catch (ArgumentException)
            {
                Trace.TraceWarning("ModelPathRejected");
            }
        }
        return null;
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
    }
}
