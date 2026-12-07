using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Instrument;
using BetterPetitPlanet.GameTask.Music.Model;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using Microsoft.Extensions.Logging;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed class MidiScoreParser
{
    private const int PercussionChannelIndex = 9; // GM Channel 10 (0-based)
    private const int MinTapDurationMs = 20;
    private const int MaxTapDurationMs = 500;

    private static readonly int[] MajorScalePitchClasses = [0, 2, 4, 5, 7, 9, 11];

    private static readonly Dictionary<int, (MusicLane Lane, string Degree)> WhiteKeyMap = new()
    {
        [0] = (MusicLane.A, "1"),
        [2] = (MusicLane.S, "2"),
        [4] = (MusicLane.D, "3"),
        [5] = (MusicLane.F, "4"),
        [7] = (MusicLane.J, "5"),
        [9] = (MusicLane.K, "6"),
        [11] = (MusicLane.L, "7")
    };

    private static readonly Dictionary<int, int> BlackKeySnapMap = new()
    {
        [1] = 0,   // C# -> C
        [3] = 2,   // D# -> D
        [6] = 5,   // F# -> F
        [8] = 7,   // G# -> G
        [10] = 9   // A# -> A
    };

    private static readonly string[] KeyNamesBySemitoneShift =
    [
        "C", "B", "Bb", "A", "Ab", "G", "Gb", "F", "E", "Eb", "D", "Db"
    ];

    private readonly ILogger<MidiScoreParser>? _logger;

    public MidiScoreParser(ILogger<MidiScoreParser>? logger = null)
    {
        _logger = logger;
    }

    public static bool IsMidiFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        var ext = Path.GetExtension(filePath);
        return string.Equals(ext, ".mid", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".midi", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<PerformanceTimeline?> ParseFileAsync(string filePath, MidiImportConfig? options = null)
    {
        if (!File.Exists(filePath))
        {
            _logger?.LogWarning("MIDI score file does not exist: {Path}", filePath);
            return null;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(filePath).ConfigureAwait(false);
            return ParseBytes(bytes, filePath, options);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to parse MIDI score file: {Path}", filePath);
            return null;
        }
    }

    public PerformanceTimeline? ParseBytes(byte[] data, string filePath = "", MidiImportConfig? options = null)
    {
        if (data == null || data.Length == 0)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var midiFile = MidiFile.Read(stream, new ReadingSettings
            {
                NoHeaderChunkPolicy = NoHeaderChunkPolicy.Abort,
                NotEnoughBytesPolicy = NotEnoughBytesPolicy.Ignore,
                InvalidChunkSizePolicy = InvalidChunkSizePolicy.Ignore,
                InvalidMetaEventParameterValuePolicy = InvalidMetaEventParameterValuePolicy.SnapToLimits,
                InvalidChannelEventParameterValuePolicy = InvalidChannelEventParameterValuePolicy.SnapToLimits,
                MissedEndOfTrackPolicy = MissedEndOfTrackPolicy.Ignore,
                UnexpectedTrackChunksCountPolicy = UnexpectedTrackChunksCountPolicy.Ignore
            });

            return ConvertMidiFile(midiFile, filePath, options ?? new MidiImportConfig());
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to read MIDI data: {Path}", filePath);
            return null;
        }
    }

    private PerformanceTimeline? ConvertMidiFile(MidiFile midiFile, string filePath, MidiImportConfig options)
    {
        var tempoMap = midiFile.GetTempoMap();
        var rawNotes = midiFile.GetNotes()
            .Where(n => !options.IgnorePercussionChannel || n.Channel != PercussionChannelIndex)
            .ToList();

        if (rawNotes.Count == 0)
        {
            _logger?.LogWarning("MIDI file contains no playable notes: {Path}", filePath);
            return null;
        }

        int transposeShift = options.AutoTransposeToC ? FindBestTransposeShiftToC(rawNotes) : 0;
        int defaultTapMs = Math.Clamp(options.DefaultTapDurationMs, MinTapDurationMs, MaxTapDurationMs);
        int minHoldMs = Math.Max(MinTapDurationMs, options.MinHoldDurationMs);

        var timedNotes = new List<TimedMidiNote>(rawNotes.Count);
        foreach (var note in rawNotes)
        {
            var metricStart = TimeConverter.ConvertTo<MetricTimeSpan>(note.Time, tempoMap);
            var metricLength = LengthConverter.ConvertTo<MetricTimeSpan>(note.Length, note.Time, tempoMap);

            long startMsLong = (long)Math.Round(metricStart.TotalMilliseconds);
            long lengthMsLong = (long)Math.Round(metricLength.TotalMilliseconds);
            if (startMsLong < 0 || startMsLong >= int.MaxValue - MaxTapDurationMs)
            {
                continue;
            }

            int startMs = (int)startMsLong;
            int rawDurationMs = (int)Math.Clamp(lengthMsLong, 1, int.MaxValue - startMs);
            timedNotes.Add(new TimedMidiNote((int)note.NoteNumber, startMs, rawDurationMs));
        }

        if (timedNotes.Count == 0)
        {
            return null;
        }

        var selectedNotes = options.MelodyOnlyMode
            ? ExtractSkylineMelody(timedNotes, options.MelodyChordWindowMs, options.MinNoteIntervalMs)
            : timedNotes;

        var mapped = new List<PerformanceEvent>(selectedNotes.Count);
        foreach (var note in selectedNotes)
        {
            int pitchClass = Mod12(note.NoteNumber + transposeShift);
            if (!WhiteKeyMap.TryGetValue(pitchClass, out var target))
            {
                if (!options.SnapBlackKeysToWhite || !BlackKeySnapMap.TryGetValue(pitchClass, out var snapped))
                {
                    continue;
                }
                target = WhiteKeyMap[snapped];
            }

            bool isHold = options.EnableHoldNotes && note.DurationMs >= minHoldMs;

            mapped.Add(new PerformanceEvent
            {
                Key = target.Lane.ToString(),
                Chord = target.Degree,
                TimeMs = note.StartMs,
                DurationMs = isHold ? note.DurationMs : defaultTapMs,
                Kind = isHold ? MusicNoteKind.Hold : MusicNoteKind.Tap
            });
        }

        if (mapped.Count == 0)
        {
            _logger?.LogWarning("MIDI file produced no mapped notes after filtering: {Path}", filePath);
            return null;
        }

        var sanitized = SanitizeLaneOverlaps(mapped, defaultTapMs, minHoldMs);
        if (sanitized.Count == 0)
        {
            return null;
        }

        double bpm = 120.0;
        try
        {
            bpm = Math.Round(tempoMap.GetTempoAtTime(new MidiTimeSpan(0)).BeatsPerMinute, 1);
            if (!double.IsFinite(bpm) || bpm <= 0) bpm = 120.0;
        }
        catch
        {
            bpm = 120.0;
        }

        string timeSignature = "4/4";
        try
        {
            var ts = tempoMap.GetTimeSignatureAtTime(new MidiTimeSpan(0));
            timeSignature = $"{ts.Numerator}/{ts.Denominator}";
        }
        catch
        {
            timeSignature = "4/4";
        }

        string title = ResolveTitle(midiFile, filePath);
        string instrument = InferInstrumentFromPath(filePath);
        string detectedKey = KeyNamesBySemitoneShift[Mod12(transposeShift)];

        var rawTimeline = new PerformanceTimeline
        {
            Metadata = new PetitSongMetadata
            {
                Title = title,
                Artist = "MIDI",
                Bpm = bpm,
                TimeSignature = timeSignature,
                Instrument = instrument,
                Key = detectedKey,
                Version = "1.0.0"
            },
            Events = sanitized,
            FilePath = filePath,
            SourceFormat = ScoreSourceFormats.Midi
        };

        return ScoreNormalizer.CopyTimeline(rawTimeline);
    }

    internal readonly record struct TimedMidiNote(int NoteNumber, int StartMs, int DurationMs)
    {
        public int EndMs => StartMs + DurationMs;
    }

    internal static List<TimedMidiNote> ExtractSkylineMelody(
        List<TimedMidiNote> notes,
        int chordWindowMs,
        int minNoteIntervalMs)
    {
        if (notes.Count <= 1) return notes;

        int window = Math.Clamp(chordWindowMs, 0, 300);
        int minInterval = Math.Clamp(minNoteIntervalMs, 0, 500);
        const int maxMaskDurationMs = 600;

        // Sort by StartMs ascending, then highest pitch first, then longer duration first.
        notes.Sort((a, b) =>
        {
            int cmp = a.StartMs.CompareTo(b.StartMs);
            if (cmp != 0) return cmp;
            cmp = b.NoteNumber.CompareTo(a.NoteNumber);
            if (cmp != 0) return cmp;
            return b.DurationMs.CompareTo(a.DurationMs);
        });

        // Pass 1: Collapse simultaneous / arpeggiated chord clusters within chordWindowMs to highest pitch.
        var skyline = new List<TimedMidiNote>(notes.Count / 2 + 1);
        int i = 0;
        while (i < notes.Count)
        {
            int clusterStart = notes[i].StartMs;
            var best = notes[i];
            int j = i + 1;
            while (j < notes.Count && notes[j].StartMs - clusterStart <= window)
            {
                if (notes[j].NoteNumber > best.NoteNumber ||
                    (notes[j].NoteNumber == best.NoteNumber && notes[j].DurationMs > best.DurationMs))
                {
                    best = notes[j];
                }
                j++;
            }

            // Use the cluster onset timestamp so rhythm stays locked to the beat.
            skyline.Add(best with { StartMs = clusterStart });
            i = j;
        }

        // Pass 2: Filter lower accompaniment notes that trigger while a higher melody note is still sustaining,
        // and enforce minNoteIntervalMs so rapid ornamentation doesn't overwhelm 7-key playback.
        var result = new List<TimedMidiNote>(skyline.Count);
        foreach (var note in skyline)
        {
            if (result.Count == 0)
            {
                result.Add(note);
                continue;
            }

            var prev = result[^1];
            int gap = note.StartMs - prev.StartMs;

            if (gap < minInterval)
            {
                // If a strictly higher note arrives right after within the interval, prefer the higher melody note.
                if (note.NoteNumber > prev.NoteNumber && gap <= window)
                {
                    result[^1] = note with { StartMs = prev.StartMs };
                }
                continue;
            }

            // Mask lower accompaniment hits underneath a still-sustaining higher melody note (capped at maxMaskDurationMs).
            int maskUntil = Math.Min(prev.EndMs - 20, prev.StartMs + maxMaskDurationMs);
            if (note.StartMs < maskUntil && note.NoteNumber < prev.NoteNumber)
            {
                continue;
            }

            result.Add(note);
        }

        return result;
    }

    internal static int FindBestTransposeShiftToC(IReadOnlyList<Note> notes)
    {
        var histogram = new int[12];
        foreach (var note in notes)
        {
            histogram[Mod12((int)note.NoteNumber)]++;
        }

        int bestShift = 0;
        int bestHits = -1;
        int bestDistance = int.MaxValue;

        for (int shift = 0; shift < 12; shift++)
        {
            int hits = 0;
            foreach (int scalePc in MajorScalePitchClasses)
            {
                hits += histogram[Mod12(scalePc - shift)];
            }

            int distance = Math.Min(shift, 12 - shift);
            if (hits > bestHits || (hits == bestHits && distance < bestDistance))
            {
                bestHits = hits;
                bestDistance = distance;
                bestShift = shift;
            }
        }

        return bestShift;
    }

    private static List<PerformanceEvent> SanitizeLaneOverlaps(
        List<PerformanceEvent> rawEvents,
        int defaultTapMs,
        int minHoldMs)
    {
        // Sort by TimeMs ascending, then Lane, then prefer longer DurationMs so dedup keeps the strongest note.
        rawEvents.Sort((a, b) =>
        {
            int cmp = a.TimeMs.CompareTo(b.TimeMs);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Key, b.Key);
            if (cmp != 0) return cmp;
            return b.DurationMs.CompareTo(a.DurationMs);
        });

        var perLane = new Dictionary<string, List<PerformanceEvent>>(StringComparer.Ordinal);
        foreach (var ev in rawEvents)
        {
            if (!perLane.TryGetValue(ev.Key, out var laneList))
            {
                laneList = [];
                perLane[ev.Key] = laneList;
            }

            if (laneList.Count == 0)
            {
                laneList.Add(ev);
                continue;
            }

            var prev = laneList[^1];

            // 1. Deduplicate simultaneous notes mapped to the same lane.
            if (ev.TimeMs == prev.TimeMs)
            {
                continue;
            }

            int gap = ev.TimeMs - prev.TimeMs;

            // 2. If previous note is a Hold overlapping the new note, trim it (or downgrade to Tap).
            if (prev.Kind == MusicNoteKind.Hold && prev.TimeMs + prev.DurationMs > ev.TimeMs)
            {
                if (gap >= minHoldMs)
                {
                    prev.DurationMs = gap;
                }
                else
                {
                    prev.Kind = MusicNoteKind.Tap;
                    prev.DurationMs = Math.Clamp(gap, MinTapDurationMs, defaultTapMs);
                }
            }

            // 3. ScoreNormalizer.Validate forbids starting a Hold before ANY prior note on the lane ends.
            //    Note that CopyTimeline clamps Tap durations to [20, 500].
            if (ev.Kind == MusicNoteKind.Hold)
            {
                bool blocked = false;
                for (int i = laneList.Count - 1; i >= 0; i--)
                {
                    var earlier = laneList[i];
                    int effectiveDuration = earlier.Kind == MusicNoteKind.Tap
                        ? Math.Clamp(earlier.DurationMs, MinTapDurationMs, MaxTapDurationMs)
                        : earlier.DurationMs;

                    if (earlier.TimeMs + effectiveDuration <= ev.TimeMs)
                    {
                        if (earlier.Kind == MusicNoteKind.Tap && ev.TimeMs - earlier.TimeMs > MaxTapDurationMs)
                        {
                            break;
                        }
                        continue;
                    }

                    int earlierGap = ev.TimeMs - earlier.TimeMs;
                    if (earlier.Kind == MusicNoteKind.Tap && earlierGap >= MinTapDurationMs)
                    {
                        earlier.DurationMs = Math.Min(earlier.DurationMs, earlierGap);
                    }
                    else
                    {
                        blocked = true;
                        break;
                    }
                }

                if (blocked)
                {
                    ev.Kind = MusicNoteKind.Tap;
                    ev.DurationMs = defaultTapMs;
                }
            }

            laneList.Add(ev);
        }

        var result = perLane.Values
            .SelectMany(list => list)
            .OrderBy(e => e.TimeMs)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .ToList();

        for (int i = 0; i < result.Count; i++)
        {
            result[i].NoteId = $"midi-{i}";
        }

        return result;
    }

    private static string ResolveTitle(MidiFile midiFile, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var fileName = Path.GetFileNameWithoutExtension(filePath);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return fileName;
            }
        }

        var trackName = midiFile.GetTrackChunks()
            .SelectMany(c => c.Events.OfType<SequenceTrackNameEvent>())
            .Select(e => e.Text?.Trim())
            .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));

        return string.IsNullOrWhiteSpace(trackName) ? "Untitled MIDI" : trackName;
    }

    private static string InferInstrumentFromPath(string filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var folderName = Path.GetFileName(dir);
                if (!string.IsNullOrWhiteSpace(folderName))
                {
                    if (MusicReadinessGate.IsAllInstruments(folderName))
                    {
                        return MusicLibraryService.UniversalInstrumentLabel;
                    }

                    if (InstrumentRegistry.Default.TryGetProfile(folderName, out var profile) && profile != null)
                    {
                        return profile.Id.ToLowerInvariant();
                    }
                }
            }
        }

        return MusicLibraryService.UniversalInstrumentLabel;
    }

    private static int Mod12(int value)
    {
        int r = value % 12;
        return r < 0 ? r + 12 : r;
    }
}
