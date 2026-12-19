namespace BetterPetitPlanet.AutoInstrument.Scores;

public static class ScoreNormalizer
{
    internal const int MinimumTapMs = 20;
    internal const int MaximumTapMs = 500;

    public static PerformanceTimeline Normalize(PetitSongScore score, string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(score);
        if (score.Sequence is not { Count: > 0 })
            throw new InvalidDataException("AutoInstrument.Score.EmptySequence");

        var notes = score.Sequence.Select((note, index) =>
        {
            if (note is null)
                throw new InvalidDataException($"AutoInstrument.Score.InvalidNote {index}");

            string? key = note.Key;
            if (string.IsNullOrWhiteSpace(key) && note.Chord is { } chord && score.KeyMapping is { } mapping)
                mapping.TryGetValue(chord, out key);

            key = key?.Trim().ToUpperInvariant();
            string? action = note.Action?.Trim().ToLowerInvariant();
            string? type = note.Type?.Trim().ToLowerInvariant();
            if (action is not ("press" or "tap" or "hold") || type is not (null or "tap" or "hold") ||
                !Enum.TryParse<InstrumentLane>(key, out var lane) || key != lane.ToString())
            {
                throw new InvalidDataException($"AutoInstrument.Score.InvalidNote {index}");
            }

            bool hold = type == "hold" || (type is null && action == "hold");
            return new PerformanceEvent(lane, note.TimeMs, note.DurationMs,
                hold ? PerformanceNoteKind.Hold : PerformanceNoteKind.Tap, $"note-{index}",
                Chord: note.Chord, Lyric: note.Lyric);
        });
        return Create(score.Metadata ?? new(), notes, ScoreSourceFormat.PetitJSON, filePath);
    }

    public static PerformanceTimeline Create(PetitSongMetadata metadata, IEnumerable<PerformanceEvent> events,
        ScoreSourceFormat format = ScoreSourceFormat.PetitJSON, string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(events);
        var notes = events.OrderBy(note => note.TimeMs).ToArray();
        if (notes.Length == 0)
            throw new InvalidDataException("AutoInstrument.Score.EmptySequence");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var note in notes)
        {
            if (!string.IsNullOrEmpty(note.NoteId) && !ids.Add(note.NoteId))
                throw new InvalidDataException("AutoInstrument.Score.DuplicateNoteId");
        }

        int origin = notes[0].TimeMs;
        int duration = 0, nextId = 0;
        var lanes = new Dictionary<InstrumentLane, (int Start, int End, int HoldEnd)>();
        for (int first = 0; first < notes.Length;)
        {
            int next = first + 1;
            int start = notes[first].TimeMs;
            while (next < notes.Length && notes[next].TimeMs == start)
                next++;
            string? group = next - first > 1 ? $"time-{start - (long)origin}" : null;
            for (int i = first; i < next; i++)
            {
                var note = notes[i];
                if (start < 0 || note.DurationMs <= 0 || !Enum.IsDefined(note.Kind) ||
                    !Enum.IsDefined(note.Lane) || (long)start + note.DurationMs > int.MaxValue)
                {
                    throw new InvalidDataException($"AutoInstrument.Score.InvalidNote {i}");
                }

                bool hold = note.Kind == PerformanceNoteKind.Hold;
                int length = hold ? note.DurationMs : Math.Clamp(note.DurationMs, MinimumTapMs, MaximumTapMs);
                if ((long)start + length > int.MaxValue)
                    throw new InvalidDataException($"AutoInstrument.Score.InvalidNote {i}");
                if (lanes.TryGetValue(note.Lane, out var previous) &&
                    (start == previous.Start || start < (hold ? previous.End : previous.HoldEnd)))
                {
                    throw new InvalidDataException($"AutoInstrument.Score.OverlappingNote {i}");
                }

                int end = start + length;
                lanes[note.Lane] = (start, Math.Max(previous.End, end), hold ? end : previous.HoldEnd);
                duration = Math.Max(duration, end - origin);

                string id = note.NoteId;
                if (string.IsNullOrEmpty(id))
                {
                    do { id = $"note-{nextId++}"; } while (!ids.Add(id));
                }
                notes[i] = note with { TimeMs = start - origin, DurationMs = length, NoteId = id, SyncGroupId = group };
            }
            first = next;
        }

        return new(metadata, notes, PetitScoreParser.ExtractSections(notes), duration, format, filePath);
    }
}
