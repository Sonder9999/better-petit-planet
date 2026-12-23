using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterPetitPlanet.AutoInstrument.Skins;

/// <summary>Reusable admission boundary for installed packages and future staged imports. Does not decode pixels.</summary>
public sealed class InstrumentSkinPackageValidator
{
    private readonly InstrumentSkinResourceLimits _limits;
    internal InstrumentSkinResourceLimits Limits => _limits;
    public InstrumentSkinPackageValidator(InstrumentSkinResourceLimits? limits = null)
    {
        _limits = limits ?? new();
        _limits.Validate();
    }

    public static void ValidateId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128 ||
            !Regex.IsMatch(id, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]*\z") ||
            Regex.IsMatch(id, @"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z", RegexOptions.IgnoreCase))
            throw new ArgumentException("AutoInstrument.Skin.InvalidId", nameof(id));
        if (id.Equals("default", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("AutoInstrument.Skin.InvalidId", nameof(id));
    }

    public static string ResolvePath(string packageDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(packageDirectory) || string.IsNullOrWhiteSpace(relativePath) ||
            Path.IsPathRooted(relativePath) || relativePath.Contains(':') || relativePath.Contains("..") ||
            relativePath.Split('/', '\\').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDeviceName(part)))
            throw new ArgumentException("AutoInstrument.Skin.InvalidResourcePath");
        string extension = Path.GetExtension(relativePath).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".json"))
            throw new ArgumentException("AutoInstrument.Skin.InvalidResourcePath");
        string root = Path.GetFullPath(packageDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string resolved = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!resolved.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("AutoInstrument.Skin.InvalidResourcePath");
        RejectReparsePoints(resolved);
        return resolved;
    }

    private static bool IsDeviceName(string part) => Regex.IsMatch(part.Split('.')[0],
        @"\A(CON|PRN|AUX|NUL|COM[0-9\u00b9\u00b2\u00b3]|LPT[0-9\u00b9\u00b2\u00b3])\z", RegexOptions.IgnoreCase);

    internal static void RejectReparsePoints(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("AutoInstrument.Skin.ReparsePoint");
        }
    }

    /// <summary>Bounded metadata discovery. Assets and hashes are validated only when the package is loaded.</summary>
    public InstrumentSkinManifest ReadManifest(string packageDirectory, string expectedId)
    {
        ValidateId(expectedId);
        RejectReparsePoints(packageDirectory);
        if (!Directory.Exists(packageDirectory)) throw new DirectoryNotFoundException("AutoInstrument.Skin.InvalidManifest");
        string path = ResolvePath(packageDirectory, "skin.json");
        InstrumentSkinManifest manifest;
        using (var stream = OpenRead(path))
        {
            if (stream.Length > _limits.MaxManifestBytes) throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
            manifest = JsonSerializer.Deserialize<InstrumentSkinManifest>(stream, new JsonSerializerOptions { MaxDepth = 32 })
                ?? throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        }
        if (manifest.SchemaVersion != 1) throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        ValidateId(manifest.Id);
        if (!manifest.Id.Equals(expectedId, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(Path.TrimEndingDirectorySeparator(packageDirectory)).Equals(expectedId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        if (string.IsNullOrWhiteSpace(manifest.DisplayName)) throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        if (manifest.Capabilities == null || manifest.Capabilities.Count != 1 || manifest.Capabilities[0] != "native-v1")
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        if (manifest.Effects is { } effects &&
            (!double.IsFinite(effects.HitEffectDurationMs) || effects.HitEffectDurationMs < 1 || effects.HitEffectDurationMs > 2000 ||
             !double.IsFinite(effects.HitEffectScale) || effects.HitEffectScale < 0.1 || effects.HitEffectScale > 4))
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        if (manifest.ContentHashes == null) throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        ValidateColors(manifest.Colors);
        return manifest;
    }

    private static void ValidateColors(InstrumentSkinColors? colors)
    {
        if (colors == null) return;
        foreach (var (name, value) in new[]
        {
            ("primaryAccent", colors.PrimaryAccent), ("secondaryAccent", colors.SecondaryAccent),
            ("holdColor", colors.HoldColor), ("trackBackground", colors.TrackBackground),
            ("laneGuide", colors.LaneGuide), ("centerGuide", colors.CenterGuide),
            ("judgementLine", colors.JudgementLine), ("keyLabel", colors.KeyLabel),
            ("keyAutoGlow", colors.KeyAutoGlow), ("keyManualGlow", colors.KeyManualGlow)
        })
        {
            if (value != null && !InstrumentSkinColor.TryParse(value, out _))
                throw new InvalidOperationException($"AutoInstrument.Skin.InvalidColor {name}");
        }
    }

    public InstrumentSkinManifest ValidateDirectory(string packageDirectory, string expectedId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manifest = ReadManifest(packageDirectory, expectedId);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Stack<string>();
        directories.Push(packageDirectory);
        int directoryCount = 0;
        long bytes = 0;
        long pixels = 0;
        while (directories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (++directoryCount > _limits.MaxFiles) throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                    directories.Push(entry);
                    continue;
                }
                string relative = Path.GetRelativePath(packageDirectory, entry);
                string path = ResolvePath(packageDirectory, relative);
                if (files.Count >= _limits.MaxFiles) throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                if (!files.TryAdd(relative.Replace('\\', '/'), path))
                    throw new InvalidOperationException("AutoInstrument.Skin.DuplicatePath");
                using var stream = OpenRead(path);
                long length = stream.Length;
                if (length > _limits.MaxPackageBytes - bytes) throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                bytes += length;
                if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (length > _limits.MaxManifestBytes) throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                    using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
                }
                else
                {
                    if (length > _limits.MaxImageBytes) throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                    var header = InstrumentSkinImageHeader.Read(stream, Path.GetExtension(path), _limits);
                    pixels += (long)header.Width * header.Height;
                    if (pixels > _limits.MaxTotalImagePixels) throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                }
            }
        }
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relative, hash) in manifest.ContentHashes)
        {
            string normalized = Path.GetRelativePath(packageDirectory, ResolvePath(packageDirectory, relative)).Replace('\\', '/');
            if (!files.ContainsKey(normalized) || normalized.Equals("skin.json", StringComparison.OrdinalIgnoreCase) ||
                hash == null || !Regex.IsMatch(hash, @"\A[0-9a-fA-F]{64}\z") || !hashes.TryAdd(normalized, hash))
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
        }
        foreach (var (relative, path) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (relative.Equals("skin.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (!hashes.TryGetValue(relative, out var hash)) throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
            using var stream = OpenRead(path);
            ValidateHash(stream, hash, cancellationToken);
        }
        foreach (var (_, relative) in InstrumentSkinRepository.GetTextures(manifest))
        {
            if (relative is null)
                continue;
            string path = ResolvePath(packageDirectory, relative);
            if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidTextureFormat");
            if (!files.ContainsKey(Path.GetRelativePath(packageDirectory, path).Replace('\\', '/')))
                throw new FileNotFoundException("AutoInstrument.Skin.PackageNotFound");
        }
        // Keep normalized keys for decoder-side hash revalidation on the same locked stream.
        manifest.ContentHashes = hashes;
        return manifest;
    }

    internal static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    public ReferenceSkinDefinition ReadThemeDefinition(string packageDirectory, string expectedId)
    {
        ValidateId(expectedId);
        RejectReparsePoints(packageDirectory);
        if (!Directory.Exists(packageDirectory))
            throw new DirectoryNotFoundException("AutoInstrument.Skin.InvalidManifest");
        string path = ResolvePath(packageDirectory, "theme.json");
        ReferenceSkinDefinition definition;
        using (var stream = OpenRead(path))
        {
            if (stream.Length > _limits.MaxManifestBytes)
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
            definition = JsonSerializer.Deserialize<ReferenceSkinDefinition>(stream,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true, MaxDepth = 32 })
                ?? throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        }
        ValidateId(definition.Id);
        if (!definition.Id.Equals(expectedId, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(Path.TrimEndingDirectorySeparator(packageDirectory)).Equals(expectedId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        if (string.IsNullOrWhiteSpace(definition.DisplayName) || definition.NoteTextures.Count < 2)
            throw new InvalidOperationException("AutoInstrument.Skin.InvalidManifest");
        return definition;
    }

    public ReferenceSkinDefinition ValidateThemeDirectory(string packageDirectory, string expectedId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var definition = ReadThemeDefinition(packageDirectory, expectedId);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Stack<string>();
        directories.Push(packageDirectory);
        int directoryCount = 0;
        long bytes = 0;
        long pixels = 0;
        while (directories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (++directoryCount > _limits.MaxFiles)
                        throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                    directories.Push(entry);
                    continue;
                }
                string relative = Path.GetRelativePath(packageDirectory, entry);
                string path = ResolvePath(packageDirectory, relative);
                if (files.Count >= _limits.MaxFiles)
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                if (!files.TryAdd(relative.Replace('\\', '/'), path))
                    throw new InvalidOperationException("AutoInstrument.Skin.DuplicatePath");
                using var stream = OpenRead(path);
                long length = stream.Length;
                if (length > _limits.MaxPackageBytes - bytes)
                    throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                bytes += length;
                if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (length > _limits.MaxManifestBytes)
                        throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                    using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
                }
                else
                {
                    if (length > _limits.MaxImageBytes)
                        throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                    var header = InstrumentSkinImageHeader.Read(stream, Path.GetExtension(path), _limits);
                    pixels += (long)header.Width * header.Height;
                    if (pixels > _limits.MaxTotalImagePixels)
                        throw new InvalidOperationException("AutoInstrument.Skin.InvalidPackage");
                }
            }
        }

        foreach (string requiredTexture in definition.NoteTextures.Take(2))
        {
            string resolved = ResolvePath(packageDirectory, requiredTexture);
            if (Path.GetExtension(resolved).Equals(".json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("AutoInstrument.Skin.InvalidTextureFormat");
            if (!files.ContainsKey(Path.GetRelativePath(packageDirectory, resolved).Replace('\\', '/')))
                throw new FileNotFoundException("AutoInstrument.Skin.PackageNotFound");
        }
        return definition;
    }

    internal static void ValidateHash(Stream stream, string expectedHash, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer[..count]);
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("AutoInstrument.Skin.HashMismatch");
        stream.Position = 0;
    }

}
