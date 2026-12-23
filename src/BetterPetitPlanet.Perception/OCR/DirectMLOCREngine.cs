using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using PixelRect = System.Drawing.Rectangle;

namespace BetterPetitPlanet.Perception;

public sealed class DirectMLOCREngine(ModelManifest manifest, AppPathResolver paths) : IOCREngine, IDisposable
{
    private readonly object _gate = new();
    private readonly OCRLanguageData _languages = new(paths);
    private (string Locale, int DeviceId, AppDataSnapshot Snapshot)? _profile;
    private ONNXImageModel? _model;
    private ImmutableArray<string> _characters;
    private bool _disposed;

    public bool Prepare(string locale, int deviceId)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            Load(locale, deviceId);
            return _model is not null;
        }
    }

    public string? Recognize(CaptureFrame image, string locale, int deviceId, PixelRect? pixelBounds = null)
    {
        var full = new PixelRect(0, 0, image.Width, image.Height);
        var bounds = PixelRect.Intersect(full, pixelBounds ?? full);
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        return RecognizeCore(locale, deviceId, image.FrameSeq, model =>
        {
            using var bgr = VisionPixels.Convert(image, ColorConversionCodes.BGRA2BGR);
            using var crop = new Mat(bgr, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            return RecognizeLine(model, crop);
        });
    }

    public string? Recognize(Mat crop, string locale, int deviceId) =>
        RecognizeCore(locale, deviceId, 0, model => RecognizeLine(model, crop));

    private string? RecognizeCore(string locale, int deviceId, long frameSeq, Func<ONNXImageModel, string?> recognize)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            Load(locale, deviceId);
            if (_model is not { } model) return null;
            try { return recognize(model); }
            catch (Exception error) when (ONNXImageModel.IsModelFailure(error) || error is OpenCVException)
            {
                Trace.TraceWarning("OCRRecognitionFailed FrameSeq={0} ErrorType={1}", frameSeq, error.GetType().Name);
                return null;
            }
        }
    }

    private string? RecognizeLine(ONNXImageModel model, Mat crop)
    {
        int height = model.InputHeight > 0 ? model.InputHeight : 48;
        int maxWidth = model.InputWidth > 0 ? model.InputWidth : 640;
        int width = Math.Clamp((int)Math.Round(crop.Width * (double)height / crop.Height), 1, maxWidth);
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(width, height));
        int tensorWidth = model.InputWidth > 0 ? maxWidth : Math.Max(32, width);
        using var padded = new Mat();
        Cv2.CopyMakeBorder(resized, padded, 0, 0, 0, tensorWidth - width, BorderTypes.Constant, Scalar.All(127.5));

        var input = ONNXImageTensor.Pack(padded, swapChannels: true, [0.5f, 0.5f, 0.5f], [0.5f, 0.5f, 0.5f]);
        using var result = model.Run(input);
        return DecodeCtc(result.First().AsTensor<float>(), _characters);
    }

    private void Load(string locale, int deviceId)
    {
        var snapshot = paths.GetDataSnapshot();
        var profile = (locale, deviceId, snapshot);
        if (_profile == profile)
            return;
        _profile = profile;
        _model?.Dispose();
        _model = null;
        _characters = _languages.ForLocale(locale, snapshot).Characters;
        if (_characters.IsDefaultOrEmpty || _characters.Any(character => string.IsNullOrEmpty(character)) ||
            manifest.Resolve(VisionModelKeys.OCRRec, locale) is not { } spec)
            return;

        var model = ONNXImageModel.Open(spec, deviceId);
        if (model is not null && (model.InputHeight > 256 || model.InputWidth > 2048))
        {
            model.Dispose();
            return;
        }
        _model = model;
    }

    internal static string? DecodeCtc(Tensor<float> output, ImmutableArray<string> characters)
    {
        var dimensions = output.Dimensions;
        if (dimensions.Length != 3 || dimensions[0] != 1 || dimensions[2] != characters.Length + 1)
            return null;

        var values = output.ToDenseTensor().Buffer.Span;
        int classes = dimensions[2];
        int previous = 0;
        var text = new StringBuilder();
        for (int t = 0; t < dimensions[1]; t++)
        {
            int bestClass = 0;
            float best = float.NegativeInfinity;
            for (int c = 0; c < classes; c++)
            {
                float score = values[t * classes + c];
                if (score > best)
                    (bestClass, best) = (c, score);
            }
            if (bestClass > 0 && bestClass != previous)
                text.Append(characters[bestClass - 1]);
            previous = bestClass;
        }
        return text.ToString();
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
