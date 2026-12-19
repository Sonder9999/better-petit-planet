using BetterPetitPlanet.Core.Geometry;

namespace BetterPetitPlanet.AutoInstrument.Instruments;

public sealed record InstrumentAnchor(AnchoredRect ROI, string Template);

public sealed class InstrumentProfile
{
    internal InstrumentProfile(string id, string[] aliases, string[] labels, InstrumentAnchor[] features)
    {
        Id = id;
        Aliases = Array.AsReadOnly(aliases);
        LaneLabels = Array.AsReadOnly(labels);
        Features = Array.AsReadOnly(features);
    }

    public string Id { get; }
    public string LocalizationKey => $"AutoInstrument.Instrument.{Id}";
    public IReadOnlyList<string> Aliases { get; }
    public IReadOnlyList<string> LaneLabels { get; }
    public IReadOnlyList<InstrumentAnchor> Features { get; }
}
