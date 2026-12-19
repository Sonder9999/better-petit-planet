namespace BetterPetitPlanet.Core;

/// <summary>A single published data-pack generation, with bundled files as the baseline.</summary>
public sealed class AppDataSnapshot
{
    private readonly AppPathResolver _install;
    private readonly AppPathResolver? _overlay;

    internal AppDataSnapshot(AppPathResolver install, Guid? generation)
    {
        _install = install;
        Generation = generation;
        if (generation is Guid id)
        {
            string directory = install.DataPackDirectory(id);
            UpdateFilePaths.EnsureNoReparsePoints(directory);
            if (!Directory.Exists(directory))
                throw new InvalidDataException("Update.InvalidDataPack");
            _overlay = new(directory);
        }
    }

    public Guid? Generation { get; }

    public string AssetPath(string relativePath) => Resolve(_install.AssetPath(relativePath));

    public string DataPath(string relativePath) => Resolve(_install.DataPath(relativePath));

    private string Resolve(string bundled)
    {
        if (_overlay is null)
            return bundled;
        string path = _overlay.AppPath(Path.GetRelativePath(_install.BaseDirectory, bundled));
        return File.Exists(path) ? path : bundled;
    }

    public IEnumerable<string> TemplateCandidates(string locale, string relativePath, bool includeCommon = true)
    {
        if (!string.IsNullOrEmpty(locale) && locale.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
        {
            while (!string.Equals(locale, "common", StringComparison.OrdinalIgnoreCase))
            {
                yield return AssetPath(Path.Combine("Templates", locale, relativePath));
                int separator = locale.LastIndexOf('-');
                if (separator <= 0)
                    break;
                locale = locale[..separator];
            }
        }
        if (includeCommon)
            yield return AssetPath(Path.Combine("Templates", "common", relativePath));
    }
}
