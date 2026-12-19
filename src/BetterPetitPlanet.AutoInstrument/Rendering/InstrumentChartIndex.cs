using BetterPetitPlanet.AutoInstrument.Scores;

namespace BetterPetitPlanet.AutoInstrument.Rendering;

/// <summary>Indexes heads by chart time and sustains by lane. Each lane has at most one hold crossing a boundary.</summary>
public sealed class InstrumentChartIndex
{
    private readonly PerformanceEvent[][] _holds;
    public PerformanceTimeline Timeline { get; }

    public InstrumentChartIndex(PerformanceTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        Timeline = timeline;
        _holds = Enum.GetValues<InstrumentLane>().Select(lane => timeline.Events
            .Where(note => note.Lane == lane && note.Kind == PerformanceNoteKind.Hold).ToArray()).ToArray();
    }

    public int FindFirstAtOrAfter(double chartTimeMs) => LowerBound(Timeline.Events, chartTimeMs);

    public IEnumerable<PerformanceEvent> GetVisibleNotes(double startMs, double endMs)
    {
        if (startMs > endMs)
            yield break;

        foreach (var lane in _holds)
        {
            int index = LowerBound(lane, startMs) - 1;
            if (index >= 0 && lane[index].EndMs >= startMs)
                yield return lane[index];
        }

        var notes = Timeline.Events;
        for (int i = FindFirstAtOrAfter(startMs); i < notes.Count && notes[i].TimeMs <= endMs; i++)
            yield return notes[i];
    }

    private static int LowerBound(IReadOnlyList<PerformanceEvent> notes, double timeMs)
    {
        int first = 0, last = notes.Count;
        while (first < last)
        {
            int middle = first + (last - first) / 2;
            if (notes[middle].TimeMs < timeMs)
                first = middle + 1;
            else
                last = middle;
        }
        return first;
    }
}
