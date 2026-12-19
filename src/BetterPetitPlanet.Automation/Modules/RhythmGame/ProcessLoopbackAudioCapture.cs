using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace BetterPetitPlanet.Automation.Modules.RhythmGame;

/// <summary>
/// Native Windows WASAPI loopback capture supporting both:
/// 1) Process-level loopback (Windows 10 20348+ / Windows 11 via ActivateAudioInterfaceAsync + VAD\Process_Loopback)
/// 2) System-level default render loopback (fallback or explicit user choice).
/// Zero third-party audio library dependencies.
/// </summary>
internal sealed partial class ProcessLoopbackAudioCapture : IRhythmAudioSource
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
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<float[]> _pcmChannel = Channel.CreateBounded<float[]>(new BoundedChannelOptions(256)
    {
        SingleWriter = true,
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private Thread? _captureThread;
    private Thread? _detectorThread;
    private Task _pendingActivationCleanup = Task.CompletedTask;
    private Task? _disposal;

    public RhythmCaptureClock Clock { get; } = new();
    public RhythmAudioCaptureMode ActiveMode { get; private set; }

    public event Action<RhythmAudioCue>? CueDetected;
    public event Action<Exception>? Failed;

    public ProcessLoopbackAudioCapture(
        IRhythmCueDetector detector,
        RhythmAudioCaptureMode requestedMode,
        int targetProcessId)
    {
        _detector = detector;
        _targetSampleRate = detector.SampleRate;
        _requestedMode = requestedMode;
        _requestedProcessId = targetProcessId;
        ActiveMode = requestedMode;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _detector.Reset();
        _detectorThread = new Thread(DetectorThreadEntry)
        {
            Name = "RhythmGame.AudioDetector",
            IsBackground = true
        };
        _detectorThread.Start();

        _captureThread = new Thread(CaptureThreadEntry)
        {
            Name = "RhythmGame.WASAPICapture",
            IsBackground = true
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();

        using var registration = cancellationToken.Register(() => _cancel.Cancel());
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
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
                    {
                        if (_cancel.IsCancellationRequested)
                            return;
                        CueDetected?.Invoke(cue);
                    }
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
                    (audioClient, format) = CreateProcessLoopbackClient(_requestedProcessId, _targetSampleRate, _cancel.Token);
                    ActiveMode = RhythmAudioCaptureMode.ProcessLoopback;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !_cancel.IsCancellationRequested)
                {
                    Trace.TraceWarning("RhythmProcessAudioFallback ErrorType={0}", ex.GetType().Name);
                    (audioClient, format) = CreateSystemLoopbackClient();
                    ActiveMode = RhythmAudioCaptureMode.SystemLoopback;
                }
            }
            else
            {
                (audioClient, format) = CreateSystemLoopbackClient();
                ActiveMode = RhythmAudioCaptureMode.SystemLoopback;
            }

            _cancel.Token.ThrowIfCancellationRequested();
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
            _started.TrySetResult();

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
                            PublishSamples(resampled);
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
                        PublishSamples(resampled);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (_cancel.IsCancellationRequested)
                _started.TrySetCanceled(_cancel.Token);
            else if (!_started.TrySetException(ex))
            {
                Failed?.Invoke(ex);
            }
        }
        finally
        {
            _pcmChannel.Writer.TryComplete();
            try
            {
                if (audioClient is not null)
                    audioClient.Stop();
            }
            catch (COMException error)
            {
                Trace.TraceWarning("RhythmAudioStopFailed ErrorCode={0}", error.HResult);
            }
            ReleaseCom(captureClient);
            ReleaseCom(audioClient);
            sampleEvent?.Dispose();
        }
    }

    private void PublishSamples(float[] samples)
    {
        // A gap would put detector cue timestamps behind the playback clock.
        if (samples.Length > 0 && !_pcmChannel.Writer.TryWrite(samples) && !_cancel.IsCancellationRequested)
            throw new InvalidOperationException("RhythmAudioBacklog");
    }

    private static void ReleaseCom(object? instance)
    {
        if (instance is not null)
            Marshal.ReleaseComObject(instance);
    }

    public ValueTask DisposeAsync()
    {
        return new(_disposal ??= DisposeCaptureAsync());
    }

    private async Task DisposeCaptureAsync()
    {
        await _cancel.CancelAsync().ConfigureAwait(false);
        await Task.Run(() =>
        {
            if (_captureThread is { IsAlive: true } capture)
                capture.Join();
            if (_detectorThread is { IsAlive: true } detector)
                detector.Join();
        }).ConfigureAwait(false);
        try { await _pendingActivationCleanup.ConfigureAwait(false); }
        finally { _cancel.Dispose(); }
    }
}
