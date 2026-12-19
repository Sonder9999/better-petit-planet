using System.Buffers.Binary;
using System.Text.Json.Serialization;

namespace BetterPetitPlanet.Automation.Modules.RhythmGame;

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
    public bool HPSSReviewEnabled { get; init; } = true;
    public double HPSSFloorDelta { get; init; } = 0.14;
    public double HPSSThresholdOffset { get; init; } = 0.0;
    public int HPSSTimeMedianFrames { get; init; } = 17;
    public int HPSSFreqMedianBins { get; init; } = 17;
    public int HPSSContextFrames { get; init; } = 12;
    public List<RhythmCueTemplate> Templates { get; init; } = [];

    public void Validate()
    {
        if (SampleRate is < 8000 or > 96000 || FftSize is < 256 or > 4096 ||
            (FftSize & (FftSize - 1)) != 0 || HopSize < 1 || HopSize > FftSize ||
            FirstBin < 1 || LastBin > FftSize / 2 + 1 || LastBin <= FirstBin ||
            !double.IsFinite(MagnitudeScale) || MagnitudeScale <= 0 || MagnitudeScale > 1000 ||
            PeakLookaheadFrames is < 1 or > 20 || !double.IsFinite(RefractorySeconds) ||
            RefractorySeconds is < 0.03 or > 2 ||
            !double.IsFinite(HPSSFloorDelta) || HPSSFloorDelta is < 0 or > 0.5 ||
            !double.IsFinite(HPSSThresholdOffset) || HPSSThresholdOffset is < -0.3 or > 0.3 ||
            HPSSTimeMedianFrames is < 3 or > 61 || HPSSFreqMedianBins is < 3 or > 61 ||
            HPSSContextFrames is < 2 or > 100)
        {
            throw new InvalidDataException("RhythmAudioDataInvalid");
        }

        if (Templates is null || Templates.Count != 5 || Templates.Any(t => t is null) ||
            Templates.Select(t => t.Kind).Distinct().Count() != 5)
        {
            throw new InvalidDataException("RhythmAudioDataInvalid");
        }

        foreach (var t in Templates)
        {
            if (!Enum.IsDefined(t.Kind) || string.IsNullOrWhiteSpace(t.File) ||
                Path.IsPathRooted(t.File) || !double.IsFinite(t.Threshold) ||
                t.Threshold is < 0.1 or > 1 || !double.IsFinite(t.OnsetOffsetSeconds) ||
                Math.Abs(t.OnsetOffsetSeconds) > 0.5)
            {
                throw new InvalidDataException("RhythmAudioDataInvalid");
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
            throw new InvalidDataException("RhythmAudioDataInvalid");

        int rate = 0;
        int offset = 12;
        ReadOnlySpan<byte> pcm = default;
        bool validFormat = false;

        while (offset <= bytes.Length - 8)
        {
            var id = bytes.Slice(offset, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            offset += 8;
            if (size > bytes.Length - offset) throw new InvalidDataException("RhythmAudioDataInvalid");
            var chunk = bytes.Slice(offset, (int)size);
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16) throw new InvalidDataException("RhythmAudioDataInvalid");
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
            throw new InvalidDataException("RhythmAudioDataInvalid");

        var samples = new float[pcm.Length / 2];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]) / 32768f;
        return new RhythmWaveData(rate, samples);
    }
}
