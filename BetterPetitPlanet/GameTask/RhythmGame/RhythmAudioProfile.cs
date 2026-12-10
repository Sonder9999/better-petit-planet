using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace BetterPetitPlanet.GameTask.RhythmGame;

public sealed record RhythmCueTemplate
{
    [JsonConverter(typeof(JsonStringEnumConverter<RhythmCueKind>))]
    public RhythmCueKind Kind { get; init; }
    public string File { get; init; } = string.Empty;
    public double Threshold { get; init; } = 0.7;
    public double OnsetOffsetSeconds { get; init; }
}

public sealed record RhythmAudioProfile
{
    public int SampleRate { get; init; } = 22050;
    public int FftSize { get; init; } = 1024;
    public int HopSize { get; init; } = 220;
    public int FirstBin { get; init; } = 20;
    public int LastBin { get; init; } = 350;
    public double MagnitudeScale { get; init; } = 8;
    public int PeakLookaheadFrames { get; init; } = 3;
    public double RefractorySeconds { get; init; } = 0.22;
    public bool HpssReviewEnabled { get; init; } = true;
    public double HpssFloorDelta { get; init; } = 0.14;
    public double HpssThresholdOffset { get; init; } = 0.0;
    public int HpssTimeMedianFrames { get; init; } = 17;
    public int HpssFreqMedianBins { get; init; } = 17;
    public int HpssContextFrames { get; init; } = 12;
    public List<RhythmCueTemplate> Templates { get; init; } = [];

    public void Validate()
    {
        if (SampleRate is < 8000 or > 96000 || FftSize is < 256 or > 4096 ||
            (FftSize & (FftSize - 1)) != 0 || HopSize < 1 || HopSize > FftSize ||
            FirstBin < 1 || LastBin > FftSize / 2 + 1 || LastBin <= FirstBin ||
            !double.IsFinite(MagnitudeScale) || MagnitudeScale <= 0 || MagnitudeScale > 1000 ||
            PeakLookaheadFrames is < 1 or > 20 || !double.IsFinite(RefractorySeconds) ||
            RefractorySeconds is < 0.03 or > 2 ||
            !double.IsFinite(HpssFloorDelta) || HpssFloorDelta is < 0 or > 0.5 ||
            !double.IsFinite(HpssThresholdOffset) || HpssThresholdOffset is < -0.3 or > 0.3 ||
            HpssTimeMedianFrames is < 3 or > 61 || HpssFreqMedianBins is < 3 or > 61 ||
            HpssContextFrames is < 2 or > 100)
        {
            throw new InvalidDataException("音频特征参数无效。");
        }

        if (Templates is null || Templates.Count != 5 || Templates.Any(t => t is null) ||
            Templates.Select(t => t.Kind).Distinct().Count() != 5)
        {
            throw new InvalidDataException("音频配置必须包含 T/L/W/A/D 各一个模板。");
        }

        foreach (var t in Templates)
        {
            if (!Enum.IsDefined(t.Kind) || string.IsNullOrWhiteSpace(t.File) ||
                Path.IsPathRooted(t.File) || !double.IsFinite(t.Threshold) ||
                t.Threshold is < 0.1 or > 1 || !double.IsFinite(t.OnsetOffsetSeconds) ||
                Math.Abs(t.OnsetOffsetSeconds) > 0.5)
            {
                throw new InvalidDataException("音频模板路径、阈值或起点补偿无效。");
            }
        }
    }
}

public sealed record RhythmWaveData(int SampleRate, float[] Samples);

public static class RhythmWaveFile
{
    public static async Task<RhythmWaveData> ReadAsync(string path, CancellationToken ct = default)
        => Decode(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));

    public static RhythmWaveData Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 44 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException("需要 PCM16 单声道 WAV 文件。");

        int rate = 0;
        int offset = 12;
        ReadOnlySpan<byte> pcm = default;
        bool validFormat = false;

        while (offset <= bytes.Length - 8)
        {
            var id = bytes.Slice(offset, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            offset += 8;
            if (size > bytes.Length - offset) throw new InvalidDataException("WAV 数据被截断。");
            var chunk = bytes.Slice(offset, (int)size);
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16) throw new InvalidDataException("WAV 格式块不完整。");
                rate = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
                validFormat = BinaryPrimitives.ReadUInt16LittleEndian(chunk) == 1 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]) == 1 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]) == 16;
            }
            else if (id.SequenceEqual("data"u8))
            {
                pcm = chunk;
            }

            offset += checked((int)size + ((int)size & 1));
        }

        if (!validFormat || rate is < 8000 or > 96000 || pcm.Length == 0 || pcm.Length % 2 != 0)
            throw new InvalidDataException("仅支持非空 PCM16 单声道 WAV。");

        var samples = new float[pcm.Length / 2];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]) / 32768f;
        return new RhythmWaveData(rate, samples);
    }
}
