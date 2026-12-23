using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using Vortice.DXGI;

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
        if (deviceId < 0)
        {
            try { return Create(model.Path, null); }
            catch (Exception error) when (IsModelFailure(error))
            {
                Trace.TraceWarning("VisionModelCPUUnavailable ModelKey={0} ErrorType={1}", model.Key, error.GetType().Name);
                return null;
            }
        }

        int preferred = deviceId;
        foreach (int adapter in Adapters(preferred))
        {
            try
            {
                // A provider can attach successfully but fail when constructing the session.
                var result = Create(model.Path, adapter);
                if (adapter != preferred)
                    Trace.TraceInformation("DirectMLFallback ModelKey={0} Adapter={1}", model.Key, adapter);
                return result;
            }
            catch (Exception error) when (IsModelFailure(error))
            {
                Trace.TraceWarning("DirectMLUnavailable ModelKey={0} Adapter={1} ErrorType={2}",
                    model.Key, adapter, error.GetType().Name);
            }
        }
        if (!model.AllowCPUFallback)
            return null;
        try { return Create(model.Path, null); }
        catch (Exception error) when (IsModelFailure(error))
        {
            Trace.TraceWarning("VisionModelUnavailable ModelKey={0} ErrorType={1}", model.Key, error.GetType().Name);
            return null;
        }
    }

    private static IEnumerable<int> Adapters(int preferred)
    {
        yield return preferred;
        // DML device IDs follow DXGI enumeration order. Only enumerate on a failed first attempt.
        int count = 0;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            while (factory.EnumAdapters1((uint)count, out var adapter).Success)
            {
                adapter.Dispose();
                count++;
            }
        }
        catch (Exception error) when (IsModelFailure(error) || error is SharpGen.Runtime.SharpGenException)
        {
            Trace.TraceWarning("DXGIEnumerationFailed ErrorType={0}", error.GetType().Name);
        }
        // Preserve the reference probe range if DXGI enumeration itself was unavailable.
        for (int index = 0; index < (count == 0 ? 4 : count); index++)
            if (index != preferred)
                yield return index;
    }

    private static ONNXImageModel Create(string path, int? deviceId)
    {
        using var options = new SessionOptions
        {
            IntraOpNumThreads = deviceId.HasValue ? 1 : 0,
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
