using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.Common.Yolo;

/// <summary>
/// Thread-safe YOLO11 ONNX Runtime detector with DirectML GPU acceleration and automatic CPU fallback.
/// Uses letterbox preprocessing (114,114,114), unsafe CHW tensor packing, and class-aware NMS.
/// </summary>
public sealed class DirectMlYoloDetector : IDisposable
{
    private readonly ILogger? _logger;
    private readonly int _deviceId;
    private readonly object _inferenceLock = new();
    private InferenceSession? _session;
    private string _inputName = "images";
    private float[] _inputBuffer = [];
    private bool _isDisposed;

    public YoloModelSpec Spec { get; }
    public string? ModelPath { get; private set; }
    public string ExecutionProviderName { get; private set; } = "Unavailable";
    public bool IsAvailable => _session is not null && !_isDisposed;

    public DirectMlYoloDetector(YoloModelSpec spec, ILogger? logger = null, string? explicitModelPath = null, int deviceId = 0)
    {
        Spec = spec;
        _logger = logger;
        _deviceId = Math.Max(0, deviceId);
        Initialize(explicitModelPath);
    }

    private void Initialize(string? explicitModelPath)
    {
        ModelPath = ResolveModelPath(Spec, explicitModelPath);
        if (ModelPath is null)
        {
            _logger?.LogWarning("[YOLO] Model {ModelId} ({FileName}) not found in search paths.", Spec.Id, Spec.FileName);
            return;
        }

        int s = Spec.InputSize;
        _inputBuffer = new float[3 * s * s];

        try
        {
            var options = new SessionOptions
            {
                EnableMemoryPattern = false,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };

            bool dmlAttached = false;
            int activeDeviceId = _deviceId;
            foreach (int devId in new[] { _deviceId, 0, 1, 2, 3 }.Distinct())
            {
                try
                {
                    options.AppendExecutionProvider_DML(devId);
                    dmlAttached = true;
                    activeDeviceId = devId;
                    if (devId != _deviceId)
                        _logger?.LogInformation("[YOLO] DirectML fallback succeeded on adapter {DeviceId} for {ModelId}.", devId, Spec.Id);
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("[YOLO] DirectML provider failed on adapter {DeviceId} for {ModelId}: {Message}", devId, Spec.Id, ex.Message);
                }
            }

            var candidate = new InferenceSession(ModelPath, options);
            string inputName = candidate.InputMetadata.Keys.FirstOrDefault() ?? "images";

            if (dmlAttached && !TryWarmup(candidate, inputName, s, TimeSpan.FromSeconds(12)))
            {
                _logger?.LogWarning("[YOLO] DirectML warmup timed out/failed for {ModelId}; falling back to CPU.", Spec.Id);
                var cpuOptions = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4)
                };
                _session = new InferenceSession(ModelPath, cpuOptions);
                _inputName = _session.InputMetadata.Keys.FirstOrDefault() ?? "images";
                ExecutionProviderName = "CPU";
            }
            else
            {
                _session = candidate;
                _inputName = inputName;
                ExecutionProviderName = dmlAttached ? "DirectML" : "CPU";
            }

