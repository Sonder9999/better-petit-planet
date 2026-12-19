using System.Collections.Immutable;

namespace BetterPetitPlanet.Automation.Modules.RhythmGame;

/// <summary>
/// Pure relative-time rhythm state machine: records host demo offsets after T and schedules playback after L.
/// </summary>
public sealed class RhythmEngine
{
    private readonly RhythmOptions _options;
    private readonly List<RhythmAudioCue> _recorded = [];
    private readonly List<RhythmPlannedKey> _pending = [];
    private readonly Dictionary<RhythmCueKind, double> _lastAccepted = [];
    private RhythmRoundPhase _phase;
    private RhythmStatusCode _code;
    private bool _gate = true;
    private double _hostStart;
    private double _playerStart;
    private double _latest = -1;

    public RhythmEngine(RhythmOptions options)
    {
        if (!double.IsFinite(options.MinimumConfidence) || options.MinimumConfidence is < 0 or > 1 ||
            !double.IsFinite(options.CooldownSeconds) || options.CooldownSeconds is < 0 or > 2 ||
            !double.IsFinite(options.CompensationSeconds) || Math.Abs(options.CompensationSeconds) > 2 ||
            !double.IsFinite(options.MaximumRoundSeconds) || options.MaximumRoundSeconds is < 1 or > 600 ||
            !double.IsFinite(options.LateToleranceSeconds) || options.LateToleranceSeconds is < 0 or > 1)
        {
            throw new ArgumentException("RhythmOptionsOutOfRange", nameof(options));
        }

        _options = options;
    }

    public RhythmEngineStatus Status => new(_phase, [.. _recorded], [.. _pending], _code);

    internal RhythmRoundPhase Phase => _phase;
    internal IReadOnlyList<RhythmAudioCue> Recorded => _recorded;

    public double? HostStartSeconds => _recorded.Count > 0 || _phase == RhythmRoundPhase.Recording ? _hostStart : null;
    public double? PlayerStartSeconds => _phase == RhythmRoundPhase.Replaying ? _playerStart : null;

    public IReadOnlyList<RhythmPlannedKey> Accept(RhythmAudioCue cue)
    {
        if (!_gate || !Enum.IsDefined(cue.Kind) || !double.IsFinite(cue.TimeSeconds) || cue.TimeSeconds < 0 ||
            !double.IsFinite(cue.Confidence) || cue.Confidence < _options.MinimumConfidence || cue.Confidence > 1 ||
            cue.TimeSeconds < _latest)
        {
            return [];
        }

        if (_lastAccepted.TryGetValue(cue.Kind, out var previous) && cue.TimeSeconds - previous < _options.CooldownSeconds)
        {
            return [];
        }

        _latest = cue.TimeSeconds;

        if (cue.Kind == RhythmCueKind.T)
        {
            if (_phase == RhythmRoundPhase.Recording && cue.TimeSeconds - _hostStart < 2.5 && cue.Confidence < 0.66)
                return [];
            if (_phase == RhythmRoundPhase.Replaying && _pending.Count > 0 && cue.TimeSeconds <= _pending[^1].DueSeconds && cue.Confidence < 0.66)
                return [];

            Reset(RhythmStatusCode.Recording);
            _latest = _hostStart = cue.TimeSeconds;
            _lastAccepted[cue.Kind] = cue.TimeSeconds;
            _phase = RhythmRoundPhase.Recording;
            return [];
        }

        if (_phase != RhythmRoundPhase.Recording) return [];

        if (cue.TimeSeconds - _hostStart > _options.MaximumRoundSeconds)
        {
            Reset(RhythmStatusCode.RoundTimedOut);
            return [];
        }

        if (cue.Kind is RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D)
        {
            if (_recorded.Count >= 512)
            {
                Reset(RhythmStatusCode.TooManyNotes);
                return [];
            }

            _recorded.Add(cue);
            _lastAccepted[cue.Kind] = cue.TimeSeconds;
            _code = RhythmStatusCode.Recording;
            return [];
        }

        if (cue.Kind != RhythmCueKind.L || _recorded.Count == 0) return [];

        _playerStart = cue.TimeSeconds;
        _pending.AddRange(_recorded.Select(note => new RhythmPlannedKey(
            note.Kind,
            _playerStart + (note.TimeSeconds - _hostStart) + _options.CompensationSeconds,
            note.TimeSeconds - _hostStart)));
        _pending.Sort((a, b) => a.DueSeconds.CompareTo(b.DueSeconds));
        _phase = RhythmRoundPhase.Replaying;
        _code = RhythmStatusCode.Replaying;
        return _pending.ToArray();
    }

