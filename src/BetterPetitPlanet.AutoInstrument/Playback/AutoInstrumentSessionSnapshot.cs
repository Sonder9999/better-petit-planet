namespace BetterPetitPlanet.AutoInstrument.Playback;

public enum AutoInstrumentPlaybackPhase { Empty, Ready, Preparing, Playing, Paused, Stopped, Completed }

public enum AutoInstrumentStatusCode
{
    Empty, Ready, Playing, Paused, Stopped, Completed, WaitingForWindow, WaitingForCapture,
    WaitingForInstrument, InstrumentMismatch, TemplatesUnavailable, InputBusy, InputRejected,
    ReadinessTimeout, EmergencyStopped, Cancelled, Faulted
}

public sealed record AutoInstrumentSessionSnapshot(Guid SessionId, long Revision, AutoInstrumentPlaybackPhase Phase,
    AutoInstrumentStatusCode Status, double PositionMs, int DurationMs, double Speed, long Timestamp,
    bool AutomaticPlayback, ulong ActiveLanes, string? InstrumentId)
{
    public string LocalizationKey => $"AutoInstrument.Status.{Status}";
}
