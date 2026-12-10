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
        => TransformWithMagnitude(samples, out _);

    public float[] TransformWithMagnitude(ReadOnlySpan<float> samples, out float[] linearMagnitude)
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

        int binCount = _profile.LastBin - _profile.FirstBin;
        linearMagnitude = new float[binCount];
        var result = new float[binCount];
        double mean = 0;
        for (int i = 0; i < binCount; i++)
        {
            int b = i + _profile.FirstBin;
            float mag = (float)Math.Sqrt(_real[b] * _real[b] + _imaginary[b] * _imaginary[b]);
            linearMagnitude[i] = mag;
            result[i] = (float)Math.Log(1 + _profile.MagnitudeScale * mag);
            mean += result[i];
        }

        mean /= binCount;
        for (int i = 0; i < binCount; i++) result[i] -= (float)mean;
        return result;
    }
}

internal static class RhythmHpssFilter
{
    /// <summary>
    /// Extracts percussive-enhanced log-magnitude features for frames [targetStart .. targetStart + targetCount)
    /// using horizontal (time) and vertical (frequency) median filtering with a Wiener-style soft mask.
    /// </summary>
    public static List<float[]> ComputePercussiveFeatures(
        IReadOnlyList<float[]> magHistory,
        int targetStart,
        int targetCount,
        RhythmAudioProfile profile)
    {
        int totalFrames = magHistory.Count;
        int bins = magHistory[0].Length;
        int halfT = profile.HpssTimeMedianFrames / 2;
        int halfF = profile.HpssFreqMedianBins / 2;

        var timeBuf = new float[profile.HpssTimeMedianFrames + 2];
        var freqBuf = new float[profile.HpssFreqMedianBins + 2];
        var output = new List<float[]>(targetCount);

        for (int k = 0; k < targetCount; k++)
        {
            int t = targetStart + k;
            int t0 = Math.Max(0, t - halfT);
            int t1 = Math.Min(totalFrames - 1, t + halfT);
            int tLen = t1 - t0 + 1;
            var currentMag = magHistory[t];

            var feat = new float[bins];
            double mean = 0;

            for (int f = 0; f < bins; f++)
            {
                for (int ti = 0; ti < tLen; ti++)
                    timeBuf[ti] = magHistory[t0 + ti][f];
                float h = Median(timeBuf, tLen);

                int f0 = Math.Max(0, f - halfF);
                int f1 = Math.Min(bins - 1, f + halfF);
                int fLen = f1 - f0 + 1;
                for (int fi = 0; fi < fLen; fi++)
                    freqBuf[fi] = currentMag[f0 + fi];
                float p = Median(freqBuf, fLen);

                double h2 = (double)h * h;
                double p2 = (double)p * p;
                double mask = (h2 + p2) < 1e-18 ? 0.0 : p2 / (h2 + p2);
                double percMag = currentMag[f] * mask;
                float val = (float)Math.Log(1.0 + profile.MagnitudeScale * percMag);
                feat[f] = val;
                mean += val;
            }

            mean /= bins;
            for (int f = 0; f < bins; f++) feat[f] -= (float)mean;
            output.Add(feat);
        }

        return output;
    }

    public static double ScoreFeatures(IReadOnlyList<float[]> liveFeatures, IReadOnlyList<float[]> knownFeatures, double knownEnergy)
    {
        if (knownEnergy < 1e-8 || liveFeatures.Count != knownFeatures.Count) return 0;
        double dot = 0, energy = 0;
        for (int i = 0; i < knownFeatures.Count; i++)
        {
            var live = liveFeatures[i];
            var known = knownFeatures[i];
            for (int j = 0; j < live.Length; j++)
            {
                dot += live[j] * known[j];
                energy += live[j] * live[j];
            }
        }

        return energy < 1e-8 ? 0 : Math.Clamp(dot / Math.Sqrt(energy * knownEnergy), -1, 1);
    }

    private static float Median(float[] buf, int length)
    {
        Array.Sort(buf, 0, length);
        int mid = length >> 1;
        return (length & 1) == 1 ? buf[mid] : 0.5f * (buf[mid - 1] + buf[mid]);
    }
}

