using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Common.Yolo;
using OpenCvSharp;
using Serilog;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.GameTask.AutoFishing;

public enum FishingSampleBucket
{
    PosCaught,
    NegWaitTimeout,
    NegCancelOor,
    HardLowConf,
    NegEmptyWater
}

public sealed record FishingSampleContext(
    string MapKey = "unknown",
    double Col = 0,
    double Row = 0,
    int Layer = 0,
    double WaterYawDeg = 0,
    double CameraYawDeg = 0,
    string Source = "stationary");

public sealed record FishingSampleStats(
    int PosCaught,
    int NegWaitTimeout,
    int NegCancelOor,
    int HardLowConf,
    int Dropped,
    int Failed,
    int NegEmptyWater = 0);

/// <summary>
/// Lightweight, non-blocking fish shadow sample collector and closed-loop auto-sorter.
/// Saves raw unmodified frames (.jpg) plus YOLO prediction and lighting metadata (.json)
/// into pos_caught/, neg_wait_timeout/, neg_cancel_oor/, and hard_low_conf/ on a single
/// background worker thread so live fishing latency is never impacted.
/// </summary>
public sealed class FishingSampleCollector : IDisposable
{
    public const string EnvSampleDir = "BPP_FISH_SAMPLE_DIR";
    public const string EnvDisable = "BPP_FISH_SAMPLE_DISABLE";
    public const float HardLowConfMin = 0.15f;
    public const float HardLowConfMax = 0.35f;

    private static readonly Lazy<FishingSampleCollector> SharedInstance = new(() => new FishingSampleCollector());
    public static FishingSampleCollector Shared => SharedInstance.Value;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _rootDirectory;
    private readonly bool? _enabledOverride;
    private readonly int _jpegQuality;
    private readonly long _hardLowConfCooldownMs;
    private readonly long _emptyWaterCooldownMs;
    private readonly int _maxOutcomePerBucket;
    private readonly int _maxHardLowConf;
    private readonly int _maxEmptyWater;
    private readonly Channel<SampleItem> _channel;
    private readonly Task _workerTask;
    private readonly CancellationTokenSource _cts = new();

    private long _sequence;
    private long _lastHardLowConfMs = long.MinValue;
    private long _lastEmptyWaterMs = long.MinValue;
    private int _pendingCount;
    private int _posCaught;
    private int _negWaitTimeout;
    private int _negCancelOor;
    private int _hardLowConf;
    private int _negEmptyWater;
    private int _dropped;
    private int _failed;
    private int _disposed;

    public string RootDirectory => _rootDirectory;
    public bool IsEnabled => _enabledOverride ?? BetterPetitPlanet.Core.Services.DiagnosticPolicy.IsFishingSampleCollectionEnabled;

