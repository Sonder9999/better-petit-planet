using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.Music.Model;

namespace BetterPetitPlanet.GameTask.Music.Service;

public static class ScoreNormalizer
{
    public static PerformanceTimeline CopyTimeline(PerformanceTimeline source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var notes = source.Events.Select(note => new PerformanceEvent
        {
            NoteId = note.NoteId,
            Key = note.Key,
            TimeMs = note.TimeMs,
            DurationMs = note.Kind == MusicNoteKind.Tap && note.DurationMs > 0
                ? Math.Clamp(note.DurationMs, 20, 500) : note.DurationMs,
            Kind = note.Kind,
            Chord = note.Chord,
            Lyric = note.Lyric
        }).OrderBy(note => note.TimeMs).ToList();

        Validate(notes);
        MergeOverlappingHolds(notes);   // ← 新增
        int leadIn = NormalizeOrigin(notes);
        int duration = notes.Count > 0 ? notes.Max(note => checked(note.TimeMs + note.DurationMs)) : 0;
        var timeline = new PerformanceTimeline
        {
            Metadata = new PetitSongMetadata
            {
                Title = source.Metadata.Title,
                Artist = source.Metadata.Artist,
                Bpm = source.Metadata.Bpm,
                TimeSignature = source.Metadata.TimeSignature,
                Instrument = source.Metadata.Instrument,
                Key = source.Metadata.Key,
                Version = source.Metadata.Version
            },
            Events = notes,
            FilePath = source.FilePath,
            TotalDurationMs = leadIn > 0 ? duration : Math.Max(duration, source.TotalDurationMs),
            Sections = source.Sections.Select(section => new SongSectionMarker
            {
                Name = section.Name,
                ShortName = section.ShortName,
                SectionType = section.SectionType,
                NoteIndex = section.NoteIndex,
                TimeMs = Math.Max(0, section.TimeMs - leadIn),
                NormalizedProgress = section.NormalizedProgress
            }).ToList()
        };
        if (timeline.Sections.Count == 0)
            timeline.Sections = PetitScoreParser.ExtractSections(notes, timeline.TotalDurationMs);
        return timeline;
    }

    public static List<PerformanceEvent> Normalize(PetitSongScore score)
    {
        if (score.Sequence == null || score.Sequence.Count == 0)
            throw new InvalidDataException("Score sequence is empty.");
        var events = score.Sequence.Select((note, index) =>
        {
            if (note == null) throw new InvalidDataException($"Event {index}: null note.");
            var key = note.Key?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(key) && score.KeyMapping != null &&
                score.KeyMapping.TryGetValue(note.Chord ?? "", out var mapped))
                key = mapped.Trim().ToUpperInvariant();
            var action = note.Action?.Trim().ToLowerInvariant();
            if (action is not ("press" or "tap" or "hold"))
                throw new InvalidDataException($"Event {index}: unknown action {action}.");
            if (note.Type is not (null or "tap" or "hold"))
                throw new InvalidDataException($"Event {index}: unknown type {note.Type}.");
            bool hold = note.Type == "hold";
            if (note.DurationMs <= 0) throw new InvalidDataException($"Event {index}: duration must be positive.");
            return new PerformanceEvent
            {
                NoteId = $"note-{index}",
                Key = key ?? "",
                TimeMs = note.TimeMs,
                DurationMs = hold ? note.DurationMs : Math.Clamp(note.DurationMs, 20, 500),
                Kind = hold ? MusicNoteKind.Hold : MusicNoteKind.Tap,
                Chord = note.Chord ?? "",
                Lyric = note.Lyric
            };
        }).OrderBy(note => note.TimeMs).ToList();