internal sealed record PendingHpssCandidate(
    RhythmMatchState State,
    long PeakFrameIndex,
    double OnsetSeconds,
    double RawScore);

internal sealed class RhythmMatchState(
    RhythmCueTemplate template,
    List<float[]> features,
    List<float[]>? percussiveFeatures = null)
{
    public RhythmCueTemplate Template { get; } = template;
    public List<float[]> Features { get; } = features;
    public double Energy { get; } = features.Sum(f => f.Sum(v => (double)v * v));
    public List<float[]>? PercussiveFeatures { get; } = percussiveFeatures;
    public double PercussiveEnergy { get; } = percussiveFeatures?.Sum(f => f.Sum(v => (double)v * v)) ?? 0;

    private double _bestScore;
    private double _bestOnset;
    private int _sinceBest;
    private double _weakBestScore;
    private double _weakBestOnset;
    private long _weakBestFrameIndex;
    private int _weakSinceBest;
    private double _lastEmitted = double.NegativeInfinity;

    public bool SupportsHpss => PercussiveFeatures is not null && PercussiveEnergy >= 1e-8 &&
                                Template.Kind is RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D;

    public bool CanEmit(double onset, RhythmAudioProfile profile)
        => onset - _lastEmitted >= profile.RefractorySeconds;

    public void MarkEmitted(double onset)
    {
        if (onset > _lastEmitted) _lastEmitted = onset;
    }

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

    public void Observe(
        double score,
        double onset,
        long frameIndex,
        RhythmAudioProfile profile,
        List<RhythmAudioCue> result,
        List<PendingHpssCandidate> hpssCandidates)
    {
        if (onset - _lastEmitted < profile.RefractorySeconds) return;

        if (score >= Template.Threshold && score > _bestScore)
        {
            _bestScore = score;
            _bestOnset = onset;
            _sinceBest = 0;
            // Clear any overlapping weak candidate since we have a strong hit.
            _weakBestScore = 0;
            _weakSinceBest = 0;
            return;
        }

        if (_bestScore > 0 && ++_sinceBest >= profile.PeakLookaheadFrames)
        {
            result.Add(new RhythmAudioCue(Template.Kind, _bestOnset, _bestScore));
            _lastEmitted = _bestOnset;
            _bestScore = 0;
            _sinceBest = 0;
            _weakBestScore = 0;
            _weakSinceBest = 0;
            return;
        }

        if (_bestScore > 0 || !profile.HpssReviewEnabled || !SupportsHpss || profile.HpssFloorDelta <= 0)
            return;

        double weakFloor = Math.Max(0.35, Template.Threshold - profile.HpssFloorDelta);
        if (score >= weakFloor && score < Template.Threshold && score > _weakBestScore)
        {
            _weakBestScore = score;
            _weakBestOnset = onset;
            _weakBestFrameIndex = frameIndex;
            _weakSinceBest = 0;
        }
        else if (_weakBestScore > 0 && ++_weakSinceBest >= profile.PeakLookaheadFrames)
        {
            hpssCandidates.Add(new PendingHpssCandidate(this, _weakBestFrameIndex, _weakBestOnset, _weakBestScore));
            _weakBestScore = 0;
            _weakSinceBest = 0;
        }
    }

    public void Reset()
    {
        _bestScore = 0;
        _sinceBest = 0;
        _weakBestScore = 0;
        _weakSinceBest = 0;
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
    private readonly List<float[]> _magHistory = [];
    private readonly List<RhythmAudioCue> _pending = [];
    private readonly List<PendingHpssCandidate> _hpssPending = [];
    private readonly double _maximumLatency;
    private readonly int _maxTemplateFrames;
    private readonly int _maxMagHistoryFrames;
    private int _bufferCount;
    private long _sampleCount;
    private long _frameIndex;
    private long _magHistoryStartFrame;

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
            var magnitudes = new List<float[]>();
            for (int i = 0; i <= audio.Length - profile.FftSize; i += profile.HopSize)
            {
                features.Add(_spectrum.TransformWithMagnitude(audio.AsSpan(i, profile.FftSize), out var mag));
                magnitudes.Add(mag);
            }

            List<float[]>? percussiveFeatures = null;
            if (profile.HpssReviewEnabled && item.Kind is RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D)
            {
                percussiveFeatures = RhythmHpssFilter.ComputePercussiveFeatures(
                    magnitudes, 0, magnitudes.Count, profile);
            }

            var state = new RhythmMatchState(item, features, percussiveFeatures);
            if (state.Energy < 1e-8) throw new InvalidDataException($"{item.Kind} 模板为空白声音。");
            _templates.Add(state);
        }

        _maxTemplateFrames = _templates.Max(t => t.Features.Count);
        _maxMagHistoryFrames = Math.Max(220, _maxTemplateFrames + 2 * profile.HpssContextFrames + profile.HpssTimeMedianFrames + 32);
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
        var feat = _spectrum.TransformWithMagnitude(_buffer, out var linearMag);
        _history.Add(feat);
        if (_history.Count > _maxTemplateFrames) _history.RemoveAt(0);

        if (_profile.HpssReviewEnabled)
        {
            _magHistory.Add(linearMag);
            if (_magHistory.Count > _maxMagHistoryFrames)
            {
                _magHistory.RemoveAt(0);
                _magHistoryStartFrame++;
            }
        }

        foreach (var state in _templates)
        {
            int count = state.Features.Count;
            if (_history.Count < count) continue;
            double score = state.Score(_history);
            double onset = (double)(_sampleCount - _profile.FftSize - (count - 1) * _profile.HopSize) / SampleRate
                + state.Template.OnsetOffsetSeconds;
            state.Observe(score, onset, _frameIndex, _profile, _pending, _hpssPending);
        }

        if (_profile.HpssReviewEnabled && _hpssPending.Count > 0)
        {
            EvaluatePendingHpss(result);
        }

        double watermark = AudioTimeSeconds - _maximumLatency;
        var ready = _pending.Where(c => c.TimeSeconds <= watermark + 1e-9).OrderBy(c => c.TimeSeconds).ToArray();
        result.AddRange(ready);
        _pending.RemoveAll(c => c.TimeSeconds <= watermark + 1e-9);

        _frameIndex++;
    }

    private void EvaluatePendingHpss(List<RhythmAudioCue> result)
    {
        for (int i = _hpssPending.Count - 1; i >= 0; i--)
        {
            var cand = _hpssPending[i];
            if (_frameIndex < cand.PeakFrameIndex + _profile.HpssContextFrames) continue;

            _hpssPending.RemoveAt(i);
            if (!cand.State.CanEmit(cand.OnsetSeconds, _profile)) continue;

            int endIdx = (int)(cand.PeakFrameIndex - _magHistoryStartFrame);
            int count = cand.State.Features.Count;
            int startIdx = endIdx - count + 1;
            if (startIdx < 0 || endIdx >= _magHistory.Count) continue;

            var percFeatures = RhythmHpssFilter.ComputePercussiveFeatures(_magHistory, startIdx, count, _profile);
            double hpssScore = RhythmHpssFilter.ScoreFeatures(
                percFeatures,
                cand.State.PercussiveFeatures!,
                cand.State.PercussiveEnergy);
            double hpssThreshold = Math.Clamp(cand.State.Template.Threshold + _profile.HpssThresholdOffset, 0.1, 1.0);
            if (hpssScore >= hpssThreshold)
            {
                cand.State.MarkEmitted(cand.OnsetSeconds);
                result.Add(new RhythmAudioCue(cand.State.Template.Kind, cand.OnsetSeconds, hpssScore));
            }
        }
    }

    public void Reset()
    {
        _history.Clear();
        _magHistory.Clear();
        _pending.Clear();
        _hpssPending.Clear();
        _bufferCount = 0;
        _sampleCount = 0;
        _frameIndex = 0;
        _magHistoryStartFrame = 0;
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
