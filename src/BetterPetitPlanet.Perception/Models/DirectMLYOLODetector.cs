using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Capture;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using PixelRect = System.Drawing.RectangleF;

namespace BetterPetitPlanet.Perception;

public readonly record struct YOLODetection(int ClassId, string ClassKey, float Confidence, PixelRect ClientBounds);
public readonly record struct YOLOObservation(CaptureFrameInfo Frame, SignalStatus Status, ImmutableArray<YOLODetection> Detections);

public sealed class DirectMLYOLODetector : IDisposable
{
    private readonly object _gate = new();
    private readonly VisionOverrides _overrides;
    private ONNXImageModel? _model;

    internal DirectMLYOLODetector(ModelSpecification spec, int deviceId, VisionOverrides overrides)
    {
        Specification = spec;
        _overrides = overrides;
        if (spec.InputSize is >= 32 and <= 2048 && !spec.Classes.IsDefaultOrEmpty &&
            spec.Classes.Length <= 512 && spec.Classes.All(key => !string.IsNullOrWhiteSpace(key)))
        {
            var model = ONNXImageModel.Open(spec, deviceId);
            if (model is not null &&
                (model.InputWidth > 0 && model.InputWidth != spec.InputSize ||
                 model.InputHeight > 0 && model.InputHeight != spec.InputSize))
            {
                model.Dispose();
                Trace.TraceWarning("YOLOInputShapeMismatch ModelKey={0}", spec.Key);
            }
            else
            {
                _model = model;
            }
        }
    }

    public ModelSpecification Specification { get; }

    public bool IsAvailable
    {
        get { lock (_gate) return _model is not null; }
    }

    public YOLOObservation Detect(CaptureFrame image)
    {
        lock (_gate)
        {
            if (_model is not { } model)
                return new(image.Info, SignalStatus.Unavailable, []);
            try
            {
                int inputSize = Specification.InputSize;
                float scale = Math.Min((float)inputSize / image.Width, (float)inputSize / image.Height);
                int width = Math.Max(1, (int)Math.Round(image.Width * scale));
                int height = Math.Max(1, (int)Math.Round(image.Height * scale));
                int left = (inputSize - width) / 2, top = (inputSize - height) / 2;
                using var bgr = VisionPixels.Convert(image, ColorConversionCodes.BGRA2BGR);
                using var resized = new Mat();
                using var padded = new Mat();
                Cv2.Resize(bgr, resized, new Size(width, height), interpolation: scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
                Cv2.CopyMakeBorder(resized, padded, top, inputSize - height - top, left, inputSize - width - left,
                    BorderTypes.Constant, Scalar.All(114));

                var tuning = _overrides.Current;
                float confidence = (float)tuning.Number($"yolo.{Specification.Key}.confidence", UnitOr(Specification.Confidence, 0.45f));
                float iou = (float)tuning.Number($"yolo.{Specification.Key}.nmsIou", UnitOr(Specification.NMSIou, 0.45f));
                var input = ONNXImageTensor.Pack(padded, swapChannels: true, [0, 0, 0], [1, 1, 1]);
                using var output = model.Run(input);
                var detections = Decode(output.First().AsTensor<float>(), image, scale, left, top, confidence, iou);
                return detections.IsDefault
                    ? new(image.Info, SignalStatus.Unavailable, [])
                    : new(image.Info, SignalStatus.Valid, detections);
            }
            catch (Exception error) when (ONNXImageModel.IsModelFailure(error) || error is OpenCVException)
            {
                Trace.TraceWarning("YOLOInferenceFailed ModelKey={0} FrameSeq={1} ErrorType={2}",
                    Specification.Key, image.FrameSeq, error.GetType().Name);
                return new(image.Info, SignalStatus.Unavailable, []);
            }
        }
    }

    private ImmutableArray<YOLODetection> Decode(Tensor<float> tensor, CaptureFrame image,
        float scale, int left, int top, float confidence, float iou)
    {
        int channels = Specification.Classes.Length + 4;
        var dimensions = tensor.Dimensions;
        if (dimensions.Length != 3 || dimensions[0] != 1 ||
            dimensions[1] != channels && dimensions[2] != channels)
            return default;
        bool channelFirst = dimensions[1] == channels;
        int anchors = dimensions[channelFirst ? 2 : 1];
        var output = tensor.ToDenseTensor().Buffer.Span;
        var candidates = new List<YOLODetection>();
        float scaleX = image.SourceROI.Width / (float)image.Width;
        float scaleY = image.SourceROI.Height / (float)image.Height;
        for (int a = 0; a < anchors; a++)
        {
            int classId = -1;
            float score = confidence;
            for (int c = 4; c < channels; c++)
            {
                float candidate = At(output, channelFirst, channels, anchors, c, a);
                if (float.IsFinite(candidate) && candidate >= score)
                    (classId, score) = (c - 4, candidate);
            }
            if (classId < 0)
                continue;

            float cx = At(output, channelFirst, channels, anchors, 0, a);
            float cy = At(output, channelFirst, channels, anchors, 1, a);
            float dx = At(output, channelFirst, channels, anchors, 2, a) / 2;
            float dy = At(output, channelFirst, channels, anchors, 3, a) / 2;
            if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(dx) || !float.IsFinite(dy))
                continue;
            float x1 = Math.Clamp((cx - dx - left) / scale, 0, image.Width);
            float x2 = Math.Clamp((cx + dx - left) / scale, 0, image.Width);
            float y1 = Math.Clamp((cy - dy - top) / scale, 0, image.Height);
            float y2 = Math.Clamp((cy + dy - top) / scale, 0, image.Height);
            if (x2 - x1 < 2 || y2 - y1 < 2)
                continue;
            var bounds = new PixelRect(image.SourceROI.X + x1 * scaleX, image.SourceROI.Y + y1 * scaleY,
                (x2 - x1) * scaleX, (y2 - y1) * scaleY);
            candidates.Add(new(classId, Specification.Classes[classId], score, bounds));
        }

        var kept = ImmutableArray.CreateBuilder<YOLODetection>();
        foreach (var candidate in candidates.OrderByDescending(box => box.Confidence))
        {
            if (kept.Any(box => box.ClassId == candidate.ClassId && IoU(box.ClientBounds, candidate.ClientBounds) > iou))
                continue;
            kept.Add(candidate);
            if (kept.Count == 64)
                break;
        }
        return kept.ToImmutable();
    }

    private static float At(ReadOnlySpan<float> values, bool channelFirst, int channels, int anchors, int channel, int anchor) =>
        values[channelFirst ? channel * anchors + anchor : anchor * channels + channel];

    private static float IoU(PixelRect a, PixelRect b)
    {
        var overlap = PixelRect.Intersect(a, b);
        float intersection = overlap.Width * overlap.Height;
        return intersection / (a.Width * a.Height + b.Width * b.Height - intersection);
    }

    private static float UnitOr(float value, float fallback) => value is >= 0 and <= 1 ? value : fallback;

    public void Dispose()
    {
        lock (_gate)
        {
            _model?.Dispose();
            _model = null;
        }
    }
}