        Validate(events);
        MergeOverlappingHolds(events);   // ← 新增
        NormalizeOrigin(events);
        return events;
    }

    /// <summary>
    /// 结构校验：只拒绝真正的非法数据（空/负时间、lane 无效、ID 重复、事件未排序）。
    /// 同轨 hold 重叠不在此处报错——那只是"冗余表达"，由 MergeOverlappingHolds 统一合并。
    /// </summary>
    public static void Validate(IReadOnlyList<PerformanceEvent> events)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < events.Count; i++)
        {
            var note = events[i];
            if (!string.IsNullOrEmpty(note.NoteId) && !ids.Add(note.NoteId))
                throw new InvalidDataException($"Event {i}: duplicate note ID '{note.NoteId}'.");
            if (note.TimeMs < 0 || note.DurationMs <= 0 || (long)note.TimeMs + note.DurationMs > int.MaxValue ||
                !Enum.TryParse<MusicLane>(note.Key, out var lane) || !Enum.IsDefined(lane) || note.Key != lane.ToString() ||
                !Enum.IsDefined(note.Kind))
                throw new InvalidDataException($"Event {i}: invalid time, duration, kind or lane '{note.Key}'.");
            if (i > 0 && events[i - 1].TimeMs > note.TimeMs)
                throw new InvalidDataException($"Event {i}: notes must be ordered.");
        }
        // 注：原 active 字典与 "duplicate or overlapping hold" 抛错已移除，
        // 同轨 hold 重叠被视作"冗余表达"由后续合并消化。
    }

    /// <summary>
    /// 同轨 hold 区间做并集合并（相交或相接均合并），并丢弃被合并区间覆盖的 Tap。
    /// 竖笛一个 lane 一个键，任一时刻要么按下要么松开，因此 hold 重叠在语义上
    /// 等价于一段更长的连续长按；不报错、不丢音，只做"表达规范化"。
    /// </summary>
    private static void MergeOverlappingHolds(List<PerformanceEvent> events)
    {
        if (events.Count == 0) return;

        var holdsByLane = new Dictionary<MusicLane, List<PerformanceEvent>>();
        var taps = new List<PerformanceEvent>();

        foreach (var e in events)
        {
            if (e.Kind == MusicNoteKind.Hold)
            {
                var lane = Enum.Parse<MusicLane>(e.Key);  // Validate 已保证 Key 合法
                if (!holdsByLane.TryGetValue(lane, out var list))
                    holdsByLane[lane] = list = new();
                list.Add(e);
            }
            else
            {
                taps.Add(e);
            }
        }

        if (holdsByLane.Count == 0) return;

        var mergedHolds = new List<PerformanceEvent>();
        foreach (var (lane, holds) in holdsByLane)
        {
            holds.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
            var first = holds[0];
            int curStart = holds[0].TimeMs;
            int curEnd = holds[0].TimeMs + holds[0].DurationMs;

            for (int i = 1; i < holds.Count; i++)
            {
                var h = holds[i];
                int hStart = h.TimeMs;
                int hEnd = h.TimeMs + h.DurationMs;
                if (hStart <= curEnd)   // 相交或相接 → 合并
                {
                    if (hEnd > curEnd) curEnd = hEnd;
                }
                else
                {
                    mergedHolds.Add(CloneWithRange(first, curStart, curEnd));
                    curStart = hStart;
                    curEnd = hEnd;
                    first = h;
                }
            }
            mergedHolds.Add(CloneWithRange(first, curStart, curEnd));
        }

        // 丢弃被合并区间覆盖的 Tap（hold 期间同键再按，物理上无意义）
        var tapsToKeep = new List<PerformanceEvent>(taps.Count);
        foreach (var tap in taps)
        {
            bool covered = false;
            foreach (var h in mergedHolds)
            {
                if (h.Key != tap.Key) continue;
                if (tap.TimeMs >= h.TimeMs && tap.TimeMs < h.TimeMs + h.DurationMs)
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) tapsToKeep.Add(tap);
        }

        events.Clear();
        events.AddRange(mergedHolds);
        events.AddRange(tapsToKeep);
        events.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
    }

    private static PerformanceEvent CloneWithRange(PerformanceEvent source, int startMs, int endMs)
        => new()
        {
            NoteId = source.NoteId,
            Key = source.Key,
            TimeMs = startMs,
            DurationMs = Math.Max(1, endMs - startMs),
            Kind = source.Kind,
            Chord = source.Chord,
            Lyric = source.Lyric
        };

    public static int NormalizeOrigin(IReadOnlyList<PerformanceEvent> events)
    {
        if (events.Count == 0) return 0;
        var ids = events.Where(note => !string.IsNullOrEmpty(note.NoteId)).Select(note => note.NoteId)
            .ToHashSet(StringComparer.Ordinal);
        int nextId = 0;
        int leadIn = events[0].TimeMs;
        for (int i = 0; i < events.Count; i++)
        {
            var note = events[i];
            note.TimeMs -= leadIn;
            if (string.IsNullOrEmpty(note.NoteId))
            {
                string generated;
                do { generated = $"note-{nextId++}"; } while (!ids.Add(generated));
                note.NoteId = generated;
            }
        }
        foreach (var group in events.GroupBy(e => e.TimeMs))
            foreach (var note in group)
                note.SyncGroupId = group.Count() > 1 ? $"time-{note.TimeMs}" : null;
        return leadIn;
    }
}