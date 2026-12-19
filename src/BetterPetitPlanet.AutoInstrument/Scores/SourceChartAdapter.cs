using System.Text.Json;

namespace BetterPetitPlanet.AutoInstrument.Scores;

public static class SourceChartAdapter
{
    private static readonly HashSet<string> Buttons = ["Left_Left", "Left_Down", "Left_Right",
        "Right_Left", "Right_Down", "Right_Right", "Right_Up"];

    public static PerformanceTimeline AdaptJSON(string json, IReadOnlyDictionary<string, InstrumentLane> laneMapping,
        string title = "")
    {
        ArgumentNullException.ThrowIfNull(laneMapping);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("buttonSequence", out var sequence) ||
            sequence.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("AutoInstrument.Score.InvalidSourceSequence");
        }

        var notes = new List<PerformanceEvent>();
        int index = 0;
        foreach (var raw in sequence.EnumerateArray())
        {
            int noteIndex = index++;
            if (raw.ValueKind != JsonValueKind.Object || ReadInteger(raw, "time") is not >= 0)
                throw new InvalidDataException($"AutoInstrument.Score.InvalidSourceTime {noteIndex}");

            bool hold = false;
            if (raw.TryGetProperty("isLongPress", out var longPress))
            {
                if (longPress.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException($"AutoInstrument.Score.InvalidSourceKind {noteIndex}");
                hold = longPress.GetBoolean();
            }

            int? length = ReadInteger(raw, "longPressTime");
            if ((raw.TryGetProperty("longPressTime", out _) && length is not >= 0) || (hold && length is not > 0))
                throw new InvalidDataException($"AutoInstrument.Score.InvalidSourceDuration {noteIndex}");

            // Melody-only entries have no gameplay lane.
            if (!raw.TryGetProperty("button", out var button))
                continue;
            if (button.ValueKind != JsonValueKind.String || button.GetString() is not { } name ||
                !Buttons.Contains(name) || !laneMapping.TryGetValue(name, out var lane) || !Enum.IsDefined(lane))
            {
                throw new InvalidDataException($"AutoInstrument.Score.InvalidSourceLane {noteIndex}");
            }

            notes.Add(new(lane, raw.GetProperty("time").GetInt32(), hold ? length!.Value : 45,
                hold ? PerformanceNoteKind.Hold : PerformanceNoteKind.Tap, $"source-{noteIndex}"));
        }

        return ScoreNormalizer.Create(new() { Title = title, Instrument = "Recorder" }, notes, ScoreSourceFormat.SourceChart);
    }

    private static int? ReadInteger(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result)
            ? result : null;
}
