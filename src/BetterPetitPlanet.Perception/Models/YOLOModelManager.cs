using System.Collections.Concurrent;
using System.Drawing;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Perception;

public sealed class YOLOModelManager(ModelManifest manifest, IConfigService config, VisionOverrides overrides) : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DirectMLYOLODetector> _detectors = new(StringComparer.Ordinal);
    private readonly LatestVisionWorker _worker = new();
    private readonly ConcurrentDictionary<string, PreviewWorker> _previewWorkers = new(StringComparer.Ordinal);
    private (string Locale, int DeviceId)? _profile;
    private bool _disposed;

    public bool HasModel(string key) =>
        manifest.Resolve(key, config.Config.GetActiveClientProfile().ClientLocale ?? "common") is not null;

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
        var request = new PreviewRequest(image.Info, image.SourceROI, image.Width, image.Height,
            settings.GetActiveClientProfile().ClientLocale ?? "common", settings.General.DirectMLDeviceId, overrides.Current);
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
            if (!_detectors.TryGetValue(key, out var detector) && manifest.Resolve(key, profile.Locale) is { } model)
            {
                detector = new DirectMLYOLODetector(model, profile.DeviceId, overrides);
                _detectors.Add(key, detector);
            }
            return detector;
        }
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
        foreach (var detector in _detectors.Values)
            detector.Dispose();
        _detectors.Clear();
    }

    internal readonly record struct PreviewRequest(CaptureFrameInfo Frame, Rectangle Source, int Width, int Height,
        string Locale, int DeviceId, VisionThresholds Thresholds);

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
