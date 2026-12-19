using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules.RhythmGame;

/// <summary>
/// Pure, deterministic dual-channel (audio + vision) fusion coordinator.
/// Shared identically by the live runtime service and offline video verification harness.
/// </summary>
public sealed class RhythmFusionCoordinator
{
    public sealed record TickResult(
        IReadOnlyList<RhythmPlannedKey> DueKeys,
        bool ShouldCancelPresses,
        int DroppedExpiredCount,
        bool RoundCompleted);

    private readonly object _sync = new();
    private readonly RhythmEngine _engine;
    private readonly double _minimumConfidence;
    private readonly Queue<RhythmAudioCue> _recentCues = [];
    private readonly Queue<RhythmAudioCue> _preGateCues = [];
    private readonly List<RhythmGestureReading> _recentGestures = [];
    private VisionThresholds _thresholds = VisionThresholds.Empty;

    private const double PreGateBufferSeconds = 2.6;
    private const double PreGateHostAnchorWindowSeconds = 1.2;
    private const double PreGatePlayerAnchorWindowSeconds = 0.5;

    private RhythmVisionFrame _vision = new(new(false, 0));
    private double _visionSeconds;
    private RhythmTurnState _currentTurn = RhythmTurnState.Unknown;
    private double _hostTurnVisualStart = -1;
    private double _playerTurnVisualStart = -1;
    private double _visHostEnteredAt = -1;
    private bool _audioHostAnchored;
    private bool _audioPlayerAnchored;
    private RhythmAudioCue? _lastAudioT;
    private RhythmAudioCue? _lastAudioL;
    private double _visWBase, _troughA, _troughW, _troughD;
    private RhythmGestureReading? _pendingVisPeak;
    private int _visPeakAge;
    private double _lastVisNoteTime = -1;
    private bool _gateOpen;
    private double _gateSince;
    private int _consecutiveSceneLossFrames;
    private int _completedRounds;
    private int _dispatchedKeyCount;

    private const int SceneLossDebounceFrames = 6;

    public bool FirstBeatRecoveryEnabled { get; set; }

    public RhythmFusionCoordinator(
        RhythmOptions options,
        bool firstBeatRecoveryEnabled = true)
    {
        _engine = new RhythmEngine(options);
        _engine.SetGate(false);
        FirstBeatRecoveryEnabled = firstBeatRecoveryEnabled;
        _minimumConfidence = options.MinimumConfidence;
    }

    public int CompletedRounds { get { lock (_sync) return _completedRounds; } }
    public int DispatchedKeyCount { get { lock (_sync) return _dispatchedKeyCount; } }