    public FishingSampleCollector(
        string? rootDirectory = null,
        bool? enabled = null,
        int queueCapacity = 64,
        int jpegQuality = 92,
        long hardLowConfCooldownMs = 5000,
        int maxOutcomePerBucket = 600,
        int maxHardLowConf = 300,
        long emptyWaterCooldownMs = 30000,
        int maxEmptyWater = 300)
    {
        _rootDirectory = ResolveRootDirectory(rootDirectory);
        _enabledOverride = enabled;
        _jpegQuality = Math.Clamp(jpegQuality, 70, 100);
        _hardLowConfCooldownMs = Math.Max(0, hardLowConfCooldownMs);
        _emptyWaterCooldownMs = Math.Max(0, emptyWaterCooldownMs);
        _maxOutcomePerBucket = Math.Max(1, maxOutcomePerBucket);
        _maxHardLowConf = Math.Max(1, maxHardLowConf);
        _maxEmptyWater = Math.Max(1, maxEmptyWater);

        _channel = Channel.CreateBounded<SampleItem>(new BoundedChannelOptions(Math.Max(4, queueCapacity))
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false
        });
        _workerTask = Task.Run(ProcessLoopAsync);
    }

    public static string BucketFolderName(FishingSampleBucket bucket) => bucket switch
    {
        FishingSampleBucket.PosCaught => "pos_caught",
        FishingSampleBucket.NegWaitTimeout => "neg_wait_timeout",
        FishingSampleBucket.NegCancelOor => "neg_cancel_oor",
        FishingSampleBucket.HardLowConf => "hard_low_conf",
        FishingSampleBucket.NegEmptyWater => "neg_empty_water",
        _ => "hard_low_conf"
    };

    public static bool HasAnyFishShadow(IReadOnlyList<YoloDetection>? detections)
    {
        if (detections is null || detections.Count == 0)
            return false;
        for (int i = 0; i < detections.Count; i++)
        {
            if (detections[i].ClassId is 0 or 1 or 2)
                return true;
        }
        return false;
    }

    public static bool HasHardLowConfidenceFish(IReadOnlyList<YoloDetection>? detections)
    {
        if (detections is null || detections.Count == 0)
            return false;
        for (int i = 0; i < detections.Count; i++)
        {
            var d = detections[i];
            if (d.ClassId is 0 or 1 or 2 && d.Confidence >= HardLowConfMin && d.Confidence <= HardLowConfMax)
                return true;
        }
        return false;
    }

    public bool TryEnqueueHardLowConf(
        Mat frame,
        IReadOnlyList<YoloDetection>? detections,
        string detectorBackend,
        AimRingState aimRingState,
        FishingSampleContext? context,
        long? nowTickMs = null)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0 || frame is null || frame.Empty())
            return false;
        if (!HasHardLowConfidenceFish(detections))
            return false;
        if (Volatile.Read(ref _hardLowConf) >= _maxHardLowConf)
            return false;

        long now = nowTickMs ?? Environment.TickCount64;
        long prev = Volatile.Read(ref _lastHardLowConfMs);
        if (prev != long.MinValue && (now - prev) < _hardLowConfCooldownMs)
            return false;
        if (Interlocked.CompareExchange(ref _lastHardLowConfMs, now, prev) != prev)
            return false;

        return TryEnqueue(
            FishingSampleBucket.HardLowConf,
            "low_conf_fish",
            frame,
            detections,
            detectorBackend,
            aimRingState,
            context);
    }

    public bool TryEnqueueEmptyWater(
        Mat frame,
        IReadOnlyList<YoloDetection>? detections,
        string detectorBackend,
        AimRingState aimRingState,
        FishingSampleContext? context,
        long? nowTickMs = null)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0 || frame is null || frame.Empty())
            return false;
        if (HasAnyFishShadow(detections))
            return false;
        if (Volatile.Read(ref _negEmptyWater) >= _maxEmptyWater)
            return false;

        long now = nowTickMs ?? Environment.TickCount64;
        long prev = Volatile.Read(ref _lastEmptyWaterMs);
        if (prev != long.MinValue && (now - prev) < _emptyWaterCooldownMs)
            return false;
        if (Interlocked.CompareExchange(ref _lastEmptyWaterMs, now, prev) != prev)
            return false;

        return TryEnqueue(
            FishingSampleBucket.NegEmptyWater,
            "empty_water_bg",
            frame,
            Array.Empty<YoloDetection>(),
            detectorBackend,
            aimRingState,
            context);
    }

    public bool TryEnqueue(
        FishingSampleBucket bucket,
        string reason,
        Mat frame,
        IReadOnlyList<YoloDetection>? detections,
        string detectorBackend,
        AimRingState aimRingState,
        FishingSampleContext? context)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0 || frame is null || frame.Empty())
            return false;

        int currentBucketCount = bucket switch
        {
            FishingSampleBucket.PosCaught => Volatile.Read(ref _posCaught),
            FishingSampleBucket.NegWaitTimeout => Volatile.Read(ref _negWaitTimeout),
            FishingSampleBucket.NegCancelOor => Volatile.Read(ref _negCancelOor),
            FishingSampleBucket.HardLowConf => Volatile.Read(ref _hardLowConf),
            FishingSampleBucket.NegEmptyWater => Volatile.Read(ref _negEmptyWater),
            _ => 0
        };
        int cap = bucket switch
        {
            FishingSampleBucket.HardLowConf => _maxHardLowConf,
            FishingSampleBucket.NegEmptyWater => _maxEmptyWater,
            _ => _maxOutcomePerBucket
        };
        if (currentBucketCount >= cap)
            return false;

        Mat? cloned = null;
        try
        {
            cloned = frame.Clone();
            var detSnapshot = detections is { Count: > 0 } ? new List<YoloDetection>(detections) : new List<YoloDetection>();
            var item = new SampleItem(
                bucket,
                string.IsNullOrWhiteSpace(reason) ? BucketFolderName(bucket) : reason,
                cloned,
                detSnapshot,
                detectorBackend ?? string.Empty,
                aimRingState,
                context ?? new FishingSampleContext(),
                DateTimeOffset.Now,
                Interlocked.Increment(ref _sequence));

            Interlocked.Increment(ref _pendingCount);
            if (_channel.Writer.TryWrite(item))
            {
                return true;
            }

            Interlocked.Decrement(ref _pendingCount);
            Interlocked.Increment(ref _dropped);
            cloned.Dispose();
            return false;
        }
        catch
        {
            cloned?.Dispose();
            Interlocked.Increment(ref _failed);
            return false;
        }
    }

    public FishingSampleStats GetStats() => new(
        Volatile.Read(ref _posCaught),
        Volatile.Read(ref _negWaitTimeout),
        Volatile.Read(ref _negCancelOor),
        Volatile.Read(ref _hardLowConf),
        Volatile.Read(ref _dropped),
        Volatile.Read(ref _failed),
        Volatile.Read(ref _negEmptyWater));

    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + Math.Max(50, (long)timeout.TotalMilliseconds);
        while (Volatile.Read(ref _pendingCount) > 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15).ConfigureAwait(false);
        }
        return Volatile.Read(ref _pendingCount) == 0;
    }

    public void LogSummary(string tag = "FishSampleStats")
    {
        var s = GetStats();
        Log.Information(
            "[{Tag}] root={Root} posCaught={Pos} negWaitTimeout={NegTimeout} negCancelOor={NegCancel} hardLowConf={HardLow} negEmptyWater={NegEmpty} dropped={Dropped} failed={Failed}",
            tag, _rootDirectory, s.PosCaught, s.NegWaitTimeout, s.NegCancelOor, s.HardLowConf, s.NegEmptyWater, s.Dropped, s.Failed);
    }

    private async Task ProcessLoopAsync()
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                try
                {
                    WriteSampleToDisk(item);
                }
                catch
                {
                    Interlocked.Increment(ref _failed);
                }
                finally
                {
                    item.Image.Dispose();
                    Interlocked.Decrement(ref _pendingCount);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void WriteSampleToDisk(SampleItem item)
    {
        string bucketName = BucketFolderName(item.Bucket);
        string dir = Path.Combine(_rootDirectory, bucketName);
        Directory.CreateDirectory(dir);

        string sampleId = $"{item.CapturedAt:yyyyMMdd_HHmmss_fff}_{item.Seq:D4}";
        string imgPath = Path.Combine(dir, sampleId + ".jpg");
        string metaPath = Path.Combine(dir, sampleId + ".json");

        var (meanLuma, brightRatio, lightingPeriod) = EstimateLighting(item.Image);

        Cv2.ImEncode(".jpg", item.Image, out byte[] jpgBytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, _jpegQuality));
        File.WriteAllBytes(imgPath, jpgBytes);

        var detDtos = new List<object>(item.Detections.Count);
        var yoloLines = new List<string>(item.Detections.Count);
        foreach (var d in item.Detections)
        {
            double cx = Math.Clamp(d.NormX + d.NormW * 0.5, 0.0, 1.0);
            double cy = Math.Clamp(d.NormY + d.NormH * 0.5, 0.0, 1.0);
            double nw = Math.Clamp(d.NormW, 0.0, 1.0);
            double nh = Math.Clamp(d.NormH, 0.0, 1.0);
            detDtos.Add(new
            {
                classId = d.ClassId,
                key = d.Key,
                conf = Math.Round(d.Confidence, 4),
                normX = Math.Round(d.NormX, 5),
                normY = Math.Round(d.NormY, 5),
                normW = Math.Round(nw, 5),
                normH = Math.Round(nh, 5),
                cx = Math.Round(cx, 5),
                cy = Math.Round(cy, 5)
            });
            yoloLines.Add(string.Format(
                CultureInfo.InvariantCulture,
                "{0} {1:F6} {2:F6} {3:F6} {4:F6}",
                d.ClassId, cx, cy, nw, nh));
        }

        var metadata = new
        {
            sampleId,
            utc = item.CapturedAt.UtcDateTime.ToString("O"),
            localTime = item.CapturedAt.ToString("O"),
            bucket = bucketName,
            reason = item.Reason,
            lightingPeriod,
            meanLuma = Math.Round(meanLuma, 2),
            brightRatio = Math.Round(brightRatio, 4),
            source = item.Context.Source,
            map = item.Context.MapKey,
            pose = new
            {
                col = Math.Round(item.Context.Col, 2),
                row = Math.Round(item.Context.Row, 2),
                layer = item.Context.Layer,
                waterYaw = Math.Round(item.Context.WaterYawDeg, 1),
                camYaw = Math.Round(item.Context.CameraYawDeg, 1)
            },
            frameWidth = item.Image.Width,
            frameHeight = item.Image.Height,
            aimRingState = item.AimRingState.ToString(),
            detectorBackend = item.DetectorBackend,
            detections = detDtos,
            yoloLines
        };

        File.WriteAllText(metaPath, JsonSerializer.Serialize(metadata, JsonOptions));

        switch (item.Bucket)
        {
            case FishingSampleBucket.PosCaught: Interlocked.Increment(ref _posCaught); break;
            case FishingSampleBucket.NegWaitTimeout: Interlocked.Increment(ref _negWaitTimeout); break;
            case FishingSampleBucket.NegCancelOor: Interlocked.Increment(ref _negCancelOor); break;
            case FishingSampleBucket.HardLowConf: Interlocked.Increment(ref _hardLowConf); break;
            case FishingSampleBucket.NegEmptyWater: Interlocked.Increment(ref _negEmptyWater); break;
        }
    }

    internal static (double MeanLuma, double BrightRatio, string LightingPeriod) EstimateLighting(Mat bgr)
    {
        using Mat small = new();
        Cv2.Resize(bgr, small, new Size(160, 90), 0, 0, InterpolationFlags.Area);
        using Mat gray = new();
        if (small.Channels() >= 3)
            Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        else
            small.CopyTo(gray);

        double meanLuma = Cv2.Mean(gray).Val0;
        using Mat brightMask = new();
        Cv2.Threshold(gray, brightMask, 220, 255, ThresholdTypes.Binary);
        double total = Math.Max(1.0, gray.Rows * gray.Cols);
        double brightRatio = Cv2.CountNonZero(brightMask) / total;

        string period = meanLuma < 85.0
            ? "night"
            : (meanLuma >= 155.0 || brightRatio >= 0.18)
                ? "day_glare"
                : meanLuma >= 115.0
                    ? "day"
                    : "dusk_dawn";

        return (meanLuma, brightRatio, period);
    }

    private static string ResolveRootDirectory(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return explicitRoot.Trim();
        string? envDir = Environment.GetEnvironmentVariable(EnvSampleDir);
        if (!string.IsNullOrWhiteSpace(envDir))
            return envDir.Trim();
        return Path.Combine(AppPathResolver.InstallRoot, "data", "fishing_samples");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _channel.Writer.TryComplete();
        try
        {
            _workerTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown wait errors.
        }
        _cts.Cancel();
        while (_channel.Reader.TryRead(out var leftover))
        {
            leftover.Image.Dispose();
            Interlocked.Decrement(ref _pendingCount);
        }
        _cts.Dispose();
    }

    private sealed record SampleItem(
        FishingSampleBucket Bucket,
        string Reason,
        Mat Image,
        List<YoloDetection> Detections,
        string DetectorBackend,
        AimRingState AimRingState,
        FishingSampleContext Context,
        DateTimeOffset CapturedAt,
        long Seq);
}
