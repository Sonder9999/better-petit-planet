using System;
using System.Collections.Generic;
using System.IO;

namespace BetterPetitPlanet.Core.Config;

/// <summary>
/// Centralized resolver for application assets and data directories.
/// Prioritizes AppContext.BaseDirectory, then falls back to repository/workspace roots
/// during development or test runs without wandering outside the repository boundary.
/// </summary>
public static class AppPathResolver
{
    private const int DefaultMaxParentLevels = 8;

    /// <summary>
    /// Root installation directory containing user-facing folders (config/, data/) and root executables.
    /// When the main app lives inside an <c>app/</c> subdirectory, resolves to its parent directory;
    /// otherwise falls back to <see cref="AppContext.BaseDirectory"/>.
    /// </summary>
    public static string InstallRoot => ResolveInstallRoot(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("BPP_INSTALL_ROOT"));

    internal static string ResolveInstallRoot(string baseDirectory, string? envOverride)
    {
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            try
            {
                string fullEnv = Path.TrimEndingDirectorySeparator(Path.GetFullPath(envOverride));
                if (Directory.Exists(fullEnv))
                {
                    return fullEnv;
                }
            }
            catch
            {
                // Ignore malformed env override
            }
        }

        string trimmedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        if (string.Equals(Path.GetFileName(trimmedBase), "app", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(trimmedBase);
            if (!string.IsNullOrWhiteSpace(parent) &&
                (File.Exists(Path.Combine(parent, "BetterPetitPlanet.exe")) ||
                 File.Exists(Path.Combine(parent, "Uninstall.exe")) ||
                 Directory.Exists(Path.Combine(parent, "config")) ||
                 Directory.Exists(Path.Combine(parent, "data"))))
            {
                return parent;
            }
        }

        return trimmedBase;
    }

    /// <summary>
    /// Resolves the backpack assets directory (<c>data/backpack_assets</c>).
    /// Prefers the 5-item release root (<see cref="InstallRoot"/>), then the app base directory,
    /// then ancestor repository directories for development and test runs.
    /// </summary>
    public static string BackpackAssetsDirectory
    {
        get
        {
            string local = Path.Combine(InstallRoot, "data", "backpack_assets");
            if (Directory.Exists(local)) return local;
            string bundled = Path.Combine(AppContext.BaseDirectory, "data", "backpack_assets");
            if (Directory.Exists(bundled)) return bundled;
            return FindDirectory(Path.Combine("data", "backpack_assets")) ?? local;
        }
    }

    /// <summary>
    /// Returns unique existing candidate root directories in priority order.
    /// </summary>
    public static IReadOnlyList<string> GetSearchRoots(
        string? explicitRoot = null,
        int maxParentLevels = DefaultMaxParentLevels,
        bool includeProjectSubdir = false)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();

