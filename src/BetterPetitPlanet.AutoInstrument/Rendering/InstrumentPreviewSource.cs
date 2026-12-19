using System.Diagnostics;
using BetterPetitPlanet.AutoInstrument.Playback;
using BetterPetitPlanet.AutoInstrument.Scores;

namespace BetterPetitPlanet.AutoInstrument.Rendering;

/// <summary>
/// Strictly isolated synthetic preview data source for in-app skin preview.
/// Never touches input arbiters, keyboard hooks, or game windows.
/// </summary>
public sealed class InstrumentPreviewSource : IDisposable
{
    public const string TitleLocalizationKey = "AutoInstrument.Preview.DemoTitle";

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly List<InstrumentHitEvent> _activeHits = [];
    private long _anchorTimestamp;
    private double _positionOffsetMs;
    private double _lastPositionMs;
    private long _revision = 1;
    private bool _isPlaying = true;
    private bool _disposed;

    public InstrumentPreviewSource(TimeProvider? clock = null, double loopDurationMs = 8600.0)
    {
        _clock = clock ?? TimeProvider.System;
        LoopDurationMs = Math.Max(4000.0, loopDurationMs);
        Timeline = CreateSyntheticDemoTimeline((int)LoopDurationMs);
        ChartIndex = new InstrumentChartIndex(Timeline);
        _anchorTimestamp = _clock.GetTimestamp();
        _positionOffsetMs = 2650.0;
        _lastPositionMs = _positionOffsetMs;
    }

    public PerformanceTimeline Timeline { get; }
    public InstrumentChartIndex ChartIndex { get; }
    public double LoopDurationMs { get; }
    public double PlaybackSpeed { get; set; } = 1.0;

