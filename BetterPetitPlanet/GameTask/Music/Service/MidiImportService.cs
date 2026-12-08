using System;
using System.Collections.Generic;
using System.Linq;
using BetterPetitPlanet.GameTask.Music.Model;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed class MidiImportOptions
{
    /// <summary>轨道索引；null = 自动选音符最多的轨道。</summary>
    public int? TrackIndex { get; set; }

    /// <summary>每拍切分格数：2 = 八分音符，4 = 十六分音符。</summary>
    public int Grid { get; set; } = 2;

    /// <summary>参与提取旋律的最低 MIDI 音高（排除左手低音）。</summary>
    public int MinPitch { get; set; } = 0;

    /// <summary>起始小节（1-based）；null = 从第 1 小节开始。</summary>
    public int? FromBar { get; set; }

    /// <summary>结束小节（含）；null = 到曲末。</summary>
    public int? ToBar { get; set; }
}

public sealed class MidiImportResult
{
    public List<PerformanceEvent> Events { get; init; } = [];
    public double Bpm { get; init; } = 120;
    public string TimeSignature { get; init; } = "4/4";
    public int BestShift { get; init; }
    public int SnappedCount { get; init; }
    public int FoldedCount { get; init; }
    public int TotalNotes { get; init; }
    public string TrackName { get; init; } = "";
    public string? Warning { get; init; }
}

public static class MidiImportService
{
    // C 大调白键音级 → 游戏 lane
    private static readonly HashSet<int> WhitePitchClasses = [0, 2, 4, 5, 7, 9, 11];

    private static readonly Dictionary<int, MusicLane> PitchClassToLane = new()
    {
        [0] = MusicLane.A,
        [2] = MusicLane.S,
        [4] = MusicLane.D,
        [5] = MusicLane.F,
        [7] = MusicLane.J,
        [9] = MusicLane.K,
        [11] = MusicLane.L,
    };

    private static readonly int[] ShiftCandidates = [0, 1, -1, 2, -2, 3, -3, 4, -4, 5, -5, 6];

    public static MidiImportResult Import(string filePath, MidiImportOptions? options = null)
    {
        options ??= new MidiImportOptions();

        var midiFile = MidiFile.Read(filePath);
        var tempoMap = midiFile.GetTempoMap();

        var ppq = midiFile.TimeDivision is TicksPerQuarterNoteTimeDivision tpqn
            ? tpqn.TicksPerQuarterNote
            : 480;

        var grid = Math.Max(1, options.Grid);
        double stepTicks = ppq / (double)grid;

        // 拍号 / BPM
        var timeSig = tempoMap.GetTimeSignatureAtTime(new MetricTimeSpan(0));
        int numerator = timeSig.Numerator > 0 ? timeSig.Numerator : 4;
        int denominator = timeSig.Denominator > 0 ? timeSig.Denominator : 4;
        string timeSignature = $"{numerator}/{denominator}";
        int stepsPerBar = (int)Math.Round(numerator * (4.0 / denominator) * grid);

        double bpm = tempoMap.GetTempoAtTime(new MetricTimeSpan(0)).BeatsPerMinute;

        // 选轨道
        var trackChunks = midiFile.GetTrackChunks().ToList();
        int trackIndex = options.TrackIndex ?? PickBestTrack(midiFile);
        if (trackIndex < 0 || trackIndex >= trackChunks.Count) trackIndex = 0;

        var trackChunk = trackChunks[trackIndex];
        string trackName = trackChunk.Events.OfType<SequenceTrackNameEvent>()
                               .FirstOrDefault()?.Text ?? $"Track {trackIndex}";

        // 提取音符（排除打击乐通道 9 与低于 MinPitch 的音）
        var rawNotes = new List<Note>();
        foreach (var note in trackChunk.GetNotes())
        {
            if (note.Velocity <= 0) continue;
            if (note.NoteNumber < options.MinPitch) continue;
            rawNotes.Add(note);
        }

        if (rawNotes.Count == 0)
        {
            return new MidiImportResult
            {
                Warning = $"轨道 {trackIndex}（{trackName}）没有有效音符",
                Bpm = Math.Round(bpm, 2),
                TimeSignature = timeSignature,
                TrackName = trackName,
            };
        }

        // 量化到格 + 每格只保留最高音
        var topByStep = new Dictionary<int, (int Pitch, int EndStep)>();
        foreach (var note in rawNotes)
        {
            int step = (int)Math.Round(note.Time / stepTicks, MidpointRounding.AwayFromZero);
            int endStep = Math.Max(step + 1,
                (int)Math.Round((note.Time + note.Length) / stepTicks, MidpointRounding.AwayFromZero));

            if (!topByStep.TryGetValue(step, out var cur) || note.NoteNumber > cur.Pitch)
                topByStep[step] = (note.NoteNumber, endStep);
        }

        var melody = topByStep
            .OrderBy(kv => kv.Key)
            .Select(kv => (Step: kv.Key, EndStep: kv.Value.EndStep, Pitch: kv.Value.Pitch))
            .ToList();

        // 选段（小节）
        int startStep = 0;
        int endStepBound = melody[^1].Step + 1;
        if (options.FromBar is > 0) startStep = (options.FromBar.Value - 1) * stepsPerBar;
        if (options.ToBar is > 0) endStepBound = options.ToBar.Value * stepsPerBar;
        if (endStepBound <= startStep) endStepBound = melody[^1].Step + 1;

        // 音延续到下一音；空出 ≥ 1 格才算休止
        var selected = new List<(int Step, int Length, int Pitch)>();
        for (int i = 0; i < melody.Count; i++)
        {
            var m = melody[i];
            if (m.Step < startStep || m.Step >= endStepBound) continue;

            int nextStep = (i + 1 < melody.Count) ? melody[i + 1].Step : endStepBound;
            if (nextStep > endStepBound) nextStep = endStepBound;
            int soundingEnd = (nextStep - m.EndStep >= grid) ? m.EndStep : nextStep;
            int length = Math.Max(1, soundingEnd - m.Step);

            selected.Add((m.Step - startStep, length, m.Pitch));
        }

        if (selected.Count == 0)
        {
            return new MidiImportResult
            {
                Warning = $"选段 [{startStep}~{endStepBound}) 内没有音符",
                Bpm = Math.Round(bpm, 2),
                TimeSignature = timeSignature,
                TrackName = trackName,
            };
        }

        // 选最优移调：代价 = 换白键数 × 3 + 折叠八度数
        int bestShift = 0, homeOctave = 0;
        double bestCost = double.PositiveInfinity;
        foreach (var shift in ShiftCandidates)
        {
            int snapCount = 0;
            var octaveCounts = new Dictionary<int, int>();
            foreach (var n in selected)
            {
                int pc = (((n.Pitch + shift) % 12) + 12) % 12;
                if (!WhitePitchClasses.Contains(pc)) snapCount++;
                int oct = (int)Math.Floor((n.Pitch + shift) / 12.0);
                octaveCounts[oct] = octaveCounts.GetValueOrDefault(oct) + 1;
            }

            var (octave, inOctave) = octaveCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key)
                .First();

            double cost = snapCount * 3 + (selected.Count - inOctave);
            if (cost < bestCost)
            {
                bestShift = shift;
                homeOctave = octave;
                bestCost = cost;
            }
        }