    /// <summary>
    /// Appends a late-resolved LISTEN-bar note (e.g. from HPSS review or tail-beat latency)
    /// while the engine is already in Replaying phase, scheduling it immediately into _pending.
    /// </summary>
    public bool TryAppendLateNote(RhythmAudioCue cue, out RhythmPlannedKey? plannedKey)
    {
        plannedKey = null;
        if (!_gate || _phase != RhythmRoundPhase.Replaying ||
            cue.Kind is not (RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D) ||
            !double.IsFinite(cue.TimeSeconds) ||
            cue.TimeSeconds < _hostStart || cue.TimeSeconds >= _playerStart ||
            cue.TimeSeconds - _hostStart > _options.MaximumRoundSeconds ||
            !double.IsFinite(cue.Confidence) || cue.Confidence < _options.MinimumConfidence || cue.Confidence > 1 ||
            _recorded.Count >= 512)
        {
            return false;
        }

        if (_recorded.Any(n => Math.Abs(n.TimeSeconds - cue.TimeSeconds) < _options.CooldownSeconds))
        {
            return false;
        }

        _recorded.Add(cue);
        _recorded.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));

        double offset = cue.TimeSeconds - _hostStart;
        plannedKey = new RhythmPlannedKey(
            cue.Kind,
            _playerStart + offset + _options.CompensationSeconds,
            offset);
        _pending.Add(plannedKey);
        _pending.Sort((a, b) => a.DueSeconds.CompareTo(b.DueSeconds));
        _code = RhythmStatusCode.LateNoteAppended;
        return true;
    }

    public bool TryInsertRecordedNote(RhythmAudioCue cue)
    {
        if (!_gate || _phase != RhythmRoundPhase.Recording ||
            cue.Kind is not (RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D) ||
            !double.IsFinite(cue.TimeSeconds) || cue.TimeSeconds < _hostStart ||
            cue.TimeSeconds - _hostStart > _options.MaximumRoundSeconds ||
            !double.IsFinite(cue.Confidence) || cue.Confidence < _options.MinimumConfidence || cue.Confidence > 1 ||
            _recorded.Count >= 512)
        {
            return false;
        }

        // Deduplicate any note (same or different kind) within CooldownSeconds to prevent dual-channel double-triggers on the same beat.
        if (_recorded.Any(n => Math.Abs(n.TimeSeconds - cue.TimeSeconds) < _options.CooldownSeconds))
        {
            return false;
        }

        _recorded.Add(cue);
        _recorded.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        if (cue.TimeSeconds > _latest) _latest = cue.TimeSeconds;
        if (!_lastAccepted.TryGetValue(cue.Kind, out var prev) || cue.TimeSeconds > prev)
            _lastAccepted[cue.Kind] = cue.TimeSeconds;
        _code = RhythmStatusCode.Recording;
        return true;
    }

    public bool TryReanchorHostStart(double newHostStartSeconds)
    {
        if (!_gate || _phase != RhythmRoundPhase.Recording || !double.IsFinite(newHostStartSeconds) ||
            newHostStartSeconds < 0 || Math.Abs(newHostStartSeconds - _hostStart) > 1.2)
        {
            return false;
        }

        _hostStart = newHostStartSeconds;
        if (_lastAccepted.ContainsKey(RhythmCueKind.T))
            _lastAccepted[RhythmCueKind.T] = newHostStartSeconds;
        return true;
    }

    public IReadOnlyList<RhythmPlannedKey> DrainDue(double nowSeconds, out int droppedExpiredCount, out bool roundCompleted)
    {
        droppedExpiredCount = 0;
        roundCompleted = false;

        if (!double.IsFinite(nowSeconds) || nowSeconds < 0 || !_gate) return [];

        if (_phase == RhythmRoundPhase.Recording && nowSeconds - _hostStart > _options.MaximumRoundSeconds)
        {
            Reset(RhythmStatusCode.RoundTimedOut);
            return [];
        }

        var due = _pending.TakeWhile(key => key.DueSeconds <= nowSeconds).ToArray();
        _pending.RemoveRange(0, due.Length);
        var timely = due.Where(key => nowSeconds - key.DueSeconds <= _options.LateToleranceSeconds).ToArray();
        droppedExpiredCount = due.Length - timely.Length;
        if (droppedExpiredCount > 0)
            _code = RhythmStatusCode.ExpiredKeys;

        if (_phase == RhythmRoundPhase.Replaying && _pending.Count == 0 && due.Length > 0)
        {
            _phase = RhythmRoundPhase.Waiting;
            roundCompleted = true;
            _code = droppedExpiredCount > 0 ? RhythmStatusCode.ExpiredKeys : RhythmStatusCode.RoundCompleted;
        }

        return timely;
    }

    public void Reset(RhythmStatusCode reason = RhythmStatusCode.WaitingForHost)
    {
        _recorded.Clear();
        _pending.Clear();
        _lastAccepted.Clear();
        _phase = RhythmRoundPhase.Waiting;
        _latest = -1;
        _code = reason;
    }

    public void SetGate(bool allowed)
    {
        if (!allowed && _gate) Reset(RhythmStatusCode.SceneLost);
        _gate = allowed;
    }
}
