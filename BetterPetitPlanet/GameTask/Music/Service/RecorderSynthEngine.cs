using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using BetterPetitPlanet.GameTask.Music.Model;

namespace BetterPetitPlanet.GameTask.Music.Service;

/// <summary>
/// 一比一复刻 Web Audio 竖笛合成器信号流（双二阶 Lowpass/Bandpass + 指数包络 + 渐入颤音），
/// 使用 Windows 原生 winmm waveOut 输出。
/// </summary>
public sealed class RecorderSynthEngine : IDisposable
{
    public const int SampleRate = 44100;
    private const int BufferFrames = 1024;
    private const int BufferCount = 3;
    private const double TwoPi = Math.PI * 2.0;

    private const double AttackSeconds = 0.06;
    private const double ReleaseTimeConstant = 0.04;
    private const double OutputPeakGain = 0.2;
    private const double MinGainFloor = 0.0001;

    private static readonly (double Multiple, double Level)[] RecorderHarmonics =
    [
        (1.0, 1.0),
        (2.0, 0.22),
        (3.0, 0.3),
        (4.0, 0.08),
        (5.0, 0.1),
    ];

    private readonly object _lock = new();
    private readonly List<FluteVoice> _voices = [];
    private readonly List<ClickVoice> _clicks = [];
    private readonly Dictionary<MusicLane, FluteVoice> _sustainVoices = new();   // ★ 持续音
    private readonly float[] _noiseBuffer;

    private IntPtr _hWaveOut;
    private Thread? _audioThread;
    private AutoResetEvent? _bufferEvent;
    private volatile bool _running;
    private bool _disposed;

