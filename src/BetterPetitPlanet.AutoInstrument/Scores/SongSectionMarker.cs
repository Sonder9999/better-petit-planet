namespace BetterPetitPlanet.AutoInstrument.Scores;

public enum SongSectionType { Intro, Verse, Chorus, Bridge, Outro }

public sealed record SongSectionMarker(SongSectionType Type, int NoteIndex, int TimeMs, double Progress,
    string? Label = null, int? Occurrence = null)
{
    public string LocalizationKey => $"AutoInstrument.Section.{Type}";
}