        void AddIfExists(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string full = Path.GetFullPath(path);
                if (visited.Add(full) && Directory.Exists(full))
                {
                    roots.Add(full);
                }
            }
            catch
            {
                // Ignore malformed paths
            }
        }

        AddIfExists(explicitRoot);
        AddIfExists(InstallRoot);
        AddIfExists(AppContext.BaseDirectory);
        AddIfExists(Directory.GetCurrentDirectory());

        CollectParentRoots(AppContext.BaseDirectory, maxParentLevels, includeProjectSubdir, AddIfExists);
        CollectParentRoots(Directory.GetCurrentDirectory(), maxParentLevels, includeProjectSubdir, AddIfExists);

        return roots;
    }

    /// <summary>
    /// Finds the first existing directory matching <paramref name="relativePath"/> under search roots.
    /// </summary>
    public static string? FindDirectory(
        string relativePath,
        string? explicitPath = null,
        Func<string, bool>? predicate = null,
        int maxParentLevels = DefaultMaxParentLevels,
        bool includeProjectSubdir = false)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && Directory.Exists(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        foreach (string root in GetSearchRoots(maxParentLevels: maxParentLevels, includeProjectSubdir: includeProjectSubdir))
        {
            string candidate = Path.Combine(root, relativePath);
            if (Directory.Exists(candidate) && (predicate == null || predicate(candidate)))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    /// <summary>
    /// Finds all unique existing directories matching <paramref name="relativePath"/> under search roots.
    /// </summary>
    public static IReadOnlyList<string> FindDirectories(
        string relativePath,
        string? explicitRoot = null,
        int maxParentLevels = DefaultMaxParentLevels,
        bool includeProjectSubdir = false)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();

        foreach (string root in GetSearchRoots(explicitRoot, maxParentLevels, includeProjectSubdir))
        {
            string candidate = Path.Combine(root, relativePath);
            if (Directory.Exists(candidate))
            {
                string full = Path.GetFullPath(candidate);
                if (visited.Add(full))
                {
                    results.Add(full);
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Resolves a file path under the application's config directory.
    /// </summary>
    public static string ConfigPath(string relativePath, string? baseRoot = null)
    {
        string root = string.IsNullOrWhiteSpace(baseRoot) ? InstallRoot : Path.GetFullPath(baseRoot);
        return Path.Combine(root, "config", NormalizeRelativePath(relativePath));
    }

    /// <summary>
    /// Resolves a file path under the application's persistent state directory (data/state).
    /// </summary>
    public static string StatePath(string relativePath, string? baseRoot = null)
    {
        string root = string.IsNullOrWhiteSpace(baseRoot) ? InstallRoot : Path.GetFullPath(baseRoot);
        return Path.Combine(root, "data", "state", NormalizeRelativePath(relativePath));
    }

    /// <summary>
    /// Resolves a file path under the Assets directory, probing search roots if needed.
    /// </summary>
    public static string AssetFilePath(string relativePath, string? explicitBaseRoot = null)
    {
        string normalized = NormalizeRelativePath(relativePath);
        if (!string.IsNullOrWhiteSpace(explicitBaseRoot))
        {
            string explicitCandidate = Path.Combine(Path.GetFullPath(explicitBaseRoot), "Assets", normalized);
            if (File.Exists(explicitCandidate))
            {
                return explicitCandidate;
            }
        }

        string? assetsDir = FindDirectory(
            "Assets",
            predicate: dir => File.Exists(Path.Combine(dir, normalized)),
            includeProjectSubdir: true);

        if (!string.IsNullOrWhiteSpace(assetsDir))
        {
            return Path.Combine(assetsDir, normalized);
        }

        string fallbackRoot = string.IsNullOrWhiteSpace(explicitBaseRoot)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(explicitBaseRoot);
        return Path.Combine(fallbackRoot, "Assets", normalized);
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        return relativePath
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);
    }

    private static void CollectParentRoots(
        string startDirectory,
        int maxParentLevels,
        bool includeProjectSubdir,
        Action<string?> add)
    {
        if (string.IsNullOrWhiteSpace(startDirectory) || maxParentLevels <= 0) return;

        try
        {
            var dir = new DirectoryInfo(startDirectory);
            for (int i = 0; i < maxParentLevels && dir != null; i++)
            {
                if (includeProjectSubdir)
                {
                    add(Path.Combine(dir.FullName, "BetterPetitPlanet"));
                }
                add(dir.FullName);

                // Stop once we reach the repository root so we never probe unrelated parent directories.
                if (IsRepositoryRoot(dir.FullName))
                {
                    break;
                }

                dir = dir.Parent;
            }
        }
        catch
        {
            // Ignore directory traversal errors
        }
    }

    private static bool IsRepositoryRoot(string dir)
    {
        return Directory.Exists(Path.Combine(dir, ".git"))
            || File.Exists(Path.Combine(dir, "BetterPetitPlanet.sln"))
            || File.Exists(Path.Combine(dir, "better_petit_planet.slnx"));
    }
}
