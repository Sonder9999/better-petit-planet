using BetterPetitPlanet.Core.Config;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using MIDIFile = Melanchall.DryWetMidi.Core.MidiFile;
using MIDITimeSpan = Melanchall.DryWetMidi.Interaction.MidiTimeSpan;

namespace BetterPetitPlanet.AutoInstrument.Scores;

public sealed class MIDIScoreParser
{
    private const int PercussionChannelIndex = 9;
    private const int MaxFileBytes = 32 * 1024 * 1024;
    private static readonly int[] MajorScale = [0, 2, 4, 5, 7, 9, 11];
    private static readonly string[] KeyNames = ["C", "B", "Bb", "A", "Ab", "G", "Gb", "F", "E", "Eb", "D", "Db"];

    public static bool IsMIDIFile(string? path) => Path.GetExtension(path)?.ToLowerInvariant() is ".mid" or ".midi";

    public async Task<PerformanceTimeline> ParseFileAsync(string path, MIDIImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        if (file.Length > MaxFileBytes)
            throw new InvalidDataException("AutoInstrument.Score.FileTooLarge");

        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return ParseBytes(bytes, path, options, cancellationToken);
    }

    public PerformanceTimeline ParseBytes(byte[] data, string? path = null, MIDIImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length > MaxFileBytes)
            throw new InvalidDataException("AutoInstrument.Score.FileTooLarge");
        options ??= new();
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(data, writable: false);
        try
        {
            var file = MIDIFile.Read(stream, new ReadingSettings
            {
                NoHeaderChunkPolicy = NoHeaderChunkPolicy.Abort,
                NotEnoughBytesPolicy = NotEnoughBytesPolicy.Ignore,
                InvalidChunkSizePolicy = InvalidChunkSizePolicy.Ignore,
                InvalidMetaEventParameterValuePolicy = InvalidMetaEventParameterValuePolicy.SnapToLimits,
                InvalidChannelEventParameterValuePolicy = InvalidChannelEventParameterValuePolicy.SnapToLimits,
                MissedEndOfTrackPolicy = MissedEndOfTrackPolicy.Ignore,
                UnexpectedTrackChunksCountPolicy = UnexpectedTrackChunksCountPolicy.Ignore
            });
            return ConvertScore(file, path, options, cancellationToken);
        }
        catch (Exception error) when (error is ArgumentException or EndOfStreamException or FormatException or
            OverflowException || error.GetType().Assembly == typeof(MIDIFile).Assembly)
        {
            throw new InvalidDataException("AutoInstrument.Score.InvalidMIDI", error);
        }
    }

    private static PerformanceTimeline ConvertScore(MIDIFile file, string? path, MIDIImportOptions options,
        CancellationToken cancellationToken)
    {
        var tempoMap = file.GetTempoMap();
        var notes = file.GetNotes().Where(note => !options.IgnorePercussionChannel || note.Channel != PercussionChannelIndex)
            .ToArray();
        int shift = options.AutoTransposeToC ? FindTranspose(notes) : 0;
        var timedNotes = new List<TimedMIDINote>(notes.Length);
        foreach (var note in notes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double time = TimeConverter.ConvertTo<MetricTimeSpan>(note.Time, tempoMap).TotalMilliseconds;
            double length = LengthConverter.ConvertTo<MetricTimeSpan>(note.Length, note.Time, tempoMap).TotalMilliseconds;
            if (time < 0 || time >= int.MaxValue - ScoreNormalizer.MaximumTapMs)
                continue;
            int start = (int)Math.Round(time);
            timedNotes.Add(new((int)note.NoteNumber, start, (int)Math.Clamp(Math.Round(length), 1, int.MaxValue - start)));
        }

        if (options.MelodyOnlyMode)
            timedNotes = ExtractSkyline(timedNotes, options.MelodyChordWindowMs, options.MinNoteIntervalMs);

        int tap = Math.Clamp(options.DefaultTapDurationMs, ScoreNormalizer.MinimumTapMs, ScoreNormalizer.MaximumTapMs);
        int minimumHold = Math.Max(ScoreNormalizer.MinimumTapMs, options.MinHoldDurationMs);
        var events = new List<PerformanceEvent>(timedNotes.Count);
        foreach (var note in timedNotes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pitchClass = Mod12(note.Pitch + shift);
            int lane = Array.IndexOf(MajorScale, pitchClass);
            if (lane < 0 && options.SnapBlackKeysToWhite)
                lane = Array.IndexOf(MajorScale, pitchClass - 1);
            if (lane < 0)
                continue;

            bool hold = options.EnableHoldNotes && note.LengthMs >= minimumHold;
            events.Add(new((InstrumentLane)lane, note.StartMs, hold ? note.LengthMs : tap,
                hold ? PerformanceNoteKind.Hold : PerformanceNoteKind.Tap, Chord: (lane + 1).ToString()));
        }

        var signature = tempoMap.GetTimeSignatureAtTime(new MIDITimeSpan(0));
        var metadata = new PetitSongMetadata
        {
            Title = Path.GetFileNameWithoutExtension(path) ?? file.GetTrackChunks()
                .SelectMany(track => track.Events.OfType<SequenceTrackNameEvent>())
                .Select(track => track.Text.Trim()).FirstOrDefault(title => title.Length > 0) ?? "",
            BPM = Math.Round(tempoMap.GetTempoAtTime(new MIDITimeSpan(0)).BeatsPerMinute, 1),
            TimeSignature = $"{signature.Numerator}/{signature.Denominator}",
            Instrument = AutoInstrumentLibraryService.UniversalInstrument,
            Key = KeyNames[Mod12(shift)]
        };
        return ScoreNormalizer.Create(metadata, ResolveLaneOverlaps(events, tap, minimumHold), ScoreSourceFormat.MIDI, path);
    }

    private static List<TimedMIDINote> ExtractSkyline(List<TimedMIDINote> notes, int chordWindowMs, int minNoteIntervalMs)
    {
        if (notes.Count <= 1)
            return notes;

        int window = Math.Clamp(chordWindowMs, 0, 300);
        int minInterval = Math.Clamp(minNoteIntervalMs, 0, 500);
        var ordered = notes.OrderBy(note => note.StartMs).ThenByDescending(note => note.Pitch)
            .ThenByDescending(note => note.LengthMs).ToArray();

        var skyline = new List<TimedMIDINote>();
        for (int i = 0; i < ordered.Length;)
        {
            var best = ordered[i];
            int start = best.StartMs;
            i++;
            while (i < ordered.Length && ordered[i].StartMs - start <= window)
            {
                var candidate = ordered[i++];
                if (candidate.Pitch > best.Pitch || (candidate.Pitch == best.Pitch && candidate.LengthMs > best.LengthMs))
                    best = candidate;
            }
            skyline.Add(best with { StartMs = start });
        }

        // A sustained melody note masks lower accompaniment onsets for up to 600 ms.
        var result = new List<TimedMIDINote> { skyline[0] };
        foreach (var note in skyline.Skip(1))
        {
            var previous = result[^1];
            int gap = note.StartMs - previous.StartMs;
            if (gap < minInterval)
            {
                if (note.Pitch > previous.Pitch && gap <= window)
                    result[^1] = note with { StartMs = previous.StartMs };
                continue;
            }
            if (gap >= Math.Min(previous.LengthMs - 20, 600) || note.Pitch >= previous.Pitch)
                result.Add(note);
        }
        return result;
    }

    private static int FindTranspose(IEnumerable<Note> notes)
    {
        var histogram = new int[12];
        foreach (var note in notes)
            histogram[(int)note.NoteNumber % 12]++;
        return Enumerable.Range(0, 12).OrderByDescending(shift => MajorScale.Sum(pitch => histogram[Mod12(pitch - shift)]))
            .ThenBy(shift => Math.Min(shift, 12 - shift)).First();
    }

    private static IEnumerable<PerformanceEvent> ResolveLaneOverlaps(List<PerformanceEvent> events, int tap, int minimumHold)
    {
        foreach (var lane in events.GroupBy(note => note.Lane))
        {
            var ordered = lane.OrderBy(note => note.TimeMs).ThenByDescending(note => note.DurationMs).ToArray();
            var playable = new List<PerformanceEvent>();
            foreach (var source in ordered)
            {
                var note = source;
                if (playable.Count > 0)
                {
                    var previous = playable[^1];
                    int gap = note.TimeMs - previous.TimeMs;
                    if (gap == 0)
                        continue;
                    if (previous.Kind == PerformanceNoteKind.Hold && previous.EndMs > note.TimeMs)
                    {
                        playable[^1] = gap >= minimumHold ? previous with { DurationMs = gap } :
                            previous with { Kind = PerformanceNoteKind.Tap, DurationMs = Math.Clamp(gap, ScoreNormalizer.MinimumTapMs, tap) };
                    }
                }

                if (note.Kind == PerformanceNoteKind.Hold)
                {
                    for (int i = playable.Count - 1; i >= 0 && note.TimeMs - playable[i].TimeMs < ScoreNormalizer.MaximumTapMs; i--)
                    {
                        var previous = playable[i];
                        if (previous.EndMs <= note.TimeMs)
                            continue;
                        int gap = note.TimeMs - previous.TimeMs;
                        if (gap < ScoreNormalizer.MinimumTapMs)
                        {
                            note = note with { Kind = PerformanceNoteKind.Tap, DurationMs = tap };
                            break;
                        }
                        playable[i] = previous with { DurationMs = gap };
                    }
                }

                playable.Add(note);
            }
            foreach (var note in playable)
                yield return note;
        }
    }

    private static int Mod12(int pitch) => (pitch % 12 + 12) % 12;

    private readonly record struct TimedMIDINote(int Pitch, int StartMs, int LengthMs);
}