    public bool IsPlaying
    {
        get { lock (_gate) return _isPlaying; }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _isPlaying)
                return;
            _anchorTimestamp = _clock.GetTimestamp();
            _isPlaying = true;
            _revision++;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (!_isPlaying)
                return;
            _positionOffsetMs = ComputePositionMs(_clock.GetTimestamp());
            _isPlaying = false;
            _revision++;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _positionOffsetMs = 2650.0;
            _lastPositionMs = _positionOffsetMs;
            _anchorTimestamp = _clock.GetTimestamp();
            _activeHits.Clear();
            _revision++;
        }
    }

    public void Seek(double positionMs)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _positionOffsetMs = Wrap(positionMs);
            _lastPositionMs = _positionOffsetMs;
            _anchorTimestamp = _clock.GetTimestamp();
            _activeHits.Clear();
            _revision++;
        }
    }

    public (InstrumentRenderSnapshot Snapshot, IReadOnlyList<InstrumentHitEvent> Hits) Capture(
        InstrumentRenderStyle style, double hitDurationMs = 900.0)
    {
        lock (_gate)
        {
            long now = _clock.GetTimestamp();
            double pos = ComputePositionMs(now);

            // Detect newly crossed note onsets (Tap & Hold) and Hold tail completions for hit bursts,
            // matching MusicEffectTimeline's onset + hold-tail burst behavior.
            if (_isPlaying)
            {
                bool wrapped = pos < _lastPositionMs;
                foreach (var note in Timeline.Events)
                {
                    if (Crossed(note.TimeMs, _lastPositionMs, pos, wrapped))
                        _activeHits.Add(new(_sessionId, _revision, note.Lane, now, InstrumentHitKind.Press));

                    if (note.Kind == PerformanceNoteKind.Hold && Crossed(note.EndMs, _lastPositionMs, pos, wrapped))
                        _activeHits.Add(new(_sessionId, _revision, note.Lane, now, InstrumentHitKind.HoldRelease));
                }
            }
            _lastPositionMs = pos;

            // Prune expired synthetic hit bursts.
            double maxAgeMs = Math.Max(280.0, hitDurationMs);
            for (int i = _activeHits.Count - 1; i >= 0; i--)
            {
                double age = _clock.GetElapsedTime(_activeHits[i].Timestamp, now).TotalMilliseconds;
                if (age < 0 || age > maxAgeMs)
                    _activeHits.RemoveAt(i);
            }

            ulong activeLanes = 0;
            foreach (var note in Timeline.Events)
            {
                if (note.Kind == PerformanceNoteKind.Hold)
                {
                    if (pos >= note.TimeMs && pos <= note.EndMs)
                        activeLanes |= 1UL << (int)note.Lane;
                }
                else
                {
                    if (pos >= note.TimeMs && pos <= note.TimeMs + 130.0)
                        activeLanes |= 1UL << (int)note.Lane;
                }
            }

            var session = new AutoInstrumentSessionSnapshot(
                _sessionId,
                _revision,
                _isPlaying ? AutoInstrumentPlaybackPhase.Playing : AutoInstrumentPlaybackPhase.Paused,
                _isPlaying ? AutoInstrumentStatusCode.Playing : AutoInstrumentStatusCode.Paused,
                pos,
                (int)LoopDurationMs,
                Math.Clamp(PlaybackSpeed, 0.25, 3.0),
                now,
                AutomaticPlayback: true,
                ActiveLanes: activeLanes,
                InstrumentId: "recorder");

            var renderSnapshot = new InstrumentRenderSnapshot(session, default, ChartIndex, style, 0);
            return (renderSnapshot, _activeHits.ToArray());
        }
    }

    private double ComputePositionMs(long now)
    {
        if (!_isPlaying)
            return Wrap(_positionOffsetMs);
        double elapsed = _clock.GetElapsedTime(_anchorTimestamp, now).TotalMilliseconds * Math.Clamp(PlaybackSpeed, 0.25, 3.0);
        return Wrap(_positionOffsetMs + elapsed);
    }

    private static bool Crossed(double targetMs, double previousMs, double currentMs, bool wrapped) =>
        wrapped
            ? (targetMs >= previousMs || targetMs <= currentMs)
            : (targetMs > previousMs && targetMs <= currentMs);

    private double Wrap(double value)
    {
        double wrapped = value % LoopDurationMs;
        return wrapped < 0 ? wrapped + LoopDurationMs : wrapped;
    }

    public static PerformanceTimeline CreateSyntheticDemoTimeline(int durationMs = 8600)
    {
        PerformanceEvent[] events =
        [
            // Opening chord: Dual Hold on A & D + Tap on S connected by sync beam
            new(InstrumentLane.A, 2800, 1450, PerformanceNoteKind.Hold, "preview-0", "preview-chord-1"),
            new(InstrumentLane.S, 2800, 45, PerformanceNoteKind.Tap, "preview-1", "preview-chord-1"),
            new(InstrumentLane.D, 2800, 1450, PerformanceNoteKind.Hold, "preview-2", "preview-chord-1"),

            // Flowing staircase across F -> J -> K -> L
            new(InstrumentLane.F, 3600, 45, PerformanceNoteKind.Tap, "preview-3"),
            new(InstrumentLane.J, 4100, 1300, PerformanceNoteKind.Hold, "preview-4"),
            new(InstrumentLane.K, 4650, 45, PerformanceNoteKind.Tap, "preview-5"),
            new(InstrumentLane.L, 5150, 1400, PerformanceNoteKind.Hold, "preview-6"),

            // Closing symmetric chord on A + F + L
            new(InstrumentLane.A, 6400, 45, PerformanceNoteKind.Tap, "preview-7", "preview-chord-2"),
            new(InstrumentLane.F, 6400, 950, PerformanceNoteKind.Hold, "preview-8", "preview-chord-2"),
            new(InstrumentLane.L, 6400, 45, PerformanceNoteKind.Tap, "preview-9", "preview-chord-2"),
        ];

        return new PerformanceTimeline(
            new PetitSongMetadata
            {
                Title = TitleLocalizationKey,
                Artist = "Built-in Demo",
                BPM = 120,
                Instrument = "recorder",
                Key = "C"
            },
            events,
            [],
            durationMs,
            ScoreSourceFormat.PetitJSON,
            "synthetic://instrument-preview-demo");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            Pause();
            _activeHits.Clear();
            _disposed = true;
        }
    }
}