        // 生成 PerformanceEvent
        var events = new List<PerformanceEvent>(selected.Count);
        int snappedTotal = 0, foldedTotal = 0;

        foreach (var n in selected)
        {
            int shifted = n.Pitch + bestShift;
            int pitchClass = ((shifted % 12) + 12) % 12;

            if (!WhitePitchClasses.Contains(pitchClass))
            {
                pitchClass--;
                snappedTotal++;
            }

            if ((int)Math.Floor(shifted / 12.0) != homeOctave)
                foldedTotal++;

            if (!PitchClassToLane.TryGetValue(pitchClass, out var lane))
                lane = MusicLane.A;

            // tick → ms
            long startTick = (long)Math.Round((n.Step + startStep) * stepTicks);
            long endTick = (long)Math.Round((n.Step + startStep + n.Length) * stepTicks);

            int startMs = (int)Math.Round(
                TimeConverter.ConvertTo<MetricTimeSpan>(startTick, tempoMap).TotalMilliseconds);
            int endMs = (int)Math.Round(
                TimeConverter.ConvertTo<MetricTimeSpan>(endTick, tempoMap).TotalMilliseconds);

            int durationMs = Math.Max(45, endMs - startMs);

            string chord = lane switch
            {
                MusicLane.A => "1",
                MusicLane.S => "2",
                MusicLane.D => "3",
                MusicLane.F => "4",
                MusicLane.J => "5",
                MusicLane.K => "6",
                MusicLane.L => "7",
                _ => "1",
            };

            events.Add(new PerformanceEvent
            {
                NoteId = Guid.NewGuid().ToString("N")[..8],
                TimeMs = Math.Max(0, startMs),
                Key = lane.ToString(),
                DurationMs = durationMs,
                Kind = durationMs > 200 ? MusicNoteKind.Hold : MusicNoteKind.Tap,
                Chord = chord,
            });
        }

        // 同 lane 同拍严格去重（保留先到的）
        var deduped = new List<PerformanceEvent>(events.Count);
        var seen = new HashSet<(string Key, int Time)>();
        foreach (var ev in events.OrderBy(e => e.TimeMs))
        {
            if (seen.Add((ev.Key, ev.TimeMs))) deduped.Add(ev);
        }

        return new MidiImportResult
        {
            Events = deduped,
            Bpm = Math.Round(bpm, 2),
            TimeSignature = timeSignature,
            BestShift = bestShift,
            SnappedCount = snappedTotal,
            FoldedCount = foldedTotal,
            TotalNotes = deduped.Count,
            TrackName = trackName,
        };
    }

    private static int PickBestTrack(MidiFile midiFile)
    {
        var tracks = midiFile.GetTrackChunks().ToList();
        int best = 0;
        int bestCount = 0;
        for (int i = 0; i < tracks.Count; i++)
        {
            int count = tracks[i].GetNotes().Count(n => n.Velocity > 0);
            if (count > bestCount)
            {
                best = i;
                bestCount = count;
            }
        }
        return best;
    }
}