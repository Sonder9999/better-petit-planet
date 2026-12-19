using System.Text.Json.Serialization;

namespace BetterPetitPlanet.AutoInstrument.Scores;

public sealed record PetitSongMetadata
{
    [JsonPropertyName("title")]
    public string Title { get; init; } = "";

    [JsonPropertyName("artist")]
    public string Artist { get; init; } = "";

    [JsonPropertyName("bpm")]
    public double BPM { get; init; } = 120;

    [JsonPropertyName("time_signature")]
    public string TimeSignature { get; init; } = "4/4";

    [JsonPropertyName("instrument")]
    public string Instrument { get; init; } = "guitar";

    [JsonPropertyName("key")]
    public string Key { get; init; } = "C";

    [JsonPropertyName("version")]
    public string Version { get; init; } = "1.0.0";
}

public sealed record PetitChordEvent
{
    [JsonRequired, JsonPropertyName("time_ms")]
    public int TimeMs { get; init; }

    [JsonPropertyName("chord")]
    public string? Chord { get; init; }

    [JsonPropertyName("key")]
    public string? Key { get; init; }

    [JsonPropertyName("action")]
    public string Action { get; init; } = "press";

    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("duration_ms")]
    public int DurationMs { get; init; } = 45;

    [JsonPropertyName("bar")]
    public int? Bar { get; init; }

    [JsonPropertyName("beat")]
    public double? Beat { get; init; }

    [JsonPropertyName("lyric")]
    public string? Lyric { get; init; }
}

public sealed record PetitSongScore
{
    [JsonPropertyName("metadata")]
    public PetitSongMetadata? Metadata { get; init; }

    [JsonPropertyName("key_mapping")]
    public Dictionary<string, string>? KeyMapping { get; init; }

    [JsonRequired, JsonPropertyName("sequence")]
    public List<PetitChordEvent> Sequence { get; init; } = [];
}