    public RecorderSynthEngine()
    {
        _noiseBuffer = new float[SampleRate];
        var rng = new Random();
        for (int i = 0; i < _noiseBuffer.Length; i++)
        {
            _noiseBuffer[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
        }

        StartAudioDevice();
    }

    public static double GetFrequency(MusicLane lane) => lane switch
    {
        MusicLane.A => 523.25,
        MusicLane.S => 587.33,
        MusicLane.D => 659.26,
        MusicLane.F => 698.46,
        MusicLane.J => 783.99,
        MusicLane.K => 880.0,
        MusicLane.L => 987.77,
        _ => 523.25
    };

    public static double GetFrequency(string key)
    {
        if (Enum.TryParse<MusicLane>(key?.Trim(), true, out var lane))
            return GetFrequency(lane);

        return (key?.Trim().ToUpperInvariant()) switch
        {
            "C4" or "C5" or "Z" => 523.25,
            "D4" or "D5" or "X" => 587.33,
            "E4" or "E5" or "C" => 659.26,
            "F4" or "F5" or "V" => 698.46,
            "G4" or "G5" or "B" => 783.99,
            "A4" or "A5" or "N" => 880.0,
            "B4" or "B5" or "M" => 987.77,
            _ => 523.25
        };
    }

    public void PlayNote(MusicLane lane, double durationSeconds, double startDelaySeconds = 0)
        => PlayFrequency(GetFrequency(lane), durationSeconds, startDelaySeconds);

    public void PlayNote(string key, double durationSeconds, double startDelaySeconds = 0)
        => PlayFrequency(GetFrequency(key), durationSeconds, startDelaySeconds);

    private void PlayFrequency(double freq, double durationSeconds, double startDelaySeconds)
    {
        if (_disposed) return;
        int startSample = Math.Max(0, (int)Math.Round(startDelaySeconds * SampleRate));
        int releaseSample = startSample + Math.Max(1, (int)Math.Round(durationSeconds * SampleRate));

        lock (_lock)
        {
            _voices.Add(new FluteVoice(freq, startSample, releaseSample, _noiseBuffer.Length));
        }
    }

    public void PlayClick(bool accent, double startDelaySeconds = 0)
    {
        if (_disposed) return;
        int startSample = Math.Max(0, (int)Math.Round(startDelaySeconds * SampleRate));
        lock (_lock)
        {
            _clicks.Add(new ClickVoice(accent ? 1320.0 : 990.0, accent ? 0.3 : 0.18, startSample));
        }
    }

    // ============================================================
    // ★ 持续音（按住发声）
    // ============================================================

    /// <summary>
    /// 按住持续发声：创建 releaseSample = int.MaxValue 的 voice，
    /// 只有当 StopSustain / StopAllSustain / ReleaseAll 触发 ForceRelease 时才开始衰减。
    /// 同一 lane 重复调用会被忽略（已在响就直接返回）。
    /// </summary>
    public void StartSustain(MusicLane lane)
    {
        if (_disposed) return;
        lock (_lock)
        {
            if (_sustainVoices.ContainsKey(lane)) return;

            double freq = GetFrequency(lane);
            var voice = new FluteVoice(freq, 0, int.MaxValue, _noiseBuffer.Length);
            _voices.Add(voice);
            _sustainVoices[lane] = voice;
        }
    }

    /// <summary>松开按键：触发自然释放（不爆音）。</summary>
    public void StopSustain(MusicLane lane)
    {
        if (_disposed) return;
        lock (_lock)
        {
            if (_sustainVoices.Remove(lane, out var voice))
                voice.ForceRelease();
        }
    }

    /// <summary>停止所有持续音（停止播放 / 关闭窗口 / 意外中断时调用）。</summary>
    public void StopAllSustain()
    {
        lock (_lock)
        {
            foreach (var v in _sustainVoices.Values)
                v.ForceRelease();
            _sustainVoices.Clear();
        }
    }

    public void ReleaseAll()
    {
        lock (_lock)
        {
            foreach (var v in _voices)
                v.ForceRelease();
            _clicks.Clear();
            _sustainVoices.Clear();   // ★ 新增
        }
    }

    private void StartAudioDevice()
    {
        var format = new WaveFormatEx
        {
            wFormatTag = 1,
            nChannels = 1,
            nSamplesPerSec = SampleRate,
            wBitsPerSample = 16,
            nBlockAlign = 2,
            nAvgBytesPerSec = SampleRate * 2,
            cbSize = 0
        };

        _bufferEvent = new AutoResetEvent(false);
        int res = WaveOutOpen(out _hWaveOut, -1, ref format, _bufferEvent.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, 0x00050000);
        if (res != 0 || _hWaveOut == IntPtr.Zero) return;

        _running = true;
        _audioThread = new Thread(AudioLoop)
        {
            IsBackground = true,
            Name = "RecorderSynthAudioThread",
            Priority = ThreadPriority.AboveNormal
        };
        _audioThread.Start();
    }

    private void AudioLoop()
    {
        var headers = new WaveHdr[BufferCount];
        var headersHandle = GCHandle.Alloc(headers, GCHandleType.Pinned);   // ★ 固定 headers
        var gcHandles = new GCHandle[BufferCount];
        var pcmBuffers = new short[BufferCount][];

        try
        {
            for (int i = 0; i < BufferCount; i++)
            {
                pcmBuffers[i] = new short[BufferFrames];
                gcHandles[i] = GCHandle.Alloc(pcmBuffers[i], GCHandleType.Pinned);
                headers[i] = new WaveHdr
                {
                    lpData = gcHandles[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)(BufferFrames * sizeof(short)),
                    dwFlags = 0
                };
                WaveOutPrepareHeader(_hWaveOut, ref headers[i], Marshal.SizeOf<WaveHdr>());
                FillBuffer(pcmBuffers[i]);
                WaveOutWrite(_hWaveOut, ref headers[i], Marshal.SizeOf<WaveHdr>());
            }

            while (_running)
            {
                _bufferEvent?.WaitOne(30);
                if (!_running) break;

                for (int i = 0; i < BufferCount; i++)
                {
                    if ((headers[i].dwFlags & 0x01) != 0)
                    {
                        FillBuffer(pcmBuffers[i]);
                        WaveOutWrite(_hWaveOut, ref headers[i], Marshal.SizeOf<WaveHdr>());
                    }
                }
            }

            WaveOutReset(_hWaveOut);
            for (int i = 0; i < BufferCount; i++)
            {
                WaveOutUnprepareHeader(_hWaveOut, ref headers[i], Marshal.SizeOf<WaveHdr>());
                if (gcHandles[i].IsAllocated) gcHandles[i].Free();
            }
            WaveOutClose(_hWaveOut);
            _hWaveOut = IntPtr.Zero;
        }
        finally
        {
            if (headersHandle.IsAllocated) headersHandle.Free();
        }
    }

    private void FillBuffer(short[] buffer)
    {
        Array.Clear(buffer, 0, buffer.Length);

        lock (_lock)
        {
            if (_voices.Count == 0 && _clicks.Count == 0) return;

            for (int i = 0; i < buffer.Length; i++)
            {
                double mix = 0.0;

                for (int v = _voices.Count - 1; v >= 0; v--)
                {
                    var voice = _voices[v];
                    mix += voice.NextSample(_noiseBuffer);
                    if (voice.IsFinished) _voices.RemoveAt(v);
                }

                for (int c = _clicks.Count - 1; c >= 0; c--)
                {
                    var click = _clicks[c];
                    mix += click.NextSample();
                    if (click.IsFinished) _clicks.RemoveAt(c);
                }

                double clamped = Math.Clamp(mix, -1.0, 1.0);
                buffer[i] = (short)(clamped * 32767.0);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        _bufferEvent?.Set();
        _audioThread?.Join(300);
        _bufferEvent?.Dispose();
        lock (_lock) { _sustainVoices.Clear(); }   // ★ 新增
    }

    private sealed class BiquadFilter
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        private BiquadFilter(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = b0 / a0;
            _b1 = b1 / a0;
            _b2 = b2 / a0;
            _a1 = a1 / a0;
            _a2 = a2 / a0;
        }

        public static BiquadFilter CreateLowpass(double sampleRate, double frequency, double q = 0.7071067811865476)
        {
            double nyquist = sampleRate * 0.5;
            double fc = Math.Clamp(frequency, 10.0, nyquist * 0.99);
            double w0 = TwoPi * fc / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);

            double b0 = (1.0 - cosW0) * 0.5;
            double b1 = 1.0 - cosW0;
            double b2 = (1.0 - cosW0) * 0.5;
            double a0 = 1.0 + alpha;
            double a1 = -2.0 * cosW0;
            double a2 = 1.0 - alpha;

            return new BiquadFilter(b0, b1, b2, a0, a1, a2);
        }

        public static BiquadFilter CreateBandpass(double sampleRate, double frequency, double q)
        {
            double nyquist = sampleRate * 0.5;
            double fc = Math.Clamp(frequency, 10.0, nyquist * 0.99);
            double w0 = TwoPi * fc / sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            double alpha = sinW0 / (2.0 * q);

            double b0 = alpha;
            double b1 = 0.0;
            double b2 = -alpha;
            double a0 = 1.0 + alpha;
            double a1 = -2.0 * cosW0;
            double a2 = 1.0 - alpha;

            return new BiquadFilter(b0, b1, b2, a0, a1, a2);
        }

        public double Process(double x0)
        {
            double y0 = _b0 * x0 + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1;
            _x1 = x0;
            _y2 = _y1;
            _y1 = y0;
            return y0;
        }
    }

    private sealed class FluteVoice
    {
        private const double InvSampleRate = 1.0 / SampleRate;
        private readonly double _frequency;
        private readonly int _startSample;
        private readonly int _releaseSample;
        private readonly int _noiseLen;

        private int _globalSample;
        private int _voiceSample;
        private int _noiseIndex;

        private readonly double[] _phases = new double[RecorderHarmonics.Length];
        private double _vibratoPhase;

        private readonly BiquadFilter _toneFilter;
        private readonly BiquadFilter _breathFilter;

        private bool _released;
        private int _releaseStartSample;
        private double _gainAtRelease;
        private double _currentOutputGain = MinGainFloor;

        public bool IsFinished { get; private set; }

        public FluteVoice(double frequency, int startSample, int releaseSample, int noiseLen)
        {
            _frequency = frequency;
            _startSample = startSample;
            _releaseSample = releaseSample;
            _noiseLen = noiseLen;
            _noiseIndex = (int)((frequency * 31) % noiseLen);

            _toneFilter = BiquadFilter.CreateLowpass(SampleRate, frequency * 8.0);
            _breathFilter = BiquadFilter.CreateBandpass(SampleRate, frequency * 3.0, 0.6);
        }

        public void ForceRelease()
        {
            if (!_released)
            {
                _released = true;
                _releaseStartSample = Math.Max(_globalSample, _startSample);
                _gainAtRelease = _currentOutputGain;
            }
        }

        public double NextSample(float[] noiseBuffer)
        {
            if (IsFinished) return 0.0;

            int currentGlobal = _globalSample++;
            if (currentGlobal < _startSample)
            {
                return 0.0;
            }

            if (!_released && currentGlobal >= _releaseSample)
            {
                _released = true;
                _releaseStartSample = currentGlobal;
                _gainAtRelease = _currentOutputGain;
            }

            double t = _voiceSample++ * InvSampleRate;

            if (!_released)
            {
                if (t <= AttackSeconds)
                {
                    double ratio = t / AttackSeconds;
                    _currentOutputGain = MinGainFloor * Math.Pow(OutputPeakGain / MinGainFloor, ratio);
                }
                else
                {
                    _currentOutputGain = OutputPeakGain;
                }
            }
            else
            {
                double dtRelease = (currentGlobal - _releaseStartSample) * InvSampleRate;
                _currentOutputGain = MinGainFloor + (_gainAtRelease - MinGainFloor) * Math.Exp(-dtRelease / ReleaseTimeConstant);
                if (dtRelease > ReleaseTimeConstant * 6.0 && _currentOutputGain <= MinGainFloor * 1.05)
                {
                    IsFinished = true;
                    return 0.0;
                }
            }

            double depth;
            if (t <= 0.2)
            {
                depth = 0.0;
            }
            else if (t < 0.5)
            {
                depth = (_frequency * 0.006) * ((t - 0.2) / 0.3);
            }
            else
            {
                depth = _frequency * 0.006;
            }

            double vibratoFreqOffset = Math.Sin(_vibratoPhase) * depth;
            _vibratoPhase += TwoPi * 5.2 * InvSampleRate;
            if (_vibratoPhase >= TwoPi) _vibratoPhase -= TwoPi;

            double harmonicSum = 0.0;
            for (int i = 0; i < RecorderHarmonics.Length; i++)
            {
                var (multiple, level) = RecorderHarmonics[i];
                double instFreq = Math.Max(20.0, _frequency * multiple + vibratoFreqOffset);
                harmonicSum += Math.Sin(_phases[i]) * level;
                _phases[i] += TwoPi * instFreq * InvSampleRate;
                if (_phases[i] >= TwoPi) _phases[i] -= TwoPi;
            }
            double filteredTone = _toneFilter.Process(harmonicSum);

            double rawNoise = noiseBuffer[_noiseIndex++];
            if (_noiseIndex >= _noiseLen) _noiseIndex = 0;
            double filteredBreath = _breathFilter.Process(rawNoise);

            double breathGainValue;
            if (t <= 0.02)
            {
                double ratio = t / 0.02;
                breathGainValue = MinGainFloor * Math.Pow(0.35 / MinGainFloor, ratio);
            }
            else if (t <= 0.15)
            {
                double ratio = (t - 0.02) / 0.13;
                breathGainValue = 0.35 * Math.Pow(0.1 / 0.35, ratio);
            }
            else
            {
                breathGainValue = 0.1;
            }

            return (filteredTone + filteredBreath * breathGainValue) * _currentOutputGain;
        }
    }

    private sealed class ClickVoice
    {
        private const double InvSampleRate = 1.0 / SampleRate;
        private readonly double _frequency;
        private readonly double _peak;
        private readonly int _startSample;
        private readonly int _endSample;

        private int _globalSample;
        private int _voiceSample;
        private double _phase;

        public bool IsFinished { get; private set; }

        public ClickVoice(double frequency, double peak, int startSample)
        {
            _frequency = frequency;
            _peak = peak;
            _startSample = startSample;
            _endSample = startSample + (int)Math.Round(0.1 * SampleRate);
        }

        public double NextSample()
        {
            if (IsFinished) return 0.0;

            int currentGlobal = _globalSample++;
            if (currentGlobal < _startSample)
            {
                return 0.0;
            }
            if (currentGlobal >= _endSample)
            {
                IsFinished = true;
                return 0.0;
            }

            double t = _voiceSample++ * InvSampleRate;
            double env;
            if (t <= 0.004)
            {
                double ratio = t / 0.004;
                env = MinGainFloor * Math.Pow(_peak / MinGainFloor, ratio);
            }
            else if (t <= 0.08)
            {
                double ratio = (t - 0.004) / 0.076;
                env = _peak * Math.Pow(MinGainFloor / _peak, ratio);
            }
            else
            {
                env = MinGainFloor;
            }

            double sample = Math.Sin(_phase) * env;
            _phase += TwoPi * _frequency * InvSampleRate;
            if (_phase >= TwoPi) _phase -= TwoPi;
            return sample;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll", EntryPoint = "waveOutOpen")]
    private static extern int WaveOutOpen(out IntPtr hWaveOut, int uDeviceID, ref WaveFormatEx lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint dwFlags);

    [DllImport("winmm.dll", EntryPoint = "waveOutPrepareHeader")]
    private static extern int WaveOutPrepareHeader(IntPtr hWaveOut, ref WaveHdr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll", EntryPoint = "waveOutUnprepareHeader")]
    private static extern int WaveOutUnprepareHeader(IntPtr hWaveOut, ref WaveHdr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll", EntryPoint = "waveOutWrite")]
    private static extern int WaveOutWrite(IntPtr hWaveOut, ref WaveHdr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll", EntryPoint = "waveOutReset")]
    private static extern int WaveOutReset(IntPtr hWaveOut);

    [DllImport("winmm.dll", EntryPoint = "waveOutClose")]
    private static extern int WaveOutClose(IntPtr hWaveOut);
}