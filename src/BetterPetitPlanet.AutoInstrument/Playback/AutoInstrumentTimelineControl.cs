using BetterPetitPlanet.AutoInstrument.Scores;

namespace BetterPetitPlanet.AutoInstrument.Playback;

/// <summary>Playback commands share the same readiness and input-lease path, including resume after seeking.</summary>
public sealed class AutoInstrumentTimelineControl(AutoInstrumentSessionCoordinator session)
{
    public AutoInstrumentSessionSnapshot Snapshot => session.Snapshot;

    /// <param name="score">The normalized chart for this session.</param>
    /// <param name="startPositionMs">An optional chart position. Omit it to use the configured count-in.</param>
    /// <param name="cancellationToken">Cancels the active run, including after playback has started.</param>
    public Task<AutoInstrumentStatusCode> StartAsync(PerformanceTimeline score, double? startPositionMs = null,
        CancellationToken cancellationToken = default) => session.StartAsync(score, startPositionMs, cancellationToken);

    public Task PauseAsync() => session.PauseAsync();
    public Task ResumeAsync() => session.ResumeAsync();
    public Task StopAsync() => session.StopAsync();
    public Task SetSpeedAsync(double speed) => session.SetSpeedAsync(speed);
    public Task SeekAsync(double positionMs, bool resume = false) => session.SeekAsync(positionMs, resume);
    public Task SeekAsync(SongSectionMarker marker, bool resume = false) => SeekAsync(marker.TimeMs, resume);
}
