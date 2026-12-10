using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterPetitPlanet.GameTask.RhythmGame;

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
    private readonly Action<string, string, string>? _logSink;
    private readonly Queue<RhythmAudioCue> _recentCues = [];
    private readonly Queue<RhythmAudioCue> _preGateCues = [];
    private readonly List<RhythmGestureReading> _recentGestures = [];

    private const double PreGateBufferSeconds = 2.6;
    private const double PreGateHostAnchorWindowSeconds = 1.2;
    private const double PreGatePlayerAnchorWindowSeconds = 0.5;

    private RhythmVisionState _vision = new(false, "等待画面", 0);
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
    private RhythmGestureReading? _latestGesture;
    private byte[]? _previewPng;
    private bool _gateOpen;
    private double _gateSince;
    private int _consecutiveSceneLossFrames;
    private int _completedRounds;
    private int _dispatchedKeyCount;

    private const double SceneHoldThreshold = 0.65;
    private const int SceneLossDebounceFrames = 6;

    public bool FirstBeatRecoveryEnabled { get; set; }

    public RhythmFusionCoordinator(
        RhythmOptions options,
        bool firstBeatRecoveryEnabled = true,
        Action<string, string, string>? logSink = null)
    {
        _engine = new RhythmEngine(options);
        _engine.SetGate(false);
        FirstBeatRecoveryEnabled = firstBeatRecoveryEnabled;
        _logSink = logSink;
    }

    public int CompletedRounds { get { lock (_sync) return _completedRounds; } }
    public int DispatchedKeyCount { get { lock (_sync) return _dispatchedKeyCount; } }

    public bool OnAudioCue(RhythmAudioCue cue, double detectedAtSeconds)
    {
        lock (_sync)
        {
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

            double detectionLatency = detectedAtSeconds - cue.TimeSeconds;
            if (cue.TimeSeconds < _gateSince)
            {
                Log("Debug", "audio.cue.before_gate",
                    $"kind={cue.Kind} t={cue.TimeSeconds:F3}s conf={cue.Confidence:F2} gateSince={_gateSince:F3}s");
                return false;
            }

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
                        if (_engine.Status.Recorded.Count > 0 && _engine.TryReanchorHostStart(effectiveCue.TimeSeconds))
                        {
                            _hostTurnVisualStart = effectiveCue.TimeSeconds;
                            Log("Info", "audio.host.reanchored",
                                $"raw={cue.Kind} t={effectiveCue.TimeSeconds:F3}s conf={cue.Confidence:F2} lat={detectionLatency * 1000:F0}ms");
                            return false;
                        }
                        if (_engine.Status.Recorded.Count == 0) _engine.Reset("音频对齐示范起点");
                    }
                    else if (cue.Kind == RhythmCueKind.L)
                    {
                        Log("Debug", "audio.cue.ignored_in_host", $"kind=L t={cue.TimeSeconds:F3}s conf={cue.Confidence:F2}");
                        return false;
                    }
                }
                else if (cue.Kind is RhythmCueKind.W or RhythmCueKind.A or RhythmCueKind.D)
                {
                    if (_engine.Status.Phase != RhythmRoundPhase.Recording && _hostTurnVisualStart >= 0)
                    {
                        _engine.Accept(new RhythmAudioCue(RhythmCueKind.T, _hostTurnVisualStart, 0.90));
                        Log("Info", "turn.host.visual_anchor", $"hostStart={_hostTurnVisualStart:F3}s");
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
                    if (!_audioPlayerAnchored && _engine.Status.Phase == RhythmRoundPhase.Recording &&
                        _playerTurnVisualStart >= 0 && Math.Abs(cue.TimeSeconds - _playerTurnVisualStart) < 0.9)
                    {
                        effectiveCue = cue with { Kind = RhythmCueKind.L };
                    }
                    else
                    {
                        Log("Debug", "audio.cue.ignored_in_player", $"kind={cue.Kind} t={cue.TimeSeconds:F3}s");
                        return false;
                    }
                }
                else
                {
                    // Allow late-resolved LISTEN-bar notes (e.g. from HPSS review or tail-beat latency)
                    // to be dynamically appended to the active Replaying schedule.
                    if (_engine.Status.Phase == RhythmRoundPhase.Replaying &&
                        _engine.TryAppendLateNote(cue, out var latePlanned))
                    {
                        Log("Info", "audio.note.late_appended",
                            $"kind={cue.Kind} t={cue.TimeSeconds:F3}s due={latePlanned!.DueSeconds:F3}s offset=+{latePlanned.OffsetSeconds:F3}s conf={cue.Confidence:F2} lat={detectionLatency * 1000:F0}ms");
                        return false;
                    }

                    Log("Debug", "audio.note.ignored_in_player", $"kind={cue.Kind} t={cue.TimeSeconds:F3}s");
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

            var visNote = matchedGesture is not null
                ? $" vis={matchedGesture.Kind}({matchedGesture.Score:F2},m={matchedGesture.Margin:F2})"
                : string.Empty;
            Log("Info", "audio.cue",
                $"kind={effectiveCue.Kind} raw={cue.Kind} t={effectiveCue.TimeSeconds:F3}s conf={effectiveCue.Confidence:F2} lat={detectionLatency * 1000:F0}ms turn={_currentTurn} phase={_engine.Status.Phase}{visNote}");

            if (plan.Count > 0)
            {
                Log("Info", "round.scheduled",
                    $"source=audio_L count={plan.Count} keys=[{FormatPlan(plan)}]");
            }

            return cancelPresses;
        }
    }

    public bool OnVisionFrame(RhythmVisionFrame frame, double nowSeconds)
    {
        lock (_sync)
        {
            bool shouldCancelPresses = false;
            _vision = frame.State;
            if (frame.PreviewPng is not null) _previewPng = frame.PreviewPng;

            if (frame.State.IsGameScene || (_gateOpen && frame.State.Confidence >= SceneHoldThreshold))
            {
                _consecutiveSceneLossFrames = 0;
            }
            else if (_gateOpen)
            {
                _consecutiveSceneLossFrames++;
            }

            if (frame.Gesture is not null)
            {
                _latestGesture = frame.Gesture;
                _recentGestures.Add(frame.Gesture);
                _recentGestures.RemoveAll(g => nowSeconds - g.TimeSeconds > 3.5);
            }
            else if (!frame.State.IsGameScene)
            {
                _latestGesture = null;
            }

            if (frame.Turn != RhythmTurnState.Unknown && frame.Turn != _currentTurn)
            {
                if (_currentTurn == RhythmTurnState.Host && frame.Turn == RhythmTurnState.Player && _pendingVisPeak is { } tailPeak)
                {
                    CommitVisualPeak(tailPeak, tailFlush: true);
                }

                _currentTurn = frame.Turn;
                ResetVisualDetector(nowSeconds);

                if (_currentTurn == RhythmTurnState.Host)
                {
                    shouldCancelPresses = true;
                    _engine.Reset("视觉进入示范回合");

                    if (_lastAudioT is { } cachedT &&
                        nowSeconds - cachedT.TimeSeconds >= -0.05 &&
                        nowSeconds - cachedT.TimeSeconds <= 0.85)
                    {
                        _hostTurnVisualStart = cachedT.TimeSeconds;
                        _audioHostAnchored = true;
                        _engine.Accept(cachedT with { Kind = RhythmCueKind.T });
                        Log("Info", "turn.host.cached_audio_anchor",
                            $"cachedT={cachedT.TimeSeconds:F3}s conf={cachedT.Confidence:F2} now={nowSeconds:F3}s");

                        if (FirstBeatRecoveryEnabled)
                            ReplayRecentGesturesFromHostAnchor(cachedT.TimeSeconds, nowSeconds);
                    }
                    else
                    {
                        _hostTurnVisualStart = Math.Max(0, nowSeconds - 0.26);
                        _audioHostAnchored = false;
                        _engine.Accept(new RhythmAudioCue(RhythmCueKind.T, _hostTurnVisualStart, 0.90));
                        Log("Info", "turn.host.visual_start",
                            $"estHostStart={_hostTurnVisualStart:F3}s now={nowSeconds:F3}s banner={frame.HostBannerScore:F2}");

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
                        _engine.Status.Phase == RhythmRoundPhase.Recording &&
                        _engine.Status.Recorded.Count > 0)
                    {
                        var plan = _engine.Accept(cachedL with { Kind = RhythmCueKind.L });
                        if (plan.Count > 0)
                        {
                            _audioPlayerAnchored = true;
                            Log("Info", "round.scheduled",
                                $"source=cached_audio_L count={plan.Count} keys=[{FormatPlan(plan)}]");
                        }
                    }
                }

                Log("Info", "turn.changed",
                    $"turn={_currentTurn} now={nowSeconds:F3}s hostBanner={frame.HostBannerScore:F2} playerYg={frame.PlayerYellowGreenRatio:F3}");
            }

            if (_gateOpen && _currentTurn == RhythmTurnState.Host && frame.Gesture is { } g && _visHostEnteredAt >= 0)
            {
                ObserveVisualGesture(g, nowSeconds);
            }

            return shouldCancelPresses;
        }
    }

    public TickResult Tick(double nowSeconds, bool isTargetForeground, bool isAudioFresh)
    {
        lock (_sync)
        {
            bool shouldCancelPresses = false;
            bool sceneAllowed = _vision.IsGameScene ||
                                (_gateOpen && _consecutiveSceneLossFrames < SceneLossDebounceFrames);
            bool allowed = isTargetForeground && sceneAllowed && isAudioFresh;
            _engine.SetGate(allowed);

            if (allowed != _gateOpen)
            {
                Log("Info", "gate.changed",
                    $"allowed={allowed} fg={isTargetForeground} scene={_vision.IsGameScene}({ _vision.Confidence:F2}) audioFresh={isAudioFresh} now={nowSeconds:F3}s");
            }

            if (!allowed && _gateOpen)
            {
                shouldCancelPresses = true;
                _currentTurn = RhythmTurnState.Unknown;
                _lastAudioT = null;
                _lastAudioL = null;
                if (!isAudioFresh)
                {
                    _engine.Reset("音频采集暂停，等待新的 T");
                    Log("Warn", "audio.clock.stalled", $"now={nowSeconds:F3}s");
                }
            }

            if (allowed && !_gateOpen)
            {
                _gateSince = nowSeconds;
                // Pre-roll replay: recover a T or L anchor that arrived just before the visual gate opened.
                while (_preGateCues.Count > 0)
                {
                    var pre = _preGateCues.Dequeue();
                    double age = nowSeconds - pre.TimeSeconds;
                    if (age < -0.05) continue;
                    if (pre.Kind == RhythmCueKind.T && age <= PreGateHostAnchorWindowSeconds)
                    {
                        _lastAudioT = pre;
                        Log("Info", "audio.preroll.anchor_T", $"t={pre.TimeSeconds:F3}s age={age * 1000:F0}ms conf={pre.Confidence:F2}");
                    }
                    else if (pre.Kind == RhythmCueKind.L && age <= PreGatePlayerAnchorWindowSeconds)
                    {
                        _lastAudioL = pre;
                        Log("Info", "audio.preroll.anchor_L", $"t={pre.TimeSeconds:F3}s age={age * 1000:F0}ms conf={pre.Confidence:F2}");
                    }
                }
            }

            _gateOpen = allowed;

            // Visual fallback for Player Turn start if audio L was missed
            if (allowed && _currentTurn == RhythmTurnState.Player && !_audioPlayerAnchored &&
                _engine.Status.Phase == RhythmRoundPhase.Recording && _engine.Status.Recorded.Count > 0 &&
                _playerTurnVisualStart >= 0 && (nowSeconds - _playerTurnVisualStart) >= 0.34)
            {
                _audioPlayerAnchored = true;
                var plan = _engine.Accept(new RhythmAudioCue(RhythmCueKind.L, _playerTurnVisualStart, 0.90));
                if (plan.Count > 0)
                {
                    Log("Info", "round.scheduled",
                        $"source=visual_fallback count={plan.Count} keys=[{FormatPlan(plan)}]");
                }
            }

            var due = _engine.DrainDue(nowSeconds, out int droppedExpired, out bool roundCompleted);
            if (droppedExpired > 0)
            {
                Log("Warn", "key.expired", $"dropped={droppedExpired} now={nowSeconds:F3}s");
            }

            if (due.Count > 0) _dispatchedKeyCount += due.Count;
            if (roundCompleted)
            {
                _completedRounds++;
                Log("Info", "round.completed", $"completedRounds={_completedRounds} now={nowSeconds:F3}s");
            }

            return new TickResult(due, shouldCancelPresses, droppedExpired, roundCompleted);
        }
    }

    public void ResetRound(string reason, double? newGateSince = null)
    {
        lock (_sync)
        {
            if (newGateSince.HasValue) _gateSince = newGateSince.Value;
            _engine.Reset(reason);
        }
    }

    public RhythmSessionSnapshot BuildSnapshot(
        bool isRunning,
        double clockSeconds,
        bool isTargetForeground,
        bool sendInputEnabled,
        RhythmAudioCaptureMode activeAudioMode,
        int targetProcessId,
        string audioFormatDescription,
        IReadOnlyList<string> recentLogs)
    {
        lock (_sync)
        {
            var status = _engine.Status;
            var hostStart = _engine.HostStartSeconds;

            var recentEvents = _recentCues
                .Reverse()
                .Take(12)
                .Select(c => $"{c.TimeSeconds:F3}s  [{c.Kind}]  相似度 {c.Confidence * 100:F0}%")
                .ToArray();

            var demoOffsets = status.Recorded
                .Select((note, idx) =>
                {
                    var offset = hostStart.HasValue ? note.TimeSeconds - hostStart.Value : 0;
                    return $"#{idx + 1}  {note.Kind}   +{offset:F3}s   ({note.Confidence * 100:F0}%)";
                })
                .ToArray();

            var pendingQueue = status.Pending
                .Select(k =>
                {
                    var countdown = Math.Max(0, k.DueSeconds - clockSeconds);
                    return $"{k.DueSeconds:F3}s  ->  {k.Kind}  (倒计时 {countdown:F2}s)";
                })
                .ToArray();

            return new RhythmSessionSnapshot(
                IsRunning: isRunning,
                Engine: status,
                HostStartSeconds: hostStart,
                ClockSeconds: clockSeconds,
                Vision: _vision,
                Turn: _currentTurn,
                IsTargetForeground: isTargetForeground,
                SendInputEnabled: sendInputEnabled,
                ActiveAudioMode: activeAudioMode,
                TargetProcessId: targetProcessId,
                AudioFormatDescription: audioFormatDescription,
                CompletedRounds: _completedRounds,
                DispatchedKeyCount: _dispatchedKeyCount,
                RecentEvents: recentEvents,
                DemoOffsets: demoOffsets,
                PendingQueue: pendingQueue,
                RecentLogs: recentLogs,
                PreviewPng: _previewPng,
                LatestGesture: _latestGesture);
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
            if (g.ScoreW > _visWBase && g.ScoreW < 0.36) _visWBase = g.ScoreW;
            _troughA = Math.Max(0.0, g.ScoreA);
            _troughW = Math.Max(0.0, g.ScoreW);
            _troughD = Math.Max(0.0, g.ScoreD);
            return;
        }

        _troughA = Math.Min(_troughA, Math.Max(0.0, g.ScoreA));
        _troughW = Math.Min(_troughW, Math.Max(_visWBase, g.ScoreW));
        _troughD = Math.Min(_troughD, Math.Max(0.0, g.ScoreD));

        var (hiScore, hiMargin, minProm) = g.Kind == RhythmCueKind.W
            ? (0.28, 0.22, 0.16)
            : (0.48, 0.40, 0.12);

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
                CommitVisualPeak(_pendingVisPeak, tailFlush: false);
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
            CommitVisualPeak(peak, tailFlush: false);
        }
    }

    private static bool IsStrongGestureOverride(RhythmGestureReading g) =>
        g.Margin >= 0.08 && (g.Kind == RhythmCueKind.W ? g.Score >= 0.35 : g.Score >= 0.55);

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

    private void CommitVisualPeak(RhythmGestureReading peak, bool tailFlush)
    {
        double anchor = _engine.HostStartSeconds ?? _hostTurnVisualStart;
        double rawEstOnset = peak.TimeSeconds - 0.12;
        // Reject lingering poses from the previous player turn right at host turn start (< +0.28s).
        if (rawEstOnset < anchor + 0.28) return;

        double estOnset = rawEstOnset;
        bool alreadyRecorded = _engine.Status.Recorded.Any(n => Math.Abs(n.TimeSeconds - estOnset) < 0.14);
        if (!alreadyRecorded && _engine.TryInsertRecordedNote(new RhythmAudioCue(peak.Kind, estOnset, 0.85)))
        {
            Log("Info", "vision.note.detected",
                $"kind={peak.Kind} estOnset={estOnset:F3}s score={peak.Score:F2} margin={peak.Margin:F2} tailFlush={tailFlush} total={_engine.Status.Recorded.Count}");
        }

        _lastVisNoteTime = Math.Max(_lastVisNoteTime, peak.TimeSeconds);
        SetTrough(peak.Kind, Math.Max(GetTrough(peak.Kind), peak.Score));
    }

    private static string FormatPlan(IReadOnlyList<RhythmPlannedKey> plan) =>
        string.Join(", ", plan.Select(k => $"{k.Kind}@{k.DueSeconds:F3}s(+{k.OffsetSeconds:F3}s)"));

    private void Log(string level, string eventName, string detail) =>
        _logSink?.Invoke(level, eventName, detail);
}