    public bool OnAudioCue(RhythmAudioCue cue, double detectedAtSeconds)
    {
        lock (_sync)
        {
            if (!Enum.IsDefined(cue.Kind) || !double.IsFinite(cue.TimeSeconds) || cue.TimeSeconds < 0 ||
                !double.IsFinite(cue.Confidence) || cue.Confidence < _minimumConfidence || cue.Confidence > 1)
                return false;

            // Scene-first gate: buffer recent cues privately while closed so a T/L cue right before
            // entering the stage is not lost, without exposing or logging anything while gated.
            if (!_gateOpen)
            {
                _preGateCues.Enqueue(cue);
                while (_preGateCues.Count > 32 ||
                       (_preGateCues.Count > 0 && detectedAtSeconds - _preGateCues.Peek().TimeSeconds > PreGateBufferSeconds))
                {
                    _preGateCues.Dequeue();
                }
                return false;
            }

            bool isNote = cue.Kind is RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D;
            bool belongsToRound = isNote && _engine.HostStartSeconds is { } anchor && cue.TimeSeconds >= anchor;
            if (cue.TimeSeconds < _gateSince && !belongsToRound)
                return false;

            _recentCues.Enqueue(cue);
            while (_recentCues.Count > 80) _recentCues.Dequeue();

            if (cue.Kind == RhythmCueKind.T) _lastAudioT = cue;
            else if (cue.Kind == RhythmCueKind.L) _lastAudioL = cue;

            var effectiveCue = cue;
            RhythmGestureReading? matchedGesture = null;

            if (_currentTurn == RhythmTurnState.Host)
            {
                if (cue.Kind is RhythmCueKind.T or RhythmCueKind.L)
                {
                    if (!_audioHostAnchored && _hostTurnVisualStart >= 0 && Math.Abs(cue.TimeSeconds - _hostTurnVisualStart) < 0.9)
                    {
                        effectiveCue = cue with { Kind = RhythmCueKind.T };
                        _audioHostAnchored = true;
                        if (_engine.Recorded.Count > 0 && _engine.TryReanchorHostStart(effectiveCue.TimeSeconds))
                        {
                            _hostTurnVisualStart = effectiveCue.TimeSeconds;
                            return false;
                        }
                        if (_engine.Recorded.Count == 0) _engine.Reset(RhythmStatusCode.AudioHostStart);
                    }
                    else if (cue.Kind == RhythmCueKind.L)
                    {
                        return false;
                    }
                }
                else if (cue.Kind is RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D)
                {
                    if (_engine.Phase != RhythmRoundPhase.Recording && _hostTurnVisualStart >= 0)
                    {
                        _engine.Accept(new RhythmAudioCue(RhythmCueKind.T, _hostTurnVisualStart, 0.90));
                    }

                    matchedGesture = FindBestGesture(cue.TimeSeconds);
                    if (matchedGesture is not null && IsStrongGestureOverride(matchedGesture))
                        effectiveCue = cue with { Kind = matchedGesture.Kind };

                    double troughRaise = matchedGesture is not null && matchedGesture.Kind == effectiveCue.Kind
                        ? matchedGesture.Score
                        : 0.65;
                    SetTrough(effectiveCue.Kind, Math.Max(GetTrough(effectiveCue.Kind), troughRaise));
                    _lastVisNoteTime = Math.Max(_lastVisNoteTime, effectiveCue.TimeSeconds + 0.12);
                    if (_pendingVisPeak is { } pp && pp.Kind == effectiveCue.Kind &&
                        Math.Abs((pp.TimeSeconds - 0.12) - effectiveCue.TimeSeconds) < 0.20)
                    {
                        _pendingVisPeak = null;
                        _visPeakAge = 0;
                    }
                }
            }
            else if (_currentTurn == RhythmTurnState.Player)
            {
                if (cue.Kind is RhythmCueKind.L or RhythmCueKind.T)
                {
                    if (!_audioPlayerAnchored && _engine.Phase == RhythmRoundPhase.Recording &&
                        _playerTurnVisualStart >= 0 && Math.Abs(cue.TimeSeconds - _playerTurnVisualStart) < 0.9)
                    {
                        effectiveCue = cue with { Kind = RhythmCueKind.L };
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    // Allow late-resolved LISTEN-bar notes (e.g. from HPSS review or tail-beat latency)
                    // to be dynamically appended to the active Replaying schedule.
                    if (_engine.Phase == RhythmRoundPhase.Replaying &&
                        _engine.TryAppendLateNote(cue, out _))
                    {
                        return false;
                    }

                    return false;
                }
            }

            var oldStart = _engine.HostStartSeconds;
            IReadOnlyList<RhythmPlannedKey> plan;
            if (_currentTurn == RhythmTurnState.Host && effectiveCue.Kind is RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D)
            {
                _engine.TryInsertRecordedNote(effectiveCue);
                plan = [];
            }
            else
            {
                plan = _engine.Accept(effectiveCue);
                if (plan.Count > 0 && _currentTurn == RhythmTurnState.Player && effectiveCue.Kind == RhythmCueKind.L)
                    _audioPlayerAnchored = true;
            }

            bool cancelPresses = effectiveCue.Kind == RhythmCueKind.T && _engine.HostStartSeconds != oldStart;

            return cancelPresses;
        }
    }

    public bool OnVisionFrame(RhythmVisionFrame frame, double nowSeconds, VisionThresholds? thresholds = null)
    {
        lock (_sync)
        {
            _thresholds = thresholds ?? VisionThresholds.Empty;
            _vision = frame;
            _visionSeconds = nowSeconds;

            if (frame.State.IsGameScene || (_gateOpen && frame.State.Confidence >= Threshold("rhythm.sceneHold", 0.65)))
            {
                _consecutiveSceneLossFrames = 0;
            }
            else if (_gateOpen)
            {
                _consecutiveSceneLossFrames++;
            }

            if (frame.Gesture is not null)
            {
                _recentGestures.Add(frame.Gesture);
                _recentGestures.RemoveAll(g => nowSeconds - g.TimeSeconds > 3.5);
                if (_recentGestures.Count > 256)
                    _recentGestures.RemoveAt(0);
            }

            return _gateOpen && ObserveTurn(frame, nowSeconds);
        }
    }

    private bool ObserveTurn(RhythmVisionFrame frame, double nowSeconds)
    {
        if (!frame.State.IsGameScene)
            return false;
        bool shouldCancelPresses = false;
        if (frame.Turn != RhythmTurnState.Unknown && frame.Turn != _currentTurn)
        {
            if (_currentTurn == RhythmTurnState.Host && frame.Turn == RhythmTurnState.Player && _pendingVisPeak is { } tailPeak)
            {
                CommitVisualPeak(tailPeak);
            }

            _currentTurn = frame.Turn;
            ResetVisualDetector(nowSeconds);

            if (_currentTurn == RhythmTurnState.Host)
            {
                shouldCancelPresses = true;
                _engine.Reset(RhythmStatusCode.VisualHostStart);

                if (_lastAudioT is { } cachedT &&
                    nowSeconds - cachedT.TimeSeconds >= -0.05 &&
                    nowSeconds - cachedT.TimeSeconds <= PreGateHostAnchorWindowSeconds)
                {
                    _hostTurnVisualStart = cachedT.TimeSeconds;
                    _audioHostAnchored = true;
                    _engine.Accept(cachedT with { Kind = RhythmCueKind.T });

                    if (FirstBeatRecoveryEnabled)
                        ReplayRecentGesturesFromHostAnchor(cachedT.TimeSeconds, nowSeconds);
                }
                else
                {
                    _hostTurnVisualStart = Math.Max(0, nowSeconds - 0.26);
                    _audioHostAnchored = false;
                    _engine.Accept(new RhythmAudioCue(RhythmCueKind.T, _hostTurnVisualStart, 0.90));

                    if (FirstBeatRecoveryEnabled)
                        ReplayRecentGesturesFromHostAnchor(_hostTurnVisualStart, nowSeconds);
                }
            }
            else if (_currentTurn == RhythmTurnState.Player)
            {
                _playerTurnVisualStart = Math.Max(0, nowSeconds - 0.06);
                _audioPlayerAnchored = false;

                if (_lastAudioL is { } cachedL &&
                    nowSeconds - cachedL.TimeSeconds >= -0.05 &&
                    nowSeconds - cachedL.TimeSeconds <= 0.40 &&
                    _engine.Phase == RhythmRoundPhase.Recording &&
                    _engine.Recorded.Count > 0)
                {
                    var plan = _engine.Accept(cachedL with { Kind = RhythmCueKind.L });
                    if (plan.Count > 0)
                    {
                        _audioPlayerAnchored = true;
                    }
                }
            }

        }

        if (_gateOpen && _currentTurn == RhythmTurnState.Host && frame.Gesture is { } g && _visHostEnteredAt >= 0)
        {
            ObserveVisualGesture(g, nowSeconds);
        }

        return shouldCancelPresses;
    }

    public TickResult Tick(double nowSeconds, bool isTargetForeground, bool isAudioFresh, bool canReplay = true)
    {
        lock (_sync)
        {
            bool shouldCancelPresses = false;
            bool sceneAllowed = _vision.State.IsGameScene ||
                                (_gateOpen && _consecutiveSceneLossFrames < SceneLossDebounceFrames);
            bool allowed = isTargetForeground && sceneAllowed && isAudioFresh;
            _engine.SetGate(allowed);

            if (!allowed && _gateOpen)
            {
                shouldCancelPresses = true;
                _currentTurn = RhythmTurnState.Unknown;
                _lastAudioT = null;
                _lastAudioL = null;
                _recentGestures.Clear();
                if (!isAudioFresh)
                    _engine.Reset(RhythmStatusCode.AudioStalled);
            }

            if (allowed && !_gateOpen)
            {
                _gateSince = nowSeconds;
                // Pre-roll replay: recover a T or L anchor that arrived just before the visual gate opened.
                while (_preGateCues.Count > 0)
                {
                    var pre = _preGateCues.Dequeue();
                    double age = _visionSeconds - pre.TimeSeconds;
                    if (age < -0.05) continue;
                    if (pre.Kind == RhythmCueKind.T && age <= PreGateHostAnchorWindowSeconds)
                    {
                        _lastAudioT = pre;
                    }
                    else if (pre.Kind == RhythmCueKind.L && age <= PreGatePlayerAnchorWindowSeconds)
                    {
                        _lastAudioL = pre;
                    }
                }
                _gateOpen = true;
                shouldCancelPresses |= ObserveTurn(_vision, _visionSeconds);
            }

            _gateOpen = allowed;

            // Visual fallback for Player Turn start if audio L was missed
            if (allowed && _currentTurn == RhythmTurnState.Player && !_audioPlayerAnchored &&
                _engine.Phase == RhythmRoundPhase.Recording && _engine.Recorded.Count > 0 &&
                _playerTurnVisualStart >= 0 && (nowSeconds - _playerTurnVisualStart) >= 0.34)
            {
                _audioPlayerAnchored = true;
                _engine.Accept(new RhythmAudioCue(RhythmCueKind.L, _playerTurnVisualStart, 0.90));
            }

            // Preview still advances the round. A key is admitted only on fresh player-turn evidence.
            var due = _engine.DrainDue(nowSeconds, out int droppedExpired, out bool roundCompleted);
            if (roundCompleted)
                _completedRounds++;

            bool admitKeys = canReplay && _vision.HasConfirmedPlayerTurn;
            return new TickResult(admitKeys ? due : [], shouldCancelPresses, droppedExpired, roundCompleted);
        }
    }

    internal void ConfirmDispatched()
    {
        lock (_sync)
            _dispatchedKeyCount++;
    }

    internal void Invalidate(double nowSeconds)
    {
        // Clear stale turn evidence so the next gate needs another publication.
        OnVisionFrame(new(new(false, 0)), nowSeconds);
        Tick(nowSeconds, isTargetForeground: false, isAudioFresh: false);
        lock (_sync)
            _preGateCues.Clear();
    }

    public RhythmSessionSnapshot BuildSnapshot(double clockSeconds, bool isTargetForeground,
        bool sendInputEnabled, RhythmAudioCaptureMode activeAudioMode)
    {
        lock (_sync)
        {
            return new(_engine.Status, _vision, _currentTurn, _engine.HostStartSeconds,
                clockSeconds, isTargetForeground, sendInputEnabled, activeAudioMode,
                _completedRounds, _dispatchedKeyCount, [.. _recentCues.Reverse().Take(12)]);
        }
    }

    /// <summary>
    /// Replays buffered gesture readings from [anchorSeconds, nowSeconds) to recover any first-beat
    /// pose peak that occurred while banner_host was still fading in.
    /// </summary>
    private void ReplayRecentGesturesFromHostAnchor(double anchorSeconds, double nowSeconds)
    {
        var window = _recentGestures
            .Where(g => g.TimeSeconds >= anchorSeconds && g.TimeSeconds < nowSeconds)
            .OrderBy(g => g.TimeSeconds)
            .ToArray();

        if (window.Length < 3) return;

        _visHostEnteredAt = anchorSeconds;
        foreach (var g in window)
        {
            ObserveVisualGesture(g, g.TimeSeconds);
        }
    }

    private void ObserveVisualGesture(RhythmGestureReading g, double sampleTime)
    {
        if (sampleTime - _visHostEnteredAt < 0.10)
        {
            if (g.ScoreW > _visWBase && g.ScoreW < Threshold("rhythm.gesture.upBaselineMax", 0.36)) _visWBase = g.ScoreW;
            _troughA = Math.Max(0.0, g.ScoreA);
            _troughW = Math.Max(0.0, g.ScoreW);
            _troughD = Math.Max(0.0, g.ScoreD);
            return;
        }

        _troughA = Math.Min(_troughA, Math.Max(0.0, g.ScoreA));
        _troughW = Math.Min(_troughW, Math.Max(_visWBase, g.ScoreW));
        _troughD = Math.Min(_troughD, Math.Max(0.0, g.ScoreD));

        var (hiScore, hiMargin, minProm) = g.Kind == RhythmCueKind.W
            ? (Threshold("rhythm.gesture.upScore", 0.28), Threshold("rhythm.gesture.upMargin", 0.22),
                Threshold("rhythm.gesture.upProminence", 0.16))
            : (Threshold("rhythm.gesture.sideScore", 0.48), Threshold("rhythm.gesture.sideMargin", 0.40),
                Threshold("rhythm.gesture.sideProminence", 0.12));

        double floor = g.Kind == RhythmCueKind.W ? _visWBase : 0.0;
        double prom = g.Score - Math.Max(floor, GetTrough(g.Kind));
        bool isActive = g.Score >= hiScore && g.Margin >= hiMargin && prom >= minProm &&
                        (g.TimeSeconds - _lastVisNoteTime >= 0.15);

        if (isActive)
        {
            if (_pendingVisPeak is null)
            {
                _pendingVisPeak = g;
                _visPeakAge = 0;
            }
            else if (_pendingVisPeak.Kind == g.Kind)
            {
                if (g.Score > _pendingVisPeak.Score)
                {
                    _pendingVisPeak = g;
                    _visPeakAge = 0;
                }
                else
                {
                    _visPeakAge++;
                }
            }
            else
            {
                CommitVisualPeak(_pendingVisPeak);
                _pendingVisPeak = g;
                _visPeakAge = 0;
            }
        }
        else if (_pendingVisPeak is not null)
        {
            _visPeakAge++;
        }

        if (_pendingVisPeak is not null && _visPeakAge >= 2)
        {
            var peak = _pendingVisPeak;
            _pendingVisPeak = null;
            _visPeakAge = 0;
            CommitVisualPeak(peak);
        }
    }

    private bool IsStrongGestureOverride(RhythmGestureReading g) =>
        g.Margin >= Threshold("rhythm.gesture.overrideMargin", 0.08) &&
        g.Score >= (g.Kind == RhythmCueKind.W
            ? Threshold("rhythm.gesture.overrideUpScore", 0.35)
            : Threshold("rhythm.gesture.overrideSideScore", 0.55));

    private double Threshold(string name, double fallback) => _thresholds.Number(name, fallback);

    private RhythmGestureReading? FindBestGesture(double cueTime)
    {
        RhythmGestureReading? best = null;
        foreach (var g in _recentGestures)
        {
            if (g.TimeSeconds >= cueTime + 0.05 && g.TimeSeconds <= cueTime + 0.26)
            {
                if (best is null || g.Margin > best.Margin) best = g;
            }
        }
        return best;
    }

    private double GetTrough(RhythmCueKind kind) => kind switch
    {
        RhythmCueKind.A => _troughA,
        RhythmCueKind.W => _troughW,
        RhythmCueKind.D => _troughD,
        _ => 0
    };

    private void SetTrough(RhythmCueKind kind, double value)
    {
        if (kind == RhythmCueKind.A) _troughA = value;
        else if (kind == RhythmCueKind.W) _troughW = value;
        else if (kind == RhythmCueKind.D) _troughD = value;
    }

    private void ResetVisualDetector(double enteredAt)
    {
        _visHostEnteredAt = enteredAt;
        _visWBase = 0;
        _troughA = _troughW = _troughD = 0;
        _pendingVisPeak = null;
        _visPeakAge = 0;
        _lastVisNoteTime = -1;
    }

    private void CommitVisualPeak(RhythmGestureReading peak)
    {
        double anchor = _engine.HostStartSeconds ?? _hostTurnVisualStart;
        double rawEstOnset = peak.TimeSeconds - 0.12;
        // Reject lingering poses from the previous player turn right at host turn start (< +0.28s).
        if (rawEstOnset < anchor + 0.28) return;

        double estOnset = rawEstOnset;
        bool alreadyRecorded = _engine.Recorded.Any(n => Math.Abs(n.TimeSeconds - estOnset) < 0.14);
        if (!alreadyRecorded)
            _engine.TryInsertRecordedNote(new RhythmAudioCue(peak.Kind, estOnset, 0.85));

        _lastVisNoteTime = Math.Max(_lastVisNoteTime, peak.TimeSeconds);
        SetTrough(peak.Kind, Math.Max(GetTrough(peak.Kind), peak.Score));
    }

}
