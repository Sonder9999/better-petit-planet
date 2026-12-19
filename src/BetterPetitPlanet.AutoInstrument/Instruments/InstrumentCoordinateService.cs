using System.Drawing;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Geometry;

namespace BetterPetitPlanet.AutoInstrument.Instruments;

public sealed class InstrumentCoordinateService(InstrumentRegistry instruments)
{
    public const int ReferenceWidth = 2560;
    public const int ReferenceHeight = 1440;
    public const int ReferenceStrikeY = 1230;
    private static readonly int[] LaneX = [598, 826, 1052, 1280, 1508, 1734, 1960];
    private static readonly string[] Syllables = ["do", "re", "mi", "fa", "so", "la", "ti"];

    public static int ReferenceLaneX(InstrumentLane lane) => LaneX[(int)lane];

    public static AnchoredRect ReferenceROI(int x, int y, int width, int height) =>
        new((double)x / ReferenceWidth, (double)y / ReferenceHeight, (double)width / ReferenceWidth,
            (double)height / ReferenceHeight, AnchorMode.BottomCenter16x9);

    public bool TryGetNoteCoordinate(string instrumentId, string label, Size clientSize, out Point point)
    {
        point = default;
        if (!instruments.TryGetProfile(instrumentId, out var instrument) || string.IsNullOrWhiteSpace(label))
            return false;

        string name = label.Trim();
        if (name.StartsWith("key_", StringComparison.OrdinalIgnoreCase))
            name = name[4..];
        for (int i = 0; i < LaneX.Length; i++)
        {
            if (!name.Equals(((InstrumentLane)i).ToString(), StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(instrument.LaneLabels[i], StringComparison.OrdinalIgnoreCase) &&
                !name.Equals((i + 1).ToString(), StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(Syllables[i], StringComparison.OrdinalIgnoreCase))
                continue;
            var bounds = CoordinateMapper.ToClientPixels(ReferenceROI(LaneX[i], ReferenceStrikeY, 1, 1), clientSize);
            if (bounds.IsEmpty)
                return false;
            point = bounds.Location;
            return true;
        }
        return false;
    }
}
