namespace BetterPetitPlanet.AutoInstrument.Instruments;

public enum InstrumentLifecycleState { Idle, Probing, Confirmed, Active, Lost }

public sealed class InstrumentStateMachine
{
    private readonly int _requiredSuccesses;
    private readonly int _allowedMisses;
    private string? _candidate;
    private int _successes;
    private int _misses;
    private long _sequence;
    private long _generation;
    private bool _playing;

    public InstrumentStateMachine(int requiredSuccesses = 2, int allowedMisses = 2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requiredSuccesses, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(allowedMisses);
        _requiredSuccesses = requiredSuccesses;
        _allowedMisses = allowedMisses;
    }

    public InstrumentLifecycleState State { get; private set; }
    public string? InstrumentId { get; private set; }
    public long VerifiedTimestamp { get; private set; }

    public void BeginProbe(long generation)
    {
        _generation = generation;
        _sequence = 0;
        _misses = _successes = 0;
        _candidate = InstrumentId = null;
        VerifiedTimestamp = 0;
        State = InstrumentLifecycleState.Probing;
    }

    public void Report(InstrumentDetection detection)
    {
        if (State == InstrumentLifecycleState.Idle || detection.Frame.Generation < _generation)
            return;
        if (detection.Frame.Generation != _generation)
            BeginProbe(detection.Frame.Generation);
        if (detection.Frame.FrameSeq <= _sequence)
            return;
        _sequence = detection.Frame.FrameSeq;

        if (detection.Code != InstrumentDetectionCode.Confirmed || detection.InstrumentId is not { } instrument)
        {
            _candidate = null;
            _successes = 0;
            if (++_misses > _allowedMisses)
                Invalidate();
            return;
        }

        _misses = 0;
        if (InstrumentId is not null && InstrumentId != instrument)
            Invalidate();
        if (_candidate != instrument)
        {
            _candidate = instrument;
            _successes = 0;
        }

        if (InstrumentId == instrument || ++_successes >= _requiredSuccesses)
        {
            InstrumentId = instrument;
            VerifiedTimestamp = detection.Frame.CapturedTimestamp;
            State = _playing ? InstrumentLifecycleState.Active : InstrumentLifecycleState.Confirmed;
        }
    }

    public void SetPlaying(bool playing)
    {
        _playing = playing;
        if (InstrumentId is not null)
            State = playing ? InstrumentLifecycleState.Active : InstrumentLifecycleState.Confirmed;
    }

    public void Invalidate()
    {
        InstrumentId = _candidate = null;
        VerifiedTimestamp = 0;
        _successes = 0;
        if (State != InstrumentLifecycleState.Idle)
            State = InstrumentLifecycleState.Lost;
    }
}
