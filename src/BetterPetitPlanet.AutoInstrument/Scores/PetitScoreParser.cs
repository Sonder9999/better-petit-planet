using System.Text.Json;

namespace BetterPetitPlanet.AutoInstrument.Scores;

public sealed class PetitScoreParser
{
    private static readonly JsonSerializerOptions JSONOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly (SongSectionType Type, string[] Keywords)[] SectionKeywords =
    [
        (SongSectionType.Intro, ["intro", "prelude", "前奏"]),
        (SongSectionType.Verse, ["pre-chorus", "prechorus", "导歌", "预备段"]),
        (SongSectionType.Bridge, ["post-chorus", "postchorus"]),
        (SongSectionType.Chorus, ["chorus", "climax", "drop", "hook", "高潮", "副歌", "refrain"]),
        (SongSectionType.Verse, ["verse", "主歌", "theme", "stanza"]),
        (SongSectionType.Bridge, ["bridge", "interlude", "间奏", "桥段", "过渡", "solo", "rap", "break"]),
        (SongSectionType.Outro, ["outro", "ending", "coda", "尾奏", "尾声", "fine", "final chord"])
    ];

    public PerformanceTimeline ParseJSON(string json, string? filePath = null) =>
        ScoreNormalizer.Normalize(JsonSerializer.Deserialize<PetitSongScore>(json, JSONOptions) ??
            throw new InvalidDataException("AutoInstrument.Score.EmptySequence"), filePath);

    public async Task<PerformanceTimeline> ParseFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        using var file = File.OpenRead(filePath);
        if (file.Length > 32 * 1024 * 1024)
            throw new InvalidDataException("AutoInstrument.Score.FileTooLarge");
        var score = await JsonSerializer.DeserializeAsync<PetitSongScore>(file, JSONOptions, cancellationToken)
            .ConfigureAwait(false);
        return ScoreNormalizer.Normalize(score ?? throw new InvalidDataException("AutoInstrument.Score.EmptySequence"), filePath);
    }

    internal static SongSectionMarker[] ExtractSections(IReadOnlyList<PerformanceEvent> notes)
    {
        var sections = new List<SongSectionMarker>();
        for (int i = 0; i < notes.Count; i++)
        {
            if (notes[i].Lyric?.Trim() is not { Length: > 0 } label)
                continue;
            foreach (var (type, keywords) in SectionKeywords)
            {
                if (!keywords.Any(keyword => label.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (sections.Count == 0 || sections[^1].Type != type || i - sections[^1].NoteIndex >= 4)
                    sections.Add(Marker(type, i, label));
                break;
            }
        }

        if (sections.Count == 0 || (sections[0].NoteIndex > 3 && sections[0].Type != SongSectionType.Intro))
            sections.Insert(0, Marker(SongSectionType.Intro, 0));

        if (notes.Count >= 20 && !sections.Any(section => section.Type == SongSectionType.Chorus))
        {
            int width = Math.Min(15, notes.Count / 3);
            var candidates = new List<(int Index, int Span)>();
            for (int i = notes.Count / 5; i + width <= notes.Count * 0.85; i += 2)
            {
                int span = notes[i + width - 1].TimeMs - notes[i].TimeMs;
                if (span > 0 && sections.All(section => Math.Abs(i - section.NoteIndex) >= 4))
                    candidates.Add((i, span));
            }

            if (candidates.Count != 0)
            {
                var peak = candidates.MinBy(candidate => candidate.Span);
                var peaks = new List<int> { peak.Index };
                if (notes.Count >= 120)
                {
                    var second = candidates.Where(candidate => Math.Abs(candidate.Index - peak.Index) >= 35 &&
                        candidate.Span * 0.70 <= peak.Span).OrderBy(candidate => candidate.Span).FirstOrDefault();
                    if (second.Span > 0)
                        peaks.Add(second.Index);
                }
                peaks.Sort();
                for (int i = 0; i < peaks.Count; i++)
                    sections.Add(Marker(SongSectionType.Chorus, peaks[i], occurrence: peaks.Count == 1 ? null : i + 1));
            }
        }

        return sections.OrderBy(section => section.NoteIndex).ToArray();

        SongSectionMarker Marker(SongSectionType type, int index, string? label = null, int? occurrence = null) =>
            new(type, index, notes[index].TimeMs, notes.Count == 1 ? 0 : (double)index / (notes.Count - 1),
                label, occurrence);
    }
}
