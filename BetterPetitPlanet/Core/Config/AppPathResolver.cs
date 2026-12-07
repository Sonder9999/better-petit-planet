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
            || File.Exists(Path.Combine(dir, "BetterPetitPlanet.sln"));
    }
}
