using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Core.Config;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common.Yolo;

/// <summary>
/// Lazy-loading singleton manager for all Petit Vision YOLO ONNX models.
/// Supports dynamic discovery and hot-swapping of compatible ONNX models.
/// </summary>
public sealed partial class YoloModelManager : IDisposable
{
    private static readonly Regex VersionSuffixRegex = MyVersionSuffixRegex();

    [GeneratedRegex(@"_v(\d+(?:\.\d+)*)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MyVersionSuffixRegex();

    private readonly ILogger<YoloModelManager>? _logger;
    private readonly IConfigService? _configService;
    private readonly ConcurrentDictionary<YoloModelKind, Lazy<DirectMlYoloDetector>> _detectors = new();
    private readonly ConcurrentDictionary<YoloModelKind, IReadOnlyList<YoloModelInspectionResult>> _compatibleCache = new();
    private readonly ConcurrentDictionary<YoloModelKind, string> _selectedOverrides = new();
    private volatile bool _isDisposed;

    public YoloModelManager(ILogger<YoloModelManager>? logger = null, IConfigService? configService = null)
    {
        _logger = logger;
        _configService = configService;
    }

    public static string GetYoloModelsDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "Yolo");

    public static IReadOnlyList<string> GetModelSearchDirectories()
    {
        string baseDir = AppContext.BaseDirectory;
        return
        [
            Path.Combine(baseDir, "Assets", "Models", "Yolo"),
            Path.Combine(baseDir, "Assets", "Models"),
            Path.Combine(baseDir, "assets", "models", "yolo")
        ];
    }

    public IReadOnlyList<YoloModelInspectionResult> GetAvailableModels(YoloModelKind kind, bool forceRefresh = false)
    {
        if (!forceRefresh && _compatibleCache.TryGetValue(kind, out var cached))
            return cached;

        var spec = YoloModelCatalog.Get(kind);
        var discovered = DiscoverCompatibleModels(spec);
        _compatibleCache[kind] = discovered;
        return discovered;
    }

    public static IReadOnlyList<YoloModelInspectionResult> DiscoverCompatibleModels(
        YoloModelSpec spec,
        IEnumerable<string>? searchDirectories = null)
    {
        var dirs = searchDirectories ?? GetModelSearchDirectories();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var compatible = new List<YoloModelInspectionResult>();

        foreach (string dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (string file in files)
            {
                string fileName = Path.GetFileName(file);
                if (!seenNames.Add(fileName))
                    continue;

                var result = YoloModelInspector.Inspect(file, spec);
                if (result.IsCompatible)
                    compatible.Add(result);
            }
        }

        compatible.Sort((a, b) => CompareCandidates(spec, a, b));
        return compatible;
    }

    public string? GetActiveModelFileName(YoloModelKind kind, bool forceRefresh = false)
    {
        string? configured = GetConfiguredModelFileName(kind);
        if (kind != YoloModelKind.Fishing)
            return string.IsNullOrWhiteSpace(configured) ? YoloModelCatalog.Get(kind).FileName : configured;

        var available = GetAvailableModels(kind, forceRefresh);
        if (available.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(configured))
        {
            var matched = available.FirstOrDefault(m =>
                string.Equals(m.FileName, configured, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                return matched.FileName;
        }

        return available[0].FileName;
    }

    public string? ResolveActiveModelPath(YoloModelKind kind, bool forceRefresh = false)
    {
        if (kind == YoloModelKind.Fishing)
        {
            var available = GetAvailableModels(kind, forceRefresh);
            if (available.Count == 0)
                return null;

            string? configured = GetConfiguredModelFileName(kind);
            if (!string.IsNullOrWhiteSpace(configured))
            {
                var matched = available.FirstOrDefault(m =>
                    string.Equals(m.FileName, configured, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                    return matched.FilePath;
            }

            return available[0].FilePath;
        }

        return DirectMlYoloDetector.ResolveModelPath(YoloModelCatalog.Get(kind));
    }

    public void SetActiveModel(YoloModelKind kind, string? fileName)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        string normalized = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetFileName(fileName.Trim());
        if (string.IsNullOrEmpty(normalized))
            _selectedOverrides.TryRemove(kind, out _);
        else
            _selectedOverrides[kind] = normalized;

        if (_detectors.TryRemove(kind, out var oldLazy) && oldLazy.IsValueCreated)
        {
            try { oldLazy.Value.Dispose(); }
            catch { /* best effort */ }
        }
    }

    public DirectMlYoloDetector GetOrLoad(YoloModelKind kind)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        int deviceId = Math.Max(0, _configService?.Config.General.DirectMlDeviceId ?? 0);
        var lazy = _detectors.GetOrAdd(kind, k =>
            new Lazy<DirectMlYoloDetector>(() =>
            {
                var spec = YoloModelCatalog.Get(k);
                string? resolvedPath = ResolveActiveModelPath(k);
                return new DirectMlYoloDetector(spec, _logger, explicitModelPath: resolvedPath, deviceId: deviceId);
            }));
        return lazy.Value;
    }

    public bool IsModelFilePresent(YoloModelKind kind) =>
        ResolveActiveModelPath(kind) is not null;

    private string? GetConfiguredModelFileName(YoloModelKind kind)
    {
        if (_selectedOverrides.TryGetValue(kind, out string? over) && !string.IsNullOrWhiteSpace(over))
            return over;

        if (kind == YoloModelKind.Fishing)
            return _configService?.Config.AutoFishing.ModelFileName;

        return null;
    }

    private static int CompareCandidates(YoloModelSpec spec, YoloModelInspectionResult a, YoloModelInspectionResult b)
    {
        // Prefer full canonical class coverage (e.g., 6-class BPP models over 2-class fish-only models).
        int covCmp = b.MappedClassCount.CompareTo(a.MappedClassCount);
        if (covCmp != 0) return covCmp;

        // Prefer filenames starting with the spec ID prefix (e.g. "fishing_").
        string prefix = spec.Id + "_";
        bool aPref = a.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        bool bPref = b.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        if (aPref != bPref) return bPref.CompareTo(aPref);

        // Prefer higher version suffix (e.g. _v5 > _v4 > _v2 > _v1).
        var aVer = ExtractVersion(a.FileName);
        var bVer = ExtractVersion(b.FileName);
        if (aVer is not null && bVer is not null)
        {
            int verCmp = bVer.CompareTo(aVer);
            if (verCmp != 0) return verCmp;
        }
        else if (aVer is not null || bVer is not null)
        {
            return aVer is not null ? -1 : 1;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName);
    }

    private static Version? ExtractVersion(string fileName)
    {
        var match = VersionSuffixRegex.Match(fileName);
        if (!match.Success) return null;
        string raw = match.Groups[1].Value;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major))
            return new Version(major, 0);
        return Version.TryParse(raw, out var v) ? v : null;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        foreach (var kv in _detectors)
        {
            if (kv.Value.IsValueCreated)
            {
                try { kv.Value.Value.Dispose(); }
                catch { /* best effort */ }
            }
        }
        _detectors.Clear();
    }
}
