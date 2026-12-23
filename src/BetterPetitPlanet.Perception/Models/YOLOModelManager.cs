using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Perception;

public sealed partial class YOLOModelManager(ModelManifest manifest, IConfigService config, VisionOverrides overrides) : IDisposable
{
    public const string FishingModelKey = VisionModelKeys.Fishing;
    private static readonly Regex VersionSuffixRegex = MyVersionSuffixRegex();

    [GeneratedRegex(@"_v(\d+(?:\.\d+)*)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MyVersionSuffixRegex();

    private readonly object _gate = new();
    private readonly Dictionary<string, (string Path, DirectMLYOLODetector Detector)> _detectors = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<YOLOModelInspectionResult>> _compatibleCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _selectedOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _modelVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly LatestVisionWorker _worker = new();
    private readonly ConcurrentDictionary<string, PreviewWorker> _previewWorkers = new(StringComparer.OrdinalIgnoreCase);
    private (string Locale, int DeviceId)? _profile;
    private bool _disposed;

    public string YOLOModelsDirectory => manifest.YOLOModelsDirectory;

    public ImmutableArray<string> GetDiscoverableModelKeys() => manifest.GetDiscoverableModelKeys();

    public long GetModelVersion(string key) => _modelVersions.GetValueOrDefault(key);

    public IReadOnlyList<YOLOModelInspectionResult> GetAvailableModels(string key, bool forceRefresh = false)
    {
        if (!forceRefresh && _compatibleCache.TryGetValue(key, out var cached))
            return cached;

        var template = manifest.GetTemplate(key);
        if (template is null)
            return [];

        var discovered = DiscoverCompatibleModels(template, manifest.GetModelSearchDirectories());
        _compatibleCache[key] = discovered;
        return discovered;
    }

    public static IReadOnlyList<YOLOModelInspectionResult> DiscoverCompatibleModels(
        ModelSpecification template,
        IEnumerable<string> searchDirectories)
    {
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var compatible = new List<YOLOModelInspectionResult>();

        foreach (string dir in searchDirectories)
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

                var result = YOLOModelInspector.Inspect(file, template);
                if (result.IsCompatible)
                    compatible.Add(result);
            }
        }

        compatible.Sort((a, b) => CompareCandidates(template, a, b));
        return compatible;
    }

    public YOLOModelInspectionResult? GetActiveModel(string key, bool forceRefresh = false)
    {
        string locale = config.Config.GetActiveClientProfile().ClientLocale ?? "common";
        return ResolveActiveSpec(key, locale, forceRefresh)?.Inspection;
    }

    public string? GetActiveModelFileName(string key, bool forceRefresh = false)
    {
        string locale = config.Config.GetActiveClientProfile().ClientLocale ?? "common";
        return ResolveActiveSpec(key, locale, forceRefresh) is { } resolved
            ? Path.GetFileName(resolved.Spec.Path)
            : null;
    }

    public int GetActiveInputMaxDimension(string key, int fallback = 960)
    {
        if (ResolveActiveSpec(key, config.Config.GetActiveClientProfile().ClientLocale ?? "common") is { } resolved)
        {
            int dim = resolved.Inspection is { } info
                ? Math.Max(info.InputWidth, info.InputHeight)
                : resolved.Spec.InputSize;
            if (dim is >= 32 and <= 2048)
                return dim;
        }
        return fallback;
    }

    public void SetActiveModel(string key, string? fileName)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            string normalized = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetFileName(fileName.Trim());
            if (string.IsNullOrEmpty(normalized))
                _selectedOverrides.TryRemove(key, out _);
            else
                _selectedOverrides[key] = normalized;

