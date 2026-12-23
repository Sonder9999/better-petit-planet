using System.Collections.Immutable;
using System.Diagnostics;
using BetterPetitPlanet.Capture;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;

namespace BetterPetitPlanet.Perception;

public readonly record struct TextDetectionObservation(CaptureFrameInfo Frame, SignalStatus Status, ImmutableArray<PixelRect> ClientBounds);

public sealed class DirectMLDetEngine(ModelManifest manifest, VisionOverrides overrides) : IDisposable
{
    private readonly object _gate = new();
    private readonly LatestVisionWorker _worker = new();
    private (string Locale, int DeviceId)? _profile;
    private ONNXImageModel? _model;
    private bool _disposed;

    public async Task<TextDetectionObservation> DetectLatestAsync(CaptureFrame image, string locale, int deviceId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var unavailable = new TextDetectionObservation(image.Info, SignalStatus.Unavailable, []);
        return await _worker.Run(image.FrameSeq, () => cancellationToken.IsCancellationRequested
            ? unavailable : Detect(image, locale, deviceId), unavailable).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public TextDetectionObservation Detect(CaptureFrame image, string locale, int deviceId)
    {
        lock (_gate)
        {
            if (_disposed)
                return new(image.Info, SignalStatus.Unavailable, []);
            Load(locale, deviceId);
            if (_model is not { } model)
                return new(image.Info, SignalStatus.Unavailable, []);
            try
            {
                var thresholds = overrides.Current;
                var size = InputSize(image, model, (int)thresholds.Number("ocr.detMaxSide", 960, 32, 2048));
                using var bgr = VisionPixels.Convert(image, ColorConversionCodes.BGRA2BGR);
                using var resized = new Mat();
                Cv2.Resize(bgr, resized, size);
                var tensor = ONNXImageTensor.Pack(resized, swapChannels: false, [0.485f, 0.456f, 0.406f], [0.229f, 0.224f, 0.225f]);
                using var result = model.Run(tensor);
                var output = result.First().AsTensor<float>();
                var shape = output.Dimensions;
                if (shape.Length != 4 || shape[0] != 1 || shape[1] != 1 || shape[2] <= 0 || shape[3] <= 0)
                    return new(image.Info, SignalStatus.Unavailable, []);
                float[] probabilities = output.ToDenseTensor().Buffer.ToArray();
                using var map = Mat.FromPixelData(shape[2], shape[3], MatType.CV_32FC1, probabilities);
                var boxes = DbNetPostProcessor.Process(map, image, thresholds);
                return new(image.Info, SignalStatus.Valid, boxes);
            }
            catch (Exception error) when (ONNXImageModel.IsModelFailure(error) || error is OpenCVException)
            {
                Trace.TraceWarning("OCRDetectionFailed FrameSeq={0} ErrorType={1}", image.FrameSeq, error.GetType().Name);
                return new(image.Info, SignalStatus.Unavailable, []);
            }
        }
    }

    private static Size InputSize(CaptureFrame image, ONNXImageModel model, int maxSide)
    {
        const int stride = 32;
        int limit = maxSide / stride * stride;
        double ratio = Math.Min(1, (double)limit / Math.Max(image.Width, image.Height));
        return new(model.InputWidth > 0 ? model.InputWidth : Align(image.Width),
            model.InputHeight > 0 ? model.InputHeight : Align(image.Height));

        int Align(int length) => Math.Max(stride, (int)Math.Round(length * ratio / stride) * stride);
    }

    private void Load(string locale, int deviceId)
    {
        if (_profile == (locale, deviceId))
            return;
        _profile = (locale, deviceId);
        _model?.Dispose();
        _model = manifest.Resolve(VisionModelKeys.OCRDet, locale) is { } spec ? ONNXImageModel.Open(spec, deviceId) : null;
        if (_model is { } model && (model.InputWidth > 2048 || model.InputHeight > 2048))
        {
            model.Dispose();
            _model = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _model?.Dispose();
            _model = null;
        }
    }
}
