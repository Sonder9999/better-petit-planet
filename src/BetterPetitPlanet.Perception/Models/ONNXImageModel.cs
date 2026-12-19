using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace BetterPetitPlanet.Perception;

internal sealed class ONNXImageModel : IDisposable
{
    private readonly InferenceSession _session;
    private readonly string _inputName;

    private ONNXImageModel(InferenceSession session, string inputName, NodeMetadata input)
    {
        _session = session;
        _inputName = inputName;
        InputHeight = input.Dimensions[2];
        InputWidth = input.Dimensions[3];
    }

    public int InputHeight { get; }
    public int InputWidth { get; }

    public static ONNXImageModel? Open(ModelSpecification model, int deviceId)
    {
        try
        {
            return Create(model.Path, Math.Max(0, deviceId));
        }
        catch (Exception error) when (IsModelFailure(error))
        {
            if (model.AllowCPUFallback)
            {
                try { return Create(model.Path, null); }
                catch (Exception fallback) when (IsModelFailure(fallback))
                {
                    Trace.TraceWarning("VisionModelUnavailable ModelKey={0} ErrorType={1}", model.Key, fallback.GetType().Name);
                    return null;
                }
            }
            Trace.TraceWarning("VisionModelUnavailable ModelKey={0} ErrorType={1}", model.Key, error.GetType().Name);
            return null;
        }
    }

    private static ONNXImageModel Create(string path, int? deviceId)
    {
        using var options = new SessionOptions
        {
            EnableMemoryPattern = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL
        };
        if (deviceId is { } index)
            options.AppendExecutionProvider_DML(index);

        var session = new InferenceSession(path, options);
        try
        {
            if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count == 0)
                throw new InvalidDataException();
            var (inputName, input) = session.InputMetadata.Single();
            if (!input.IsTensor || input.ElementType != typeof(float) || input.Dimensions.Length != 4 ||
                input.Dimensions[0] is > 1 or 0 || input.Dimensions[1] is not (3 or -1))
                throw new InvalidDataException();
            var output = session.OutputMetadata.Values.First();
            if (!output.IsTensor || output.ElementType != typeof(float))
                throw new InvalidDataException();
            return new(session, inputName, input);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(DenseTensor<float> tensor) =>
        _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);

    public void Dispose() => _session.Dispose();

    public static bool IsModelFailure(Exception error) => error is OnnxRuntimeException or IOException or
        UnauthorizedAccessException or TypeInitializationException or DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException or InvalidDataException;
}

internal static class ONNXImageTensor
{
    public static unsafe DenseTensor<float> Pack(Mat image, bool swapChannels,
        ReadOnlySpan<float> mean, ReadOnlySpan<float> deviation)
    {
        int width = image.Width, height = image.Height;
        int plane = checked(width * height);
        var pixels = new float[checked(plane * 3)];
        for (int y = 0; y < height; y++)
        {
            byte* row = (byte*)image.Ptr(y);
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                int offset = x * 3;
                float first = row[offset + (swapChannels ? 2 : 0)] / 255f;
                float middle = row[offset + 1] / 255f;
                float last = row[offset + (swapChannels ? 0 : 2)] / 255f;
                pixels[index] = (first - mean[0]) / deviation[0];
                pixels[plane + index] = (middle - mean[1]) / deviation[1];
                pixels[plane * 2 + index] = (last - mean[2]) / deviation[2];
            }
        }
        return new(pixels, [1, 3, height, width]);
    }
}