            _modelVersions.AddOrUpdate(key, 1, static (_, prev) => prev + 1);
            if (_detectors.Remove(key, out var existing))
                existing.Detector.Dispose();
        }
    }

    public bool HasModel(string key) =>
        ResolveActiveSpec(key, config.Config.GetActiveClientProfile().ClientLocale ?? "common") is not null;

    public bool TryDetectMat(string key, OpenCvSharp.Mat frame, out ImmutableArray<YOLODetection> detections)
    {
        detections = [];
        var detector = GetOrLoad(key);
        return detector is not null && detector.TryDetectMat(frame, out detections);
    }

    public async Task<YOLOObservation> DetectLatestAsync(
        string key, CaptureFrame image, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var unavailable = new YOLOObservation(image.Info, SignalStatus.Unavailable, []);
        return await _worker.Run(image.FrameSeq, () =>
        {
            if (cancellationToken.IsCancellationRequested)
                return unavailable;
            return GetOrLoad(key)?.Detect(image) ?? unavailable;
        }, unavailable).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Read-only previews share full-view detections without replacing gameplay inference requests.</summary>
    public async Task<YOLOObservation> DetectPreviewAsync(string key, CaptureFrame image, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = config.Config;
        string locale = settings.GetActiveClientProfile().ClientLocale ?? "common";
        string? activeModel = GetActiveModelFileName(key);
        var request = new PreviewRequest(image.Info, image.SourceROI, image.Width, image.Height,
            locale, settings.General.DirectMLDeviceId, activeModel ?? string.Empty, overrides.Current);
        var unavailable = new YOLOObservation(image.Info, SignalStatus.Unavailable, []);
        var worker = _previewWorkers.GetOrAdd(key, static _ => new());
        return await worker.Run(request, () => GetOrLoad(key, (request.Locale, request.DeviceId))?.Detect(image) ?? unavailable,
            unavailable, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private DirectMLYOLODetector? GetOrLoad(string key, (string Locale, int DeviceId)? expected = null)
    {
        lock (_gate)
        {
            if (_disposed)
                return null;
            var current = config.Config;
            var profile = (Locale: current.GetActiveClientProfile().ClientLocale ?? "common",
                DeviceId: current.General.DirectMLDeviceId);
            if (expected is { } requested && requested != profile)
                return null;
            if (_profile != profile)
            {
                DisposeModels();
                _profile = profile;
            }

            var resolved = ResolveActiveSpec(key, profile.Locale);
            if (resolved is null)
            {
                if (_detectors.Remove(key, out var stale))
                    stale.Detector.Dispose();
                return null;
            }

            if (_detectors.TryGetValue(key, out var entry))
            {
                if (string.Equals(entry.Path, resolved.Value.Spec.Path, StringComparison.OrdinalIgnoreCase))
                    return entry.Detector;

                entry.Detector.Dispose();
                _detectors.Remove(key);
            }

            var detector = new DirectMLYOLODetector(resolved.Value.Spec, profile.DeviceId, overrides, resolved.Value.Inspection);
            _detectors.Add(key, (resolved.Value.Spec.Path, detector));
            return detector;
        }
    }

    private (ModelSpecification Spec, YOLOModelInspectionResult? Inspection)? ResolveActiveSpec(
        string key, string locale, bool forceRefresh = false)
    {
        var template = manifest.GetTemplate(key);
        if (template is { AutoDiscover: true })
        {
            var available = GetAvailableModels(key, forceRefresh);
            if (available.Count > 0)
            {
                string? configured = GetConfiguredModelFileName(key);
                var chosen = !string.IsNullOrWhiteSpace(configured)
                    ? available.FirstOrDefault(m => string.Equals(m.FileName, configured, StringComparison.OrdinalIgnoreCase))
                        ?? available[0]
                    : available[0];
                return (template with { Path = chosen.FilePath, InputSize = Math.Max(chosen.InputWidth, chosen.InputHeight) }, chosen);
            }
        }

        return manifest.Resolve(key, locale) is { } fallback ? (fallback, null) : null;
    }

    private string? GetConfiguredModelFileName(string key)
    {
        if (_selectedOverrides.TryGetValue(key, out string? over) && !string.IsNullOrWhiteSpace(over))
            return over;

        return config.Config.GetSelectedModel(key);
    }

    private static int CompareCandidates(ModelSpecification template, YOLOModelInspectionResult a, YOLOModelInspectionResult b)
    {
        // Prefer full canonical class coverage (e.g. 6-class BPP models over 2-class partial models).
        int covCmp = b.MappedClassCount.CompareTo(a.MappedClassCount);
        if (covCmp != 0) return covCmp;

        // Prefer filenames matching a manifest-declared prefix for this logical model key.
        bool aPref = HasDeclaredPrefix(template, a.FileName);
        bool bPref = HasDeclaredPrefix(template, b.FileName);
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

    private static bool HasDeclaredPrefix(ModelSpecification template, string fileName)
    {
        if (template.FilePrefixes.IsDefaultOrEmpty)
            return fileName.StartsWith(template.Key + "_", StringComparison.OrdinalIgnoreCase);
        return template.FilePrefixes.Any(prefix =>
            fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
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
        lock (_gate)
        {
            _disposed = true;
            DisposeModels();
        }
    }

    private void DisposeModels()
    {
        foreach (var entry in _detectors.Values)
            entry.Detector.Dispose();
        _detectors.Clear();
    }

    internal readonly record struct PreviewRequest(CaptureFrameInfo Frame, Rectangle Source, int Width, int Height,
        string Locale, int DeviceId, string ModelFileName, VisionThresholds Thresholds);

    internal sealed class PreviewWorker
    {
        private readonly object _gate = new();
        private readonly LatestVisionWorker _worker = new();
        private PendingPreview? _latest;

        public Task<YOLOObservation> Run(PreviewRequest request, Func<YOLOObservation> detect,
            YOLOObservation dropped, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_latest is { } latest)
                {
                    if (request.Frame.FrameSeq < latest.Request.Frame.FrameSeq)
                        return Task.FromResult(dropped);
                    if (request == latest.Request && !latest.Skipped)
                    {
                        latest.Waiters?.Add(cancellationToken);
                        return latest.Result;
                    }
                }

                var preview = new PendingPreview(request, cancellationToken);
                _latest = preview;
                return preview.Result = _worker.Run(request.Frame.FrameSeq, () =>
                {
                    lock (_gate)
                    {
                        preview.Skipped = preview.Waiters!.TrueForAll(token => token.IsCancellationRequested);
                        preview.Waiters = null;
                        if (preview.Skipped)
                            return dropped;
                    }
                    return detect();
                }, dropped);
            }
        }

        private sealed class PendingPreview(PreviewRequest request, CancellationToken caller)
        {
            public PreviewRequest Request { get; } = request;
            public List<CancellationToken>? Waiters { get; set; } = [caller];
            public Task<YOLOObservation> Result { get; set; } = null!;
            public bool Skipped { get; set; }
        }
    }
}
