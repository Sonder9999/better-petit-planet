using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.GameTask.Music.Service;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using Xunit;

namespace BetterPetitPlanet.Test;

public class MidiScoreParserTest
{
    private static byte[] BuildMidiBytes(params (int NoteNumber, long TimeTicks, long LengthTicks, int Channel)[] notes)
    {
        var trackChunk = new TrackChunk(
            new SetTempoEvent(500000), // 120 BPM
            new TimeSignatureEvent(4, 4));

        using (var manager = trackChunk.ManageNotes())
        {
            foreach (var (noteNumber, timeTicks, lengthTicks, channel) in notes)
            {
                manager.Objects.Add(new Note((SevenBitNumber)noteNumber, lengthTicks, timeTicks)
                {
                    Channel = (FourBitNumber)channel,
                    Velocity = (SevenBitNumber)100
                });
            }
        }

        var midiFile = new MidiFile(trackChunk)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(480)
        };

        using var ms = new MemoryStream();
        midiFile.Write(ms);
        return ms.ToArray();
    }

    [Fact]
    public void ParseBytes_CMajorScale_MapsToSevenRecorderLanes()
    {
        // C4, D4, E4, F4, G4, A4, B4 at 500ms intervals (480 ticks = 1 quarter note at 120 BPM)
        var bytes = BuildMidiBytes(
            (60, 0, 240, 0),
            (62, 480, 240, 0),
            (64, 960, 240, 0),
            (65, 1440, 240, 0),
            (67, 1920, 240, 0),
            (69, 2400, 240, 0),
            (71, 2880, 240, 0));

        var parser = new MidiScoreParser();
        var timeline = parser.ParseBytes(bytes, "c_scale.mid");

        Assert.NotNull(timeline);
        Assert.Equal("c_scale", timeline.Metadata.Title);
        Assert.Equal("通用", timeline.Metadata.Instrument);
        Assert.Equal("C", timeline.Metadata.Key);
        Assert.Equal(120.0, timeline.Metadata.Bpm);
        Assert.Equal("4/4", timeline.Metadata.TimeSignature);
        Assert.Equal(ScoreSourceFormats.Midi, timeline.SourceFormat);
        Assert.Equal(["A", "S", "D", "F", "J", "K", "L"], timeline.Events.Select(e => e.Key).ToArray());
        Assert.Equal([0, 500, 1000, 1500, 2000, 2500, 3000], timeline.Events.Select(e => e.TimeMs).ToArray());
        Assert.True(MusicReadinessGate.MatchesInstrument(timeline.Metadata.Instrument, "Recorder", "竖笛"));
        Assert.True(MusicReadinessGate.MatchesInstrument(timeline.Metadata.Instrument, "Guitar", "吉他"));
    }

    [Fact]
    public void ParseBytes_DMajorScale_AutoTransposesToC()
    {
        // D4, E4, F#4, G4, A4, B4, C#5 -> shifts -2 semitones to C major
        var bytes = BuildMidiBytes(
            (62, 0, 240, 0),
            (64, 480, 240, 0),
            (66, 960, 240, 0),
            (67, 1440, 240, 0),
            (69, 1920, 240, 0),
            (71, 2400, 240, 0),
            (73, 2880, 240, 0));

        var parser = new MidiScoreParser();
        var timeline = parser.ParseBytes(bytes, "d_scale.mid", new MidiImportConfig
        {
            AutoTransposeToC = true,
            SnapBlackKeysToWhite = false // Proves zero black keys remain after transposition
        });

        Assert.NotNull(timeline);
        Assert.Equal("D", timeline.Metadata.Key);
        Assert.Equal(["A", "S", "D", "F", "J", "K", "L"], timeline.Events.Select(e => e.Key).ToArray());
    }

    [Fact]
    public void ParseBytes_PercussionChannel_IsIgnoredByDefault()
    {
        var bytes = BuildMidiBytes(
            (36, 0, 240, 9),   // Kick drum on channel 10 (index 9)
            (60, 480, 240, 0), // Melody C4 on channel 1
            (38, 960, 240, 9));

        var parser = new MidiScoreParser();
        var timeline = parser.ParseBytes(bytes, "with_drums.mid");

        Assert.NotNull(timeline);
        Assert.Single(timeline.Events);
        Assert.Equal("A", timeline.Events[0].Key);
        Assert.Equal(0, timeline.Events[0].TimeMs); // Origin normalized to 0
    }

    [Fact]
    public void ParseBytes_OverlappingAndSimultaneousSameLaneNotes_SanitizedAndValidates()
    {
        // C4 and C5 simultaneously at t=0 (both fold to lane A), plus overlapping long C4 at t=300ms
        var bytes = BuildMidiBytes(
            (60, 0, 960, 0),   // 1000ms hold on lane A
            (72, 0, 240, 0),   // Duplicate octave on lane A at exact same timestamp
            (60, 288, 960, 0), // Starts at 300ms while first hold is still active
            (64, 288, 480, 0)  // E4 simultaneously on lane D (valid sync group)
        );

        var parser = new MidiScoreParser();
        var timeline = parser.ParseBytes(bytes, "overlap.mid", new MidiImportConfig
        {
            AutoTransposeToC = false,
            MelodyOnlyMode = false,
            EnableHoldNotes = true,
            MinHoldDurationMs = 250
        });

        Assert.NotNull(timeline);
        ScoreNormalizer.Validate(timeline.Events);

        var laneA = timeline.Events.Where(e => e.Key == "A").ToList();
        Assert.Equal(2, laneA.Count);
        Assert.Equal(0, laneA[0].TimeMs);
        Assert.Equal(MusicNoteKind.Hold, laneA[0].Kind);
        Assert.Equal(300, laneA[0].DurationMs); // Trimmed to end right before next note
        Assert.Equal(300, laneA[1].TimeMs);
        Assert.Equal(MusicNoteKind.Hold, laneA[1].Kind);
    }

    [Fact]
    public void ParseBytes_BlackKeyStrategy_SnapVsSkip()
    {
        // C4 (60) and C#4 (61)
        var bytes = BuildMidiBytes(
            (60, 0, 240, 0),
            (61, 480, 240, 0));

        var parser = new MidiScoreParser();

        var snapped = parser.ParseBytes(bytes, "chromatic.mid", new MidiImportConfig
        {
            AutoTransposeToC = false,
            SnapBlackKeysToWhite = true
        });
        Assert.NotNull(snapped);
        Assert.Equal(2, snapped.Events.Count);
        Assert.Equal(["A", "A"], snapped.Events.Select(e => e.Key).ToArray());

        var skipped = parser.ParseBytes(bytes, "chromatic.mid", new MidiImportConfig
        {
            AutoTransposeToC = false,
            SnapBlackKeysToWhite = false
        });
        Assert.NotNull(skipped);
        Assert.Single(skipped.Events);
        Assert.Equal("A", skipped.Events[0].Key);
    }

    [Fact]
    public void ParseBytes_MelodyOnlyMode_ToggleBetweenSimplifiedAndOriginal()
    {
        // Chord at t=0 (C4 + E4 + G4), plus low accompaniment D3 at t=250ms while G4 sustains to 500ms, then A4 at t=500ms
        var bytes = BuildMidiBytes(
            (60, 0, 240, 0),   // C4
            (64, 0, 240, 0),   // E4
            (67, 0, 480, 0),   // G4 (sustains 500ms)
            (50, 240, 120, 0), // D3 accompaniment underneath sustaining G4
            (69, 480, 240, 0)  // A4 melody
        );

        var parser = new MidiScoreParser();

        var simplified = parser.ParseBytes(bytes, "chord_demo.mid", new MidiImportConfig
        {
            AutoTransposeToC = false,
            MelodyOnlyMode = true
        });
        Assert.NotNull(simplified);
        Assert.Equal(2, simplified.Events.Count);
        Assert.Equal(["J", "K"], simplified.Events.Select(e => e.Key).ToArray()); // G4 -> J, A4 -> K

        var original = parser.ParseBytes(bytes, "chord_demo.mid", new MidiImportConfig
        {
            AutoTransposeToC = false,
            MelodyOnlyMode = false
        });
        Assert.NotNull(original);
        Assert.Equal(5, original.Events.Count);
    }

    [Fact]
    public async Task MusicLibraryService_ScansInstrumentAndCommonFolders()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "BetterPetitPlanet_MidiLib_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var recorderDir = Path.Combine(tempDir, "recorder");
            var guitarDir = Path.Combine(tempDir, "guitar");
            var commonDir = Path.Combine(tempDir, "common");
            Directory.CreateDirectory(recorderDir);
            Directory.CreateDirectory(guitarDir);
            Directory.CreateDirectory(commonDir);

            var midiBytes = BuildMidiBytes((60, 0, 240, 0), (67, 480, 240, 0));
            await File.WriteAllBytesAsync(Path.Combine(recorderDir, "rec_only.mid"), midiBytes);
            await File.WriteAllBytesAsync(Path.Combine(guitarDir, "gtr_only.mid"), midiBytes);
            await File.WriteAllBytesAsync(Path.Combine(commonDir, "common_song.mid"), midiBytes);
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "root_song.mid"), midiBytes);

            // MIDI-only directory should be discovered by FindSongsDirectory
            Assert.Equal(tempDir, MusicLibraryService.FindSongsDirectory(tempDir));

            var configService = new ConfigService();
            var library = new MusicLibraryService(new PetitScoreParser(), configService, midiParser: new MidiScoreParser());

            var allScores = await library.ScanAndLoadScoresAsync(targetDir: tempDir, instrumentFilter: "全部乐器");
            Assert.Equal(4, allScores.Count);

            // Recorder filter: recorder/ + common/ + root (excludes guitar/)
            var recorderScores = await library.ScanAndLoadScoresAsync(targetDir: tempDir, instrumentFilter: "竖笛");
            Assert.Equal(3, recorderScores.Count);
            Assert.Contains(recorderScores, s => s.Metadata.Title == "rec_only" && s.Metadata.Instrument == "recorder");
            Assert.Contains(recorderScores, s => s.Metadata.Title == "common_song" && s.Metadata.Instrument == "通用");
            Assert.Contains(recorderScores, s => s.Metadata.Title == "root_song" && s.Metadata.Instrument == "通用");
            Assert.DoesNotContain(recorderScores, s => s.Metadata.Title == "gtr_only");

            // Guitar filter: guitar/ + common/ + root (excludes recorder/)
            var guitarScores = await library.ScanAndLoadScoresAsync(targetDir: tempDir, instrumentFilter: "吉他");
            Assert.Equal(3, guitarScores.Count);
            Assert.Contains(guitarScores, s => s.Metadata.Title == "gtr_only" && s.Metadata.Instrument == "guitar");
            Assert.Contains(guitarScores, s => s.Metadata.Title == "common_song" && s.Metadata.Instrument == "通用");
            Assert.Contains(guitarScores, s => s.Metadata.Title == "root_song" && s.Metadata.Instrument == "通用");
            Assert.DoesNotContain(guitarScores, s => s.Metadata.Title == "rec_only");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
