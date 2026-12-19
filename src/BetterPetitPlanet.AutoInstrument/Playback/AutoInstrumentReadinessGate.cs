using BetterPetitPlanet.AutoInstrument.Instruments;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Process;

namespace BetterPetitPlanet.AutoInstrument.Playback;

public readonly record struct InstrumentReadiness(AutoInstrumentStatusCode Code, GameWindowSnapshot Window,
    long Generation, string? InstrumentId = null, ulong ManualLanes = 0)
{
    public bool IsReady => Code == AutoInstrumentStatusCode.Ready;
}

public sealed class AutoInstrumentReadinessGate
{
    private readonly InstrumentRegistry _instruments;
    private readonly TimeProvider _clock;
    private readonly AutoInstrumentPlaybackOptions _options;
    private readonly InstrumentStateMachine _state = new();
    private readonly object _gate = new();
    private GameWindowSnapshot _window;
    private long _generation;
    private long _lastProbe;
    private InstrumentDetectionCode? _lastDetection;
    private ulong _manualLanes;

    public AutoInstrumentReadinessGate(InstrumentRegistry instruments, TimeProvider clock,
        AutoInstrumentPlaybackOptions options)
    {
        _instruments = instruments;
        _clock = clock;
        _options = options;
    }

    internal void ObserveTarget(in GameWindowSnapshot window, long generation)
    {
        lock (_gate)
        {
            if (generation != _generation || !_window.HasSameClientGeometry(window) ||
                _window.AcceptsInput != window.AcceptsInput)
            {
                _state.BeginProbe(generation);
                _lastDetection = null;
                _manualLanes = 0;
            }
            _window = window;
            _generation = generation;
            _lastProbe = _clock.GetTimestamp();
        }
    }

    internal void Observe(in GameWindowSnapshot window, long generation, InstrumentDetection? detection, ulong manualLanes)
    {
        lock (_gate)
        {
            if (!_window.HasSameClientGeometry(window) || !_window.AcceptsInput || generation != _generation)
                return;
            _manualLanes = manualLanes;
            if (detection is null)
                return;
            _lastDetection = detection.Code;
            _state.Report(detection);
            if (detection.Code == InstrumentDetectionCode.TemplatesUnavailable)
                _state.Invalidate();
        }
    }

    internal InstrumentReadiness Check(string? expectedInstrument, long captureGeneration)
    {
        lock (_gate)
        {
            var status = GetStatus(expectedInstrument, captureGeneration);
            return new(status, _window, _generation, _state.InstrumentId, _manualLanes);
        }
    }

    internal void SetPlaying(bool playing)
    {
        lock (_gate)
            _state.SetPlaying(playing);
    }

    private AutoInstrumentStatusCode GetStatus(string? expectedInstrument, long captureGeneration)
    {
        if (!_window.AcceptsInput)
            return AutoInstrumentStatusCode.WaitingForWindow;
        if (_generation != captureGeneration || _lastDetection is null ||
            _clock.GetElapsedTime(_lastProbe) > _options.DetectionMaxAge)
            return AutoInstrumentStatusCode.WaitingForCapture;
        if (_lastDetection == InstrumentDetectionCode.TemplatesUnavailable)
            return AutoInstrumentStatusCode.TemplatesUnavailable;
        if (_state.InstrumentId is not { } instrument)
            return AutoInstrumentStatusCode.WaitingForInstrument;
        if (_clock.GetElapsedTime(_state.VerifiedTimestamp) > _options.DetectionMaxAge)
            return AutoInstrumentStatusCode.WaitingForCapture;
        if (!AutoInstrumentLibraryService.IsUniversalInstrument(expectedInstrument) &&
            (!_instruments.TryGetProfile(expectedInstrument, out var profile) || profile.Id != instrument))
            return AutoInstrumentStatusCode.InstrumentMismatch;
        return AutoInstrumentStatusCode.Ready;
    }
}
