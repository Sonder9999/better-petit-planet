using BetterPetitPlanet.AutoInstrument.Playback;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.AutoInstrument.Rendering;

public sealed record InstrumentRenderSnapshot(AutoInstrumentSessionSnapshot Session, GameWindowSnapshot Window,
    InstrumentChartIndex Chart, InstrumentRenderStyle Style, ulong ManualLanes)
{
    public bool IsAnimating => Session.Phase == AutoInstrumentPlaybackPhase.Playing;

    public double GetDisplayTimeMs(long timestamp, TimeProvider clock)
    {
        double position = Session.PositionMs;
        if (IsAnimating && timestamp > Session.Timestamp)
            position = Math.Min(Session.DurationMs,
                position + clock.GetElapsedTime(Session.Timestamp, timestamp).TotalMilliseconds * Session.Speed);
        return position + Style.VisualOffsetMs;
    }
}

public enum InstrumentHitKind { Press, HoldRelease, Manual }

public readonly record struct InstrumentHitEvent(Guid SessionId, long Revision, InstrumentLane Lane,
    long Timestamp, InstrumentHitKind Kind);
