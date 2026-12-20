using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.PetitMaker;

/// <summary>
/// Default filesystem resolver for decoupled PetitMaker Lite dist and artwork directories.
/// Resolves <c>data/petitmaker-dist/</c> and <c>data/petitmaker-assets/</c> relative to <see cref="AppPathResolver.InstallRoot"/>,
/// with optional environment variable overrides (<c>BPP_PETITMAKER_DIST_DIR</c>, <c>BPP_PETITMAKER_ASSETS_DIR</c>).
/// </summary>
public sealed class PetitMakerAssetResolver : IPetitMakerAssetResolver
{
    public const string DistEnvVar = "BPP_PETITMAKER_DIST_DIR";
    public const string AssetsEnvVar = "BPP_PETITMAKER_ASSETS_DIR";
    public const string DistRelativePath = "data/petitmaker-dist";
    public const string AssetsRelativePath = "data/petitmaker-assets";

    private static readonly string[] RecommendedAssetSubdirs = ["icons", "surfaces", "fonts"];
    private static readonly HashSet<string> RecognizedAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".webp", ".avif", ".jpg", ".jpeg", ".svg", ".woff", ".woff2", ".json", ".glb", ".gltf",
    };

    private readonly string _baseDirectory;
    private readonly Func<string, string?> _envLookup;

    public PetitMakerAssetResolver(
        string? baseDirectory = null,
        Func<string, string?>? envLookup = null)
    {
        _baseDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(baseDirectory) ? AppPathResolver.InstallRoot : baseDirectory);
        _envLookup = envLookup ?? Environment.GetEnvironmentVariable;
    }

    public string GetDistDirectory()
    {
        string? overridePath = _envLookup(DistEnvVar);
        if (!string.IsNullOrWhiteSpace(overridePath))
            return Path.GetFullPath(overridePath.Trim());

        return Path.GetFullPath(Path.Combine(_baseDirectory, "data", "petitmaker-dist"));
    }

    public string GetAssetsDirectory()
    {
        string? overridePath = _envLookup(AssetsEnvVar);
        if (!string.IsNullOrWhiteSpace(overridePath))
            return Path.GetFullPath(overridePath.Trim());

        return Path.GetFullPath(Path.Combine(_baseDirectory, "data", "petitmaker-assets"));
    }

    public bool IsDistAvailable()
    {
        string indexPath = Path.Combine(GetDistDirectory(), "index.html");
        return File.Exists(indexPath);
    }

    public PetitMakerAssetResolution Inspect()
    {
        string distDir = GetDistDirectory();
        string indexHtml = Path.Combine(distDir, "index.html");
        bool distReady = File.Exists(indexHtml);

        string assetsDir = GetAssetsDirectory();
        var missingEntries = new List<string>();
        PetitMakerAssetAvailability availability;
        int fileCount = 0;

        if (!Directory.Exists(assetsDir))
        {
            availability = PetitMakerAssetAvailability.Missing;
            missingEntries.AddRange(RecommendedAssetSubdirs);
        }
        else
        {
            try
            {
                fileCount = Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories)
                    .Count(path => RecognizedAssetExtensions.Contains(Path.GetExtension(path)));
            }
            catch (IOException)
            {
                fileCount = 0;
            }
            catch (UnauthorizedAccessException)
            {
                fileCount = 0;
            }

            foreach (string sub in RecommendedAssetSubdirs)
            {
                string candidate = Path.Combine(assetsDir, sub);
                if (!Directory.Exists(candidate))
                    missingEntries.Add(sub);
            }

            availability = fileCount > 0
                ? PetitMakerAssetAvailability.Available
                : PetitMakerAssetAvailability.Empty;
        }

        return new PetitMakerAssetResolution(
            BaseDirectory: _baseDirectory,
            DistDirectory: distDir,
            DistIndexHtmlPath: indexHtml,
            IsDistReady: distReady,
            AssetsDirectory: assetsDir,
            AssetsAvailability: availability,
            AssetFileCount: fileCount,
            MissingRecommendedEntries: missingEntries);
    }

    public string? TryResolveAssetFile(string relativePath)
    {
        string? normalized = NormalizeSafeRelativePath(relativePath);
        if (normalized is null)
            return null;

        string root = GetAssetsDirectory();
        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        string fullPath = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            return null;

        return fullPath;
    }

    public string? TryBuildAssetUrl(string relativePath)
    {
        string? normalized = NormalizeSafeRelativePath(relativePath);
        if (normalized is null)
            return null;

        string escaped = string.Join('/', normalized.Split('/').Select(Uri.EscapeDataString));
        return $"https://{PetitMakerHostConfiguration.AssetsVirtualHostName}/{escaped}";
    }

    internal static string? NormalizeSafeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        string trimmed = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        if (trimmed.Length == 0)
            return null;

        // Reject URI schemes, drive letters, or traversal segments.
        if (trimmed.Contains("://", StringComparison.Ordinal) || trimmed.Contains(':'))
            return null;

        string[] segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return null;

        foreach (string seg in segments)
        {
            if (seg == "." || seg == ".." || seg.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
                return null;
        }

        return string.Join('/', segments);
    }
}
