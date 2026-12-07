using System;
using System.Collections.Concurrent;
using BetterPetitPlanet.Core.Config;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Common.Yolo;

/// <summary>
/// Lazy-loading singleton manager for all Petit Vision YOLO11 ONNX models.
/// Shares loaded DirectML sessions between AutoFishing and VisionLab without duplicating VRAM.
/// </summary>
public sealed class YoloModelManager : IDisposable
{
    private readonly ILogger<YoloModelManager>? _logger;
    private readonly IConfigService? _configService;
    private readonly ConcurrentDictionary<YoloModelKind, Lazy<DirectMlYoloDetector>> _detectors = new();
    private volatile bool _isDisposed;

    public YoloModelManager(ILogger<YoloModelManager>? logger = null, IConfigService? configService = null)
    {
        _logger = logger;
        _configService = configService;
    }

    public DirectMlYoloDetector GetOrLoad(YoloModelKind kind)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        int deviceId = Math.Max(0, _configService?.Config.General.DirectMlDeviceId ?? 0);
        var lazy = _detectors.GetOrAdd(kind, k =>
            new Lazy<DirectMlYoloDetector>(() => new DirectMlYoloDetector(YoloModelCatalog.Get(k), _logger, deviceId: deviceId)));
        return lazy.Value;
    }

    public bool IsModelFilePresent(YoloModelKind kind) =>
        DirectMlYoloDetector.ResolveModelPath(YoloModelCatalog.Get(kind)) is not null;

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
