using BetterPetitPlanet.AutoInstrument.Instruments;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;

namespace BetterPetitPlanet.AutoInstrument.Playback;

public sealed class AutoInstrumentPlaybackService : IDisposable
{
    internal const string OwnerId = "AutoInstrument";
    private readonly TimeProvider _clockSource;
    private readonly AutoInstrumentSessionClock _clock;
    private readonly IInputArbiter _input;
    private readonly AutoInstrumentPlaybackOptions _options;
    private readonly InstrumentCoordinateService? _coordinates;
    private readonly AutoInstrumentNoteScheduler _scheduler = new();
    private readonly object _gate = new();
    private Guid _sessionId;
    private long _revision;
    private long _requestedAt;
    private long _leaseRenewedAt;
    private long _targetGeneration;
    private GameWindowSnapshot _target;
    private string? _instrument;
    private AutoInstrumentPlaybackPhase _phase;
    private AutoInstrumentStatusCode _status;
    private InputLease? _lease;
    private int _duration;
    private bool _automatic;
    private InstrumentInputMode _inputMode;
    private bool _autoPauseOnFocusLost = true;
    private bool _disposed;

    public AutoInstrumentPlaybackService(IInputArbiter input, TimeProvider clock, AutoInstrumentPlaybackOptions options,
        InstrumentCoordinateService? coordinates = null)
    {
        options.Validate();
        _input = input;
        _clockSource = clock;
        _clock = new(clock);
        _options = options;
        _coordinates = coordinates;
        _input.EmergencyStopTriggered += OnEmergencyStop;
    }

    public AutoInstrumentSessionSnapshot Snapshot
    {
        get { lock (_gate) return CaptureSnapshot(); }
    }