            _logger?.LogInformation(
                "[YOLO] Loaded {ModelId} ({InputSize}px, {Classes} classes) via {Provider} from {Path}",
                Spec.Id, Spec.InputSize, Spec.Classes.Count, ExecutionProviderName, ModelPath);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[YOLO] Failed to initialize InferenceSession for {ModelId}", Spec.Id);
            _session = null;
            ExecutionProviderName = "Error";
        }
    }

    public static string? ResolveModelPath(YoloModelSpec spec, string? explicitModelPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitModelPath) && File.Exists(explicitModelPath))
            return explicitModelPath;

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Assets", "Models", "Yolo", spec.FileName),
            Path.Combine(baseDir, "Assets", "Models", spec.FileName),
            Path.Combine(baseDir, "assets", "models", "yolo", spec.FileName)
        ];

        foreach (string path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    private bool TryWarmup(InferenceSession session, string inputName, int inputSize, TimeSpan timeout)
    {
        try
        {
            var task = Task.Run(() =>
            {
                var dummy = new DenseTensor<float>([1, 3, inputSize, inputSize]);
                var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(inputName, dummy) };
                using var res = session.Run(inputs);
                return res.Count > 0;
            });
            return task.Wait(timeout) && task.Result;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[YOLO] DirectML warmup exception for {ModelId}", Spec.Id);
            return false;
        }
    }

    public IReadOnlyList<YoloDetection> Detect(Mat bgrFrame, float? confThreshold = null, float? nmsIouThreshold = null)
    {
        if (_session is null || _isDisposed || bgrFrame is null || bgrFrame.Empty())
            return Array.Empty<YoloDetection>();

        float conf = confThreshold ?? Spec.DefaultConfThreshold;
        float iou = nmsIouThreshold ?? Spec.NmsIouThreshold;
        int targetSize = Spec.InputSize;

        lock (_inferenceLock)
        {
            if (_session is null || _isDisposed || bgrFrame.Empty())
                return Array.Empty<YoloDetection>();

            try
            {
                int origW = bgrFrame.Width;
                int origH = bgrFrame.Height;

                float scale = Math.Min((float)targetSize / origW, (float)targetSize / origH);
                int newW = Math.Max(1, (int)Math.Round(origW * scale));
                int newH = Math.Max(1, (int)Math.Round(origH * scale));
                int padLeft = (targetSize - newW) / 2;
                int padTop = (targetSize - newH) / 2;
                int padRight = targetSize - newW - padLeft;
                int padBottom = targetSize - newH - padTop;

                using Mat resized = new();
                Cv2.Resize(bgrFrame, resized, new Size(newW, newH), 0, 0,
                    scale < 1.0f ? InterpolationFlags.Area : InterpolationFlags.Linear);

                using Mat padded = new();
                Cv2.CopyMakeBorder(resized, padded, padTop, padBottom, padLeft, padRight,
                    BorderTypes.Constant, new Scalar(114, 114, 114));

                using Mat rgb = new();
                if (padded.Channels() == 4)
                    Cv2.CvtColor(padded, rgb, ColorConversionCodes.BGRA2RGB);
                else if (padded.Channels() == 3)
                    Cv2.CvtColor(padded, rgb, ColorConversionCodes.BGR2RGB);
                else
                    Cv2.CvtColor(padded, rgb, ColorConversionCodes.GRAY2RGB);

                PackRgbToChwBuffer(rgb, _inputBuffer, targetSize);

                var inputTensor = new DenseTensor<float>(_inputBuffer, [1, 3, targetSize, targetSize]);
                var inputs = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor(_inputName, inputTensor)
                };

                using var results = _session.Run(inputs);
                var output = results[0].AsTensor<float>();

                return DecodeAndNms(output, origW, origH, scale, padLeft, padTop, conf, iou);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[YOLO] Inference error for {ModelId}", Spec.Id);
                return Array.Empty<YoloDetection>();
            }
        }
    }

    private static unsafe void PackRgbToChwBuffer(Mat rgbMat, float[] dst, int size)
    {
        int planeSize = size * size;
        const float inv255 = 1.0f / 255.0f;

        if (rgbMat.IsContinuous())
        {
            byte* src = (byte*)rgbMat.DataPointer;
            fixed (float* pDst = dst)
            {
                float* rPlane = pDst;
                float* gPlane = pDst + planeSize;
                float* bPlane = pDst + planeSize * 2;

                for (int i = 0; i < planeSize; i++)
                {
                    int sIdx = i * 3;
                    rPlane[i] = src[sIdx] * inv255;
                    gPlane[i] = src[sIdx + 1] * inv255;
                    bPlane[i] = src[sIdx + 2] * inv255;
                }
            }
            return;
        }

        long stride = rgbMat.Step();
        byte* basePtr = (byte*)rgbMat.DataPointer;
        fixed (float* pDst = dst)
        {
            float* rPlane = pDst;
            float* gPlane = pDst + planeSize;
            float* bPlane = pDst + planeSize * 2;

            for (int y = 0; y < size; y++)
            {
                byte* row = basePtr + y * stride;
                int rowOffset = y * size;
                for (int x = 0; x < size; x++)
                {
                    int sIdx = x * 3;
                    int dIdx = rowOffset + x;
                    rPlane[dIdx] = row[sIdx] * inv255;
                    gPlane[dIdx] = row[sIdx + 1] * inv255;
                    bPlane[dIdx] = row[sIdx + 2] * inv255;
                }
            }
        }
    }

    private readonly record struct RawBox(int ClassId, float Score, float X1, float Y1, float X2, float Y2);

    private IReadOnlyList<YoloDetection> DecodeAndNms(
        Tensor<float> output,
        int origW,
        int origH,
        float scale,
        int padLeft,
        int padTop,
        float confThreshold,
        float iouThreshold)
    {
        var dims = output.Dimensions;
        if (dims.Length != 3)
            return Array.Empty<YoloDetection>();

        int dim1 = dims[1];
        int dim2 = dims[2];
        int expectedChannels = 4 + Spec.Classes.Count;

        // Standard Ultralytics YOLO11 export is [1, 4 + numClasses, numAnchors]
        bool channelFirst = dim1 == expectedChannels || dim1 < dim2;
        int numChannels = channelFirst ? dim1 : dim2;
        int numAnchors = channelFirst ? dim2 : dim1;
        int numClasses = Math.Min(Spec.Classes.Count, numChannels - 4);
        if (numClasses <= 0 || numAnchors <= 0)
            return Array.Empty<YoloDetection>();

        var raw = new List<RawBox>(32);

        if (output is DenseTensor<float> dense && channelFirst)
        {
            ReadOnlySpan<float> span = dense.Buffer.Span;
            int stride = numAnchors;
            for (int a = 0; a < numAnchors; a++)
            {
                int bestCls = -1;
                float bestScore = confThreshold;
                for (int c = 0; c < numClasses; c++)
                {
                    float score = span[(4 + c) * stride + a];
                    if (score >= bestScore)
                    {
                        bestScore = score;
                        bestCls = c;
                    }
                }

                if (bestCls < 0)
                    continue;

                float cx = span[a];
                float cy = span[stride + a];
                float w = span[2 * stride + a];
                float h = span[3 * stride + a];

                float x1 = Math.Clamp((cx - w * 0.5f - padLeft) / scale, 0f, origW);
                float y1 = Math.Clamp((cy - h * 0.5f - padTop) / scale, 0f, origH);
                float x2 = Math.Clamp((cx + w * 0.5f - padLeft) / scale, 0f, origW);
                float y2 = Math.Clamp((cy + h * 0.5f - padTop) / scale, 0f, origH);

                if (x2 - x1 >= 2f && y2 - y1 >= 2f)
                    raw.Add(new RawBox(bestCls, bestScore, x1, y1, x2, y2));
            }
        }
        else
        {
            for (int a = 0; a < numAnchors; a++)
            {
                int bestCls = -1;
                float bestScore = confThreshold;
                for (int c = 0; c < numClasses; c++)
                {
                    float score = channelFirst ? output[0, 4 + c, a] : output[0, a, 4 + c];
                    if (score >= bestScore)
                    {
                        bestScore = score;
                        bestCls = c;
                    }
                }

                if (bestCls < 0)
                    continue;

                float cx = channelFirst ? output[0, 0, a] : output[0, a, 0];
                float cy = channelFirst ? output[0, 1, a] : output[0, a, 1];
                float w = channelFirst ? output[0, 2, a] : output[0, a, 2];
                float h = channelFirst ? output[0, 3, a] : output[0, a, 3];

                float x1 = Math.Clamp((cx - w * 0.5f - padLeft) / scale, 0f, origW);
                float y1 = Math.Clamp((cy - h * 0.5f - padTop) / scale, 0f, origH);
                float x2 = Math.Clamp((cx + w * 0.5f - padLeft) / scale, 0f, origW);
                float y2 = Math.Clamp((cy + h * 0.5f - padTop) / scale, 0f, origH);

                if (x2 - x1 >= 2f && y2 - y1 >= 2f)
                    raw.Add(new RawBox(bestCls, bestScore, x1, y1, x2, y2));
            }
        }

        if (raw.Count == 0)
            return Array.Empty<YoloDetection>();

        raw.Sort((a, b) => b.Score.CompareTo(a.Score));

        var kept = new List<RawBox>(Math.Min(raw.Count, 64));
        foreach (var cand in raw)
        {
            bool suppressed = false;
            foreach (var k in kept)
            {
                if (k.ClassId == cand.ClassId && ComputeIoU(k, cand) > iouThreshold)
                {
                    suppressed = true;
                    break;
                }
            }

            if (!suppressed)
            {
                kept.Add(cand);
                if (kept.Count >= 64)
                    break;
            }
        }

        double invW = 1.0 / Math.Max(1, origW);
        double invH = 1.0 / Math.Max(1, origH);
        var detections = new List<YoloDetection>(kept.Count);
        foreach (var b in kept)
        {
            var meta = Spec.Classes[b.ClassId];
            detections.Add(new YoloDetection(
                Spec.Kind,
                b.ClassId,
                meta.Key,
                meta.DisplayName,
                b.Score,
                b.X1,
                b.Y1,
                b.X2,
                b.Y2,
                b.X1 * invW,
                b.Y1 * invH,
                (b.X2 - b.X1) * invW,
                (b.Y2 - b.Y1) * invH,
                meta.ColorHex,
                meta.IsDashed));
        }

        return detections;
    }

    private static float ComputeIoU(RawBox a, RawBox b)
    {
        float ix1 = Math.Max(a.X1, b.X1);
        float iy1 = Math.Max(a.Y1, b.Y1);
        float ix2 = Math.Min(a.X2, b.X2);
        float iy2 = Math.Min(a.Y2, b.Y2);
        float iw = Math.Max(0f, ix2 - ix1);
        float ih = Math.Max(0f, iy2 - iy1);
        float inter = iw * ih;
        if (inter <= 0f) return 0f;
        float areaA = (a.X2 - a.X1) * (a.Y2 - a.Y1);
        float areaB = (b.X2 - b.X1) * (b.Y2 - b.Y1);
        float union = areaA + areaB - inter;
        return union > 0f ? inter / union : 0f;
    }

    public void Dispose()
    {
        lock (_inferenceLock)
        {
            if (!_isDisposed)
            {
                _session?.Dispose();
                _session = null;
                _isDisposed = true;
            }
        }
        GC.SuppressFinalize(this);
    }
}
