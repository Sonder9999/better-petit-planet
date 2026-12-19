namespace BetterPetitPlanet.AutoInstrument.Scores;

// These lane names are identifiers in existing charts. GameKeyBindings resolves the controls.
public enum InstrumentLane { A, S, D, F, J, K, L }
public enum PerformanceNoteKind { Tap, Hold }
public enum ScoreSourceFormat { PetitJSON, MIDI, SourceChart }

public sealed record PerformanceEvent(InstrumentLane Lane, int TimeMs, int DurationMs,
    PerformanceNoteKind Kind = PerformanceNoteKind.Tap, string NoteId = "", string? SyncGroupId = null,
    string? Chord = null, string? Lyric = null)
{
    public int EndMs => checked(TimeMs + DurationMs);
}

public sealed class PerformanceTimeline
{
    internal PerformanceTimeline(PetitSongMetadata metadata, PerformanceEvent[] events, SongSectionMarker[] sections,
        int totalDurationMs, ScoreSourceFormat sourceFormat, string? filePath)
    {
        Metadata = metadata;
        Events = Array.AsReadOnly(events);
        Sections = Array.AsReadOnly(sections);
        TotalDurationMs = totalDurationMs;
        SourceFormat = sourceFormat;
        FilePath = filePath;
    }

    public PetitSongMetadata Metadata { get; }
    public IReadOnlyList<PerformanceEvent> Events { get; }
    public IReadOnlyList<SongSectionMarker> Sections { get; }
    public int TotalDurationMs { get; }
    public ScoreSourceFormat SourceFormat { get; }
    public string? FilePath { get; }

    internal PerformanceTimeline WithInstrument(string instrument) =>
        new(Metadata with { Instrument = instrument }, Events.ToArray(), Sections.ToArray(), TotalDurationMs,
            SourceFormat, FilePath);
}
