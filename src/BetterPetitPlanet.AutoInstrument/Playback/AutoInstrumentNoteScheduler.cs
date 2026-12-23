using BetterPetitPlanet.AutoInstrument.Instruments;
using BetterPetitPlanet.AutoInstrument.Rendering;
using BetterPetitPlanet.AutoInstrument.Scores;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.Core.Process;
using BetterPetitPlanet.Input;

namespace BetterPetitPlanet.AutoInstrument.Playback;

/// <summary>Consumes sorted starts once per traversal. InputArbiter owns each acknowledged key until release.</summary>
internal sealed class AutoInstrumentNoteScheduler
{
    private readonly HeldNote[] _held = new HeldNote[7];
    private InstrumentChartIndex? _chart;
    private int _next;
    private int _mouseHeldLane = -1;
    private double _mouseHeldX;
    private double _mouseHeldY;

    public ulong ActiveLanes { get; private set; }

    public void Load(InstrumentChartIndex chart, double positionMs)
    {
        _chart = chart;
        Seek(positionMs);
    }

    public void Seek(double positionMs)
    {
        ClearHeld();
        _next = _chart?.FindFirstAtOrAfter(positionMs) ?? 0;
    }

    public void ClearHeld()
    {
        Array.Clear(_held);
        ActiveLanes = 0;
        _mouseHeldLane = -1;
    }

    public bool Advance(double positionMs, double speed, TimeSpan lateTolerance, ulong manualLanes, IInputArbiter input,
        InputLease lease, Guid sessionId, long revision, long now, List<InstrumentHitEvent> hits) =>
        Advance(positionMs, speed, lateTolerance, manualLanes, InstrumentInputMode.Keyboard, default, null, null,
            input, lease, sessionId, revision, now, hits);

    public bool Advance(double positionMs, double speed, TimeSpan lateTolerance, ulong manualLanes,
        InstrumentInputMode inputMode, in GameWindowSnapshot window, InstrumentCoordinateService? coordinates,
        string? instrumentId, IInputArbiter input, InputLease lease, Guid sessionId, long revision, long now,
        List<InstrumentHitEvent> hits)
    {
        if (_chart is null)
            return true;

        return inputMode == InstrumentInputMode.Mouse && coordinates is not null && !string.IsNullOrEmpty(instrumentId)
            ? AdvanceMouse(positionMs, speed, lateTolerance, manualLanes, window, coordinates, instrumentId, input, lease,
                sessionId, revision, now, hits)
            : AdvanceKeyboard(positionMs, speed, lateTolerance, manualLanes, input, lease, sessionId, revision, now, hits);
    }

    private bool AdvanceKeyboard(double positionMs, double speed, TimeSpan lateTolerance, ulong manualLanes,
        IInputArbiter input, InputLease lease, Guid sessionId, long revision, long now, List<InstrumentHitEvent> hits)
    {
        var notes = _chart!.Timeline.Events;
        Span<int> starts = stackalloc int[_held.Length];
        Span<GameActionTransition> transitions = stackalloc GameActionTransition[_held.Length * 2];
        // Each batch represents one score timestamp. Repeated lanes are released before their next onset.
        do
        {
            starts.Fill(-1);
            if (_next < notes.Count && notes[_next].TimeMs <= positionMs)
            {
                int onsetMs = notes[_next].TimeMs;
                do
                {
                    int index = _next++;
                    var note = notes[index];
                    int lane = (int)note.Lane;
                    if ((manualLanes & (1UL << lane)) == 0 &&
                        (note.Kind == PerformanceNoteKind.Tap
                            ? (positionMs - onsetMs) / speed <= lateTolerance.TotalMilliseconds
                            : note.EndMs > positionMs))
                    {
                        starts[lane] = index;
                    }
                }
                while (_next < notes.Count && notes[_next].TimeMs == onsetMs);
            }

            ulong releaseMask = 0;
            int count = 0;
            for (int i = 0; i < _held.Length; i++)
            {
                ulong laneBit = 1UL << i;
                if ((ActiveLanes & laneBit) == 0 || (manualLanes & laneBit) != 0 ||
                    (_held[i].EndMs > positionMs && starts[i] < 0))
                    continue;
                releaseMask |= laneBit;
                transitions[count++] = new(InstrumentRegistry.GetAction((InstrumentLane)i), false);
            }

            for (int i = 0; i < starts.Length; i++)
                if (starts[i] >= 0)
                    transitions[count++] = new(InstrumentRegistry.GetAction((InstrumentLane)i), true);

            if (count == 0)
                continue;
            if (!input.ApplyActions(lease, transitions[..count]))
                return false;

            ActiveLanes &= ~releaseMask;
            for (int i = 0; i < _held.Length; i++)
            {
                var lane = (InstrumentLane)i;
                if ((releaseMask & (1UL << i)) != 0 && _held[i].IsHold)
                    hits.Add(new(sessionId, revision, lane, now, InstrumentHitKind.HoldRelease));
                if (starts[i] < 0)
                    continue;

                var note = notes[starts[i]];
                bool hold = note.Kind == PerformanceNoteKind.Hold;
                // Keep a late tap down for an observable interval unless the lane retriggers first.
                _held[i] = new(hold ? note.EndMs : Math.Max(note.EndMs, positionMs + 8 * speed), hold);
                ActiveLanes |= 1UL << i;
                hits.Add(new(sessionId, revision, lane, now, InstrumentHitKind.Press));
            }
        }
        while (_next < notes.Count && notes[_next].TimeMs <= positionMs);

        return true;
    }

