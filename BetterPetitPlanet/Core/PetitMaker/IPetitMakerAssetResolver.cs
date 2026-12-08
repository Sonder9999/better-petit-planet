using System.Collections.Generic;

namespace BetterPetitPlanet.Core.PetitMaker;

/// <summary>
/// Health and availability status for the decoupled PetitMaker static build and art assets directories.
/// </summary>
public enum PetitMakerAssetAvailability
{
    /// <summary>Directory exists and contains expected non-empty resources.</summary>
    Available = 0,

    /// <summary>Directory exists but no asset files were found (procedural fallback active).</summary>
    Empty = 1,

    /// <summary>Directory does not exist yet (procedural fallback active).</summary>
    Missing = 2,
}

/// <summary>
/// Snapshot of resolved PetitMaker runtime paths and integrity diagnostics.
/// </summary>
public sealed record PetitMakerAssetResolution(
    string BaseDirectory,
    string DistDirectory,
    string DistIndexHtmlPath,
    bool IsDistReady,
    string AssetsDirectory,
    PetitMakerAssetAvailability AssetsAvailability,
    int AssetFileCount,
    IReadOnlyList<string> MissingRecommendedEntries);

/// <summary>
/// Resolves decoupled local PetitMaker dist and art asset directories without hardcoding absolute paths.
/// Users can drop artwork into <c>data/petitmaker-assets/</c> at any time and it takes effect automatically.
/// </summary>
public interface IPetitMakerAssetResolver
{
    /// <summary>Resolves the root directory for built PetitMaker Lite static files (<c>data/petitmaker-dist/</c>).</summary>
    string GetDistDirectory();

    /// <summary>Resolves the root directory for optional PetitMaker art assets (<c>data/petitmaker-assets/</c>).</summary>
    string GetAssetsDirectory();

    /// <summary>Checks whether <c>index.html</c> exists under the resolved dist directory.</summary>
    bool IsDistAvailable();

    /// <summary>Performs a non-blocking integrity check across dist and asset directories.</summary>
    PetitMakerAssetResolution Inspect();

    /// <summary>
    /// Resolves a relative asset path under <c>data/petitmaker-assets/</c>, guarding against directory traversal.
    /// Returns <see langword="null"/> if the path is invalid or escapes the assets root.
    /// </summary>
    string? TryResolveAssetFile(string relativePath);

    /// <summary>
    /// Converts a relative asset path into a virtual-host HTTPS URL (<c>https://petitmaker-assets.local/...</c>).
    /// Returns <see langword="null"/> if the relative path is invalid.
    /// </summary>
    string? TryBuildAssetUrl(string relativePath);
}
