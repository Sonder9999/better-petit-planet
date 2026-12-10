using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask.RhythmGame;

/// <summary>
/// Native Windows WASAPI loopback capture supporting both:
/// 1) Process-level loopback (Windows 10 20348+ / Windows 11 via ActivateAudioInterfaceAsync + VAD\Process_Loopback)
/// 2) System-level default render loopback (fallback or explicit user choice).
/// Zero third-party audio library dependencies.
/// </summary>
public sealed class ProcessLoopbackAudioCapture : IRhythmAudioSource
{
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const uint AudclntShareModeShared = 0;
    private const uint AudclntStreamFlagsLoopback = 0x00020000;
    private const uint AudclntStreamFlagsEventCallback = 0x00040000;
    private const uint AudclntStreamFlagsAutoConvertPcm = 0x80000000;
    private const uint AudclntStreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint AudclntBufferFlagsSilent = 0x2;
    private const uint AudioClientActivationTypeProcessLoopback = 1;
    private const uint ProcessLoopbackModeIncludeTargetProcessTree = 0;
    private const ushort VtBlob = 65;
    private const ushort WaveFormatPcm = 1;
    private const ushort WaveFormatIeeeFloat = 3;
    private const ushort WaveFormatExtensible = 0xFFFE;
    private static readonly Guid KsDataFormatSubTypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid KsDataFormatSubTypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    private readonly IRhythmCueDetector _detector;
    private readonly int _targetSampleRate;
    private readonly RhythmAudioCaptureMode _requestedMode;
    private readonly int _requestedProcessId;
    private readonly Action<string, string>? _logCallback;
    private readonly CancellationTokenSource _cancel = new();
    private readonly ManualResetEventSlim _startedEvent = new(false);
    private readonly Channel<float[]> _pcmChannel = Channel.CreateBounded<float[]>(new BoundedChannelOptions(256)
    {
        SingleWriter = true,
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private Thread? _captureThread;
    private Thread? _detectorThread;
    private Exception? _startupException;
    private int _disposed;

    public RhythmCaptureClock Clock { get; } = new();
    public RhythmAudioCaptureMode ActiveMode { get; private set; }
    public string FormatDescription { get; private set; } = "未初始化";
    public int BoundProcessId { get; private set; }

    public event Action<RhythmAudioCue>? CueDetected;
    public event Action<Exception>? Failed;

    public ProcessLoopbackAudioCapture(
        IRhythmCueDetector detector,
        int targetSampleRate,
        RhythmAudioCaptureMode requestedMode,
        int targetProcessId,
        Action<string, string>? logCallback = null)
    {
        _detector = detector;
        _targetSampleRate = targetSampleRate;
        _requestedMode = requestedMode;
        _requestedProcessId = targetProcessId;
        _logCallback = logCallback;
        ActiveMode = requestedMode;
        BoundProcessId = requestedMode == RhythmAudioCaptureMode.ProcessLoopback ? targetProcessId : 0;
    }

    public void Start()
    {
        if (_captureThread is not null) return;
        _detector.Reset();
        _detectorThread = new Thread(DetectorThreadEntry)
        {
            Name = "RhythmGame.AudioDetector",
            IsBackground = true
        };
        _detectorThread.Start();

        _captureThread = new Thread(CaptureThreadEntry)
        {
            Name = "RhythmGame.WasapiCapture",
            IsBackground = true
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();

        if (!_startedEvent.Wait(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("WASAPI 音频采集初始化超时（超过 5 秒）。");

        if (_startupException is not null)
            throw new IOException($"WASAPI 音频采集启动失败: {_startupException.Message}", _startupException);
    }

    private void DetectorThreadEntry()
    {
        try
        {
            var reader = _pcmChannel.Reader;
            while (reader.WaitToReadAsync(_cancel.Token).AsTask().GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var chunk))
                {
                    if (_cancel.IsCancellationRequested) return;
                    foreach (var cue in _detector.Push(chunk))
                        CueDetected?.Invoke(cue);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch (Exception ex)
        {
            if (!_cancel.IsCancellationRequested)
                Failed?.Invoke(ex);
        }
    }

    private void CaptureThreadEntry()
    {
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        EventWaitHandle? sampleEvent = null;

        try
        {
            AudioFormatInfo format;
            if (_requestedMode == RhythmAudioCaptureMode.ProcessLoopback && _requestedProcessId > 0)
            {
                try
                {
                    (audioClient, format) = CreateProcessLoopbackClient(_requestedProcessId, _targetSampleRate);
                    ActiveMode = RhythmAudioCaptureMode.ProcessLoopback;
                    BoundProcessId = _requestedProcessId;
                    FormatDescription = $"ProcessLoopback(PID={_requestedProcessId}) {format.SampleRate}Hz {format.Channels}ch {(format.IsFloat ? "Float32" : $"PCM{format.BitsPerSample}")}";
                    _logCallback?.Invoke("Info", $"进程级音频采集已激活: {FormatDescription}");
                }
                catch (Exception ex)
                {
                    _logCallback?.Invoke("Warn", $"进程级音频采集不可用 ({ex.Message})，自动降级为系统回环采集");
                    (audioClient, format) = CreateSystemLoopbackClient();
                    ActiveMode = RhythmAudioCaptureMode.SystemLoopback;
                    BoundProcessId = 0;
                    FormatDescription = $"SystemLoopback(降级) {format.SampleRate}Hz {format.Channels}ch {(format.IsFloat ? "Float32" : $"PCM{format.BitsPerSample}")}";
                }
            }
            else
            {
                (audioClient, format) = CreateSystemLoopbackClient();
                ActiveMode = RhythmAudioCaptureMode.SystemLoopback;
                BoundProcessId = 0;
                FormatDescription = $"SystemLoopback {format.SampleRate}Hz {format.Channels}ch {(format.IsFloat ? "Float32" : $"PCM{format.BitsPerSample}")}";
                _logCallback?.Invoke("Info", $"系统回环音频采集已激活: {FormatDescription}");
            }

            sampleEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            int hrEvent = audioClient.SetEventHandle(sampleEvent.SafeWaitHandle.DangerousGetHandle());
            Marshal.ThrowExceptionForHR(hrEvent);

            var captureGuid = IidIAudioCaptureClient;
            int hrService = audioClient.GetService(ref captureGuid, out var captureObj);
            Marshal.ThrowExceptionForHR(hrService);
            captureClient = (IAudioCaptureClient)captureObj;

            int hrStart = audioClient.Start();
            Marshal.ThrowExceptionForHR(hrStart);

            // Signal successful initialization before entering the loop.
            _startedEvent.Set();

            var resampler = new RhythmMonoResampler(format.SampleRate, _targetSampleRate);
            long totalFrames = 0;
            var waitHandles = new WaitHandle[] { sampleEvent, _cancel.Token.WaitHandle };
            byte[] scratchBytes = [];

            // Seed clock immediately so a quiet target process does not trip stall detection on startup.
            Clock.Update(0, Stopwatch.GetTimestamp());
            long lastPacketTick = Stopwatch.GetTimestamp();

            while (!_cancel.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(waitHandles, 20);
                if (signaled == 1 || _cancel.IsCancellationRequested) break;

                bool readAnyPacket = false;
                while (!_cancel.IsCancellationRequested)
                {
                    int hrNext = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hrNext < 0) Marshal.ThrowExceptionForHR(hrNext);
                    if (packetFrames == 0) break;

                    int hrGet = captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
                    if (hrGet < 0) Marshal.ThrowExceptionForHR(hrGet);

                    try
                    {
                        if (numFrames > 0)
                        {
                            readAnyPacket = true;
                            totalFrames += numFrames;
                            lastPacketTick = Stopwatch.GetTimestamp();
                            Clock.Update((double)totalFrames / format.SampleRate, lastPacketTick);

                            float[] mono;
                            if ((flags & AudclntBufferFlagsSilent) != 0 || dataPtr == IntPtr.Zero)
                            {
                                mono = new float[numFrames];
                            }
                            else
                            {
                                int byteCount = checked((int)(numFrames * format.BlockAlign));
                                if (scratchBytes.Length < byteCount) scratchBytes = new byte[byteCount];
                                Marshal.Copy(dataPtr, scratchBytes, 0, byteCount);
                                mono = DecodeMono(scratchBytes, byteCount, format);
                            }

                            var resampled = resampler.Push(mono);
                            if (resampled.Length > 0)
                            {
                                _pcmChannel.Writer.TryWrite(resampled);
                            }
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(numFrames);
                    }
                }

                // In process-loopback mode, WASAPI may not deliver packets while the target process is silent.
                // Advance silence frames smoothly so the audio clock and detector watermark stay alive.
                if (!readAnyPacket)
                {
                    long nowTick = Stopwatch.GetTimestamp();
                    double idleSec = (double)(nowTick - lastPacketTick) / Stopwatch.Frequency;
                    if (idleSec >= 0.020)
                    {
                        int silenceFrames = Math.Clamp((int)(idleSec * format.SampleRate), 1, format.SampleRate / 10);
                        totalFrames += silenceFrames;
                        lastPacketTick = nowTick;
                        Clock.Update((double)totalFrames / format.SampleRate, nowTick);

                        var resampled = resampler.Push(new float[silenceFrames]);
                        if (resampled.Length > 0)
                        {
                            _pcmChannel.Writer.TryWrite(resampled);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!_startedEvent.IsSet)
            {
                _startupException = ex;
                _startedEvent.Set();
            }
            else if (!_cancel.IsCancellationRequested)
            {
                Failed?.Invoke(ex);
            }
        }
        finally
        {
            if (audioClient is not null)
            {
                try { audioClient.Stop(); } catch { }
            }

            if (captureClient is not null)
                try { Marshal.ReleaseComObject(captureClient); } catch { }

            if (audioClient is not null)
                try { Marshal.ReleaseComObject(audioClient); } catch { }

            sampleEvent?.Dispose();
        }
    }

    private static (IAudioClient Client, AudioFormatInfo Format) CreateProcessLoopbackClient(int processId, int preferredSampleRate)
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
        IntPtr propVariantPtr = Marshal.AllocHGlobal(24);
        try
        {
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
                out var asyncOp);
            Marshal.ThrowExceptionForHR(hr);

            try
            {
                var client = handler.WaitForAudioClient(TimeSpan.FromSeconds(4));

                // Process loopback does NOT support GetMixFormat(); caller supplies desired format directly.
                // Prefer target sample rate mono float32 with WASAPI auto-convert; fall back to 48kHz stereo float32.
                var candidates = new[]
                {
                    new AudioFormatInfo(preferredSampleRate, 1, 32, 4, true),
                    new AudioFormatInfo(48000, 2, 32, 8, true),
                    new AudioFormatInfo(44100, 2, 32, 8, true)
                };

                Exception? lastError = null;
                foreach (var candidate in candidates)
                {
                    var wfx = BuildWaveFormatEx(candidate);
                    IntPtr wfxPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
                    try
                    {
                        Marshal.StructureToPtr(wfx, wfxPtr, false);
                        var sessionGuid = Guid.Empty;
                        uint flags = AudclntStreamFlagsLoopback | AudclntStreamFlagsEventCallback |
                                     AudclntStreamFlagsAutoConvertPcm | AudclntStreamFlagsSrcDefaultQuality;
                        int initHr = client.Initialize(AudclntShareModeShared, flags, 0, 0, wfxPtr, ref sessionGuid);
                        if (initHr >= 0) return (client, candidate);
                        lastError = Marshal.GetExceptionForHR(initHr);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(wfxPtr);
                    }
                }

                Marshal.ReleaseComObject(client);
                throw lastError ?? new NotSupportedException("进程级音频流格式初始化失败。");
            }
            finally
            {
                if (asyncOp is not null)
                    try { Marshal.ReleaseComObject(asyncOp); } catch { }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(propVariantPtr);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    private static (IAudioClient Client, AudioFormatInfo Format) CreateSystemLoopbackClient()
    {
        var enumeratorType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator)
            ?? throw new InvalidOperationException("无法创建 MMDeviceEnumerator COM 实例。");
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType)!;
        IMMDevice? device = null;
        try
        {
            // eRender = 0, eConsole = 0
            int hr = enumerator.GetDefaultAudioEndpoint(0, 0, out device);
            Marshal.ThrowExceptionForHR(hr);

            var iid = IidIAudioClient;
            hr = device.Activate(ref iid, 0x17, IntPtr.Zero, out var clientObj);
            Marshal.ThrowExceptionForHR(hr);
            var client = (IAudioClient)clientObj;

            hr = client.GetMixFormat(out IntPtr mixFormatPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                var format = ParseWaveFormat(mixFormatPtr);
                var sessionGuid = Guid.Empty;
                uint flags = AudclntStreamFlagsLoopback | AudclntStreamFlagsEventCallback;
                hr = client.Initialize(AudclntShareModeShared, flags, 0, 0, mixFormatPtr, ref sessionGuid);
                Marshal.ThrowExceptionForHR(hr);
                return (client, format);
            }
            finally
            {
                Marshal.FreeCoTaskMem(mixFormatPtr);
            }
        }
        finally
        {
            if (device is not null) try { Marshal.ReleaseComObject(device); } catch { }
            try { Marshal.ReleaseComObject(enumerator); } catch { }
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
            else throw new NotSupportedException($"不支持的系统音频 SubFormat: {ext.SubFormat}");
        }
        else
        {
            throw new NotSupportedException($"不支持的系统音频 FormatTag: {wfx.FormatTag}");
        }

        if (wfx.Channels < 1 || wfx.SamplesPerSec < 8000 ||
            !(isFloat && wfx.BitsPerSample == 32 || !isFloat && wfx.BitsPerSample is 16 or 24 or 32))
        {
            throw new NotSupportedException($"不支持的系统音频格式: {wfx.SamplesPerSec}Hz {wfx.Channels}ch {wfx.BitsPerSample}bit");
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

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _pcmChannel.Writer.TryComplete();
        _cancel.Cancel();
        if (_captureThread is { IsAlive: true } thread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }
        if (_detectorThread is { IsAlive: true } detThread)
        {
            detThread.Join(TimeSpan.FromSeconds(2));
        }
        _startedEvent.Dispose();
        _cancel.Dispose();
        return ValueTask.CompletedTask;
    }

    private readonly record struct AudioFormatInfo(
        int SampleRate,
        int Channels,
        int BitsPerSample,
        int BlockAlign,
        bool IsFloat);

    [DllImport("Mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public uint ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public uint ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct BlobPropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint CbSize;
        [FieldOffset(16)] public IntPtr BlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort CbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensibleStruct
    {
        public WaveFormatEx Format;
        public ushort ValidBitsPerSample;
        public uint ChannelMask;
        public Guid SubFormat;
    }

    [ComImport]
    [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(uint shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, ref Guid audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long hnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(uint shareMode, IntPtr pFormat, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly TaskCompletionSource<IAudioClient> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                int hr = activateOperation.GetActivateResult(out int activateResult, out object activatedInterface);
                if (hr < 0)
                {
                    _tcs.TrySetException(Marshal.GetExceptionForHR(hr)!);
                    return;
                }

                if (activateResult < 0)
                {
                    _tcs.TrySetException(Marshal.GetExceptionForHR(activateResult)!);
                    return;
                }

                _tcs.TrySetResult((IAudioClient)activatedInterface);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }

        public IAudioClient WaitForAudioClient(TimeSpan timeout)
        {
            if (!_tcs.Task.Wait(timeout))
                throw new TimeoutException("ActivateAudioInterfaceAsync 等待进程级音频接口超时。");
            return _tcs.Task.GetAwaiter().GetResult();
        }
    }
}
