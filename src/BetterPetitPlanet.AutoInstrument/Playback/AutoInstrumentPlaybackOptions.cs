namespace BetterPetitPlanet.AutoInstrument.Playback;

public sealed record AutoInstrumentPlaybackOptions
{
    public TimeSpan SchedulerInterval { get; init; } = TimeSpan.FromMilliseconds(5);
    public TimeSpan ProbeInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan SnapshotInterval { get; init; } = TimeSpan.FromMilliseconds(33);
    public TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan DetectionMaxAge { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan CountIn { get; init; } = TimeSpan.FromMilliseconds(1500);
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan LeaseRenewInterval { get; init; } = TimeSpan.FromMilliseconds(75);
    public TimeSpan LateNoteTolerance { get; init; } = TimeSpan.FromMilliseconds(35);

    internal void Validate()
    {
        if (SchedulerInterval <= TimeSpan.Zero || ProbeInterval <= TimeSpan.Zero || SnapshotInterval <= TimeSpan.Zero ||
            LeaseRenewInterval <= TimeSpan.Zero || LeaseDuration <= LeaseRenewInterval || LeaseRenewInterval < SchedulerInterval ||
            ReadinessTimeout <= TimeSpan.Zero || DetectionMaxAge <= ProbeInterval ||
            CountIn < TimeSpan.Zero || LateNoteTolerance < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(AutoInstrumentPlaybackOptions));
    }
}
