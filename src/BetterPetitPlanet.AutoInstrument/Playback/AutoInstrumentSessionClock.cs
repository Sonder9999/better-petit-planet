namespace BetterPetitPlanet.AutoInstrument.Playback;

public sealed class AutoInstrumentSessionClock(TimeProvider clock)
{
    private long _anchor;
    private double _positionMs;

    public bool IsRunning { get; private set; }
    public double Speed { get; private set; } = 1;
    public double PositionMs => PositionAt(clock.GetTimestamp());

    internal double PositionAt(long timestamp) => _positionMs +
        (IsRunning ? clock.GetElapsedTime(_anchor, timestamp).TotalMilliseconds * Speed : 0);

    public void Start()
    {
        if (IsRunning)
            return;
        _anchor = clock.GetTimestamp();
        IsRunning = true;
    }

    public void Pause()
    {
        _positionMs = PositionMs;
        IsRunning = false;
    }

    public void Seek(double positionMs)
    {
        if (!double.IsFinite(positionMs))
            throw new ArgumentOutOfRangeException(nameof(positionMs));
        _positionMs = positionMs;
        _anchor = clock.GetTimestamp();
    }

    public void SetSpeed(double speed)
    {
        if (!double.IsFinite(speed) || speed is < 0.2 or > 5)
            throw new ArgumentOutOfRangeException(nameof(speed));
        long now = clock.GetTimestamp();
        _positionMs = PositionAt(now);
        _anchor = now;
        Speed = speed;
    }
}