    internal void Load(InstrumentChartIndex chart, AutoInstrumentConfig config, double? startPositionMs)
    {
        if (startPositionMs is { } start && !double.IsFinite(start))
            throw new ArgumentOutOfRangeException(nameof(startPositionMs));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ReleaseLease();
            _clock.Pause();
            _clock.SetSpeed(double.IsFinite(config.PlaybackSpeed) ? Math.Clamp(config.PlaybackSpeed, 0.25, 3.0) : 1);
            _duration = chart.Timeline.TotalDurationMs;
            double preparationMs = Math.Clamp(config.PreparationMs, 0, 8000);
            _clock.Seek(startPositionMs.HasValue ? Math.Clamp(startPositionMs.Value, 0, _duration) :
                -preparationMs);
            _scheduler.Load(chart, _clock.PositionMs);
            _sessionId = Guid.NewGuid();
            _instrument = null;
            _automatic = config.AutomaticPlaybackEnabled;
            _inputMode = config.InputMode;
            _autoPauseOnFocusLost = config.AutoPauseOnFocusLost;
            Transition(AutoInstrumentPlaybackPhase.Ready, AutoInstrumentStatusCode.Ready);
        }
    }

    internal void RequestStart()
    {
        lock (_gate)
        {
            if (_phase is not (AutoInstrumentPlaybackPhase.Ready or AutoInstrumentPlaybackPhase.Paused))
                return;

            if (_input.IsAdmissionFrozen)
                Stop(AutoInstrumentStatusCode.EmergencyStopped);
            else
            {
                _requestedAt = _clockSource.GetTimestamp();
                Transition(AutoInstrumentPlaybackPhase.Preparing, AutoInstrumentStatusCode.WaitingForCapture);
            }
        }
    }

    public void Pause()
    {
        lock (_gate)
            if (_phase is AutoInstrumentPlaybackPhase.Playing or AutoInstrumentPlaybackPhase.Preparing)
                PauseCore(AutoInstrumentStatusCode.Paused);
    }

    public void Seek(double positionMs)
    {
        if (!double.IsFinite(positionMs))
            throw new ArgumentOutOfRangeException(nameof(positionMs));
        lock (_gate)
        {
            if (_phase is AutoInstrumentPlaybackPhase.Empty or AutoInstrumentPlaybackPhase.Stopped or AutoInstrumentPlaybackPhase.Completed)
                return;

            PauseCore(AutoInstrumentStatusCode.Paused);
            _clock.Seek(Math.Clamp(positionMs, 0, _duration));
            _scheduler.Seek(_clock.PositionMs);
            _revision++;
        }
    }

    public void SetSpeed(double speed)
    {
        lock (_gate)
        {
            _clock.SetSpeed(speed);
            _revision++;
        }
    }

    internal void UpdateRuntimeOptions(AutoInstrumentConfig config)
    {
        lock (_gate)
        {
            _inputMode = config.InputMode;
            _autoPauseOnFocusLost = config.AutoPauseOnFocusLost;
        }
    }

    internal bool IsTerminal
    {
        get { lock (_gate) return _phase is AutoInstrumentPlaybackPhase.Stopped or AutoInstrumentPlaybackPhase.Completed; }
    }

    internal void Stop(AutoInstrumentStatusCode status = AutoInstrumentStatusCode.Stopped)
    {
        lock (_gate)
        {
            if (_phase is AutoInstrumentPlaybackPhase.Empty or AutoInstrumentPlaybackPhase.Stopped or AutoInstrumentPlaybackPhase.Completed)
                return;
            _clock.Pause();
            ReleaseLease();
            Transition(AutoInstrumentPlaybackPhase.Stopped, status);
        }
    }

    internal AutoInstrumentSessionSnapshot Advance(in InstrumentReadiness readiness, List<InstrumentHitEvent> hits)
    {
        lock (_gate)
        {
            if (_disposed || _phase is AutoInstrumentPlaybackPhase.Empty or AutoInstrumentPlaybackPhase.Stopped or AutoInstrumentPlaybackPhase.Completed)
                return CaptureSnapshot();

            if (_input.IsAdmissionFrozen)
            {
                Stop(AutoInstrumentStatusCode.EmergencyStopped);
                return CaptureSnapshot();
            }

            if (_phase == AutoInstrumentPlaybackPhase.Preparing)
                TryStart(readiness);
            if (_phase != AutoInstrumentPlaybackPhase.Playing)
                return CaptureSnapshot();

            bool windowOk = readiness.IsReady && readiness.Window.HasSameClientGeometry(_target) &&
                readiness.Generation == _targetGeneration && readiness.InstrumentId == _instrument;
            if (!windowOk)
            {
                bool allowUnfocusedContinue = !_autoPauseOnFocusLost &&
                    (!_automatic || _inputMode == InstrumentInputMode.Mouse) &&
                    readiness.Code == AutoInstrumentStatusCode.WaitingForWindow &&
                    readiness.Window.CanCapture && readiness.Window.HasSameClientGeometry(_target);
                if (!allowUnfocusedContinue)
                {
                    PauseCore(readiness.IsReady ? AutoInstrumentStatusCode.WaitingForInstrument : readiness.Code);
                    return CaptureSnapshot();
                }
            }

            long now = _clockSource.GetTimestamp();
            double position = _clock.PositionAt(now);
            if (_lease is not null)
            {
                if (_clockSource.GetElapsedTime(_leaseRenewedAt, now) >= _options.LeaseRenewInterval)
                {
                    if (!_input.TryRenew(_lease, _options.LeaseDuration))
                    {
                        PauseCore(_input.IsAdmissionFrozen ? AutoInstrumentStatusCode.EmergencyStopped : AutoInstrumentStatusCode.InputRejected);
                        return CaptureSnapshot();
                    }
                    _leaseRenewedAt = now;
                }

                if (!_scheduler.Advance(position, _clock.Speed, _options.LateNoteTolerance, readiness.ManualLanes,
                    _inputMode, readiness.Window, _coordinates, _instrument,
                    _input, _lease, _sessionId, _revision, now, hits))
                {
                    // Preserve the playhead for a deliberate resume after an input rejection.
                    PauseCore(_input.IsAdmissionFrozen ? AutoInstrumentStatusCode.EmergencyStopped : AutoInstrumentStatusCode.InputRejected);
                    return CaptureSnapshot();
                }
            }

            if (position >= _duration && _scheduler.ActiveLanes == 0)
            {
                ReleaseLease();
                _clock.Pause();
                _clock.Seek(_duration);
                Transition(AutoInstrumentPlaybackPhase.Completed, AutoInstrumentStatusCode.Completed);
            }
            return CaptureSnapshot();
        }
    }

    private void TryStart(in InstrumentReadiness readiness)
    {
        long now = _clockSource.GetTimestamp();
        if (_clockSource.GetElapsedTime(_requestedAt, now) >= _options.ReadinessTimeout)
        {
            Stop(AutoInstrumentStatusCode.ReadinessTimeout);
            return;
        }
        if (!readiness.IsReady)
        {
            _status = readiness.Code;
            return;
        }

        if (_automatic)
        {
            bool backgroundMouse = _inputMode == InstrumentInputMode.Mouse && !_autoPauseOnFocusLost;
            _lease = backgroundMouse
                ? _input.TryAcquireBackground(OwnerId, InputPriority.NormalAction, _options.LeaseDuration, readiness.Window)
                : _input.TryAcquire(OwnerId, InputPriority.NormalAction, _options.LeaseDuration, readiness.Window);
            if (_lease is null)
            {
                _status = AutoInstrumentStatusCode.InputBusy;
                return;
            }
        }

        _target = readiness.Window;
        _targetGeneration = readiness.Generation;
        _instrument = readiness.InstrumentId;
        _leaseRenewedAt = now;
        _clock.Start();
        Transition(AutoInstrumentPlaybackPhase.Playing, AutoInstrumentStatusCode.Playing);
    }

    private void PauseCore(AutoInstrumentStatusCode status)
    {
        if (status == AutoInstrumentStatusCode.EmergencyStopped)
        {
            Stop(status);
            return;
        }
        _clock.Pause();
        ReleaseLease();
        Transition(AutoInstrumentPlaybackPhase.Paused, status);
    }

    private void ReleaseLease()
    {
        var lease = _lease;
        _lease = null;
        _scheduler.ClearHeld();
        lease?.Dispose();
    }

    private AutoInstrumentSessionSnapshot CaptureSnapshot()
    {
        long now = _clockSource.GetTimestamp();
        return new(_sessionId, _revision, _phase, _status, Math.Min(_duration, _clock.PositionAt(now)),
            _duration, _clock.Speed, now, _automatic, _scheduler.ActiveLanes, _instrument);
    }

    private void Transition(AutoInstrumentPlaybackPhase phase, AutoInstrumentStatusCode status)
    {
        _phase = phase;
        _status = status;
        _revision++;
    }

    private void OnEmergencyStop(object? sender, EventArgs args) => Stop(AutoInstrumentStatusCode.EmergencyStopped);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _input.EmergencyStopTriggered -= OnEmergencyStop;
            Stop();
        }
    }
}
