using System.Diagnostics.CodeAnalysis;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.AutoInstrument.Instruments;

public sealed class InstrumentRegistry
{
    public const string RecorderId = "Recorder";
    public const string GuitarId = "Guitar";
    private readonly Dictionary<string, InstrumentProfile> _lookup = new(StringComparer.OrdinalIgnoreCase);

    public InstrumentRegistry()
    {
        string[] degrees = ["1", "2", "3", "4", "5", "6", "7"];
        string[] syllables = ["do", "re", "mi", "fa", "so", "la", "ti"];
        string[] chords = ["C", "Dm", "Em", "F", "G", "Am", "G7"];
        int[] chordWidths = [49, 114, 105, 43, 53, 116, 94];
        int[] chordLeft = [573, 768, 1000, 1259, 1479, 1675, 1913];

        var recorder = new List<InstrumentAnchor>();
        var guitar = new List<InstrumentAnchor>();
        var common = new List<InstrumentAnchor>();
        foreach (var lane in Enum.GetValues<InstrumentLane>())
        {
            int index = (int)lane;
            int x = InstrumentCoordinateService.ReferenceLaneX(lane);
            common.Add(Anchor(x - 24, 1272, 48, 38, $"key_{lane}.png"));
            recorder.Add(Anchor(x - 27, 1147, 54, 58, $"{RecorderId}/{degrees[index]}.png"));
            recorder.Add(Anchor(x - 26, 1214, 52, 32, $"{RecorderId}/{syllables[index]}.png"));
            guitar.Add(Anchor(chordLeft[index], 1158, chordWidths[index], 57, $"{GuitarId}/{chords[index]}.png"));
        }

        KeyboardAnchors = common.AsReadOnly();
        Profiles = Array.AsReadOnly(new InstrumentProfile[]
        {
            new(RecorderId, ["竖笛", "flute"], degrees, recorder.ToArray()),
            new(GuitarId, ["吉他"], chords, guitar.ToArray())
        });
        foreach (var profile in Profiles)
        {
            _lookup.Add(profile.Id, profile);
            foreach (var alias in profile.Aliases)
                _lookup.Add(alias, profile);
        }
    }

    public IReadOnlyList<InstrumentProfile> Profiles { get; }

    public static string? GetLocalizationKey(string instrumentId) => instrumentId switch
    {
        RecorderId => "AutoInstrument.Instrument.Recorder",
        GuitarId => "AutoInstrument.Instrument.Guitar",
        _ => null
    };
    public IReadOnlyList<InstrumentAnchor> KeyboardAnchors { get; }

    public bool TryGetProfile(string? id, [NotNullWhen(true)] out InstrumentProfile? profile) =>
        _lookup.TryGetValue(id?.Trim() ?? "", out profile);

    public static GameAction GetAction(InstrumentLane lane) => lane switch
    {
        InstrumentLane.A => GameAction.InstrumentLane1,
        InstrumentLane.S => GameAction.InstrumentLane2,
        InstrumentLane.D => GameAction.InstrumentLane3,
        InstrumentLane.F => GameAction.InstrumentLane4,
        InstrumentLane.J => GameAction.InstrumentLane5,
        InstrumentLane.K => GameAction.InstrumentLane6,
        InstrumentLane.L => GameAction.InstrumentLane7,
        _ => throw new ArgumentOutOfRangeException(nameof(lane))
    };

    private static InstrumentAnchor Anchor(int x, int y, int width, int height, string name) =>
        new(InstrumentCoordinateService.ReferenceROI(x, y, width, height), $"Instruments/{name}");
}
