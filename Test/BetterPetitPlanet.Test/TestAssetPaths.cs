using System;
using System.IO;
using System.Text.Json;
using BetterPetitPlanet.Core.Config;
using Xunit;

namespace BetterPetitPlanet.Test;

public static class TestAssetKeys
{
    public const string FishingAssetsRoot = nameof(TestAssetConfig.FishingAssetsRoot);
    public const string FishingLabVideosRoot = nameof(TestAssetConfig.FishingLabVideosRoot);
    public const string InstrumentScreenshotsDir = nameof(TestAssetConfig.InstrumentScreenshotsDir);
    public const string InstrumentNegativeScreenshot = nameof(TestAssetConfig.InstrumentNegativeScreenshot);
    public const string InstrumentNightGrassScreenshot = nameof(TestAssetConfig.InstrumentNightGrassScreenshot);
    public const string MapScannerReal2KCapturesDir = nameof(TestAssetConfig.MapScannerReal2KCapturesDir);
    public const string MapScannerSnowy2KCapturesDir = nameof(TestAssetConfig.MapScannerSnowy2KCapturesDir);
    public const string RhythmVideosDir = nameof(TestAssetConfig.RhythmVideosDir);
    public const string RhythmAudioDir = nameof(TestAssetConfig.RhythmAudioDir);
}

public sealed class TestAssetConfig
{
    public string? FishingAssetsRoot { get; set; }
    public string? FishingLabVideosRoot { get; set; }
    public string? InstrumentScreenshotsDir { get; set; }
    public string? InstrumentNegativeScreenshot { get; set; }
    public string? InstrumentNightGrassScreenshot { get; set; }
    public string? MapScannerReal2KCapturesDir { get; set; }
    public string? MapScannerSnowy2KCapturesDir { get; set; }
    public string? RhythmVideosDir { get; set; }
    public string? RhythmAudioDir { get; set; }
}

/// <summary>
/// Loads local developer test asset paths from config/test.local.json (gitignored).
/// Copy config/test.example.json to config/test.local.json to enable local media/fixture tests.
/// </summary>
public static class TestAssetPaths
{
    private static readonly Lazy<TestAssetConfig> _config = new(LoadConfig);

    public static TestAssetConfig Config => _config.Value;

    public static string? FishingAssetsRoot => ResolveDirectory(Config.FishingAssetsRoot);

    public static string? FishingLabVideosRoot =>
        ResolveDirectory(Config.FishingLabVideosRoot)
        ?? (FishingAssetsRoot is { } root ? ResolveDirectory(Path.Combine(root, "lab_videos")) : null);

    public static string? InstrumentScreenshotsDir => ResolveDirectory(Config.InstrumentScreenshotsDir);
    public static string? InstrumentNegativeScreenshot => ResolveFile(Config.InstrumentNegativeScreenshot);
    public static string? InstrumentNightGrassScreenshot => ResolveFile(Config.InstrumentNightGrassScreenshot);
    public static string? MapScannerReal2KCapturesDir => ResolveDirectory(Config.MapScannerReal2KCapturesDir);
    public static string? MapScannerSnowy2KCapturesDir => ResolveDirectory(Config.MapScannerSnowy2KCapturesDir);
    public static string? RhythmVideosDir => ResolveDirectory(Config.RhythmVideosDir);
    public static string? RhythmAudioDir => ResolveDirectory(Config.RhythmAudioDir);

    public static string? GetPath(string key) => key switch
    {
        TestAssetKeys.FishingAssetsRoot => FishingAssetsRoot,
        TestAssetKeys.FishingLabVideosRoot => FishingLabVideosRoot,
        TestAssetKeys.InstrumentScreenshotsDir => InstrumentScreenshotsDir,
        TestAssetKeys.InstrumentNegativeScreenshot => InstrumentNegativeScreenshot,
        TestAssetKeys.InstrumentNightGrassScreenshot => InstrumentNightGrassScreenshot,
        TestAssetKeys.MapScannerReal2KCapturesDir => MapScannerReal2KCapturesDir,
        TestAssetKeys.MapScannerSnowy2KCapturesDir => MapScannerSnowy2KCapturesDir,
        TestAssetKeys.RhythmVideosDir => RhythmVideosDir,
        TestAssetKeys.RhythmAudioDir => RhythmAudioDir,
        _ => null
    };

    public static bool HasAssets(string[] keys, out string? skipReason)
    {
        foreach (string key in keys)
        {
            if (GetPath(key) is null)
            {
                skipReason = $"Local test asset '{key}' is not configured or does not exist. Copy config/test.example.json to config/test.local.json and set the path.";
                return false;
            }
        }

        skipReason = null;
        return true;
    }

    public static string? ResolveInstrumentScreenshot(string fileName)
    {
        if (InstrumentScreenshotsDir is not { } dir) return null;
        string path = Path.Combine(dir, fileName);
        return File.Exists(path) ? path : null;
    }

    private static string? ResolveDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string full = Path.GetFullPath(path);
        return Directory.Exists(full) ? full : null;
    }

    private static string? ResolveFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string full = Path.GetFullPath(path);
        return File.Exists(full) ? full : null;
    }

    private static TestAssetConfig LoadConfig()
    {
        foreach (string root in AppPathResolver.GetSearchRoots())
        {
            string candidate = Path.Combine(root, "config", "test.local.json");
            if (!File.Exists(candidate)) continue;

            try
            {
                string json = File.ReadAllText(candidate);
                return JsonSerializer.Deserialize<TestAssetConfig>(
                    json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new TestAssetConfig();
            }
            catch
            {
                return new TestAssetConfig();
            }
        }

        return new TestAssetConfig();
    }
}

/// <summary>
/// xUnit Fact that automatically marks the test as Skipped when required local assets are absent.
/// </summary>
public sealed class LocalAssetFactAttribute : FactAttribute
{
    public LocalAssetFactAttribute(params string[] requiredAssets)
    {
        if (!TestAssetPaths.HasAssets(requiredAssets, out string? reason))
        {
            Skip = reason;
        }
    }
}

/// <summary>
/// xUnit Theory that automatically marks the test as Skipped when required local assets are absent.
/// </summary>
public sealed class LocalAssetTheoryAttribute : TheoryAttribute
{
    public LocalAssetTheoryAttribute(params string[] requiredAssets)
    {
        if (!TestAssetPaths.HasAssets(requiredAssets, out string? reason))
        {
            Skip = reason;
        }
    }
}