    private bool AdvanceMouse(double positionMs, double speed, TimeSpan lateTolerance, ulong manualLanes,
        in GameWindowSnapshot window, InstrumentCoordinateService coordinates, string instrumentId,
        IInputArbiter input, InputLease lease, Guid sessionId, long revision, long now, List<InstrumentHitEvent> hits)
    {
        var notes = _chart!.Timeline.Events;
        var client = window.ClientScreenRect;
        if (client.Width <= 1 || client.Height <= 1)
            return false;

        Span<int> starts = stackalloc int[_held.Length];
        do
        {
            starts.Fill(-1);
            int startCount = 0;
            if (_next < notes.Count && notes[_next].TimeMs <= positionMs)
            {
                int onsetMs = notes[_next].TimeMs;
                do
                {
                    int index = _next++;
                    var note = notes[index];
                    int lane = (int)note.Lane;
                    if ((manualLanes & (1UL << lane)) == 0 &&
                        (note.Kind == PerformanceNoteKind.Tap
                            ? (positionMs - onsetMs) / speed <= lateTolerance.TotalMilliseconds
                            : note.EndMs > positionMs))
                    {
                        starts[lane] = index;
                        startCount++;
                    }
                }
                while (_next < notes.Count && notes[_next].TimeMs == onsetMs);
            }

            // Release any finished or preempted mouse hold before triggering the next note.
            if (_mouseHeldLane >= 0)
            {
                bool shouldRelease = _held[_mouseHeldLane].EndMs <= positionMs || startCount > 0;
                if (shouldRelease)
                {
                    if (!input.PostLeftUpNormalized(lease, _mouseHeldX, _mouseHeldY))
                        return false;
                    var releasedLane = (InstrumentLane)_mouseHeldLane;
                    if (_held[_mouseHeldLane].IsHold)
                        hits.Add(new(sessionId, revision, releasedLane, now, InstrumentHitKind.HoldRelease));
                    ActiveLanes &= ~(1UL << _mouseHeldLane);
                    _mouseHeldLane = -1;
                }
            }

            // Expire visual tap-hold flags for lanes clicked in previous frames.
            for (int i = 0; i < _held.Length; i++)
            {
                if (i == _mouseHeldLane)
                    continue;
                if ((ActiveLanes & (1UL << i)) != 0 && _held[i].EndMs <= positionMs)
                    ActiveLanes &= ~(1UL << i);
            }

            if (startCount == 0)
                continue;

            // Mouse can only click sequentially; hold the last hold-note if present.
            int holdCandidate = -1;
            for (int i = 0; i < starts.Length; i++)
            {
                if (starts[i] < 0)
                    continue;
                var note = notes[starts[i]];
                if (note.Kind == PerformanceNoteKind.Hold && startCount == 1)
                    holdCandidate = i;
            }

            for (int i = 0; i < starts.Length; i++)
            {
                if (starts[i] < 0)
                    continue;

                var lane = (InstrumentLane)i;
                if (!coordinates.TryGetNoteCoordinate(instrumentId, lane.ToString(), client.Size, out var local))
                    continue;

                double nx = Math.Clamp((double)local.X / (client.Width - 1), 0.0, 1.0);
                double ny = Math.Clamp((double)local.Y / (client.Height - 1), 0.0, 1.0);
                var note = notes[starts[i]];
                if (i == holdCandidate)
                {
                    if (!input.PostLeftDownNormalized(lease, nx, ny))
                        return false;
                    _mouseHeldLane = i;
                    _mouseHeldX = nx;
                    _mouseHeldY = ny;
                    _held[i] = new(note.EndMs, true);
                }
                else
                {
                    if (!input.PostLeftClickNormalized(lease, nx, ny))
                        return false;
                    _held[i] = new(Math.Max(note.EndMs, positionMs + 60 * speed), false);
                }

                ActiveLanes |= 1UL << i;
                hits.Add(new(sessionId, revision, lane, now, InstrumentHitKind.Press));
            }
        }
        while (_next < notes.Count && notes[_next].TimeMs <= positionMs);

        return true;
    }

    private readonly record struct HeldNote(double EndMs, bool IsHold);
}
