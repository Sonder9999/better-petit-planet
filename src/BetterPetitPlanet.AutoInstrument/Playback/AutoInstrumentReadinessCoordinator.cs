using BetterPetitPlanet.AutoInstrument.Instruments;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;

namespace BetterPetitPlanet.AutoInstrument.Playback;

public sealed class AutoInstrumentReadinessCoordinator(IGameWindowMonitor windows, InstrumentDetector detector,
    IInputActivityMonitor activity, IConfigService config, AutoInstrumentReadinessGate gate)
{
    private GameWindowSnapshot _previous;
    private long _sequence;
    private long _generation;

    internal void Reset()
    {
        _previous = default;
        _sequence = 0;
        _generation = detector.CurrentGeneration;
        gate.SetPlaying(false);
        gate.ObserveTarget(default, _generation);
    }

    internal void Probe()
    {
        var window = windows.GetSnapshot();
        long generation = detector.CurrentGeneration;
        if (generation != _generation || !_previous.HasSameClientGeometry(window) ||
            window.AcceptsInput != _previous.AcceptsInput)
            _sequence = 0;

        _generation = generation;
        _previous = window;
        gate.ObserveTarget(window, generation);
        if (!window.AcceptsInput)
            return;

        var detection = detector.Detect(window, _sequence);
        if (detector.CurrentGeneration != generation)
            return;
        if (detection is not null)
            _sequence = detection.Frame.FrameSeq;

        Span<ushort> keys = stackalloc ushort[7];
        var bindings = config.Config.GameKeys;
        for (int i = 0; i < keys.Length; i++)
            keys[i] = bindings.Resolve(InstrumentRegistry.GetAction((InstrumentLane)i));

        gate.Observe(window, generation, detection, activity.ReadHeldKeys(window, keys));
    }

    internal InstrumentReadiness Check(string? instrument) => gate.Check(instrument, detector.CurrentGeneration);
    internal void SetPlaying(bool playing) => gate.SetPlaying(playing);
}
