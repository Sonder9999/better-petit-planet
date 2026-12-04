namespace BetterPetitPlanet.GameTask.Music.Model;

public sealed record MusicHeldInputSnapshot(string Key, long LeaseId, string ReleaseState);

public sealed record MusicSessionSnapshot(
    string SessionId, string State, double PositionMs, double DurationMs,
    double PlaybackSpeed, double HostMonotonicMs,
    bool AutomaticPlaybackEnabled, long Revision, string[] ActiveKeys,
    MusicHeldInputSnapshot[]? HeldInputs = null);
