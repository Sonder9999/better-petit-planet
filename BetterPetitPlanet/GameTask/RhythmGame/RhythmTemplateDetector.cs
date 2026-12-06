using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask.RhythmGame;

internal sealed class RhythmSpectrum
{
    private readonly RhythmAudioProfile _profile;
    private readonly double[] _window;
    private readonly double[] _real;
    private readonly double[] _imaginary;

    public RhythmSpectrum(RhythmAudioProfile profile)
    {
        _profile = profile;
        _window = Enumerable.Range(0, profile.FftSize)
            .Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (profile.FftSize - 1)))
            .ToArray();
        _real = new double[profile.FftSize];
        _imaginary = new double[profile.FftSize];
    }

    public float[] Transform(ReadOnlySpan<float> samples)
    {
        int n = _real.Length;
        for (int i = 0; i < n; i++)
        {
            _real[i] = samples[i] * _window[i];
            _imaginary[i] = 0;
        }

        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (_real[i], _real[j]) = (_real[j], _real[i]);
        }

        for (int length = 2; length <= n; length <<= 1)
        {
            double wr = Math.Cos(-2 * Math.PI / length);
            double wi = Math.Sin(-2 * Math.PI / length);
            for (int i = 0; i < n; i += length)
            {
                double ur = 1, ui = 0;
                for (int j = 0; j < length / 2; j++)
                {
                    int a = i + j, b = a + length / 2;
                    double vr = _real[b] * ur - _imaginary[b] * ui;
                    double vi = _real[b] * ui + _imaginary[b] * ur;
                    _real[b] = _real[a] - vr;
                    _imaginary[b] = _imaginary[a] - vi;
                    _real[a] += vr;
                    _imaginary[a] += vi;
                    (ur, ui) = (ur * wr - ui * wi, ur * wi + ui * wr);
                }
            }
        }

        var result = new float[_profile.LastBin - _profile.FirstBin];
        double mean = 0;
        for (int i = 0; i < result.Length; i++)
        {
            int b = i + _profile.FirstBin;
            result[i] = (float)Math.Log(1 + _profile.MagnitudeScale *
                Math.Sqrt(_real[b] * _real[b] + _imaginary[b] * _imaginary[b]));
            mean += result[i];
        }

        mean /= result.Length;
        for (int i = 0; i < result.Length; i++) result[i] -= (float)mean;
        return result;
    }
}

internal sealed class RhythmMatchState(RhythmCueTemplate template, List<float[]> features)
{
    public RhythmCueTemplate Template { get; } = template;
    public List<float[]> Features { get; } = features;
    public double Energy { get; } = features.Sum(f => f.Sum(v => (double)v * v));
    private double _bestScore;
    private double _bestOnset;
    private int _sinceBest;
    private double _lastEmitted = double.NegativeInfinity;

    public double Score(List<float[]> history)
    {
        double dot = 0, energy = 0;
        int start = history.Count - Features.Count;
        for (int i = 0; i < Features.Count; i++)
        {
            var live = history[start + i];
            var known = Features[i];
            for (int j = 0; j < live.Length; j++)
            {
                dot += live[j] * known[j];
                energy += live[j] * live[j];
            }
        }

        return energy < 1e-8 ? 0 : Math.Clamp(dot / Math.Sqrt(energy * Energy), -1, 1);
    }

    public void Observe(double score, double onset, RhythmAudioProfile profile, List<RhythmAudioCue> result)
    {
        if (onset - _lastEmitted < profile.RefractorySeconds) return;
        if (score >= Template.Threshold && score > _bestScore)
        {
            _bestScore = score;
            _bestOnset = onset;
            _sinceBest = 0;
        }
        else if (_bestScore > 0 && ++_sinceBest >= profile.PeakLookaheadFrames)
        {
            result.Add(new RhythmAudioCue(Template.Kind, _bestOnset, _bestScore));
            _lastEmitted = _bestOnset;
            _bestScore = 0;
            _sinceBest = 0;
        }
    }

    public void Reset()
    {
        _bestScore = 0;
        _sinceBest = 0;
        _lastEmitted = double.NegativeInfinity;
    }
}

public sealed class RhythmTemplateDetector : IRhythmCueDetector
{
    private readonly RhythmAudioProfile _profile;
    private readonly RhythmSpectrum _spectrum;
    private readonly float[] _buffer;
    private readonly List<RhythmMatchState> _templates = [];
    private readonly List<float[]> _history = [];
    private readonly List<RhythmAudioCue> _pending = [];
    private readonly double _maximumLatency;
    private int _bufferCount;
    private long _sampleCount;

    public int SampleRate => _profile.SampleRate;
    public double AudioTimeSeconds => (double)_sampleCount / SampleRate;

