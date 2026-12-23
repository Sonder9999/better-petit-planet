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
    private readonly int _inputWidth;
    private readonly int _inputHeight;
    private readonly int[] _classToCanonicalMap = [];
    private ONNXImageModel? _model;

    internal DirectMLYOLODetector(ModelSpecification spec, int deviceId, VisionOverrides overrides,
        YOLOModelInspectionResult? precomputedInspection = null)
    {
        Specification = spec;
        _overrides = overrides;
        if (spec.Classes.IsDefaultOrEmpty || spec.Classes.Length > 512 ||
            spec.Classes.Any(key => string.IsNullOrWhiteSpace(key)))
        {
            return;
        }

        var inspection = precomputedInspection ?? YOLOModelInspector.Inspect(spec.Path, spec);
        Inspection = inspection;
        if (!inspection.IsCompatible)
        {
            Trace.TraceWarning("YOLOIncompatibleModel ModelKey={0} Path={1} Reason={2}",
                spec.Key, spec.Path, inspection.IncompatibleReason);
            return;
        }

        _inputWidth = inspection.InputWidth;
        _inputHeight = inspection.InputHeight;
        _classToCanonicalMap = inspection.ClassToCanonicalMap;
        _model = ONNXImageModel.Open(spec, deviceId);
    }

    public ModelSpecification Specification { get; }
    public int InputWidth => _inputWidth;
    public int InputHeight => _inputHeight;
    public YOLOModelInspectionResult? Inspection { get; }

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
                int targetW = _inputWidth > 0 ? _inputWidth : Specification.InputSize;
                int targetH = _inputHeight > 0 ? _inputHeight : Specification.InputSize;
                float scale = Math.Min((float)targetW / image.Width, (float)targetH / image.Height);
                int width = Math.Max(1, (int)Math.Round(image.Width * scale));
                int height = Math.Max(1, (int)Math.Round(image.Height * scale));
                int left = (targetW - width) / 2, top = (targetH - height) / 2;
                using var bgr = VisionPixels.Convert(image, ColorConversionCodes.BGRA2BGR);
                using var resized = new Mat();
                using var padded = new Mat();
                Cv2.Resize(bgr, resized, new Size(width, height), interpolation: scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
                Cv2.CopyMakeBorder(resized, padded, top, targetH - height - top, left, targetW - width - left,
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

    public bool TryDetectMat(Mat frame, out ImmutableArray<YOLODetection> detections)
    {
        detections = [];
        if (frame is null || frame.Empty() || frame.Channels() is not (3 or 4))
            return false;

        lock (_gate)
        {
            if (_model is not { } model)
                return false;
            try
            {
                int targetW = _inputWidth > 0 ? _inputWidth : Specification.InputSize;
                int targetH = _inputHeight > 0 ? _inputHeight : Specification.InputSize;
                float scale = Math.Min((float)targetW / frame.Width, (float)targetH / frame.Height);
                int width = Math.Max(1, (int)Math.Round(frame.Width * scale));
                int height = Math.Max(1, (int)Math.Round(frame.Height * scale));
                int left = (targetW - width) / 2, top = (targetH - height) / 2;
                using var converted = frame.Channels() == 4 ? new Mat() : null;
                if (converted is not null)
                    Cv2.CvtColor(frame, converted, ColorConversionCodes.BGRA2BGR);
                var bgr = converted ?? frame;
                using var resized = new Mat();
                using var padded = new Mat();
                Cv2.Resize(bgr, resized, new Size(width, height), interpolation: scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
                Cv2.CopyMakeBorder(resized, padded, top, targetH - height - top, left, targetW - width - left,
                    BorderTypes.Constant, Scalar.All(114));

                var tuning = _overrides.Current;
                float confidence = (float)tuning.Number($"yolo.{Specification.Key}.confidence", UnitOr(Specification.Confidence, 0.45f));
                float iou = (float)tuning.Number($"yolo.{Specification.Key}.nmsIou", UnitOr(Specification.NMSIou, 0.45f));
                var input = ONNXImageTensor.Pack(padded, swapChannels: true, [0, 0, 0], [1, 1, 1]);
                using var output = model.Run(input);
                var decoded = Decode(output.First().AsTensor<float>(),
                    new System.Drawing.Rectangle(0, 0, frame.Width, frame.Height),
                    frame.Width, frame.Height, scale, left, top, confidence, iou);
                if (decoded.IsDefault)
                    return false;
                detections = decoded;
                return true;
            }
            catch (Exception error) when (ONNXImageModel.IsModelFailure(error) || error is OpenCVException)
            {
                Trace.TraceWarning("YOLOMatInferenceFailed ModelKey={0} ErrorType={1}",
                    Specification.Key, error.GetType().Name);
                return false;
            }
        }
    }

    private ImmutableArray<YOLODetection> Decode(Tensor<float> tensor, CaptureFrame image,
        float scale, int left, int top, float confidence, float iou) =>
        Decode(tensor, image.SourceROI, image.Width, image.Height, scale, left, top, confidence, iou);

    private ImmutableArray<YOLODetection> Decode(Tensor<float> tensor, System.Drawing.Rectangle sourceROI,
        int imageWidth, int imageHeight, float scale, int left, int top, float confidence, float iou)
    {
        var dimensions = tensor.Dimensions;
        if (dimensions.Length != 3 || dimensions[0] != 1)
            return default;

        int[] classMap = _classToCanonicalMap;
        int mapLimit = classMap.Length > 0 ? classMap.Length : Specification.Classes.Length;
        int expectedChannels = mapLimit + 4;
        int dim1 = dimensions[1];
        int dim2 = dimensions[2];
        bool channelFirst = dim1 == expectedChannels || (dim2 != expectedChannels && dim1 < dim2);
        int channels = channelFirst ? dim1 : dim2;
        int anchors = channelFirst ? dim2 : dim1;
        int numClasses = Math.Min(mapLimit, channels - 4);
        if (numClasses <= 0 || anchors <= 0)
            return default;

        var output = tensor.ToDenseTensor().Buffer.Span;
        var candidates = new List<YOLODetection>();
        float scaleX = sourceROI.Width / (float)imageWidth;
        float scaleY = sourceROI.Height / (float)imageHeight;
        for (int a = 0; a < anchors; a++)
        {
            int bestCanonicalId = -1;
            float score = confidence;
            for (int c = 0; c < numClasses; c++)
            {
                int canonicalId = classMap.Length > 0 ? classMap[c] : c;
                if (canonicalId < 0 || canonicalId >= Specification.Classes.Length)
                    continue;
                float candidate = At(output, channelFirst, channels, anchors, 4 + c, a);
                if (float.IsFinite(candidate) && candidate >= score)
                    (bestCanonicalId, score) = (canonicalId, candidate);
            }
            if (bestCanonicalId < 0)
                continue;

            float cx = At(output, channelFirst, channels, anchors, 0, a);
            float cy = At(output, channelFirst, channels, anchors, 1, a);
            float dx = At(output, channelFirst, channels, anchors, 2, a) / 2;
            float dy = At(output, channelFirst, channels, anchors, 3, a) / 2;
            if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(dx) || !float.IsFinite(dy))
                continue;
            float x1 = Math.Clamp((cx - dx - left) / scale, 0, imageWidth);
            float x2 = Math.Clamp((cx + dx - left) / scale, 0, imageWidth);
            float y1 = Math.Clamp((cy - dy - top) / scale, 0, imageHeight);
            float y2 = Math.Clamp((cy + dy - top) / scale, 0, imageHeight);
            if (x2 - x1 < 2 || y2 - y1 < 2)
                continue;
            var bounds = new PixelRect(sourceROI.X + x1 * scaleX, sourceROI.Y + y1 * scaleY,
                (x2 - x1) * scaleX, (y2 - y1) * scaleY);
            candidates.Add(new(bestCanonicalId, Specification.Classes[bestCanonicalId], score, bounds));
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
