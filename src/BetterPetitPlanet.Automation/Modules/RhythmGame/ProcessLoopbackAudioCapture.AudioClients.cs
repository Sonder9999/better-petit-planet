using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace BetterPetitPlanet.Automation.Modules.RhythmGame;

internal sealed partial class ProcessLoopbackAudioCapture
{
    private (IAudioClient Client, AudioFormatInfo Format) CreateProcessLoopbackClient(
        int processId, int preferredSampleRate, CancellationToken cancellationToken)
    {
        var activationParams = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationTypeProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = unchecked((uint)processId),
                ProcessLoopbackMode = ProcessLoopbackModeIncludeTargetProcessTree
            }
        };

        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
        IntPtr propVariantPtr = IntPtr.Zero;
        IActivateAudioInterfaceAsyncOperation? activation = null;
        try
        {
            propVariantPtr = Marshal.AllocHGlobal(24);
            Marshal.StructureToPtr(activationParams, paramsPtr, false);
            var propVariant = new BlobPropVariant
            {
                Vt = VtBlob,
                CbSize = (uint)paramsSize,
                BlobData = paramsPtr
            };
            Marshal.StructureToPtr(propVariant, propVariantPtr, false);

            var handler = new ActivationCompletionHandler();
            var iid = IidIAudioClient;
            int hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                ref iid,
                propVariantPtr,
                handler,
                out activation);
            Marshal.ThrowExceptionForHR(hr);
            IAudioClient client;
            try
            {
                client = handler.Completion.WaitAsync(TimeSpan.FromSeconds(4), cancellationToken).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                // WASAPI can still call back. Keep the operation and its arguments alive until it does.
                _pendingActivationCleanup = ReleaseAbandonedActivationAsync(handler.Completion, activation, propVariantPtr, paramsPtr);
                activation = null;
                propVariantPtr = IntPtr.Zero;
                paramsPtr = IntPtr.Zero;
                throw;
            }
            return InitializeProcessLoopback(client, preferredSampleRate, cancellationToken);
        }
        finally
        {
            ReleaseActivation(activation, propVariantPtr, paramsPtr);
        }
    }

    private static (IAudioClient Client, AudioFormatInfo Format) InitializeProcessLoopback(
        IAudioClient client, int preferredSampleRate, CancellationToken cancellationToken)
    {
        bool initialized = false;
        try
        {
            AudioFormatInfo[] candidates =
            [
                new(preferredSampleRate, 1, 32, 4, true),
                new(48000, 2, 32, 8, true),
                new(44100, 2, 32, 8, true)
            ];
            Exception? lastError = null;
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IntPtr wfxPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
                try
                {
                    Marshal.StructureToPtr(BuildWaveFormatEx(candidate), wfxPtr, false);
                    var sessionGuid = Guid.Empty;
                    uint flags = AudclntStreamFlagsLoopback | AudclntStreamFlagsEventCallback |
                                 AudclntStreamFlagsAutoConvertPcm | AudclntStreamFlagsSrcDefaultQuality;
                    int initHr = client.Initialize(AudclntShareModeShared, flags, 0, 0, wfxPtr, ref sessionGuid);
                    if (initHr >= 0)
                    {
                        initialized = true;
                        return (client, candidate);
                    }
                    lastError = Marshal.GetExceptionForHR(initHr);
                }
                finally { Marshal.FreeHGlobal(wfxPtr); }
            }
            throw lastError ?? new NotSupportedException("RhythmProcessAudioFormatUnavailable");
        }
        finally
        {
            if (!initialized)
                ReleaseCom(client);
        }
    }

    private static async Task ReleaseAbandonedActivationAsync(Task<IAudioClient> completion,
        IActivateAudioInterfaceAsyncOperation? activation, IntPtr propVariant, IntPtr parameters)
    {
        try { ReleaseCom(await completion.ConfigureAwait(false)); }
        catch (Exception error)
        {
            Trace.TraceWarning("RhythmAbandonedActivationEnded ErrorType={0}", error.GetType().Name);
        }
        finally { ReleaseActivation(activation, propVariant, parameters); }
    }

    private static void ReleaseActivation(IActivateAudioInterfaceAsyncOperation? activation, IntPtr propVariant, IntPtr parameters)
    {
        try { ReleaseCom(activation); }
        finally
        {
            Marshal.FreeHGlobal(propVariant);
            Marshal.FreeHGlobal(parameters);
        }
    }

    private static (IAudioClient Client, AudioFormatInfo Format) CreateSystemLoopbackClient()
    {
        var enumeratorType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator)
            ?? throw new InvalidOperationException("RhythmAudioEnumeratorUnavailable");
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType)!;
        IMMDevice? device = null;
        IAudioClient? client = null;
        bool initialized = false;
        try
        {
            // eRender = 0, eConsole = 0
            int hr = enumerator.GetDefaultAudioEndpoint(0, 0, out device);
            Marshal.ThrowExceptionForHR(hr);

            var iid = IidIAudioClient;
            hr = device.Activate(ref iid, 0x17, IntPtr.Zero, out var clientObj);
            Marshal.ThrowExceptionForHR(hr);
            client = (IAudioClient)clientObj;

            hr = client.GetMixFormat(out IntPtr mixFormatPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                var format = ParseWaveFormat(mixFormatPtr);
                var sessionGuid = Guid.Empty;
                uint flags = AudclntStreamFlagsLoopback | AudclntStreamFlagsEventCallback;
                hr = client.Initialize(AudclntShareModeShared, flags, 0, 0, mixFormatPtr, ref sessionGuid);
                Marshal.ThrowExceptionForHR(hr);
                initialized = true;
                return (client, format);
            }
            finally
            {
                Marshal.FreeCoTaskMem(mixFormatPtr);
            }
        }
        finally
        {
            if (!initialized)
                ReleaseCom(client);
            ReleaseCom(device);
            ReleaseCom(enumerator);
        }
    }

    private static WaveFormatEx BuildWaveFormatEx(AudioFormatInfo info) => new()
    {
        FormatTag = info.IsFloat ? WaveFormatIeeeFloat : WaveFormatPcm,
        Channels = (ushort)info.Channels,
        SamplesPerSec = (uint)info.SampleRate,
        AvgBytesPerSec = (uint)(info.SampleRate * info.BlockAlign),
        BlockAlign = (ushort)info.BlockAlign,
        BitsPerSample = (ushort)info.BitsPerSample,
        CbSize = 0
    };

    private static AudioFormatInfo ParseWaveFormat(IntPtr ptr)
    {
        var wfx = Marshal.PtrToStructure<WaveFormatEx>(ptr);
        bool isFloat;
        if (wfx.FormatTag == WaveFormatIeeeFloat)
        {
            isFloat = true;
        }
        else if (wfx.FormatTag == WaveFormatPcm)
        {
            isFloat = false;
        }
        else if (wfx.FormatTag == WaveFormatExtensible && wfx.CbSize >= 22)
        {
            var ext = Marshal.PtrToStructure<WaveFormatExtensibleStruct>(ptr);
            if (ext.SubFormat == KsDataFormatSubTypeIeeeFloat) isFloat = true;
            else if (ext.SubFormat == KsDataFormatSubTypePcm) isFloat = false;
            else throw new NotSupportedException("RhythmAudioSubformatUnsupported");
        }
        else
        {
            throw new NotSupportedException("RhythmAudioFormatUnsupported");
        }

        if (wfx.Channels < 1 || wfx.SamplesPerSec < 8000 ||
            !(isFloat && wfx.BitsPerSample == 32 || !isFloat && wfx.BitsPerSample is 16 or 24 or 32))
        {
            throw new NotSupportedException("RhythmAudioSampleLayoutUnsupported");
        }

        return new AudioFormatInfo((int)wfx.SamplesPerSec, wfx.Channels, wfx.BitsPerSample, wfx.BlockAlign, isFloat);
    }

    private static float[] DecodeMono(byte[] bytes, int byteCount, AudioFormatInfo format)
    {
        int frameCount = byteCount / format.BlockAlign;
        var output = new float[frameCount];
        int sampleBytes = format.BitsPerSample / 8;

        for (int frame = 0; frame < frameCount; frame++)
        {
            double sum = 0;
            for (int ch = 0; ch < format.Channels; ch++)
            {
                int offset = frame * format.BlockAlign + ch * sampleBytes;
                sum += format.IsFloat
                    ? BitConverter.ToSingle(bytes, offset)
                    : sampleBytes switch
                    {
                        2 => BitConverter.ToInt16(bytes, offset) / 32768f,
                        3 => ((bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16)) << 8 >> 8) / 8388608f,
                        4 => BitConverter.ToInt32(bytes, offset) / 2147483648f,
                        _ => 0
                    };
            }

            output[frame] = (float)(sum / format.Channels);
        }

        return output;
    }

    private readonly record struct AudioFormatInfo(
        int SampleRate,
        int Channels,
        int BitsPerSample,
        int BlockAlign,
        bool IsFloat);
}