    public static async Task<RhythmTemplateDetector> LoadAsync(string profilePath, CancellationToken ct = default)
    {
        var json = await File.ReadAllTextAsync(profilePath, ct).ConfigureAwait(false);
        var profile = JsonSerializer.Deserialize<RhythmAudioProfile>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("音频配置为空。");

        profile.Validate();
        string directory = Path.GetDirectoryName(Path.GetFullPath(profilePath))!;
        var templates = new Dictionary<RhythmCueKind, float[]>();
        foreach (var template in profile.Templates)
        {
            string file = Path.GetFullPath(Path.Combine(directory, template.File));
            if (!file.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("音频模板必须位于 profile 目录内。");
            var wave = await RhythmWaveFile.ReadAsync(file, ct).ConfigureAwait(false);
            if (wave.SampleRate != profile.SampleRate)
                throw new InvalidDataException("模板采样率与 profile 不一致。");
            templates.Add(template.Kind, wave.Samples);
        }

        return new RhythmTemplateDetector(profile, templates);
    }

    public RhythmTemplateDetector(RhythmAudioProfile profile, IReadOnlyDictionary<RhythmCueKind, float[]> templates)
    {
        profile.Validate();
        _profile = profile;
        _spectrum = new RhythmSpectrum(profile);
        _buffer = new float[profile.FftSize];

        foreach (var item in profile.Templates)
        {
            if (!templates.TryGetValue(item.Kind, out var audio) ||
                audio.Length < profile.FftSize + 2 * profile.HopSize || audio.Length > profile.SampleRate / 2 ||
                audio.Any(s => !float.IsFinite(s)))
            {
                throw new InvalidDataException($"{item.Kind} 模板必须包含 3 帧以上且不超过 0.5 秒的有效声音。");
            }

            var features = new List<float[]>();
            for (int i = 0; i <= audio.Length - profile.FftSize; i += profile.HopSize)
                features.Add(_spectrum.Transform(audio.AsSpan(i, profile.FftSize)));

            var state = new RhythmMatchState(item, features);
            if (state.Energy < 1e-8) throw new InvalidDataException($"{item.Kind} 模板为空白声音。");
            _templates.Add(state);
        }

        _maximumLatency = _templates.Max(t => (double)(profile.FftSize +
            (t.Features.Count - 1 + profile.PeakLookaheadFrames) * profile.HopSize) / SampleRate
            - t.Template.OnsetOffsetSeconds);
    }

    public IReadOnlyList<RhythmAudioCue> Push(ReadOnlySpan<float> samples)
    {
        foreach (float sample in samples)
            if (!float.IsFinite(sample)) throw new InvalidDataException("音频包含非有限数值。");

        var result = new List<RhythmAudioCue>();
        foreach (float sample in samples)
        {
            _buffer[_bufferCount++] = sample;
            _sampleCount++;
            if (_bufferCount < _buffer.Length) continue;
            ProcessFrame(result);
            Array.Copy(_buffer, _profile.HopSize, _buffer, 0, _buffer.Length - _profile.HopSize);
            _bufferCount -= _profile.HopSize;
        }

        result.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        return result;
    }

    private void ProcessFrame(List<RhythmAudioCue> result)
    {
        _history.Add(_spectrum.Transform(_buffer));
        int max = _templates.Max(t => t.Features.Count);
        if (_history.Count > max) _history.RemoveAt(0);

        foreach (var state in _templates)
        {
            int count = state.Features.Count;
            if (_history.Count < count) continue;
            double score = state.Score(_history);
            double onset = (double)(_sampleCount - _profile.FftSize - (count - 1) * _profile.HopSize) / SampleRate
                + state.Template.OnsetOffsetSeconds;
            state.Observe(score, onset, _profile, _pending);
        }

        double watermark = AudioTimeSeconds - _maximumLatency;
        var ready = _pending.Where(c => c.TimeSeconds <= watermark + 1e-9).OrderBy(c => c.TimeSeconds).ToArray();
        result.AddRange(ready);
        _pending.RemoveAll(c => c.TimeSeconds <= watermark + 1e-9);
    }

    public void Reset()
    {
        _history.Clear();
        _pending.Clear();
        _bufferCount = 0;
        _sampleCount = 0;
        Array.Clear(_buffer);
        foreach (var state in _templates) state.Reset();
    }
}

public sealed class RhythmMonoResampler(int inputRate, int outputRate)
{
    private readonly double _step = (double)inputRate / outputRate;
    private double _next;
    private long _index;
    private float _previous;

    public float[] Push(ReadOnlySpan<float> mono)
    {
        if (inputRate == outputRate) return mono.ToArray();

        var result = new List<float>((int)(mono.Length / _step) + 2);
        foreach (var current in mono)
        {
            while (_next <= _index)
            {
                result.Add(_index == 0 ? current : _previous + (current - _previous) * (float)(_next - (_index - 1)));
                _next += _step;
            }

            _previous = current;
            _index++;
        }

        return result.ToArray();
    }
}

public sealed class RhythmCaptureClock
{
    private readonly object _sync = new();
    private double _endSeconds;
    private double _lastReturned;
    private long _timestamp;

    public bool IsFresh(int maximumAgeMilliseconds)
    {
        lock (_sync)
            return _timestamp != 0 && Stopwatch.GetElapsedTime(_timestamp).TotalMilliseconds <= maximumAgeMilliseconds;
    }

    public bool Update(double seconds, long callbackTimestamp, int maximumGapMilliseconds = int.MaxValue)
    {
        lock (_sync)
        {
            var wallDelta = (double)(callbackTimestamp - _timestamp) / Stopwatch.Frequency;
            var sampleDelta = seconds - _endSeconds;
            if (_timestamp != 0 && wallDelta - sampleDelta > maximumGapMilliseconds / 1000d)
                return false;
            _endSeconds = seconds;
            _timestamp = callbackTimestamp;
            return true;
        }
    }

    public double Seconds
    {
        get
        {
            lock (_sync)
            {
                if (_timestamp == 0) return 0;
                var elapsed = Stopwatch.GetElapsedTime(_timestamp).TotalSeconds;
                _lastReturned = Math.Max(_lastReturned, _endSeconds + Math.Min(elapsed, 0.05));
                return _lastReturned;
            }
        }
    }
}
